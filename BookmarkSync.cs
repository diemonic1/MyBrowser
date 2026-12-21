using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Microsoft.UI.Dispatching;

namespace MyBrowser.Next;

/// <summary>Что сейчас происходит с синхронизацией закладок (значок под аватаркой профиля).</summary>
public enum SyncPhase { Off, Synced, Pending, Starting, Syncing, WaitingCloud, Closing, Error }

public sealed record SyncLogEntry(DateTime Time, string Text, bool IsError);

/// <summary>
/// Синхронизация закладок с другим браузером (Chrome, Яндекс и любой на Chromium) через его расширение
/// «D!EMONIC | MyBrowser Sync» (репозиторий BrowserExtensions, папка DIEMONIC_MyBrowserSync).
/// <para>
/// Связь — WebSocket на 127.0.0.1 (первый свободный из <see cref="Ports"/>): расширение само находит запущенный
/// MyBrowser, никаких записей в реестре и вспомогательных программ. Пускаем только расширения
/// (заголовок Origin «chrome-extension://…» — сайт его подделать не может).
/// </para>
/// <para>
/// Браузер запущен — наши правки уходят сразу. Закрыт — через 10 секунд после последней (<see cref="LocalDelay"/>):
/// вдруг вы правите дальше. Тогда MyBrowser запускает его без окон (<see cref="SyncBrowserProcess"/>), сверяет закладки, даёт
/// ему время отправить их в своё облако и закрывает. Где лежит браузер, MyBrowser узнаёт сам — по процессу,
/// который подключился.
/// </para>
/// <para>
/// Синхронизация своя у каждого профиля и только с одним браузером: файл <see cref="ConfigFile"/> в файлах профиля
/// (у профиля с паролем — зашифрован). Первое подключение расширения — вопрос «включить?»; дальше без вопросов.
/// Сверку деревьев делает <see cref="BookmarkSyncMerge"/>, расширение только отдаёт дерево и выполняет правки.
/// Пока синхронизация включена, импорт закладок недоступен (<see cref="IsEnabled"/>).
/// </para>
/// </summary>
public static class BookmarkSync
{
    public static readonly int[] Ports = [51827, 51828, 51829];
    private const string ConfigFile = "bookmark-sync.json";
    private const int MaxMessage = 64 * 1024 * 1024;
    /// <summary>Браузер закрыт — наши правки отправляются (запуском его в фоне) через столько после последней.</summary>
    public static readonly TimeSpan LocalDelay = TimeSpan.FromSeconds(10);
    /// <summary>Браузер запущен — правки уходят почти сразу (склеиваются только правки одного действия).</summary>
    private static readonly TimeSpan QuickDelay = TimeSpan.FromMilliseconds(400);
    /// <summary>Запущенный нами браузер живёт не меньше этого: успеть подтянуть изменения из своего облака.</summary>
    private static readonly TimeSpan MinBackgroundLife = TimeSpan.FromSeconds(30);
    /// <summary>И столько после последней сверки: успеть отправить правки в своё облако.</summary>
    private static readonly TimeSpan CloudGrace = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan LaunchTimeout = TimeSpan.FromSeconds(60);

    public sealed class Config
    {
        public bool Enabled { get; set; }
        public string? InstallId { get; set; }
        public string? Browser { get; set; }
        /// <summary>Exe браузера — чтобы запускать его в фоне, когда он закрыт.</summary>
        public string? ExePath { get; set; }
        public DateTime? LastSyncUtc { get; set; }
        public SyncBase? Base { get; set; }
    }

    private sealed class Client
    {
        public required WebSocket Socket { get; init; }
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public string? InstallId;
        public string Browser = "";
        public string? ExePath;
        public string State = "";
        /// <summary>Идёт сверка: ждём дерево или подтверждение правок.</summary>
        public bool Busy;
        /// <summary>Пока шла сверка, что-то поменялось — сверить ещё раз.</summary>
        public bool Dirty;
        public DateTime BusySince;
        public int Seq;
        public SyncMergeResult? Pending;
        public string? PendingSummary;
    }

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static readonly JsonSerializerOptions FileJson = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static BookmarkStore? _store;
    private static DispatcherQueue _ui = null!;
    private static Func<DialogHost?> _dialogs = () => null;
    private static Func<string?> _profileName = () => null;
    private static ProfileFiles? _files;
    private static bool _filesKnown;
    private static Config _config = new();
    private static readonly List<Client> _clients = new();
    /// <summary>Расширения, которым в этот запуск ответили «Отмена» (или от которых синхронизацию отключили) — не спрашивать снова сами.</summary>
    private static readonly HashSet<string> _declined = new();
    private static bool _asking;
    private static bool _applyingLocal;
    private static TcpListener? _listener;

