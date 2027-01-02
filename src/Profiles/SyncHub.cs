using System.Collections.Concurrent;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Dispatching;

namespace MyBrowser.Next;

/// <summary>Synced: everything is synchronized except history and tabs (they wait their five minutes); Waiting: there are unsent changes.</summary>
public enum SyncPhase { Off, Working, Synced, Waiting, Error }

/// <summary>
/// Sync between devices in the running program: when to start a pass (a few seconds after a change, once a minute),
/// state for the icon and settings. The pass itself is SyncEngine (Core), access to program data is SyncHost.
/// </summary>
public static class SyncHub
{
    private static readonly TimeSpan Every = TimeSpan.FromMinutes(1), EveryEco = TimeSpan.FromMinutes(10), AfterChange = TimeSpan.FromSeconds(5);
    /// <summary>After a summons we expect replies more often, but briefly: the others see it within a minute.</summary>
    private static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(5), WatchFor = TimeSpan.FromMinutes(2);

    private static DispatcherQueueTimer? _timer;
    private static DateTime _next, _watchUntil;
    /// <summary>A summons not yet passed to a pass.</summary>
    private static string? _call;
    private static SyncEngine? _engine;
    internal static SyncEngine? Engine => _engine;
    private static SyncHost? _host;
    private static CancellationTokenSource _stop = new();
    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static bool _started, _hooked, _again, _finishing;
    /// <summary>There are changes of bookmarks, apps, settings… not yet sent. History and tabs do not count here.</summary>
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
    public static IReadOnlyList<(string Id, string Name, DateTime Utc)> Devices { get; private set; } = [];
    /// <summary>What is synchronized incompletely and why.</summary>
    public static IReadOnlyList<string> Notes { get; private set; } = [];
    public static event Action? Changed;

    /// <summary>The program opened (on the UI thread, the profile is already open).</summary>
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
        // History and tabs do not ask for a separate pass: the once-a-minute check notices them and SyncEngine sends them after five.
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

    /// <summary>Something changed here: a pass in a few seconds (changes in a row in one go).</summary>
    public static void Touch()
    {
        if (!IsEnabled || _applying) return; // applying others' changes is not a local change
        _dirty = true;
        if (Phase == SyncPhase.Synced) Set(SyncPhase.Waiting, null);
        Soon();
    }

    /// <summary>The power saving mode was turned off: the next pass does not wait for the long pause.</summary>
    internal static void EcoChanged() { if (!EcoMode.IsOn) Soon(); }

    private static void Soon()
    {
        if (!IsEnabled || _failures > 0) return; // after an error we wait our pause, not every change
        var at = DateTime.UtcNow + AfterChange;
        if (at < _next) _next = at;
    }

    /// <summary>Data is saved also because of tabs and window position: a pass is needed only if something synchronized at once changed.</summary>
    private static void OnSaved()
    {
        if (!IsEnabled || App.IsSwitching || Session.Profile == null) return;
        var stamp = SyncHost.Stamp();
        var changed = _stamp != null && _stamp != stamp;
        _stamp = stamp;
        if (changed) Touch();
    }

    /// <summary>On the UI thread: changes from another device are put into the data, not a user change.</summary>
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

    /// <summary>A profile was opened or closed.</summary>
    public static void ProfileChanged(string id)
    {
        _engine?.Recheck(id);
        _stamp = null;
        Soon();
        Set(Phase, Error); // other devices' tabs: each profile has its own
    }

    /// <summary>
    /// Another profile's history is changed by its tabs. A closed profile is reconciled once, until there is something new in the cloud; it must be reconciled again.
    /// The mark is removed right before the pass: what changes during the pass goes with the next one.
    /// </summary>
    internal static void OtherChanged(string id) => OthersChanged.Add(id);
    private static readonly HashSet<string> OthersChanged = new();

    public static void SyncNow()
    {
        if (!IsEnabled) return;
        _failures = 0;
        _ = RunAsync(true);
    }

    /// <summary>The sync window was opened: reconcile ourselves and ask the other devices to send all they have (SYNC.md, 7).</summary>
    public static void Call()
    {
        if (!IsEnabled) return;
        _call = DateTime.UtcNow.ToString("O");
        _watchUntil = DateTime.UtcNow + WatchFor;
        SyncNow();
    }

