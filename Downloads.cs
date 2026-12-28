using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

public enum DownloadState { InProgress, Paused, Completed, Failed, Cancelled }

/// <summary>Скачанный (или скачиваемый) файл в менеджере загрузок профиля. Формат downloads.json — тот же, что у WPF-версии.</summary>
public sealed class DownloadRecord : Notify
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; set; }

    private long _total, _received;
    public long TotalBytes { get => _total; set { if (Set(ref _total, value)) Changed(); } }
    public long ReceivedBytes { get => _received; set { if (Set(ref _received, value)) Changed(); } }

    private DownloadState _state;
    public DownloadState State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            if (value == DownloadState.Completed) _exists = true; // только что скачан — файл на месте
            Changed();
        }
    }

    private string? _error;
    public string? Error { get => _error; set { if (Set(ref _error, value)) Changed(); } }

    /// <summary>Скачан, а по нему ещё не щёлкали в менеджере (пока есть такие — кнопка менеджера видна).</summary>
    private bool _isNew;
    public bool IsNew { get => _isNew; set => Set(ref _isNew, value); }

    private double _speed;
    /// <summary>Скорость, байт в секунду (пока качается).</summary>
    [JsonIgnore] public double Speed { get => _speed; set { if (Set(ref _speed, value)) Changed(); } }

    [JsonIgnore] public CoreWebView2DownloadOperation? Operation { get; set; }
    /// <summary>Список, где эта загрузка; null — убрана из него.</summary>
    [JsonIgnore] internal DownloadList? List { get; set; }
    [JsonIgnore] public long LastBytes { get; set; }
    [JsonIgnore] public DateTime LastTick { get; set; }
    /// <summary>
    /// Сколько скачано на самом деле: движок сообщает об этом очень часто, а в ReceivedBytes (и на экран) число
    /// попадает раз в секунду (Downloads.UpdateSpeed) — иначе строка и полоска перерисовывались на каждый пакет.
    /// </summary>
    [JsonIgnore] public long PendingBytes { get; set; }

    /// <summary>Есть ли файл на диске — запомненное; проверяется в фоне при открытии списка (Downloads.CheckFiles).</summary>
    private bool? _exists;

    public void SetExists(bool exists)
    {
        if (_exists == exists) return;
        _exists = exists;
        Changed();
    }

    [JsonIgnore] public string FileName => System.IO.Path.GetFileName(Path);
    [JsonIgnore] public bool IsActive => State is DownloadState.InProgress or DownloadState.Paused;
    [JsonIgnore] public bool FileExists => State == DownloadState.Completed && (_exists ?? true);
    [JsonIgnore] public double Progress => TotalBytes > 0 ? Math.Clamp((double)ReceivedBytes / TotalBytes, 0, 1) : 0;
    [JsonIgnore] public bool HasTotal => TotalBytes > 0;

    /// <summary>Строка состояния под именем файла.</summary>
    [JsonIgnore]
    public string StatusText => State switch
    {
        DownloadState.InProgress => (TotalBytes > 0 ? L.T("downloads.received_of", ("received", Size(ReceivedBytes)), ("total", Size(TotalBytes))) : Size(ReceivedBytes)) +
                                    (Speed > 0 ? " · " + L.T("units.per_second", ("size", Size((long)Speed))) : "") + Remaining(),
        DownloadState.Paused => TotalBytes > 0 ? L.T("downloads.paused_of", ("received", Size(ReceivedBytes)), ("total", Size(TotalBytes)))
            : L.T("downloads.paused", ("received", Size(ReceivedBytes))),
        DownloadState.Completed => FileExists ? $"{Size(TotalBytes > 0 ? TotalBytes : ReceivedBytes)} · {UrlUtil.HostOf(Url)}" : L.T("downloads.file_gone"),
        DownloadState.Cancelled => L.T("downloads.cancelled"),
        _ => L.T("downloads.error", ("reason", ErrorText)),
    };

    // l10n-keys: downloads.errors.*
    /// <summary>Причина ошибки: в <see cref="Error"/> лежит ключ текста; в списках, сохранённых до появления переводов, — сам русский текст.</summary>
    private string ErrorText => Error == null ? L.T("downloads.errors.other") : Error.StartsWith("downloads.errors.", StringComparison.Ordinal) ? L.T(Error) : Error;

    private string Remaining()
    {
        if (Speed <= 0 || TotalBytes <= 0 || ReceivedBytes >= TotalBytes) return "";
        var s = (TotalBytes - ReceivedBytes) / Speed;
        return " · " + (s < 60 ? L.T("downloads.left_seconds", ("time", Math.Ceiling(s))) : s < 3600 ? L.T("downloads.left_minutes", ("time", Math.Ceiling(s / 60)))
            : L.T("downloads.left_hours", ("time", $"{s / 3600:0.#}")));
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => L.T("units.bytes", ("size", bytes)),
        < 1024 * 1024 => L.T("units.kilobytes", ("size", (bytes / 1024.0).ToString("0.#"))),
        < 1024L * 1024 * 1024 => L.T("units.megabytes", ("size", (bytes / 1024.0 / 1024).ToString("0.#"))),
        _ => L.T("units.gigabytes", ("size", (bytes / 1024.0 / 1024 / 1024).ToString("0.##"))),
    };

    /// <summary>Пересчитать производные свойства (строку состояния, прогресс).</summary>
    public void Changed()
    {
        Raise(nameof(StatusText));
        Raise(nameof(Progress));
        Raise(nameof(HasTotal));
        Raise(nameof(IsActive));
        Raise(nameof(FileExists));
    }
}