    // Наши правки ждут отправки.
    private static DispatcherQueueTimer _localTimer = null!;
    private static bool _pendingLocal;
    private static DateTime _pendingDueUtc;

    // Браузер, запущенный нами в фоне.
    private static Process? _launched;
    private static string? _launchedExe;
    private static DateTime _launchedAt;
    private static DispatcherQueueTimer _launchTimer = null!;
    private static DispatcherQueueTimer _closeTimer = null!;
    private static DateTime _closeDueUtc;
    private static bool _closing;

    private static string? _error;
    private static string? _lastSummary;
    private static readonly List<SyncLogEntry> _log = new();

    /// <summary>Поменялось то, что видно в настройках (включили, отключили, подключилось расширение).</summary>
    public static event Action? StatusChanged;
    /// <summary>Поменялся этап синхронизации — значок и его попап.</summary>
    public static event Action? PhaseChanged;
    /// <summary>Из того браузера пришли новые закладки (адреса) — им можно подгрузить иконки.</summary>
    public static event Action<IReadOnlyList<string>>? BookmarksArrived;

    /// <summary>Синхронизация включена в открытом профиле — импорт закладок недоступен.</summary>
    public static bool IsEnabled => _files != null && _config.Enabled;
    /// <summary>С каким браузером синхронизируется открытый профиль.</summary>
    public static string? Browser => IsEnabled ? _config.Browser : null;
    public static DateTime? LastSyncUtc => IsEnabled ? _config.LastSyncUtc : null;
    /// <summary>Расширение браузера, с которым включена синхронизация, сейчас подключено.</summary>
    public static bool Connected => Active() != null;
    /// <summary>Подключённые расширения, с которыми синхронизация не включена (их можно включить из настроек).</summary>
    public static IReadOnlyList<(string InstallId, string Browser)> Waiting =>
        _clients.Where(c => c.InstallId != null && !(IsEnabled && c.InstallId == _config.InstallId))
            .Select(c => (c.InstallId!, c.Browser)).DistinctBy(c => c.Item1).ToList();

    public static SyncPhase Phase { get; private set; } = SyncPhase.Off;
    public static string? LastError => _error;
    public static string? LastSummary => _lastSummary;
    public static IReadOnlyList<SyncLogEntry> Log => _log;
    public static bool BrowserStartedByUs => _launched != null;

    /// <summary>Заголовок этапа для попапа.</summary>
    public static string PhaseTitle => Phase switch
    {
        SyncPhase.Off => "Синхронизация выключена",
        SyncPhase.Synced => "Всё синхронизировано",
        SyncPhase.Pending => "Ждём, пока вы закончите править",
        SyncPhase.Starting => $"Запускаем «{Browser}» в фоне",
        SyncPhase.Syncing => "Сверяем закладки",
        SyncPhase.WaitingCloud => "Ждём отправки в облако",
        SyncPhase.Closing => $"Закрываем «{Browser}»",
        SyncPhase.Error => "Ошибка синхронизации",
        _ => "",
    };

    /// <summary>Пояснение этапа (с обратным отсчётом — попап обновляет его раз в секунду).</summary>
    public static string PhaseText
    {
        get
        {
            var b = $"«{Browser}»";
            static string Secs(DateTime due) => $"{Math.Max(0, (int)Math.Ceiling((due - DateTime.UtcNow).TotalSeconds))} с";
            return Phase switch
            {
                SyncPhase.Off => "Поставьте расширение «D!EMONIC | MyBrowser Sync» в Chrome, Яндекс Браузер или другой браузер на Chromium.",
                SyncPhase.Synced => Connected
                    ? $"{b} запущен: правки уходят туда и приходят оттуда сразу."
                    : $"{b} закрыт. Когда вы поменяете закладки, MyBrowser запустит его в фоне без окон, передаст правки и закроет.",
                SyncPhase.Pending => Connected ? $"Отправляем в {b}."
                    : $"{b} закрыт: запустим его в фоне через {Secs(_pendingDueUtc)} — отсчёт идёт заново от каждой правки.",
                SyncPhase.Starting => "Без окон и значка в трее. Ждём, пока подключится расширение.",
                SyncPhase.Syncing => $"Обмен правками с {b}.",
                SyncPhase.WaitingCloud => $"{b} отправляет изменения в свою облачную синхронизацию и подтягивает чужие. Закроем через {Secs(_closeDueUtc)}.",
                SyncPhase.Closing => "Штатно: профиль браузера сохраняется, при следующем запуске он не пожалуется на неправильное закрытие.",
                SyncPhase.Error => _error ?? "",
                _ => "",
            };
        }
    }

