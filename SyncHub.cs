using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Dispatching;

namespace MyBrowser.Next;

/// <summary>Synced — синхронизировано всё, кроме истории и вкладок (они ждут своих пяти минут); Waiting — есть неотправленные правки.</summary>
public enum SyncPhase { Off, Working, Synced, Waiting, Error }

/// <summary>
/// Синхронизация между устройствами в открытой программе: когда запускать проход (через несколько секунд после правки, раз в минуту),
/// состояние для значка и настроек. Сам проход — SyncEngine (ядро), доступ к данным программы — SyncHost.
/// </summary>
public static class SyncHub
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1), AfterChange = TimeSpan.FromSeconds(5);
    /// <summary>После призыва ответы ждём чаще, но недолго: остальные видят его в течение минуты.</summary>
    private static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(5), WatchFor = TimeSpan.FromMinutes(2);

    private static DispatcherQueueTimer? _timer;
    private static DateTime _next, _watchUntil;
    /// <summary>Призыв, который ещё не передан проходу.</summary>
    private static string? _call;
    private static SyncEngine? _engine;
    internal static SyncEngine? Engine => _engine;
    private static SyncHost? _host;
    private static CancellationTokenSource _stop = new();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _started, _hooked, _again, _finishing;
    /// <summary>Есть правки закладок, приложений, настроек…, которые ещё не ушли. История и вкладки сюда не относятся.</summary>
    private static bool _dirty;
    private static bool _applying;
    private static string? _stamp;
    private static readonly SyncJournal Log = new(SyncSettings.Dir);
    public static IReadOnlyList<SyncReport> LogItems => Log.Items;
    private static int _failures;

    private static SyncSettings? _settings;
    public static SyncSettings Settings => _settings ??= SyncSettings.Load();

    public static bool IsEnabled => Settings.Enabled;
    public static SyncPhase Phase { get; private set; }
    public static string? Error { get; private set; }
    public static DateTime? LastUtc { get; private set; }
    public static IReadOnlyList<(string Name, DateTime Utc)> Devices { get; private set; } = [];
    /// <summary>Что синхронизируется не полностью и почему.</summary>
    public static IReadOnlyList<string> Notes { get; private set; } = [];
    public static event Action? Changed;

    /// <summary>Программа открылась (в потоке интерфейса, профиль уже открыт).</summary>
    public static void Start()
    {
        if (_started) return;
        _started = true;
        Hook();
        if (IsEnabled) Begin();
    }

    private static void Hook()
    {
        if (_hooked) return;
        _hooked = true;
        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromSeconds(1);
        _timer.Tick += (_, _) => { if (DateTime.UtcNow >= _next) _ = RunAsync(false); };
        // История и вкладки отдельного прохода не просят: их заметит проверка раз в минуту, а отправит SyncEngine через пять.
        Session.Saved += OnSaved;
        Session.Bookmarks.Changed += () => { if (!App.IsSwitching) Touch(); };
        ExtensionLibrary.Changed += () => UiThread.Post(Touch);
    }

    private static void Begin()
    {
        _stop = new();
        _engine = null;
        _failures = 0;
        _dirty = true;
        _next = DateTime.UtcNow.AddSeconds(3);
        Set(SyncPhase.Waiting, null);
        _timer!.Start();
    }

    /// <summary>Здесь что-то изменилось: проход — через несколько секунд (правки подряд — одним разом).</summary>
    public static void Touch()
    {
        if (!IsEnabled || _applying) return; // применяем чужое — это не здешняя правка
        _dirty = true;
        if (Phase == SyncPhase.Synced) Set(SyncPhase.Waiting, null);
        Soon();
    }

    private static void Soon()
    {
        if (!IsEnabled || _failures > 0) return; // после ошибки ждём своей паузы, а не каждой правки
        var at = DateTime.UtcNow + AfterChange;
        if (at < _next) _next = at;
    }

    /// <summary>Данные сохраняются и из-за вкладок, и из-за места окна — проход нужен, только если изменилось то, что синхронизируется сразу.</summary>
    private static void OnSaved()
    {
        if (!IsEnabled || App.IsSwitching || Session.Profile == null) return;
        var stamp = SyncHost.Stamp();
        var changed = _stamp != null && _stamp != stamp;
        _stamp = stamp;
        if (changed) Touch();
    }

    /// <summary>В потоке интерфейса: изменения с другого устройства кладутся в данные, это не правка пользователя.</summary>
    internal static void Applying(Action apply)
    {
        _applying = true;
        try { apply(); }
        finally
        {
            _applying = false;
            _stamp = SyncHost.Stamp();
        }
    }

    /// <summary>Профиль открыли или закрыли.</summary>
    public static void ProfileChanged(string id)
    {
        _engine?.Recheck(id);
        _stamp = null;
        Soon();
        Set(Phase, Error); // вкладки других устройств — у каждого профиля свои
    }

    /// <summary>
    /// Историю другого профиля меняют его вкладки. Закрытый профиль сверяется один раз, пока в облаке нет нового, — его надо сверить снова.
    /// Отметка снимается перед самым проходом: изменённое во время прохода уйдёт со следующим.
    /// </summary>
    internal static void OtherChanged(string id) => OthersChanged.Add(id);
    private static readonly HashSet<string> OthersChanged = new();

    public static void SyncNow()
    {
        if (!IsEnabled) return;
        _failures = 0;
        _ = RunAsync(true);
    }

    /// <summary>Открыли окно синхронизации: сверяемся сами и зовём остальные устройства прислать всё, что у них есть (SYNC.md, 7).</summary>
    public static void Call()
    {
        if (!IsEnabled) return;
        _call = DateTime.UtcNow.ToString("O");
        _watchUntil = DateTime.UtcNow + WatchFor;
        SyncNow();
    }

    /// <summary>Окно закрыли — снова раз в минуту.</summary>
    public static void StopWatching() => _watchUntil = default;

    /// <summary>Окно спрятали в трей: вкладки и история уходят сразу.</summary>
    public static void Leave()
    {
        if (!IsEnabled || _failures > 0) return;
        Session.Save();
        SyncNow();
    }

    public static bool CanFinish => IsEnabled && _started && _failures == 0 && Session.Profile != null && !Session.ReadOnly;

    /// <summary>Браузер закрывают: последний проход, вместе с вкладками и историей. Нет сети или она медленная — выход не держим.</summary>
    public static async Task FinishAsync()
    {
        if (!CanFinish || _finishing) return;
        _finishing = true;
        _timer?.Stop();
        Session.Save();
        async Task Last()
        {
            await Gate.WaitAsync(_stop.Token);
            Gate.Release();
            await RunAsync(true);
        }
        var last = Last();
        if (await Task.WhenAny(last, Task.Delay(TimeSpan.FromSeconds(6))) != last) _stop.Cancel();
        try { if (last.IsCompleted) await last; } catch (OperationCanceledException) { }
    }

    /// <summary>Выход из программы: идущий проход бросается (своё состояние он запишет в следующий раз).</summary>
    public static void Stop()
    {
        _timer?.Stop();
        _stop.Cancel();
    }

    /// <summary>
    /// Дождаться, пока синхронизация отпустит данные профилей: перед закрытием, шифрованием и удалением профиля.
    /// Иначе она могла бы дописать файл в уже зашифрованную или удалённую папку.
    /// </summary>
    public static async Task PauseAsync()
    {
        _stop.Cancel();
        await Gate.WaitAsync();
        _stop = new();
        Gate.Release();
    }

    internal static CancellationToken StopToken => _stop.Token;

    private static void Set(SyncPhase phase, string? error)
    {
        Phase = phase;
        Error = error;
        try { Changed?.Invoke(); } catch (Exception ex) { Journal.Log(ex); }
    }

    private static async Task RunAsync(bool force)
    {
        _next = DateTime.UtcNow + (DateTime.UtcNow < _watchUntil ? WatchEvery : Every);
        if (!IsEnabled || App.IsExiting || App.IsSwitching || Session.ReadOnly) return;
        if (!await Gate.WaitAsync(0)) { if (force) _again = true; return; }
        var ct = _stop.Token;
        var dirty = _dirty;
        _dirty = false;
        try
        {
            if (force || dirty || Phase != SyncPhase.Synced) Set(SyncPhase.Working, null); // обычная проверка раз в минуту значком не мигает
            var s = Settings;
            _host ??= new SyncHost();
            _engine ??= await Task.Run(() => Create(s, s.CreateStore(), _host, false));
            var engine = _engine;
            if (_call != null) (engine.Call, _call) = (_call, null);
            foreach (var id in OthersChanged) engine.Recheck(id);
            OthersChanged.Clear();
            await Task.Run(() => engine.RunAsync(force, ct), ct);
            _failures = 0;
            LastUtc = DateTime.UtcNow;
            Devices = engine.OtherDevices;
            Notes = engine.Skipped.Values.Concat(_host.Notes.Values).ToList();
            Log.Add(engine.Report);
            if (IsEnabled) Set(_dirty ? SyncPhase.Waiting : SyncPhase.Synced, null); // правка, сделанная во время прохода, ещё не ушла
            if (!_finishing) _ = AskDeletedProfilesAsync(engine);
        }
        catch (OperationCanceledException) { _dirty |= dirty; /* выключили или выходим */ }
        catch (Exception ex)
        {
            _failures++;
            _dirty |= dirty;
            // Нет сети или сервис лежит — всё реже, до раза в 10 минут; данные при этом целы и догонят потом.
            _next = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(600, 30 * Math.Pow(2, Math.Min(_failures, 5))));
            if (_failures == 1) Journal.Log(ex);
            var text = ex is S3Exception or SyncPasswordException ? ex.Message : "Не получилось: " + ex.Message;
            if (_failures == 1) Log.Add(new SyncReport { Error = "Ошибка: " + text });
            Set(SyncPhase.Error, text);
        }
        finally { RequestStats.Current.Save(); Gate.Release(); }
        if (!_again) return;
        _again = false;
        await RunAsync(true);
    }

    private static SyncEngine Create(SyncSettings s, IObjectStore store, SyncHost host, bool dry) =>
        new(host, store, dry ? new byte[32] : s.DeriveKey(), s.Folder.Trim(), s.DeviceId, s.DeviceName, dry, dry ? null : RequestStats.Current);

    // ───────────────────────────── включить, проверить, выключить ─────────────────────────────

    /// <summary>Проверка связи и пароля. Возвращает итог словами и есть ли в облаке другие устройства.</summary>
    public static async Task<(string Text, bool HasOthers)> TestAsync()
    {
        var s = Settings;
        if (s.Problem() is { } problem) throw new InvalidOperationException(problem);
        var host = new SyncHost();
        return await Task.Run(async () =>
        {
            using var store = s.CreateStore();
            var engine = Create(s, store, host, false);
            var text = await engine.TestAsync();
            return (text, engine.OtherDevices.Count > 0);
        });
    }

    /// <summary>Сколько займёт копия этого устройства в облаке (сжатая и зашифрованная). Никуда ничего не отправляет.</summary>
    public static async Task<(long Total, string Text)> MeasureAsync()
    {
        var store = new MemoryStore();
        var host = new SyncHost(dry: true);
        await Task.Run(() => Create(Settings, store, host, true).RunAsync(true));
        long Sum(Func<string, bool> match) => store.Files.Where(f => match(f.Key[(f.Key.LastIndexOf('/') + 1)..])).Sum(f => (long)f.Value.Length);
        var total = Sum(_ => true);
        var data = Sum(n => n is "c" or "manifest" || n.StartsWith("p-") || n.StartsWith("t-"));
        var history = Sum(n => n.StartsWith("h-"));
        var blobs = Sum(n => n.StartsWith("k-") || n.StartsWith("b-"));
        var extensions = Sum(n => n.StartsWith("x-"));
        var closed = (await host.UiAsync(() => Session.Config.Profiles.Where(p => p.HasPassword && p != Session.Profile).Select(p => p.Name).ToList()));
        return (total, $"Всего {Size(total)}: настройки, приложения, закладки и вкладки — {Size(data)}, история — {Size(history)}, " +
            $"значки и файлы своих расширений — {Size(blobs)}, данные расширений — {Size(extensions)}."
            + (closed.Count > 0 ? " Без закрытых профилей с паролем: " + string.Join(", ", closed.Select(n => "«" + n + "»")) + " — они добавятся, когда вы их откроете." : ""));
    }

    public static string Size(long bytes) => bytes < 1024 * 1024 ? $"{Math.Max(1, bytes / 1024)} КБ" : $"{bytes / 1024d / 1024:0.0} МБ";

    public static void Enable()
    {
        Settings.Enabled = true;
        Settings.Save();
        Hook();
        Begin();
    }

    /// <summary>Выключить; <paramref name="deleteCopy"/> — и удалить из облака копию этого устройства.</summary>
    public static async Task DisableAsync(bool deleteCopy)
    {
        Settings.Enabled = false;
        Settings.Save();
        _timer?.Stop();
        _stop.Cancel();
        await Gate.WaitAsync();
        try
        {
            if (deleteCopy)
            {
                var s = Settings;
                var host = new SyncHost();
                await Task.Run(async () =>
                {
                    using var store = s.CreateStore();
                    await Create(s, store, host, false).DeleteOwnAsync();
                });
            }
        }
        finally
        {
            _engine = null;
            Gate.Release();
            Set(SyncPhase.Off, null);
        }
    }

    /// <summary>
    /// Вкладки открытого профиля на других устройствах — какими их увидел последний проход; только устройства, где они есть.
    /// Те, что отсюда попросили закрыть, уже не показываются.
    /// </summary>
    public static List<DeviceTabs> OtherTabs()
    {
        if (!IsEnabled || _engine is not { } engine || Session.Profile is not { } p || Session.Files is not { } files) return [];
        var all = engine.OtherTabs(p.Id);
        if (all.All(d => d.Tabs.Count == 0)) return [];
        var asked = TabRequests.Read(files);
        foreach (var d in all)
            if (asked.TryGetValue(d.DeviceId, out var list)) d.Tabs = d.Tabs.Where(t => !list.Any(r => r.Id == t.Id && r.Url == t.Url)).ToList();
        return all.Where(d => d.Tabs.Count > 0).ToList();
    }

    /// <summary>Закрыть вкладку на другом устройстве: здесь она пропадает сразу, там — когда устройство выйдет на связь.</summary>
    public static void CloseOtherTab(string device, TabState tab)
    {
        if (Session.Files is not { } files) return;
        TabRequests.Add(files, device, tab);
        Soon();
        Set(Phase, Error);
    }

    /// <summary>Пароль, который профилю задали на другом устройстве (его ключи), если здесь он ещё без пароля.</summary>
    public static ProfileCrypto? SharedCrypto(string profileId) =>
        _engine?.CommonValue("pcrypto/" + profileId) is { } json ? JsonSerializer.Deserialize<ProfileCrypto>(json, SyncProfile.Json) : null;

    // ───────────────────────────── ключ открытого профиля ─────────────────────────────

    private static readonly ConcurrentDictionary<string, byte[]> Keys = new();
    /// <summary>Открыт профиль с паролем: его ключ нужен, чтобы читать его файлы из облака. Забывается при закрытии профиля.</summary>
    public static void SetKey(string profileId, byte[] key) => Keys[profileId] = key.ToArray();
    public static void ForgetKeys()
    {
        foreach (var id in Keys.Keys)
            if (Keys.TryRemove(id, out var k)) System.Security.Cryptography.CryptographicOperations.ZeroMemory(k);
    }
    internal static byte[]? KeyOf(string profileId) => Keys.TryGetValue(profileId, out var k) ? k.ToArray() : null;

    // ───────────────────────────── профиль удалили на другом устройстве ─────────────────────────────

    private static readonly HashSet<string> AskedProfiles = new();

    private static async Task AskDeletedProfilesAsync(SyncEngine engine)
    {
        try
        {
            foreach (var item in engine.DeletedElsewhere("profile/"))
            {
                var id = item["profile/".Length..];
                if (Session.Config.Profiles.FirstOrDefault(p => p.Id == id) is not { IsDefault: false } p || !AskedProfiles.Add(item)) continue;
                if (MainWindow.Primary is not { } w) return;
                var answer = await (MainWindow.Focused ?? w).Dialogs.Choose("Профиль «" + p.Name + "» удалён на другом устройстве",
                    "Удалить его и здесь — со всеми приложениями, входами в аккаунты, закладками и историей? Это нельзя отменить. " +
                    "Если оставить, профиль вернётся и на другие устройства.", "Удалить", "Оставить");
                if (answer == 0)
                {
                    if (!await MainWindow.DeleteProfileAsync(p)) AskedProfiles.Remove(item); // спросим ещё раз
                }
                else if (answer == 1) (_engine ?? engine).RestoreProfile(id);
                Touch();
            }
            foreach (var id in engine.LostKeys())
            {
                if (Session.Config.Profiles.FirstOrDefault(p => p.Id == id) is not { HasPassword: true } p || !AskedProfiles.Add(ProfileRecords.Crypto + id)) continue;
                if (MainWindow.Primary is not { } w) return;
                var answer = await (MainWindow.Focused ?? w).Dialogs.Choose("Пароль профиля «" + p.Name + "» есть только здесь",
                    "На других устройствах этот профиль без пароля: его там сняли, или профиль удаляли, а потом вернули. Чтобы данные не ушли в облако без пароля профиля, " +
                    "здесь он не синхронизируется.\n\nВернуть пароль на все устройства? Там попросят ввести его. Если пароль больше не нужен — " +
                    "снимите его и здесь: «Настройки → Профили».", "Вернуть пароль");
                if (answer == 0 && p.HasPassword) (_engine ?? engine).RestoreProfile(id);
                Touch();
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}

/// <summary>Данные программы для SyncEngine: снять, применить на ходу, показать.</summary>
public sealed class SyncHost(bool dry = false) : ISyncHost
{
    private readonly DispatcherQueue _queue = MainWindow.Primary!.DispatcherQueue;
    /// <summary>Что не получилось применить (расширение не скачалось…).</summary>
    public ConcurrentDictionary<string, string> Notes { get; } = new();

    public string StateDir => SyncSettings.Dir;
    public Task<T> UiAsync<T>(Func<T> f) => ((ISyncHost)this).Ui(f);

    Task<T> ISyncHost.Ui<T>(Func<T> f)
    {
        if (_queue.HasThreadAccess) return Task.FromResult(f());
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_queue.TryEnqueue(() =>
            {
                try { done.SetResult(f()); }
                catch (Exception ex) { done.SetException(ex); }
            })) done.SetCanceled();
        return done.Task;
    }

    // ───────────────────────────── общее: настройки, профили, расширения ─────────────────────────────

    /// <summary>Настройки, которые у каждого устройства свои: зависят от его мониторов, видеокарты, папок и браузеров.</summary>
    private static readonly HashSet<string> OwnSettings =
    [
        nameof(UiSettings.HardwareAcceleration), nameof(UiSettings.DownloadFolder), nameof(UiSettings.WindowMonitor), nameof(UiSettings.WindowMonitorNumber),
        nameof(UiSettings.BookmarkSync), nameof(UiSettings.BookmarkSyncFile), nameof(UiSettings.BookmarkLastImportUtc),
        nameof(UiSettings.ExtProWidth), nameof(UiSettings.ExtProHeight), nameof(UiSettings.ExtCompactWidth), nameof(UiSettings.ExtCompactHeight),
        nameof(UiSettings.ExtSidePanelWidth), nameof(UiSettings.DownloadsWidth), nameof(UiSettings.DownloadsHeight),
    ];

    private static readonly Dictionary<string, PropertyInfo> UiProps = typeof(UiSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite && !OwnSettings.Contains(p.Name)).ToDictionary(p => p.Name);

    private sealed class SharedProfile
    {
        [JsonPropertyName("n")] public string Name { get; set; } = "";
        [JsonPropertyName("b")] public bool NotifyInBackground { get; set; }
        [JsonPropertyName("c")] public DateTime CreatedUtc { get; set; }
    }

    private sealed class SharedExtension
    {
        [JsonPropertyName("s")] public ExtensionSource Source { get; set; }
        /// <summary>Название и значок (base64 png) — чтобы показать расширение там, где его нет.</summary>
        [JsonPropertyName("n")] public string? Name { get; set; }
        [JsonPropertyName("i")] public string? Icon { get; set; }
        [JsonPropertyName("k")] public string? Key { get; set; }
        /// <summary>Файлы распакованного расширения («b:отпечаток»).</summary>
        [JsonPropertyName("h")] public string? Files { get; set; }
    }

    /// <summary>Архивы распакованных расширений: собираются заново, только когда их папка изменилась.</summary>
    private static readonly ConcurrentDictionary<string, (string Stamp, string Hash, byte[] Zip)> Packages = new();

    public async Task<Dictionary<string, string>> CaptureCommonAsync(SyncState state, Dictionary<string, Func<byte[]?>> blobs)
    {
        var map = await UiAsync(() =>
        {
            var m = new Dictionary<string, string>();
            foreach (var (name, p) in UiProps)
                if (p.GetValue(Session.Ui) is { } value) m["ui/" + name] = JsonSerializer.Serialize(value, p.PropertyType, SyncProfile.Json);
            foreach (var p in Session.Config.Profiles)
            {
                m["profile/" + p.Id] = SyncProfile.Text(new SharedProfile { Name = p.Name, NotifyInBackground = p.NotifyInBackground, CreatedUtc = p.CreatedUtc });
                if (p.Crypto != null) m["pcrypto/" + p.Id] = SyncProfile.Text(p.Crypto);
            }
            if (!dry && !Session.Config.KnowsProfileColors)
            {
                Session.Config.KnowsProfileColors = true;
                if (ProfileColor.Restore(Session.Config.Profiles, state)) SyncHub.Applying(() => ShowColors(Session.Config.Profiles));
                Session.SaveSoon();
            }
            ProfileColor.Capture(Session.Config.Profiles, m);
            return m;
        });
        foreach (var id in map.Keys.Where(k => k.StartsWith("profile/")).Select(k => k[8..]).ToList())
        {
            var path = ProfileStore.AvatarPath(id);
            if (JsonFiles.ReadWithRetry(path) is not { } png) continue;
            var hash = SyncCrypto.Hash(png);
            map["avatar/" + id] = SyncProfile.Text("b:" + hash);
            blobs[hash] = () => png;
        }
        foreach (var e in ExtensionLibrary.Entries)
        {
            var item = "ext/" + e.Id;
            if (e.FromStore) map[item] = SyncProfile.Text(await LabelAsync(state, e, new SharedExtension { Source = ExtensionSource.Store }));
            else if (e.IsDev && e.SourcePath != null && Directory.Exists(e.SourcePath))
            {
                try
                {
                    var stamp = e.Folder + "|" + e.SourceStamp;
                    if (!Packages.TryGetValue(e.Id, out var pack) || pack.Stamp != stamp)
                    {
                        var zip = await ExtensionLibrary.PackageAsync(e, false);
                        Packages[e.Id] = pack = (stamp, SyncCrypto.Hash(zip), zip);
                    }
                    map[item] = SyncProfile.Text(await LabelAsync(state, e, new SharedExtension { Source = ExtensionSource.Unpacked, Key = e.Key, Files = "b:" + pack.Hash }));
                    blobs[pack.Hash] = () => pack.Zip;
                }
                catch (Exception ex)
                {
                    Journal.Log(ex);
                    if (Known(state, item) is { } same) map[item] = same;
                }
            }
            // Приехало с другого устройства (своей папки с исходниками здесь нет): менялось оно не здесь.
            else if (Known(state, item) is { } same) map[item] = same;
        }
        return map;
    }

    private static readonly ConcurrentDictionary<string, string?> SmallIcons = new();

    /// <summary>Название и значок: те, что уже есть в общих данных, иначе здешние. Свои поверх чужих не пишем — устройства переписывали бы их по кругу.</summary>
    private static async Task<SharedExtension> LabelAsync(SyncState state, ExtensionEntry e, SharedExtension shared)
    {
        string? json;
        lock (state) json = state.Items.TryGetValue("ext/" + e.Id, out var it) ? it.Shared : null;
        var known = json == null ? null : JsonSerializer.Deserialize<SharedExtension>(json, SyncProfile.Json);
        var name = ExtensionLibrary.Info(e).Name;
        shared.Name = known?.Name ?? (name.Length > 0 ? name : e.Name.Length > 0 ? e.Name : null);
        shared.Icon = known?.Icon ?? await SmallIconAsync(e);
        return shared;
    }

    /// <summary>Значок расширения, уменьшенный до 48 (или 32) точек: до 8 КБ, чтобы запись оставалась маленькой.</summary>
    private static async Task<string?> SmallIconAsync(ExtensionEntry e)
    {
        var key = e.Id + "/" + e.Folder;
        if (SmallIcons.TryGetValue(key, out var cached)) return cached;
        string? result = null;
        try
        {
            if (ExtensionLibrary.Info(e).IconPath(48) is { } rel)
            {
                var path = Path.Combine(ExtensionLibrary.PathOf(e), rel.TrimStart('/').Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(path))
                    foreach (var size in new uint[] { 48, 32 })
                        if (await ResizeAsync(await File.ReadAllBytesAsync(path), size) is { Length: <= 8 * 1024 } png) { result = Convert.ToBase64String(png); break; }
            }
        }
        catch (Exception ex) { Journal.Log(ex); } // svg и испорченные картинки — без значка
        return SmallIcons[key] = result;
    }

    private static async Task<byte[]> ResizeAsync(byte[] image, uint size)
    {
        using var source = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        await source.WriteAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(image));
        source.Seek(0);
        var decoder = await Windows.Graphics.Imaging.BitmapDecoder.CreateAsync(source);
        using var target = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        var pixels = await decoder.GetPixelDataAsync(Windows.Graphics.Imaging.BitmapPixelFormat.Rgba8, Windows.Graphics.Imaging.BitmapAlphaMode.Straight,
            new Windows.Graphics.Imaging.BitmapTransform { ScaledWidth = size, ScaledHeight = size, InterpolationMode = Windows.Graphics.Imaging.BitmapInterpolationMode.Fant },
            Windows.Graphics.Imaging.ExifOrientationMode.IgnoreExifOrientation, Windows.Graphics.Imaging.ColorManagementMode.DoNotColorManage);
        var encoder = await Windows.Graphics.Imaging.BitmapEncoder.CreateAsync(Windows.Graphics.Imaging.BitmapEncoder.PngEncoderId, target);
        encoder.SetPixelData(Windows.Graphics.Imaging.BitmapPixelFormat.Rgba8, Windows.Graphics.Imaging.BitmapAlphaMode.Straight, size, size, 96, 96, pixels.DetachPixelData());
        await encoder.FlushAsync();
        var bytes = new byte[target.Size];
        target.Seek(0);
        await target.ReadAsync(System.Runtime.InteropServices.WindowsRuntime.WindowsRuntimeBufferExtensions.AsBuffer(bytes), (uint)bytes.Length, Windows.Storage.Streams.InputStreamOptions.None);
        return bytes;
    }

    /// <summary>Отпечаток того, что синхронизируется сразу (кроме закладок — у них своё событие): по нему видно, что сохранение — не только из-за вкладок.</summary>
    internal static string Stamp()
    {
        var text = new System.Text.StringBuilder();
        foreach (var (name, p) in UiProps) text.Append(name).Append('=').Append(JsonSerializer.Serialize(p.GetValue(Session.Ui), p.PropertyType, SyncProfile.Json)).Append('\n');
        foreach (var p in Session.Config.Profiles) text.Append(p.Id).Append(p.Name).Append(p.Color).Append(p.NotifyInBackground).Append(p.Crypto?.PublicKey).Append(p.Crypto?.Salt).Append('\n');
        if (Session.Files is { } files)
            foreach (var (k, v) in new SyncProfile
                     {
                         Files = files, Sites = Session.Data.Sites, Pinned = Session.Data.PinnedExtensions,
                         HiddenExtensions = Session.Data.Extensions.Where(e => e.Value.Hidden).Select(e => e.Key).ToHashSet(),
                     }.Capture()) text.Append(k).Append(v).Append('\n');
        return SyncCrypto.Hash(System.Text.Encoding.UTF8.GetBytes(text.ToString()));
    }

    private static string? Known(SyncState state, string item)
    {
        lock (state) return state.Items.TryGetValue(item, out var it) ? it.P || it.X ? it.Expected : it.Shared : null;
    }

    public async Task<ICollection<string>> ApplyCommonAsync(IReadOnlyDictionary<string, string?> changes, Func<string, Task<byte[]?>> blob)
    {
        var done = new HashSet<string>();
        if (dry) return done;
        await UiAsync(() =>
        {
            SyncHub.Applying(() =>
            {
                ApplyProfiles(changes, done);
                ApplySettings(changes, done);
            });
            return true;
        });
        foreach (var (k, value) in changes.Where(c => c.Key.StartsWith("avatar/")))
        {
            var id = k[7..];
            if (!await UiAsync(() => Session.Config.Profiles.Any(p => p.Id == id))) { done.Add(k); continue; }
            if (!await ProfileRecords.ApplyAvatarAsync(ProfileStore.AvatarPath(id), value, SyncHub.Engine?.IsProfileDeleted(id) == true, blob)) continue;
            done.Add(k);
            await UiAsync(() =>
            {
                if (Session.Profile?.Id == id) MainWindow.ShowSynced(Session.Profile);
                MainWindow.RefreshTabOwners();
                return true;
            });
        }
        foreach (var (k, value) in changes.Where(c => c.Key.StartsWith("ext/")))
            if (await ApplyExtensionAsync(k[4..], value, blob)) done.Add(k);
        return done;
    }

    private static void ShowColors(IReadOnlyCollection<ProfileInfo> changed)
    {
        if (Session.Profile is { } open && changed.Contains(open)) MainWindow.ShowSynced(open);
        MainWindow.RefreshTabOwners();
        MainWindow.RefreshSettingsPages();
    }

    private static void ApplyProfiles(IReadOnlyDictionary<string, string?> changes, HashSet<string> done)
    {
        var profiles = Session.Config.Profiles;
        var created = new HashSet<string>();
        foreach (var (k, value) in changes.Where(c => c.Key.StartsWith("profile/")))
        {
            var id = k[8..];
            done.Add(k);
            // Удалили на другом устройстве — здесь спросим (SyncHub.AskDeletedProfilesAsync): вместе с ним пропадут входы в аккаунты.
            if (value == null || !ProfileStore.IsSafeId(id) || JsonSerializer.Deserialize<SharedProfile>(value, SyncProfile.Json) is not { } r) continue;
            var p = profiles.FirstOrDefault(x => x.Id == id);
            if (p == null)
            {
                p = new ProfileInfo { Id = id, CreatedUtc = r.CreatedUtc };
                Directory.CreateDirectory(ProfileStore.ProfileDir(id));
                profiles.Add(p);
                created.Add(id);
            }
            p.Name = r.Name;
            p.NotifyInBackground = r.NotifyInBackground && !p.HasPassword;
            if (p == Session.Profile) MainWindow.ShowSynced(p);
        }
        foreach (var (k, value) in changes.Where(c => c.Key.StartsWith("pcrypto/")))
        {
            var p = profiles.FirstOrDefault(x => x.Id == k[8..]);
            done.Add(k);
            if (p == null || p.IsDefault || value == null || JsonSerializer.Deserialize<ProfileCrypto>(value, SyncProfile.Json) is not { } crypto) continue;
            // Новый здесь профиль или смена пароля при тех же ключах. Зашифровать уже открытые данные сам проход не может —
            // об этом скажет SyncEngine.Skipped, а сделает «Задать пароль» (ProfilePasswords).
            if (created.Contains(p.Id) || p.Crypto?.PublicKey == crypto.PublicKey)
            {
                p.Crypto = crypto;
                p.NotifyInBackground = false;
            }
        }
        if (changes.Keys.Any(k => k.StartsWith("profile/") || k.StartsWith("pcrypto/")))
        {
            Store.SaveChecked(Session.Config);
            MainWindow.RefreshSettingsPages();
            MainWindow.RefreshTabOwners();
            BackgroundProfiles.Refresh();
        }
        // После профилей: новый приходит вместе со своим цветом.
        var colored = ProfileColor.Apply(profiles, changes, done, id => SyncHub.Engine?.IsProfileDeleted(id) == true);
        if (colored.Count == 0) return;
        Store.SaveChecked(Session.Config);
        ShowColors(colored);
    }

    private static void ApplySettings(IReadOnlyDictionary<string, string?> changes, HashSet<string> done)
    {
        MainWindow.FlushPendingSettings(); // то, что крутят в настройках прямо сейчас, — сначала в общий объект
        var names = new HashSet<string>();
        var defaults = new UiSettings();
        foreach (var (k, value) in changes.Where(c => c.Key.StartsWith("ui/")))
        {
            if (!UiProps.TryGetValue(k[3..], out var p)) continue; // настройка из более новой версии — подождёт обновления
            done.Add(k);
            try { p.SetValue(Session.Ui, value == null ? p.GetValue(defaults) : JsonSerializer.Deserialize(value, p.PropertyType, SyncProfile.Json)); }
            catch (JsonException ex) { Journal.Log(ex); continue; }
            names.Add(p.Name);
        }
        if (names.Count > 0) MainWindow.SettingsSynced(names);
    }

    // ───────────────────────────── расширения ─────────────────────────────

    private readonly ConcurrentDictionary<string, bool> _tried = new();
    private Task _installs = Task.CompletedTask;

    /// <summary>true — применено (или применять нечего). Расширения из магазина ставятся в фоне, выключенными.</summary>
    private async Task<bool> ApplyExtensionAsync(string id, string? value, Func<string, Task<byte[]?>> blob)
    {
        if (!ExtensionPackage.IsValidId(id)) return true;
        var have = ExtensionLibrary.Find(id);
        if (value == null)
        {
            if (have != null) await await UiAsync(() => ExtensionsHub.RemoveAsync(id, everywhere: true));
            return true;
        }
        if (JsonSerializer.Deserialize<SharedExtension>(value, SyncProfile.Json) is not { } r) return true;
        if (r.Source == ExtensionSource.Store)
        {
            if (have != null) return true;
            if (_tried.TryAdd(id, true))
                _installs = _installs.ContinueWith(_ => InstallFromStoreAsync(id), TaskScheduler.Default).Unwrap();
            return false; // поставится — следующий проход это увидит
        }
        // Здесь есть своя папка с исходниками — она главнее присланной копии.
        if (have is { SourcePath: { } path } && Directory.Exists(path)) return true;
        if (SyncEngine.HashOf(r.Files) is not { } hash || await blob(hash) is not { } zip) return false;
        var temp = Path.Combine(Path.GetTempPath(), "MyBrowser-ext-" + Guid.NewGuid().ToString("N"));
        try
        {
            ExtensionPackage.ExtractZip(zip, temp);
            ExtensionLibrary.InstallFolder(temp, ExtensionSource.Unpacked, null, r.Key);
            if (have == null) await SeedDataAsync(id);
            await RefreshRuntimeAsync();
            Notes.TryRemove(id, out _);
            return true;
        }
        catch (Exception ex)
        {
            if (_tried.TryAdd(id, true)) Journal.Log(ex);
            Notes[id] = "Расширение " + id + " не установилось: " + ex.Message;
            return false;
        }
        finally { try { Directory.Delete(temp, true); } catch { /* временная папка */ } }
    }

    private async Task InstallFromStoreAsync(string id)
    {
        try
        {
            if (App.IsExiting) return;
            await ExtensionLibrary.InstallFromStoreAsync(id); // в профилях оно выключено: состояния «включено» у него нет
            await SeedDataAsync(id);
            await RefreshRuntimeAsync();
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            Notes[id] = "Расширение " + id + " не скачалось из Chrome Web Store: " + ex.Message + " Попробую снова после перезапуска.";
        }
    }

    private async Task RefreshRuntimeAsync() => await await UiAsync(async () =>
    {
        await ExtensionsHub.SyncAsync();
        ExtensionsHub.RaiseChanged();
    });

    /// <summary>Данные расширения с другого устройства — один раз, при первой установке; лягут при следующем открытии профиля.</summary>
    private async Task SeedDataAsync(string id)
    {
        if (SyncHub.Engine is not { } engine) return;
        foreach (var p in await UiAsync(() => Session.Config.Profiles.Where(p => !p.HasPassword).ToList()))
            try
            {
                if (!ExtensionImport.HasData(EngineDir(p), id) && await engine.ExtensionDataAsync(p.Id, id) is { } data)
                    ExtensionImport.StagePackedData(data, id, p.Id);
            }
            catch (Exception ex) { Journal.Log(ex); }
    }

    private static string EngineDir(ProfileInfo p) => Path.Combine(ProfileStore.PlainWebDir(p), "EBWebView", "WV2Profile_main");

    public async Task<Dictionary<string, byte[]>?> ExtensionDataAsync(ProfileInfo p)
    {
        var enabled = await UiAsync(() => OpenProfile(p) is null ? null
            : (p == Session.Profile ? Session.Data : ProfileStore.LoadData(Closed(p))).Extensions.Where(e => e.Value is { Enabled: true, Hidden: false }).Select(e => e.Key).ToList());
        if (enabled == null) return null;
        var result = new Dictionary<string, byte[]>();
        foreach (var id in enabled.Where(id => ExtensionLibrary.Find(id) != null))
            try { if (ExtensionImport.PackData(EngineDir(p), id, 20 * 1024 * 1024) is { } data) result[id] = data; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* движок держит — в другой раз */ }
        return result;
    }

    // ───────────────────────────── профили ─────────────────────────────

    private readonly Dictionary<string, FolderFiles> _closedFiles = new();
    private FolderFiles Closed(ProfileInfo p) => _closedFiles.TryGetValue(p.Id, out var f) ? f : _closedFiles[p.Id] = new FolderFiles(ProfileStore.ProfileDir(p.Id));

    public List<ProfileInfo> Profiles() => Session.Config.Profiles.ToList();

    public SyncProfile? OpenProfile(ProfileInfo p)
    {
        // Профиль меняют или меняют ему пароль — данные сейчас не трогаем.
        if (App.IsSwitching || App.IsExiting || Session.Profile == null || Session.Files == null || !Session.Config.Profiles.Contains(p)) return null;
        ProfileData data;
        ProfileFiles files;
        List<BookmarkNode> bar;
        List<HistoryEntry> history;
        if (p == Session.Profile)
        {
            if (Session.Bookmarks.Files != Session.Files) return null;
            (data, files, bar, history) = (Session.Data, Session.Files, Session.Bookmarks.Bar, Session.History.Items);
        }
        else
        {
            // Открыты его вкладки: историю ведут они (OtherProfile), остальное — на диске. Они её как раз читают — в другой раз.
            var other = OtherProfiles.Find(p.Id);
            if (p.HasPassword || other is { IsLoading: true }) return null;
            SaveQueue.Flush();
            files = Closed(p);
            data = ProfileStore.LoadData(files);
            var (b, h) = (new BookmarkStore(), new BrowsingHistory());
            b.Reload(files);
            if (other?.LiveHistory == null) h.Reload(files);
            (bar, history) = (b.Bar, other?.LiveHistory?.Items ?? h.Items);
        }
        return new SyncProfile
        {
            Files = files, Sites = data.Sites, Bar = bar, History = history, Pinned = data.PinnedExtensions,
            HiddenExtensions = data.Extensions.Where(e => e.Value.Hidden).Select(e => e.Key).ToHashSet(),
        };
    }

    public void CommitProfile(ProfileInfo p, SyncProfile d, bool isHistory)
    {
        if (!dry) SyncHub.Applying(() => Commit(p, d, isHistory));
    }

    private void Commit(ProfileInfo p, SyncProfile d, bool isHistory)
    {
        var open = p == Session.Profile;
        if (isHistory)
        {
            if ((open ? Session.History : OtherProfiles.Find(p.Id)?.LiveHistory) is { } live) { live.Replace(d.History); return; }
            var h = new BrowsingHistory();
            h.Reload(d.Files);
            h.Replace(d.History);
            h.Flush();
            return;
        }
        var data = open ? Session.Data : ProfileStore.LoadData(d.Files);
        var hiddenChanged = false;
        foreach (var id in data.Extensions.Keys.Concat(d.HiddenExtensions).ToHashSet())
        {
            var hidden = d.HiddenExtensions.Contains(id);
            if (!data.Extensions.TryGetValue(id, out var st))
            {
                if (!ExtensionPackage.IsValidId(id)) continue;
                data.Extensions[id] = st = new ExtensionProfileState();
            }
            if (st.Hidden == hidden) continue;
            st.Hidden = hidden;
            st.Incognito = false;
            st.Enabled = false; // вернувшееся в профиль расширение включает сам пользователь
            hiddenChanged = true;
        }
        if (!ReferenceEquals(data.PinnedExtensions, d.Pinned))
        {
            data.PinnedExtensions.Clear(); // тот же список держит ExtensionsHub.Pinned
            data.PinnedExtensions.AddRange(d.Pinned);
            hiddenChanged = true;
        }
        if (!open)
        {
            data.Sites = d.Sites;
            ProfileStore.SaveData(d.Files, data);
            var b = new BookmarkStore();
            b.Reload(d.Files);
            b.Replace(d.Bar);
            return;
        }
        Apps.ApplySynced(d.Sites);
        Session.Bookmarks.Replace(d.Bar);
        if (hiddenChanged)
        {
            _ = ExtensionsHub.SyncAsync();
            ExtensionsHub.RaiseChanged();
        }
        MainWindow.RefreshSettingsPages();
    }

    public void FilesChanged(ProfileInfo p, IReadOnlyList<string> paths)
    {
        if (p != Session.Profile) return;
        if (paths.Any(f => f.StartsWith(SyncState.TabloDir, StringComparison.Ordinal))) TabloPage.Synced();
        if (paths.All(f => f.StartsWith(SyncState.TabloDir, StringComparison.Ordinal))) return;
        MainWindow.IconsSynced();
        foreach (var site in Apps.All.Where(s => paths.Contains(Store.IconFile(s.Id))).ToList()) _ = Apps.ReloadIconAsync(site);
    }

    public async Task FlushAsync()
    {
        if (dry) return;
        await UiAsync(() =>
        {
            Session.Save();
            Session.History.Flush();
            OtherProfiles.FlushHistory();
            return true;
        });
        await Task.Run(() => SaveQueue.Flush());
    }

    public byte[]? PrivateKey(string profileId) => SyncHub.KeyOf(profileId);
    public List<TabState>? Tabs(ProfileInfo p) => p == Session.Profile ? Session.Tabs?.Invoke().Tabs ?? [] : null;

    public void CloseTabs(ProfileInfo p, IReadOnlyList<TabRequest> tabs)
    {
        if (!dry && p == Session.Profile) MainWindow.CloseAsked(tabs);
    }

    private static readonly Dictionary<string, DateTime> Asked = new();

    public async Task<bool?> ConfirmMassDeleteAsync(ProfileInfo p, int count)
    {
        if (dry) return true;
        return await await UiAsync(async () =>
        {
            if (Asked.TryGetValue(p.Id, out var at) && DateTime.UtcNow - at < TimeSpan.FromMinutes(30)) return (bool?)null;
            var question = (MainWindow.Focused ?? MainWindow.Primary!).Dialogs.Choose("Пропало много закладок и приложений",
                $"В профиле «{p.Name}» с прошлой синхронизации пропало записей: {count}. Если вы удалили их сами — удалю и на других устройствах. " +
                "Если нет — верну из облака.", "Удалить везде", "Вернуть");
            // Профиль закрывают, а вопрос ещё висит — не держим закрытие; спросим в другой раз.
            var stopped = new TaskCompletionSource();
            using var _ = SyncHub.StopToken.Register(() => stopped.TrySetResult());
            if (await Task.WhenAny(question, stopped.Task) != question) return null;
            var answer = await question;
            if (answer is 0 or 1) { Asked.Remove(p.Id); return answer == 0; }
            Asked[p.Id] = DateTime.UtcNow;
            return null;
        });
    }
}