/// <summary>Загрузки одного владельца страниц (<see cref="TabContext"/>): хранятся в его файлах (downloads.json); файлов нет — только в памяти.</summary>
public sealed class DownloadList
{
    private const string FileName = "downloads.json";
    private const int Max = 300;

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private ProfileFiles? _files;
    private readonly UiTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>Загрузки, новые — первыми.</summary>
    public ObservableCollection<DownloadRecord> Items { get; } = new();

    /// <summary>Чьи это загрузки: «Скачать снова» открывает страницу этого владельца.</summary>
    internal TabContext? Owner { get; set; }

    /// <summary>Что-то поменялось: число идущих загрузок, новые файлы, список.</summary>
    public event Action? Changed;

    public DownloadList() => _saveTimer.Tick += (_, _) => Flush();

    /// <summary>Качается или стоит на паузе: движок ещё нужен.</summary>
    public bool HasUnfinished => Items.Any(d => d.IsActive);
    public int ActiveCount => Items.Count(d => d.State == DownloadState.InProgress);
    public bool AnyNew => Items.Any(d => d.IsNew);

    /// <summary>Читает список из файлов профиля, ничего не меняя в открытом (можно в фоне); null — его нет или он не прочитался.</summary>
    internal static List<DownloadRecord>? Load(ProfileFiles files)
    {
        try { return files.ReadJson<List<DownloadRecord>>(FileName, Json); }
        catch (Exception ex) { Journal.Log(ex); return null; }
    }

    /// <summary>Открывает список из этих файлов; прежние загрузки отменяются. null — закрыть.</summary>
    public void Reload(ProfileFiles? files) => Reload(files, files != null ? Load(files) : null);

    /// <param name="ready">Уже прочитанное из <paramref name="files"/> (<see cref="Load"/>).</param>
    internal void Reload(ProfileFiles? files, List<DownloadRecord>? ready)
    {
        Flush();
        foreach (var d in Items.ToList())
        {
            try { d.Operation?.Cancel(); } catch { /* уже */ }
            Downloads.Forget(d);
            d.List = null; // последние события отменённой загрузки следующему профилю не нужны
        }
        _files = files;
        Items.Clear();
        foreach (var d in ready ?? [])
        {
            // Прерванные закрытием программы — ошибка (докачать можно кнопкой «Скачать снова»).
            if (d.IsActive) { d.State = DownloadState.Failed; d.Error = "downloads.errors.browser_closed"; }
            d.List = this;
            Items.Add(d);
        }
        RaiseChanged();
    }

    private void Touch()
    {
        if (_files != null) _saveTimer.Start(); // заново: пишем через 2 секунды после последнего изменения
    }