    /// <summary>Запускается главным окном один раз.</summary>
    public static void Start(BookmarkStore store, DispatcherQueue ui, Func<DialogHost?> dialogs, Func<string?> profileName)
    {
        if (_store != null) return;
        _store = store;
        _ui = ui;
        _dialogs = dialogs;
        _profileName = profileName;
        _localTimer = NewTimer(LocalDelay);
        _launchTimer = NewTimer(LaunchTimeout);
        _closeTimer = NewTimer(TimeSpan.FromSeconds(1));
        _localTimer.Tick += (_, _) =>
        {
            _localTimer.Stop();
            Trigger();
        };
        _launchTimer.Tick += (_, _) =>
        {
            _launchTimer.Stop();
            if (_launched == null || Connected) return;
            Fail($"«{Browser}» запустился, но расширение не подключилось за минуту. Проверьте, что расширение MyBrowser Sync в нём включено.");
            CloseLaunched();
        };
        _closeTimer.Tick += (_, _) =>
        {
            _closeTimer.Stop();
            // Пока вы правите или идёт сверка — подождать ещё.
            if (_pendingLocal || _localTimer.IsRunning || Active() is { Busy: true }) { ScheduleClose(TimeSpan.FromSeconds(5)); return; }
            CloseLaunched();
        };
        store.Changed += OnStoreChanged;
        OnStoreChanged();
        Listen();
    }

    private static DispatcherQueueTimer NewTimer(TimeSpan interval)
    {
        var t = _ui.CreateTimer();
        t.Interval = interval;
        t.IsRepeating = false;
        return t;
    }

    /// <summary>Выполнить на потоке окна и дождаться (сообщения приходят из фоновых потоков).</summary>
    private static Task OnUi(Action action)
    {
        var tcs = new TaskCompletionSource();
        if (!_ui.TryEnqueue(() =>
        {
            try { action(); tcs.SetResult(); }
            catch (Exception ex) { tcs.SetException(ex); }
        })) tcs.SetResult();
        return tcs.Task;
    }