    /// <summary>The window was closed: once a minute again.</summary>
    public static void StopWatching() => _watchUntil = default;

    /// <summary>The window was hidden to the tray: tabs and history leave at once.</summary>
    public static void Leave()
    {
        if (!IsEnabled || _failures > 0) return;
        Session.Save();
        SyncNow();
    }

    public static bool CanFinish => IsEnabled && _started && _failures == 0 && Session.Profile != null && !Session.ReadOnly;

    /// <summary>The browser is closing: a last pass, with tabs and history. No network or a slow one: exit is not held.</summary>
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

    /// <summary>Program exit: a running pass is dropped (it writes its state next time).</summary>
    public static void Stop()
    {
        _timer?.Stop();
        _stop.Cancel();
    }

    /// <summary>
    /// Wait until sync releases the profile data: before closing, encrypting and deleting a profile.
    /// Otherwise it could write a file into an already encrypted or deleted folder.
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
        _next = DateTime.UtcNow + (DateTime.UtcNow < _watchUntil ? WatchEvery : EcoMode.IsOn ? EveryEco : Every);
        if (!IsEnabled || App.IsExiting || App.IsSwitching || Session.ReadOnly) return;
        if (!await Gate.WaitAsync(0)) { if (force) _again = true; return; }
        var ct = _stop.Token;
        var dirty = _dirty;
        _dirty = false;
        try
        {
            if (force || dirty || Phase != SyncPhase.Synced) Set(SyncPhase.Working, null); // the ordinary once-a-minute check does not blink the icon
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
            if (IsEnabled) Set(_dirty ? SyncPhase.Waiting : SyncPhase.Synced, null); // a change made during the pass has not left yet
            if (!_finishing) _ = AskDeletedProfilesAsync(engine);
        }
        catch (OperationCanceledException) { _dirty |= dirty; /* turned off or exiting */ }
        catch (Exception ex)
        {
            _failures++;
            _dirty |= dirty;
            // No network or the service is down: less and less often, down to once in 10 minutes; data stays intact and catches up later.
            _next = DateTime.UtcNow + TimeSpan.FromSeconds(Math.Min(600, 30 * Math.Pow(2, Math.Min(_failures, 5))));
            if (_failures == 1) Journal.Log(ex);
            var text = ex is S3Exception or SyncPasswordException ? ex.Message : L.T("sync.failed", ("error", ex.Message));
            if (_failures == 1) Log.Add(new SyncReport { Error = L.T("sync.journal.error", ("error", text)) });
            Set(SyncPhase.Error, text);
        }
        finally { RequestStats.Current.Save(); Gate.Release(); }
        if (!_again) return;
        _again = false;
        await RunAsync(true);
    }

    private static SyncEngine Create(SyncSettings s, IObjectStore store, SyncHost host, bool dry) =>
        new(host, store, dry ? new byte[32] : s.DeriveKey(), s.Folder.Trim(), s.DeviceId, s.DeviceName, dry, dry ? null : RequestStats.Current);

    // ───────────────────────────── enable, check, disable ─────────────────────────────

    /// <summary>Connection and password check. Returns the result in words and whether there are other devices in the cloud.</summary>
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

    /// <summary>How much this device's copy will take in the cloud (compressed and encrypted). Sends nothing anywhere.</summary>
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
        return (total, L.T("sync.size.text", ("total", Size(total)), ("data", Size(data)), ("history", Size(history)), ("files", Size(blobs)), ("extensions", Size(extensions)))
            + (closed.Count > 0 ? " " + L.T("sync.size.closed_profiles", ("names", string.Join(", ", closed.Select(L.Quoted)))) : ""));
    }

    public static string Size(long bytes) => bytes < 1024 * 1024 ? L.T("units.kilobytes", ("size", Math.Max(1, bytes / 1024))) : L.T("units.megabytes", ("size", $"{bytes / 1024d / 1024:0.0}"));

    public static void Enable()
    {
        Settings.Enabled = true;
        Settings.Save();
        Hook();
        Begin();
    }

    /// <summary>Turn off; <paramref name="deleteCopy"/>: also delete this device's copy from the cloud.</summary>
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

    /// <summary>Remove another device from sync: its copy in the cloud is deleted for good. Waits for the running pass.</summary>
    public static async Task RemoveDeviceAsync(string id)
    {
        await Gate.WaitAsync();
        try
        {
            if (!IsEnabled) return;
            var s = Settings;
            _host ??= new SyncHost();
            _engine ??= await Task.Run(() => Create(s, s.CreateStore(), _host, false));
            var (engine, ct) = (_engine, _stop.Token);
            await Task.Run(() => engine.RemoveDeviceAsync(id, ct), ct);
            Devices = Devices.Where(d => d.Id != id).ToList();
        }
        finally { RequestStats.Current.Save(); Gate.Release(); }
        Set(Phase, Error); // its tabs are gone from the tab strip too
    }

    /// <summary>
    /// Tabs of the open profile on other devices, as the last pass saw them; only devices that have any.
    /// Those asked from here to be closed are no longer shown.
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

    /// <summary>Close a tab on another device: it vanishes here at once, there when the device gets online.</summary>
    public static void CloseOtherTab(string device, TabState tab)
    {
        if (Session.Files is not { } files) return;
        TabRequests.Add(files, device, tab);
        Soon();
        Set(Phase, Error);
    }

    /// <summary>The password set for the profile on another device (its keys), if here it still has none.</summary>
    public static ProfileCrypto? SharedCrypto(string profileId) =>
        _engine?.CommonValue("pcrypto/" + profileId) is { } json ? JsonSerializer.Deserialize<ProfileCrypto>(json, SyncProfile.Json) : null;

    // ───────────────────────────── key of the open profile ─────────────────────────────

    private static readonly ConcurrentDictionary<string, byte[]> Keys = new();
    /// <summary>A password-protected profile is open: its key is needed to read its files from the cloud. Forgotten when the profile closes.</summary>
    public static void SetKey(string profileId, byte[] key) => Keys[profileId] = key.ToArray();
    public static void ForgetKeys()
    {
        foreach (var id in Keys.Keys)
            if (Keys.TryRemove(id, out var k)) System.Security.Cryptography.CryptographicOperations.ZeroMemory(k);
    }
    internal static byte[]? KeyOf(string profileId) => Keys.TryGetValue(profileId, out var k) ? k.ToArray() : null;

    // ───────────────────────────── profile deleted on another device ─────────────────────────────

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
                var answer = await (MainWindow.Focused ?? w).Dialogs.Choose(L.T("sync.profile_deleted.title", ("name", p.Name)),
                    L.T("sync.profile_deleted.text"), L.T("common.delete"), L.T("sync.profile_deleted.keep_button"));
                if (answer == 0)
                {
                    if (!await MainWindow.DeleteProfileAsync(p)) AskedProfiles.Remove(item); // ask again
                }
                else if (answer == 1) (_engine ?? engine).RestoreProfile(id);
                Touch();
            }
            foreach (var id in engine.LostKeys())
            {
                if (Session.Config.Profiles.FirstOrDefault(p => p.Id == id) is not { HasPassword: true } p || !AskedProfiles.Add(ProfileRecords.Crypto + id)) continue;
                if (MainWindow.Primary is not { } w) return;
                var answer = await (MainWindow.Focused ?? w).Dialogs.Choose(L.T("sync.password_only_here.title", ("name", p.Name)),
                    L.T("sync.password_only_here.text"), L.T("sync.password_only_here.return_button"));
                if (answer == 0 && p.HasPassword) (_engine ?? engine).RestoreProfile(id);
                Touch();
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}