    public void Flush()
    {
        _saveTimer.Stop();
        if (_files == null) return;
        try { _files.WriteText(FileName, JsonSerializer.Serialize(Items.ToList(), Json)); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    internal void RaiseChanged()
    {
        Changed?.Invoke();
        Touch();
    }

    internal void Add(DownloadRecord d)
    {
        d.List = this;
        Items.Insert(0, d);
        while (Items.Count > Max) Items.RemoveAt(Items.Count - 1);
        RaiseChanged();
    }

    internal void Remove(DownloadRecord d)
    {
        Items.Remove(d);
        RaiseChanged();
    }

    /// <summary>Проверяет в фоне, на месте ли скачанные файлы (при открытии списка загрузок).</summary>
    public void CheckFiles()
    {
        var done = Items.Where(d => d.State == DownloadState.Completed).Select(d => (Record: d, d.Path)).ToList();
        if (done.Count == 0) return;
        Task.Run(() =>
        {
            var result = done.Select(x => (x.Record, Exists: File.Exists(x.Path))).ToList();
            UiThread.Post(() => { foreach (var (d, exists) in result) d.SetExists(exists); });
        });
    }

    /// <summary>Очистить список: уходят законченные, идущие остаются; новых файлов больше нет.</summary>
    public void Clear()
    {
        var active = Items.Where(d => d.IsActive).ToList();
        Items.Clear();
        foreach (var d in active) Items.Add(d);
        foreach (var d in Items) d.IsNew = false;
        RaiseChanged();
    }
}

/// <summary>
/// Менеджер загрузок: все скачивания со страниц (вкладки, приложения). Встроенное окно загрузок движка не показывается — файлы
/// сохраняются в папку из настроек. Кнопка и панель показывают список открытого профиля (<see cref="Open"/>).
/// </summary>
public static class Downloads
{
    private static DispatcherQueue _ui = null!;
    private static DispatcherQueueTimer _speedTimer = null!;

    /// <summary>Загрузки, которые сейчас качаются, — всех владельцев.</summary>
    private static readonly HashSet<DownloadRecord> Running = new();

    /// <summary>Загрузки открытого профиля.</summary>
    public static DownloadList Open { get; } = new();

    /// <inheritdoc cref="DownloadList.Items"/>
    public static ObservableCollection<DownloadRecord> Items => Open.Items;

    /// <summary>В загрузках открытого профиля что-то поменялось.</summary>
    public static event Action? Changed { add => Open.Changed += value; remove => Open.Changed -= value; }

    /// <summary>Загрузка началась (false) или закончилась — успешно или нет (true): для короткого сообщения в окне.</summary>
    public static event Action<DownloadRecord, bool>? Notice;

    public static Func<UiSettings> Ui { get; set; } = () => new UiSettings();
    /// <summary>Скачать снова: открыть адрес в фоновой вкладке (она закроется сама, когда начнётся загрузка) того же владельца.</summary>
    internal static Action<string, TabContext> Retry { get; set; } = (_, _) => { };
    /// <summary>Окно, от которого открываются окна выбора файла (задаёт главное окно).</summary>
    public static nint Hwnd { get; set; }
    /// <summary>Открытый попап приложения (0 — закрыт): он поверх всех, поэтому окно сохранения открывается от него, иначе оказалось бы под ним.</summary>
    public static Func<nint> OpenPopup { get; set; } = () => 0;

    public static void Init(DispatcherQueue ui)
    {
        _ui = ui;
        _speedTimer = ui.CreateTimer();
        _speedTimer.Interval = TimeSpan.FromSeconds(1);
        _speedTimer.IsRepeating = true;
        _speedTimer.Tick += (_, _) => UpdateSpeed();
    }

    public static int ActiveCount => Open.ActiveCount;
    public static bool AnyNew => Open.AnyNew;

    /// <summary>Папка для загрузок: из настроек или «Загрузки» Windows.</summary>
    public static string Folder()
    {
        var custom = Ui().DownloadFolder;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            try { Directory.CreateDirectory(custom); return custom; }
            catch { /* недоступна — в стандартную */ }
        }
        return DefaultFolder();
    }

    /// <summary>Папка «Загрузки» Windows.</summary>
    public static string DefaultFolder()
    {
        try
        {
            if (Windows.Storage.UserDataPaths.GetDefault().Downloads is { Length: > 0 } p) return p;
        }
        catch { /* ниже */ }
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>Свободное имя в папке: «файл.zip», «файл (1).zip»…</summary>
    public static string UniquePath(string folder, string name)
    {
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (string.IsNullOrWhiteSpace(name)) name = "download";
        var path = System.IO.Path.Combine(folder, name);
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var ext = System.IO.Path.GetExtension(name);
        for (var i = 1; File.Exists(path) || Running.Any(d => d.IsActive && string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)); i++)
            path = System.IO.Path.Combine(folder, $"{stem} ({i}){ext}");
        return path;
    }

    // ───────────────────────────── загрузки со страниц ─────────────────────────────

    /// <summary>
    /// Подключает страницу: её загрузки идут в список её владельца. <paramref name="retryTab"/> — страница открыта только ради
    /// повторной загрузки; <paramref name="closePage"/> закрывает её, когда загрузка началась.
    /// <paramref name="window"/> — окно, где сейчас страница (0 — не на экране): от него открывается «Сохранить как».
    /// </summary>
    internal static void Attach(CoreWebView2 cw, TabContext context, Func<bool> retryTab, Action closePage, Func<nint>? window = null)
    {
        cw.DownloadStarting += async (_, e) =>
        {
            e.Handled = true; // своё окно загрузок у движка не показываем
            var deferral = e.GetDeferral();
            try
            {
                var op = e.DownloadOperation;
                var suggested = System.IO.Path.GetFileName(e.ResultFilePath);
                if (Ui().DownloadAsk)
                {
                    var picked = await PickPathAsync(suggested, window?.Invoke() ?? 0);
                    // Пока выбирали, куда сохранить, профиль закрыли: записывать загрузку некуда.
                    if (context.IsClosed) { e.Cancel = true; return; }
                    if (picked == null) { e.Cancel = true; if (retryTab()) closePage(); return; }
                    e.ResultFilePath = picked;
                }
                else e.ResultFilePath = UniquePath(Folder(), suggested);

                var record = new DownloadRecord
                {
                    Url = op.Uri, Path = e.ResultFilePath, TotalBytes = Math.Max(0, (long)op.TotalBytesToReceive),
                    State = DownloadState.InProgress, Operation = op, LastTick = DateTime.UtcNow,
                };
                Track(record, op, context.IsIncognito);
                context.Downloads.Add(record);
                Notice?.Invoke(record, false);
                if (retryTab()) closePage();
            }
            catch (Exception ex) { Journal.Log(ex); }
            finally { deferral.Complete(); }
        };
    }

    /// <summary>
    /// «Спрашивать, куда сохранить»: окно открывается в папке загрузок из настроек, есть «Все файлы» (как в WPF-версии).
    /// Выбор пути — новым окном Windows App SDK; если оно само создало пустой файл, файл убирается, иначе движок сохранил бы «файл (1)».
    /// </summary>
    internal static async Task<string?> PickPathAsync(string suggested, nint owner = 0)
    {
        if (owner == 0) owner = OpenPopup();
        if (owner == 0) owner = Hwnd;
        var started = DateTime.Now;
        try
        {
            var ext = System.IO.Path.GetExtension(suggested);
            Microsoft.Windows.Storage.Pickers.FileSavePicker Make(bool allFiles)
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(owner))
                {
                    SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(suggested),
                };
                try { if (Directory.Exists(Folder())) picker.SuggestedFolder = Folder(); } catch { /* старая сборка без SuggestedFolder */ }
                if (ext.Length > 1) picker.FileTypeChoices.Add(L.T("downloads.file_type", ("extension", ext.TrimStart('.').ToUpperInvariant())), new List<string> { ext });
                if (allFiles || ext.Length <= 1) picker.FileTypeChoices.Add(L.T("downloads.all_files"), new List<string> { "*" });
                return picker;
            }
            Microsoft.Windows.Storage.Pickers.PickFileResult? result;
            try { result = await Make(allFiles: true).PickSaveFileAsync(); }
            catch (ArgumentException) when (ext.Length > 1) { result = await Make(allFiles: false).PickSaveFileAsync(); } // «*» не принят
            var path = result?.Path;
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                var f = new FileInfo(path);
                if (f.Exists && f.Length == 0 && f.CreationTime >= started.AddSeconds(-2)) f.Delete();
            }
            catch (Exception ex) { Journal.Log(ex); }
            return path;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return null;
        }
    }

    /// <summary>Файл из инкогнито остаётся на диске: адреса файла и страницы из его метки «из интернета» убираются (в приватном режиме их и нет).</summary>
    private static async Task CleanMarkAsync(string path)
    {
        try
        {
            if (!await Task.Run(() => ZoneMark.RemoveAddresses(path))) Journal.Log(new IOException("Из метки скачанного файла не убрались адреса."));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static void Track(DownloadRecord record, CoreWebView2DownloadOperation op, bool incognito)
    {
        op.BytesReceivedChanged += (_, _) =>
        {
            record.PendingBytes = (long)op.BytesReceived;
            var t = (long)op.TotalBytesToReceive;
            if (t > 0 && t != record.TotalBytes) record.TotalBytes = t;
        };
        op.StateChanged += (_, _) =>
        {
            try { record.ReceivedBytes = record.PendingBytes = (long)op.BytesReceived; } catch { /* операция уже недоступна */ }
            switch (op.State)
            {
                case CoreWebView2DownloadState.Completed:
                    record.Path = op.ResultFilePath;
                    record.ReceivedBytes = (long)op.BytesReceived;
                    record.TotalBytes = Math.Max(record.TotalBytes, (long)op.BytesReceived);
                    record.State = DownloadState.Completed;
                    record.FinishedUtc = DateTime.UtcNow;
                    record.IsNew = true;
                    record.Operation = null;
                    if (incognito) _ = CleanMarkAsync(record.Path);
                    Notice?.Invoke(record, true);
                    break;
                case CoreWebView2DownloadState.Interrupted:
                    if (op.CanResume && (record.State == DownloadState.Paused || op.InterruptReason is CoreWebView2DownloadInterruptReason.UserPaused or CoreWebView2DownloadInterruptReason.None))
                    {
                        record.State = DownloadState.Paused;
                        break;
                    }
                    record.State = op.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled ? DownloadState.Cancelled : DownloadState.Failed;
                    record.Error = Reason(op.InterruptReason);
                    record.FinishedUtc = DateTime.UtcNow;
                    record.Operation = null;
                    if (record.State == DownloadState.Failed) Notice?.Invoke(record, true);
                    break;
                default:
                    if (record.State != DownloadState.Paused) record.State = DownloadState.InProgress;
                    break;
            }
            record.Speed = 0;
            if (!record.IsActive) Running.Remove(record);
            record.List?.RaiseChanged();
        };
        Running.Add(record);
        _speedTimer.Start();
    }

    /// <summary>Профиль закрыли: событий от этой загрузки можно и не дождаться.</summary>
    internal static void Forget(DownloadRecord d) => Running.Remove(d);

    private static void UpdateSpeed()
    {
        var now = DateTime.UtcNow;
        var any = false;
        foreach (var d in Running)
        {
            if (d.State != DownloadState.InProgress) continue;
            any = true;
            if (d.PendingBytes > d.ReceivedBytes) d.ReceivedBytes = d.PendingBytes;
            var dt = (now - d.LastTick).TotalSeconds;
            if (dt <= 0) continue;
            var instant = Math.Max(0, (d.ReceivedBytes - d.LastBytes) / dt);
            d.Speed = d.Speed <= 0 ? instant : d.Speed * 0.6 + instant * 0.4; // сглаживание, чтобы цифры не прыгали
            d.LastBytes = d.ReceivedBytes;
            d.LastTick = now;
        }
        if (!any) _speedTimer.Stop();
    }

    private static string Reason(CoreWebView2DownloadInterruptReason r) => r switch
    {
        CoreWebView2DownloadInterruptReason.FileAccessDenied => "downloads.errors.access_denied",
        CoreWebView2DownloadInterruptReason.FileNoSpace => "downloads.errors.no_space",
        CoreWebView2DownloadInterruptReason.FileNameTooLong => "downloads.errors.name_too_long",
        CoreWebView2DownloadInterruptReason.FileTooLarge => "downloads.errors.too_large",
        CoreWebView2DownloadInterruptReason.FileMalicious or CoreWebView2DownloadInterruptReason.FileBlockedByPolicy
            or CoreWebView2DownloadInterruptReason.FileSecurityCheckFailed => "downloads.errors.blocked",
        CoreWebView2DownloadInterruptReason.NetworkFailed or CoreWebView2DownloadInterruptReason.NetworkDisconnected => "downloads.errors.network",
        CoreWebView2DownloadInterruptReason.NetworkTimeout => "downloads.errors.timeout",
        CoreWebView2DownloadInterruptReason.ServerUnauthorized or CoreWebView2DownloadInterruptReason.ServerForbidden => "downloads.errors.forbidden",
        CoreWebView2DownloadInterruptReason.ServerBadContent or CoreWebView2DownloadInterruptReason.ServerFailed => "downloads.errors.server",
        CoreWebView2DownloadInterruptReason.UserCanceled => "downloads.errors.cancelled",
        CoreWebView2DownloadInterruptReason.UserPaused => "downloads.errors.paused",
        CoreWebView2DownloadInterruptReason.DownloadProcessCrashed or CoreWebView2DownloadInterruptReason.UserShutdown => "downloads.errors.browser_closed",
        _ => "downloads.errors.other",
    };

    /// <summary>Файл скачан не со страницы (расширением) — тоже в список.</summary>
    public static void AddFinished(DownloadList list, string url, string path)
    {
        long size = 0;
        try { size = new System.IO.FileInfo(path).Length; } catch { /* нет */ }
        list.Add(new DownloadRecord
        {
            Url = url, Path = path, TotalBytes = size, ReceivedBytes = size, State = DownloadState.Completed,
            FinishedUtc = DateTime.UtcNow, IsNew = true,
        });
    }

    // ───────────────────────────── действия ─────────────────────────────

    /// <summary>Открыть скачанный файл (и он больше не новый).</summary>
    public static void OpenFile(DownloadRecord d)
    {
        MarkSeen(d);
        if (!File.Exists(d.Path)) { ShowInFolder(d); return; }
        try { Process.Start(new ProcessStartInfo(d.Path) { UseShellExecute = true }); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    public static void ShowInFolder(DownloadRecord d)
    {
        MarkSeen(d);
        try
        {
            if (File.Exists(d.Path)) Process.Start("explorer.exe", "/select,\"" + d.Path + "\"");
            else OpenFolder();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    public static void OpenFolder()
    {
        try { Process.Start("explorer.exe", "\"" + Folder() + "\""); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    public static void MarkSeen(DownloadRecord d)
    {
        if (!d.IsNew) return;
        d.IsNew = false;
        d.List?.RaiseChanged();
    }

    public static void Pause(DownloadRecord d)
    {
        if (d.Operation == null) return;
        try { d.Operation.Pause(); d.State = DownloadState.Paused; d.Speed = 0; d.List?.RaiseChanged(); } catch { /* уже */ }
    }

    public static void Resume(DownloadRecord d)
    {
        if (d.Operation is { CanResume: true } op)
        {
            try
            {
                op.Resume();
                d.State = DownloadState.InProgress;
                d.LastBytes = d.ReceivedBytes;
                d.LastTick = DateTime.UtcNow;
                Running.Add(d);
                _speedTimer.Start();
                d.List?.RaiseChanged();
                return;
            }
            catch { /* ниже */ }
        }
        Again(d);
    }

    public static void Cancel(DownloadRecord d) { try { d.Operation?.Cancel(); } catch { /* уже */ } }

    /// <summary>Скачать заново (строка уходит из списка — придёт новая).</summary>
    public static void Again(DownloadRecord d)
    {
        var owner = d.List?.Owner;
        Remove(d);
        if (owner != null && Uri.TryCreate(d.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") Retry(d.Url, owner);
    }

    public static void Remove(DownloadRecord d)
    {
        if (d.IsActive) Cancel(d);
        d.List?.Remove(d);
        d.List = null;
    }

    /// <inheritdoc cref="DownloadList.Clear"/>
    public static void Clear() => Open.Clear();
}