    /// <summary>Выход из программы: закрыть подключения и запущенный нами браузер.</summary>
    public static void Stop()
    {
        try { _listener?.Stop(); } catch { /* уже остановлен */ }
        foreach (var c in _clients.ToList())
            try { c.Socket.Abort(); } catch { /* уже закрыт */ }
        if (_launched is { } p)
            try
            {
                if (!p.HasExited && !SyncBrowserProcess.HasVisibleWindow(p.Id) && SyncBrowserProcess.CloseHiddenWindows(p.Id) >= 0)
                {
                    Thread.Sleep(2500);
                    if (!p.HasExited) p.Kill(entireProcessTree: true);
                }
            }
            catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>«Синхронизировать сейчас» из попапа: не ждать 10 секунд; браузер закрыт — запустить.</summary>
    public static void SyncNow()
    {
        if (!IsEnabled) return;
        _localTimer.Stop();
        _pendingLocal = true;
        Trigger();
        UpdatePhase();
    }

    // ───────────────────────────── журнал и этап ─────────────────────────────

    private static void Note(string text, bool error = false)
    {
        _log.Insert(0, new SyncLogEntry(DateTime.Now, text, error));
        if (_log.Count > 40) _log.RemoveAt(_log.Count - 1);
        if (error) Journal.Log(new InvalidOperationException("Синхронизация закладок: " + text));
    }

    private static void Fail(string text)
    {
        _error = text;
        Note(text, true);
        UpdatePhase();
    }

    private static void UpdatePhase()
    {
        var active = Active();
        Phase = !IsEnabled ? SyncPhase.Off
            : _closing ? SyncPhase.Closing
            : active is { Busy: true } ? SyncPhase.Syncing
            : _launched != null && active == null && _launchTimer.IsRunning ? SyncPhase.Starting
            : _error != null ? SyncPhase.Error
            : _pendingLocal || _localTimer.IsRunning ? SyncPhase.Pending
            : _launched != null && _closeTimer.IsRunning ? SyncPhase.WaitingCloud
            : SyncPhase.Synced;
        PhaseChanged?.Invoke();
    }

    // ───────────────────────────── включение и отключение ─────────────────────────────

    public static void Enable(string installId)
    {
        var client = _clients.FirstOrDefault(c => c.InstallId == installId);
        if (client == null || _files == null) return;
        _config = new Config { Enabled = true, InstallId = installId, Browser = client.Browser, ExePath = client.ExePath };
        _declined.Remove(installId);
        _error = null;
        _log.Clear();
        Note($"Синхронизация с «{client.Browser}» включена");
        SaveConfig();
        foreach (var c in _clients) Evaluate(c);
        StatusChanged?.Invoke();
        UpdatePhase();
    }

    public static void Disable()
    {
        if (_files == null) return;
        _config = new Config();
        SaveConfig();
        _localTimer.Stop();
        _pendingLocal = false;
        _error = null;
        foreach (var c in _clients)
        {
            if (c.InstallId != null) _declined.Add(c.InstallId);
            ResetCycle(c);
            Evaluate(c);
        }
        if (_launched != null) CloseLaunched();
        StatusChanged?.Invoke();
        UpdatePhase();
    }

    private static void ResetCycle(Client c)
    {
        c.Busy = false;
        c.Dirty = false;
        c.Pending = null;
    }

    // ───────────────────────────── профиль и наши правки ─────────────────────────────

    private static void OnStoreChanged()
    {
        if (_store == null || _applyingLocal) return;
        if (!_filesKnown || !ReferenceEquals(_store.Files, _files))
        {
            // Открыли другой профиль (или закрыли текущий): у него своя синхронизация.
            _filesKnown = true;
            _files = _store.Files;
            _config = LoadConfig();
            _localTimer.Stop();
            _pendingLocal = false;
            _error = null;
            _log.Clear();
            _lastSummary = null;
            foreach (var c in _clients)
            {
                ResetCycle(c);
                Evaluate(c);
            }
            StatusChanged?.Invoke();
            UpdatePhase();
            return;
        }
        if (!IsEnabled) return;
        // Ваша правка. Браузер запущен (расширение на связи) — отправить сразу (короткая пауза лишь склеивает правки
        // одного действия, например перетаскивания); закрыт — через 10 секунд после последней: запускать его ради
        // каждой правки незачем, вдруг вы правите дальше.
        _pendingLocal = true;
        _localTimer.Stop();
        _localTimer.Interval = Connected ? QuickDelay : LocalDelay;
        _pendingDueUtc = DateTime.UtcNow + _localTimer.Interval;
        _localTimer.Start();
        UpdatePhase();
    }

    private static Config LoadConfig()
    {
        if (_files == null) return new Config();
        try { return _files.ReadJson<Config>(ConfigFile, FileJson) ?? new Config(); }
        catch (Exception ex) { Journal.Log(ex); return new Config(); }
    }

    private static void SaveConfig()
    {
        try { _files?.WriteText(ConfigFile, JsonSerializer.Serialize(_config, FileJson)); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static Client? Active() =>
        IsEnabled ? _clients.FirstOrDefault(c => c.InstallId == _config.InstallId) : null;

    /// <summary>Пора отправить наши правки: браузер подключён — сверить, закрыт — запустить в фоне.</summary>
    private static void Trigger()
    {
        if (!IsEnabled) return;
        if (Active() is { } c) { RequestTree(c); UpdatePhase(); return; }
        if (_launched != null && !_launched.HasExited) return; // уже запускается — сверим, когда подключится
        Launch();
    }

    // ───────────────────────────── браузер в фоне ─────────────────────────────

    private static void Launch()
    {
        var b = $"«{Browser}»";
        var exe = _config.ExePath is { } known && File.Exists(known) ? known : GuessExe(_config.Browser);
        if (string.IsNullOrEmpty(exe) || !File.Exists(exe))
        {
            Fail($"Не знаю, где установлен {b}, — не могу запустить его в фоне. Откройте его один раз: расширение подключится, " +
                 "и MyBrowser запомнит. Правки отправятся сами.");
            return;
        }
        var running = SyncBrowserProcess.ProcessesOf(exe);
        var isRunning = running.Count > 0;
        foreach (var p in running) p.Dispose();
        if (isRunning)
        {
            Fail($"{b} запущен, но расширение MyBrowser Sync не подключено. Проверьте, что оно включено. " +
                 "Правки отправятся, как только оно подключится.");
            return;
        }
        try
        {
            _launched = SyncBrowserProcess.Launch(exe);
            _launchedExe = exe;
            _launchedAt = DateTime.UtcNow;
            _error = null;
            _launchTimer.Stop();
            _launchTimer.Start();
            Note($"{b} закрыт — запускаю его в фоне, без окон");
        }
        catch (Exception ex)
        {
            _launched = null;
            Fail($"Не удалось запустить {b}: {ex.Message}");
            return;
        }
        UpdatePhase();
    }

    /// <summary>Exe браузера в обычных местах установки — пока расширение ни разу не подключалось к этой версии.</summary>
    private static string? GuessExe(string? browser)
    {
        var rel = browser switch
        {
            "Яндекс Браузер" => @"Yandex\YandexBrowser\Application\browser.exe",
            "Google Chrome" => @"Google\Chrome\Application\chrome.exe",
            "Microsoft Edge" => @"Microsoft\Edge\Application\msedge.exe",
            "Brave" => @"BraveSoftware\Brave-Browser\Application\brave.exe",
            "Vivaldi" => @"Vivaldi\Application\vivaldi.exe",
            _ => null,
        };
        if (rel == null) return null;
        foreach (var root in new[] { Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolder.ProgramFiles, Environment.SpecialFolder.ProgramFilesX86 })
        {
            var path = Path.Combine(Environment.GetFolderPath(root), rel);
            if (File.Exists(path)) return path;
        }
        return null;
    }

    private static void ScheduleClose(TimeSpan? after = null)
    {
        if (_launched == null) return;
        var now = DateTime.UtcNow;
        var due = after is { } a ? now + a : new[] { now + CloudGrace, _launchedAt + MinBackgroundLife }.Max();
        _closeDueUtc = due;
        _closeTimer.Stop();
        _closeTimer.Interval = due - now < TimeSpan.FromMilliseconds(100) ? TimeSpan.FromMilliseconds(100) : due - now;
        _closeTimer.Start();
        UpdatePhase();
    }

    /// <summary>
    /// Закрывает запущенный нами браузер: вежливо закрыть его скрытые окна (профиль сохраняется штатно), через
    /// 4 секунды — завершить оставшийся пустой процесс. Если вы тем временем открыли в нём окно — не трогаем.
    /// </summary>
    private static async void CloseLaunched()
    {
        if (_launched is not { } proc || _closing) return;
        _closeTimer.Stop();
        _launchTimer.Stop();
        var b = $"«{Browser ?? _config.Browser}»";
        try
        {
            var main = proc;
            if (main.HasExited && _launchedExe != null)
            {
                // Exe оказался запускающим и передал работу другому процессу — берём самый ранний процесс браузера.
                var all = SyncBrowserProcess.ProcessesOf(_launchedExe);
                main = all.OrderBy(p => { try { return p.StartTime; } catch { return DateTime.MaxValue; } }).FirstOrDefault() ?? proc;
                foreach (var p in all.Where(p => p != main)) p.Dispose();
            }
            if (main.HasExited) { Note($"{b} уже закрыт"); return; }
            if (SyncBrowserProcess.HasVisibleWindow(main.Id))
            {
                Note($"{b} открыт вами — оставляю его работать");
                return;
            }
            _closing = true;
            UpdatePhase();
            SyncBrowserProcess.CloseHiddenWindows(main.Id);
            await Task.Delay(4000);
            if (!main.HasExited && !SyncBrowserProcess.HasVisibleWindow(main.Id)) main.Kill(entireProcessTree: true);
            Note($"{b} закрыт");
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            Note($"Не удалось закрыть {b}: {ex.Message}", true);
        }
        finally
        {
            _closing = false;
            _launched = null;
            _launchedExe = null;
            UpdatePhase();
        }
    }

    // ───────────────────────────── состояние расширения ─────────────────────────────

    /// <summary>Что сказать расширению: active / busy / off / asking / noprofile — и спросить, если оно новое.</summary>
    private static void Evaluate(Client c)
    {
        if (c.InstallId == null) return;
        if (_files == null) { SendStatus(c, "noprofile"); return; }
        if (_config.Enabled)
        {
            if (c.InstallId == _config.InstallId)
            {
                var changed = false;
                if (c.Browser.Length > 0 && _config.Browser != c.Browser) { _config.Browser = c.Browser; changed = true; }
                if (c.ExePath != null && _config.ExePath != c.ExePath) { _config.ExePath = c.ExePath; changed = true; }
                if (changed) SaveConfig();
                _launchTimer.Stop();
                SendStatus(c, "active");
                RequestTree(c);
                UpdatePhase();
            }
            else SendStatus(c, "busy");
            return;
        }
        if (_declined.Contains(c.InstallId)) { SendStatus(c, "off"); return; }
        Ask(c);
    }

    private static void SendStatus(Client c, string state)
    {
        c.State = state;
        Send(c, new { type = "status", state, profile = _profileName() ?? "", browser = _config.Browser ?? "" });
    }

    private static void Ask(Client c)
    {
        SendStatus(c, "asking");
        if (_asking) return;
        _asking = true;
        var installId = c.InstallId!;
        // Не изнутри обработчика сообщения: окно-вопрос ждёт ответа, а сообщения пусть идут своим чередом.
        _ui.TryEnqueue(async () =>
        {
            try
            {
                var client = _clients.FirstOrDefault(x => x.InstallId == installId);
                if (client == null || _files == null || _config.Enabled || _dialogs() is null) { return; }
                var profile = _profileName();
                // Браузер в трее — вопрос отдельным окном поверх всех: расширение не висит в «спрашиваю», пока окно не откроют.
                var yes = await Notice.Choose($"Синхронизировать закладки с «{client.Browser}»?",
                    $"В «{client.Browser}» установлено расширение MyBrowser Sync. Если включить, закладки " +
                    (string.IsNullOrEmpty(profile) ? "этого профиля" : $"профиля «{profile}»") +
                    " и этого браузера объединятся (одинаковые не удвоятся) и дальше будут меняться вместе: " +
                    "добавили, переименовали, перенесли или удалили здесь — то же произойдёт там, и наоборот. " +
                    "Его «Другие закладки» — папка «Другие закладки» на нашей панели. Когда он закрыт, MyBrowser " +
                    "запускает его в фоне без окон, передаёт правки и закрывает.\n\n" +
                    "Пока синхронизация включена, импорт закладок недоступен. Отключить — в окне значка синхронизации на боковой панели.",
                    "Включить") == 0;
                if (yes && _clients.Any(x => x.InstallId == installId)) Enable(installId);
                else
                {
                    _declined.Add(installId);
                    foreach (var x in _clients.Where(x => x.InstallId == installId)) Evaluate(x);
                    StatusChanged?.Invoke();
                }
            }
            catch (Exception ex) { Journal.Log(ex); }
            finally
            {
                _asking = false;
                // Пока висел вопрос, могли подключиться другие — спросить и их.
                foreach (var x in _clients.Where(x => x.State == "asking").ToList()) Evaluate(x);
            }
        });
    }

    // ───────────────────────────── сверка ─────────────────────────────

    private static void RequestTree(Client c)
    {
        // Ответа нет полминуты (расширение не смогло прочитать закладки, потерялось сообщение) — спросить заново.
        if (c.Busy && DateTime.UtcNow - c.BusySince < TimeSpan.FromSeconds(30)) { c.Dirty = true; return; }
        c.Busy = true;
        c.Pending = null;
        c.BusySince = DateTime.UtcNow;
        Send(c, new { type = "getTree", seq = ++c.Seq });
    }

    private static void OnTree(Client c, SyncRemoteTree? tree)
    {
        if (_store == null || Active() != c) return;
        if (c.Pending != null) { c.Dirty = true; return; } // ждём подтверждения прошлых правок
        if (tree?.Bar == null) { c.Busy = false; UpdatePhase(); return; }
        c.Busy = true;
        c.BusySince = DateTime.UtcNow;
        // Отправляем наши закладки такими, какие они сейчас: всё, что вы поменяли до этой секунды, уходит этой сверкой.
        _localTimer.Stop();
        _pendingLocal = false;
        UpdatePhase();

        var before = Flatten(_store.Bar);
        SyncMergeResult result;
        try { result = BookmarkSyncMerge.Merge(_store.Bar, tree, _config.Base); }
        catch (Exception ex)
        {
            Journal.Log(ex);
            c.Busy = false;
            Fail("Не удалось сверить закладки: " + ex.Message);
            return;
        }
        var after = Flatten(result.Bar);
        var arrived = after.Where(kv => !before.ContainsKey(kv.Key) && kv.Value.Url is { Length: > 0 }).Select(kv => kv.Value.Url!).ToList();
        c.PendingSummary = Summary(result.Ops, before, after);
        if (result.LocalChanged)
        {
            _applyingLocal = true;
            try { _store.Replace(result.Bar); }
            finally { _applyingLocal = false; }
            if (arrived.Count > 0) BookmarksArrived?.Invoke(arrived);
        }
        if (result.Ops.Count == 0)
        {
            Finish(c, result.Base, new Dictionary<string, string>(), sent: false);
            return;
        }
        c.Pending = result;
        Send(c, new { type = "apply", seq = c.Seq, ops = result.Ops });
    }

    private static void OnApplied(Client c, JsonNode msg)
    {
        if (Active() != c || c.Pending is not { } pending) return;
        var created = new Dictionary<string, string>();
        if (msg["created"] is JsonObject obj)
            foreach (var (k, v) in obj)
                if (v?.GetValue<string>() is { } id) created[k] = id;
        if (msg["failed"] is JsonArray failed && failed.Count > 0)
            Note($"«{Browser}» не принял правок: {failed.Count} — они остались только здесь. " + failed.ToJsonString(), true);
        c.Pending = null;
        Finish(c, pending.Base, created, sent: true);
    }

    private static void Finish(Client c, SyncBase newBase, Dictionary<string, string> created, bool sent)
    {
        BookmarkSyncMerge.Resolve(newBase, created);
        _config.Base = newBase;
        _config.LastSyncUtc = DateTime.UtcNow;
        SaveConfig();
        c.Busy = false;
        _error = null;
        if (c.PendingSummary is { } summary)
        {
            _lastSummary = summary;
            if (summary != NoChanges) Note(summary);
            c.PendingSummary = null;
        }
        if (c.Dirty)
        {
            c.Dirty = false;
            RequestTree(c);
        }
        if (_launched != null) ScheduleClose();
        StatusChanged?.Invoke();
        UpdatePhase();
    }

    private const string NoChanges = "Сверено, изменений нет";

    /// <summary>Снимок значений (сверка правит те же объекты закладок на месте — ссылки на них не годятся).</summary>
    private static Dictionary<string, (string Title, string? Url)> Flatten(List<BookmarkNode> bar)
    {
        var map = new Dictionary<string, (string, string?)>();
        foreach (var n in BookmarkStore.Walk(bar)) map.TryAdd(n.Id, (n.Title, n.Url));
        return map;
    }

    private static string Summary(List<SyncOp> ops, Dictionary<string, (string Title, string? Url)> before,
        Dictionary<string, (string Title, string? Url)> after)
    {
        static string Part(int n, string what) => n > 0 ? $"{what} {n}" : "";
        static string Join(params string[] parts) => string.Join(", ", parts.Where(p => p.Length > 0));
        var sent = Join(Part(ops.Count(o => o.Op == "create"), "добавлено"), Part(ops.Count(o => o.Op == "update"), "изменено"),
            Part(ops.Count(o => o.Op == "move"), "перенесено"), Part(ops.Count(o => o.Op == "remove"), "удалено"));
        var changed = after.Count(kv => before.TryGetValue(kv.Key, out var old) && (old.Title != kv.Value.Title || old.Url != kv.Value.Url));
        var got = Join(Part(after.Keys.Count(k => !before.ContainsKey(k)), "добавлено"), Part(changed, "изменено"),
            Part(before.Keys.Count(k => !after.ContainsKey(k)), "удалено"));
        if (sent.Length == 0 && got.Length == 0) return NoChanges;
        return Join(sent.Length > 0 ? $"Отправлено в «{Browser}»: {sent}" : "", got.Length > 0 ? $"получено оттуда: {got}" : "");
    }

    // ───────────────────────────── сообщения ─────────────────────────────

    private static void OnMessage(Client c, string text)
    {
        JsonNode? msg;
        try { msg = JsonNode.Parse(text); }
        catch { return; }
        if (msg == null) return;
        switch (msg["type"]?.GetValue<string>())
        {
            case "hello":
                c.InstallId = msg["installId"]?.GetValue<string>() is { Length: > 0 and <= 100 } id ? id : null;
                c.Browser = BrowserTitle(msg["browser"]?.GetValue<string>());
                if (IsEnabled && c.InstallId == _config.InstallId)
                    Note(_launched != null ? $"«{c.Browser}» запущен в фоне, расширение подключилось" : $"«{c.Browser}» подключился");
                Evaluate(c);
                StatusChanged?.Invoke();
                break;
            case "ping":
                Send(c, new { type = "pong" });
                break;
            case "tree":
                SyncRemoteTree? tree = null;
                try { tree = msg["tree"]?.Deserialize<SyncRemoteTree>(Json); }
                catch (Exception ex) { Journal.Log(ex); }
                OnTree(c, tree);
                break;
            case "applied":
                OnApplied(c, msg);
                break;
            case "request":
                if (c.InstallId == null || IsEnabled) { Evaluate(c); break; }
                _declined.Remove(c.InstallId);
                Ask(c);
                break;
            case "syncNow":
                if (Active() == c) RequestTree(c);
                else Evaluate(c);
                break;
        }
    }

    private static string BrowserTitle(string? name) => name switch
    {
        "Yandex Browser" => "Яндекс Браузер",
        null or "" => "Браузер",
        _ => name.Length > 60 ? name[..60] : name,
    };

    private static void Send(Client c, object msg)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(msg, Json);
        _ = Task.Run(async () =>
        {
            await c.SendLock.WaitAsync();
            try
            {
                if (c.Socket.State == WebSocketState.Open)
                    await c.Socket.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
            }
            catch { /* отключились — уберёт цикл чтения */ }
            finally { c.SendLock.Release(); }
        });
    }

    // ───────────────────────────── WebSocket-сервер ─────────────────────────────

    private static void Listen()
    {
        foreach (var port in Ports)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Loopback, port);
                listener.Server.ExclusiveAddressUse = true;
                listener.Start();
                _listener = listener;
                _ = Task.Run(() => AcceptLoop(listener));
                return;
            }
            catch (SocketException) { /* порт занят — следующий */ }
        }
        Journal.Log(new InvalidOperationException("Синхронизация закладок: все порты заняты: " + string.Join(", ", Ports)));
    }

    private static async Task AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            TcpClient tcp;
            try { tcp = await listener.AcceptTcpClientAsync(); }
            catch { return; } // остановлен
            _ = Task.Run(() => Serve(tcp));
        }
    }

    private static async Task Serve(TcpClient tcp)
    {
        using var _ = tcp;
        var stream = tcp.GetStream();
        WebSocket socket;
        string? exe = null;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var head = await ReadHead(stream, cts.Token);
            var lines = head.Split("\r\n");
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in lines.Skip(1))
            {
                var colon = line.IndexOf(':');
                if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
            }
            var origin = headers.GetValueOrDefault("Origin") ?? "";
            if (!lines[0].StartsWith("GET /mybrowser-sync", StringComparison.Ordinal)
                || !origin.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase)
                || headers.GetValueOrDefault("Sec-WebSocket-Key") is not { Length: > 0 } key)
            {
                await stream.WriteAsync("HTTP/1.1 403 Forbidden\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray());
                return;
            }
            // Какой браузер подключился (его exe) — чтобы потом запускать его в фоне.
            if (tcp.Client.RemoteEndPoint is IPEndPoint remote && tcp.Client.LocalEndPoint is IPEndPoint local)
                exe = SyncBrowserProcess.ExeOfConnection(remote.Port, local.Port);
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n"));
            socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions
            {
                IsServer = true,
                KeepAliveInterval = TimeSpan.FromSeconds(30),
            });
        }
        catch { return; }

        var client = new Client { Socket = socket, ExePath = exe };
                await OnUi(() => _clients.Add(client));
        try
        {
            var buffer = new byte[64 * 1024];
            using var message = new MemoryStream();
            while (socket.State == WebSocketState.Open)
            {
                var r = await socket.ReceiveAsync(buffer, CancellationToken.None);
                if (r.MessageType == WebSocketMessageType.Close) break;
                message.Write(buffer, 0, r.Count);
                if (message.Length > MaxMessage) break;
                if (!r.EndOfMessage) continue;
                var text = Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
                message.SetLength(0);
                await OnUi(() =>
                {
                    try { OnMessage(client, text); }
                    catch (Exception ex) { Journal.Log(ex); }
                });
            }
        }
        catch { /* соединение оборвалось */ }
        finally
        {
            try { socket.Abort(); } catch { /* уже закрыт */ }
            await OnUi(() =>
            {
                var wasActive = Active() == client;
                _clients.Remove(client);
                if (wasActive)
                {
                    if (_launched == null) Note($"«{client.Browser}» закрыт");
                    // Сверка оборвалась — повторить через 10 секунд (браузер закрыт — запустим в фоне).
                    if ((client.Busy || client.Pending != null) && !_closing)
                    {
                        _pendingLocal = true;
                        _pendingDueUtc = DateTime.UtcNow + LocalDelay;
                        _localTimer.Stop();
                        _localTimer.Interval = LocalDelay;
                        _localTimer.Start();
                    }
                }
                StatusChanged?.Invoke();
                UpdatePhase();
            });
        }
    }

    private static async Task<string> ReadHead(NetworkStream stream, CancellationToken ct)
    {
        // По байту до пустой строки: сразу за заголовками пойдут кадры WebSocket, их не трогаем.
        var bytes = new List<byte>(1024);
        var one = new byte[1];
        while (bytes.Count < 16 * 1024)
        {
            if (await stream.ReadAsync(one, ct) == 0) throw new IOException("closed");
            bytes.Add(one[0]);
            var n = bytes.Count;
            if (n >= 4 && bytes[n - 4] == '\r' && bytes[n - 3] == '\n' && bytes[n - 2] == '\r' && bytes[n - 1] == '\n')
                return Encoding.ASCII.GetString(bytes.ToArray(), 0, n - 4);
        }
        throw new IOException("header too large");
    }
}