/// <summary>Program data for SyncEngine: take, apply on the fly, show.</summary>
public sealed class SyncHost(bool dry = false) : ISyncHost
{
    private readonly DispatcherQueue _queue = MainWindow.Primary!.DispatcherQueue;
    /// <summary>What could not be applied (an extension did not download…).</summary>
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

    // ───────────────────────────── general: settings, profiles, extensions ─────────────────────────────

    /// <summary>Settings that are per device: they depend on its monitors, video card, folders and browsers.</summary>
    private static readonly HashSet<string> OwnSettings =
    [
        nameof(UiSettings.EcoMode), nameof(UiSettings.EcoExcept),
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
        /// <summary>Name and icon (base64 png), to show an extension where it is absent.</summary>
        [JsonPropertyName("n")] public string? Name { get; set; }
        [JsonPropertyName("i")] public string? Icon { get; set; }
        [JsonPropertyName("k")] public string? Key { get; set; }
        /// <summary>Files of an unpacked extension ("b:fingerprint").</summary>
        [JsonPropertyName("h")] public string? Files { get; set; }
    }

    /// <summary>Archives of unpacked extensions: rebuilt only when their folder changed.</summary>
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
                m["profile/" + p.Id] = SyncProfile.Text(new SharedProfile { Name = p.StoredName, NotifyInBackground = p.NotifyInBackground, CreatedUtc = p.CreatedUtc });
                if (p.Crypto != null) m["pcrypto/" + p.Id] = SyncProfile.Text(p.Crypto);
            }
            if (!dry && !Session.Config.KnowsProfileColors)
            {
                Session.Config.KnowsProfileColors = true;
                if (ProfileColor.Restore(Session.Config.Profiles, state)) SyncHub.Applying(() => ShowColors(Session.Config.Profiles));
                Session.SaveSoon();
            }
            ProfileColor.Capture(Session.Config.Profiles, m);
            MainName.Capture(Session.Config.Profiles, m);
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
            // Came from another device (there is no source folder of our own here): it was not changed here.
            else if (Known(state, item) is { } same) map[item] = same;
        }
        return map;
    }

    private static readonly ConcurrentDictionary<string, string?> SmallIcons = new();

    /// <summary>Name and icon: those already in the shared data, otherwise the local ones. Ours are not written over others: devices would rewrite them in circles.</summary>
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

    /// <summary>Extension icon downscaled to 48 (or 32) pixels: up to 8 KB, so the record stays small.</summary>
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
        catch (Exception ex) { Journal.Log(ex); } // svg and broken pictures: no icon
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

    /// <summary>Fingerprint of what is synchronized at once (except bookmarks, they have their own event): it shows that a save is not only about tabs.</summary>
    internal static string Stamp()
    {
        var text = new System.Text.StringBuilder();
        foreach (var (name, p) in UiProps) text.Append(name).Append('=').Append(JsonSerializer.Serialize(p.GetValue(Session.Ui), p.PropertyType, SyncProfile.Json)).Append('\n');
        foreach (var p in Session.Config.Profiles) text.Append(p.Id).Append(p.StoredName).Append('|').Append(p.TypedName).Append(p.Color).Append(p.NotifyInBackground).Append(p.Crypto?.PublicKey).Append(p.Crypto?.Salt).Append('\n');
        if (Session.Files is { } files)
            foreach (var (k, v) in new SyncProfile
                     {
                         Files = files, Sites = Session.Data.Sites, Pinned = Session.Data.PinnedExtensions,
                         HiddenExtensions = Session.Data.Extensions.Where(e => e.Value.Hidden).Select(e => e.Key).ToHashSet(),
                         NotifySites = Session.Data.NotifySites,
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
            // Deleted on another device: ask here (SyncHub.AskDeletedProfilesAsync), sign-ins to accounts would be lost with it.
            if (value == null || !ProfileStore.IsSafeId(id) || JsonSerializer.Deserialize<SharedProfile>(value, SyncProfile.Json) is not { } r) continue;
            var p = profiles.FirstOrDefault(x => x.Id == id);
            if (p == null)
            {
                p = new ProfileInfo { Id = id, CreatedUtc = r.CreatedUtc };
                Directory.CreateDirectory(ProfileStore.ProfileDir(id));
                profiles.Add(p);
                created.Add(id);
            }
            p.StoredName = r.Name;
            p.NotifyInBackground = r.NotifyInBackground && !p.HasPassword;
            if (p == Session.Profile) MainWindow.ShowSynced(p);
        }
        var named = MainName.Apply(profiles, changes, done);
        if (named && Session.Profile is { IsDefault: true } main) MainWindow.ShowSynced(main);
        foreach (var (k, value) in changes.Where(c => c.Key.StartsWith("pcrypto/")))
        {
            var p = profiles.FirstOrDefault(x => x.Id == k[8..]);
            done.Add(k);
            if (p == null || p.IsDefault || value == null || JsonSerializer.Deserialize<ProfileCrypto>(value, SyncProfile.Json) is not { } crypto) continue;
            // A profile new here or a password change with the same keys. A pass cannot encrypt already open data itself:
            // SyncEngine.Skipped says so, and "Set password" does it (ProfilePasswords).
            if (created.Contains(p.Id) || p.Crypto?.PublicKey == crypto.PublicKey)
            {
                p.Crypto = crypto;
                p.NotifyInBackground = false;
            }
        }
        if (named || changes.Keys.Any(k => k.StartsWith("profile/") || k.StartsWith("pcrypto/")))
        {
            Store.SaveChecked(Session.Config);
            MainWindow.RefreshSettingsPages();
            MainWindow.RefreshTabOwners();
            BackgroundProfiles.Refresh();
        }
        // After profiles: a new one arrives together with its color.
        var colored = ProfileColor.Apply(profiles, changes, done, id => SyncHub.Engine?.IsProfileDeleted(id) == true);
        if (colored.Count == 0) return;
        Store.SaveChecked(Session.Config);
        ShowColors(colored);
    }

    private static void ApplySettings(IReadOnlyDictionary<string, string?> changes, HashSet<string> done)
    {
        MainWindow.FlushPendingSettings(); // what is being adjusted in the settings right now goes into the shared object first
        var names = new HashSet<string>();
        var defaults = new UiSettings();
        foreach (var (k, value) in changes.Where(c => c.Key.StartsWith("ui/")))
        {
            if (!UiProps.TryGetValue(k[3..], out var p)) continue; // a setting from a newer version waits for an update
            done.Add(k);
            try { p.SetValue(Session.Ui, value == null ? p.GetValue(defaults) : JsonSerializer.Deserialize(value, p.PropertyType, SyncProfile.Json)); }
            catch (JsonException ex) { Journal.Log(ex); continue; }
            names.Add(p.Name);
        }
        if (names.Count > 0) MainWindow.SettingsSynced(names);
    }

    // ───────────────────────────── extensions ─────────────────────────────

    private readonly ConcurrentDictionary<string, bool> _tried = new();
    private Task _installs = Task.CompletedTask;

    /// <summary>true: applied (or nothing to apply). Store extensions are installed in the background, disabled.</summary>
    private async Task<bool> ApplyExtensionAsync(string id, string? value, Func<string, Task<byte[]?>> blob)
    {
        if (!ExtensionPackage.IsValidId(id)) return true;
        var have = ExtensionLibrary.Find(id);
        if (value == null)
        {
            if (have != null) await await UiAsync(() => ExtensionsHub.Open.RemoveAsync(id, everywhere: true));
            return true;
        }
        if (JsonSerializer.Deserialize<SharedExtension>(value, SyncProfile.Json) is not { } r) return true;
        if (r.Source == ExtensionSource.Store)
        {
            if (have != null) return true;
            if (_tried.TryAdd(id, true))
                _installs = _installs.ContinueWith(_ => InstallFromStoreAsync(id), TaskScheduler.Default).Unwrap();
            return false; // it will be installed, the next pass sees it
        }
        // There is a source folder of our own here: it takes priority over the sent copy.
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
            Notes[id] = L.T("sync.extension_not_installed", ("id", id), ("error", ex.Message));
            return false;
        }
        finally { try { Directory.Delete(temp, true); } catch { /* temporary folder */ } }
    }

    private async Task InstallFromStoreAsync(string id)
    {
        try
        {
            if (App.IsExiting) return;
            await ExtensionLibrary.InstallFromStoreAsync(id); // it is disabled in profiles: it has no "enabled" state
            await SeedDataAsync(id);
            await RefreshRuntimeAsync();
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            Notes[id] = L.T("sync.extension_not_downloaded", ("id", id), ("error", ex.Message));
        }
    }

    private async Task RefreshRuntimeAsync() => await await UiAsync(async () =>
    {
        await ExtensionsHub.SyncAsync();
        ExtensionsHub.RaiseChanged();
    });

    /// <summary>Extension data from another device: once, at first installation; applies at the next profile opening.</summary>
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
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* held by the engine: another time */ }
        return result;
    }

    // ───────────────────────────── profiles ─────────────────────────────

    private readonly Dictionary<string, FolderFiles> _closedFiles = new();
    private FolderFiles Closed(ProfileInfo p) => _closedFiles.TryGetValue(p.Id, out var f) ? f : _closedFiles[p.Id] = new FolderFiles(ProfileStore.ProfileDir(p.Id));

    public List<ProfileInfo> Profiles() => Session.Config.Profiles.ToList();

    public SyncProfile? OpenProfile(ProfileInfo p)
    {
        // The profile or its password is being changed: do not touch the data now.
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
            // Its tabs are open: they maintain the history and bookmarks (OtherProfile), the rest is on disk. They are just reading it: another time.
            var other = OtherProfiles.Find(p.Id);
            if (p.HasPassword || other is { IsLoading: true }) return null;
            SaveQueue.Flush();
            files = Closed(p);
            data = ProfileStore.LoadData(files);
            var (b, h) = (new BookmarkStore(), new BrowsingHistory());
            if (other?.LiveBookmarks == null) b.Reload(files);
            if (other?.LiveHistory == null) h.Reload(files);
            (bar, history) = (other?.LiveBookmarks?.Bar ?? b.Bar, other?.LiveHistory?.Items ?? h.Items);
        }
        return new SyncProfile
        {
            Files = files, Sites = data.Sites, Bar = bar, History = history, Pinned = data.PinnedExtensions,
            HiddenExtensions = data.Extensions.Where(e => e.Value.Hidden).Select(e => e.Key).ToHashSet(),
            NotifySites = data.NotifySites,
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
            st.Enabled = false; // the user enables an extension returned to the profile
            hiddenChanged = true;
        }
        if (!ReferenceEquals(data.PinnedExtensions, d.Pinned))
        {
            data.PinnedExtensions.Clear(); // the list itself stays: buttons at the address bar read it
            data.PinnedExtensions.AddRange(d.Pinned);
            hiddenChanged = true;
        }
        var answered = !data.NotifySites.OrderBy(s => s.Key).SequenceEqual(d.NotifySites.OrderBy(s => s.Key));
        data.NotifySites = d.NotifySites;
        if (!open)
        {
            data.Sites = d.Sites;
            ProfileStore.SaveData(d.Files, data);
            var other = OtherProfiles.Find(p.Id);
            if (answered) ApplyAnswers(other?.Context);
            if (hiddenChanged) other?.Extensions.Synced(data);
            if (other?.LiveBookmarks is { } bookmarks) { bookmarks.Replace(d.Bar); return; }
            var b = new BookmarkStore();
            b.Reload(d.Files);
            b.Replace(d.Bar);
            return;
        }
        if (answered) ApplyAnswers(TabContext.Open);
        Apps.ApplySynced(d.Sites);
        Session.Bookmarks.Replace(d.Bar);
        if (hiddenChanged)
        {
            _ = ExtensionsHub.SyncAsync();
            ExtensionsHub.RaiseChanged();
        }
        MainWindow.RefreshSettingsPages();
    }

    /// <summary>Answers about notifications arrived: the running engine learns them now, one not running when it starts (<see cref="NotifyPermission.EngineStarted"/>).</summary>
    private static void ApplyAnswers(TabContext? context)
    {
        if (context != null && MainWindow.PageOf(context) is { } page) _ = NotifyPermission.ApplyAsync(context, page);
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
            var question = (MainWindow.Focused ?? MainWindow.Primary!).Dialogs.Choose(L.T("sync.mass_delete.title"),
                L.T("sync.mass_delete.text", ("name", p.Name), ("count", count)), L.T("sync.mass_delete.delete_button"), L.T("sync.mass_delete.return_button"));
            // The profile is being closed while the question still hangs: do not hold up closing; ask another time.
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
