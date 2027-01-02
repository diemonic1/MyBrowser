using System.Collections.ObjectModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Profiles whose tabs or own windows are open next to the main profile's windows (docs/ARCHITECTURE.md, items 72 and 77). A profile is here while there is at least
/// one window or tab of it.
/// All calls come from the UI thread.
/// </summary>
internal static class OtherProfiles
{
    private static readonly Dictionary<string, OtherProfile> Live = new();
    private static readonly Dictionary<string, List<DateTime>> Deaths = new();

    public static OtherProfile? Find(string id) => Live.GetValueOrDefault(id);

    /// <summary>All profiles open now next to the main one.</summary>
    public static IReadOnlyList<OtherProfile> All => Live.Values.ToList();

    /// <summary>The extension library changed: bring running environments of these profiles in line with it.</summary>
    public static Task SyncExtensionsAsync() => Task.WhenAll(All.Select(o => o.Extensions.Runtime?.SyncAsync() ?? Task.CompletedTask));

    /// <summary>
    /// Owner of this profile's tabs; every <paramref name="user"/> leaves later (<see cref="OtherProfile.Leave"/>). null: cannot open, the profile
    /// is deleted, is the open one, or its password has not been entered yet (<see cref="UnlockAsync"/>).
    /// </summary>
    /// <param name="restoring">Tabs of the profile being opened are restored. Otherwise, while the profile is being changed, do not open tabs.</param>
    public static TabContext? Enter(ProfileInfo profile, object user, bool restoring = false)
    {
        if (App.IsExiting || App.IsSwitching && !restoring || Session.Profile is not { } opened) return null;
        if (!Session.Config.Profiles.Contains(profile) || !OtherProfileTabs.CanOpen(profile, opened, IsUnlocked(profile.Id))) return null;
        if (!Live.TryGetValue(profile.Id, out var other)) Live[profile.Id] = other = new OtherProfile(profile);
        other.Enter(user);
        return other.Context;
    }

    /// <summary>The password-protected profile is decrypted: at least one of its tabs is open, the password is no longer needed.</summary>
    public static bool IsUnlocked(string id) => Find(id)?.Vault != null;

    /// <summary>A copy of the key of a profile opened by tabs (wipe after use); null: not open.</summary>
    public static byte[]? CopyKey(string id) => Find(id)?.Vault?.CopyKey();

    /// <summary>
    /// Password-protected profile: asks for the password, decrypts the data and starts unpacking the engine. <paramref name="seat"/> keeps the profile open
    /// while it has no tabs. null: not opened (cancel, exit or an error, already reported).
    /// </summary>
    /// <param name="forWindow">A window is being opened, not a tab: say so.</param>
    public static async Task<TabContext?> UnlockAsync(ProfileInfo profile, object seat, bool forWindow = false)
    {
        if (Enter(profile, seat) is { } already) return already;
        if (await App.AskKeyAsync(profile, L.T("profiles.named_title", ("name", profile.Name)), (ProfileSealing.IsBusy(profile), forWindow) switch
            {
                (true, false) => L.T("profiles.unlock_tab_busy_text"),
                (false, false) => L.T("profiles.unlock_tab_text"),
                (true, true) => L.T("profiles.unlock_window_busy_text"),
                (false, true) => L.T("profiles.unlock_window_text"),
            }) is not { } key) return null;
        try
        {
            TabContext? context = null;
            var failed = false;
            // While the data is being decrypted nobody else opens or deletes the profile or changes its password, and exit waits.
            var ran = await App.RunAloneAsync(async () =>
            {
                if (profile == Session.Profile || !profile.HasPassword || !Session.Config.Profiles.Contains(profile)) return; // changed while the password was typed
                if (Find(profile.Id) == null)
                {
                    var files = await ProfileSealing.OpenFilesAsync(profile, key);
                    if (files == null) { failed = true; return; }
                    OpenedVault vault;
                    try
                    {
                        if (App.IsExiting) throw new OperationCanceledException();
                        vault = OpenedVault.Open(profile, files, key);
                    }
                    catch (Exception ex)
                    {
                        failed = ex is not OperationCanceledException;
                        if (failed) PrivateJournal.LogGeneral("Password-protected profile did not open as a tab", ex);
                        await Task.Run(files.Close);
                        return;
                    }
                    PrivateJournal.OpenedInTab(files);
                    try { Live[profile.Id] = new OtherProfile(profile, vault); }
                    catch
                    {
                        ProfileSealing.Start(vault, EngineHosts.ExitedAsync(vault.Work.Path, 30)); // without an owner nothing stays decrypted
                        failed = true;
                        throw;
                    }
                }
                var other = Live[profile.Id];
                other.Enter(seat);
                context = other.Context;
            });
            BackgroundProfiles.Refresh(); // their start may have been skipped while decrypting
            if (!ran && !App.IsExiting)
                await (forWindow ? Notice.Info(L.T("profiles.window_failed_title"), L.T("profiles.window_failed_busy"))
                    : Notice.Info(L.T("tabs.open_failed_title"), L.T("tabs.open_failed_busy")));
            if (failed && !App.IsExiting) await App.SayNotOpened(profile);
            return context;
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>
    /// The profile is about to become the main one: like <see cref="Release"/>, but a decrypted password-protected profile is handed over whole, work folder and key
    /// stay the same. The caller is responsible for it from here; null: it has no tabs.
    /// </summary>
    public static (OpenedVault? Vault, TabContext? Tabs) Take(string id)
    {
        var other = Find(id);
        var vault = other?.TakeVault();
        Release(id);
        return (vault, other?.Context);
    }

    internal static void Remove(OtherProfile other)
    {
        if (Live.GetValueOrDefault(other.Profile.Id) == other) Live.Remove(other.Profile.Id);
    }

    /// <summary>
    /// The profile is about to become the main one: everything its tabs held in memory is on disk and they write there no more. The tabs stay
    /// on screen and close together with the previous profile, which remembers them.
    /// </summary>
    public static void Release(string id)
    {
        Find(id)?.CloseData();
        ClosedNotifications.Flush(id);
    }

    /// <summary>
    /// The profile is being deleted or its password is set or removed: its tabs close in all windows, the engine exits and releases the folder, and the work folder
    /// of a password-protected profile is sealed (if that fails, <see cref="ProfileSealing.EnsureAsync"/> says so).
    /// </summary>
    public static async Task CloseAsync(ProfileInfo profile, bool forEdit = false)
    {
        if (Find(profile.Id) is { } other)
        {
            other.CloseData(forEdit);
            MainWindow.CloseTabsOf(other.Context);
        }
        await EngineHosts.ExitedAsync(ProfileStore.PlainWebDir(profile), 30);
        await ProfileSealing.WaitAsync(profile.Id);
    }

    /// <summary>Program exit: history and downloads go to disk. Pages are closed by the windows.</summary>
    public static void CloseAll()
    {
        foreach (var other in Live.Values.ToList())
            try { other.CloseData(); } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Before the sync state is written: history of live profiles goes to disk.</summary>
    public static void FlushHistory()
    {
        foreach (var other in Live.Values) other.LiveHistory?.Flush();
    }

    /// <summary>
    /// The engine crashed: only this profile's tabs are dead; they reopen, logins on disk are intact. Crashing again and again, it stays as is.
    /// </summary>
    internal static void OnDied(OtherProfile dead)
    {
        if (App.IsExiting || Find(dead.Profile.Id) != dead) return; // the profile is being changed: tabs will close anyway
        var id = dead.Profile.Id;
        if (!Deaths.TryGetValue(id, out var deaths)) Deaths[id] = deaths = new();
        deaths.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(5));
        deaths.Add(DateTime.UtcNow);
        dead.CloseData(); // finish writing history before the next one reads it
        if (dead.Profile.HasPassword && dead.Vault == null) return; // no tabs, only a download: it is already being sealed
        if (deaths.Count > 3)
        {
            var locked = dead.Vault != null;
            // A password-protected profile does not stay decrypted: the tabs are dead and it would not let a new one open. Without a password, only its windows close.
            if (locked) MainWindow.CloseTabsOf(dead.Context);
            else MainWindow.CloseBrokenWindows(dead.Context);
            MainWindow.SayOtherBroken(dead.Context, locked); // afterwards: a question in a closed window would be lost
        }
        else
        {
            var next = Live[id] = new OtherProfile(dead.Profile, dead.TakeVault()); // same work folder
            MainWindow.MoveOther(dead.Context, next.Context);
            next.EndIfUnused(); // all tabs were empty
        }
        BackgroundProfiles.Restart(id); // its apps lived in the same engine
    }
}

/// <summary>
/// One such profile: engine, history, bookmarks, downloads and extensions shared by all its windows and tabs. The engine starts with the first shown tab;
/// the data is read then, and from that moment until <see cref="CloseData"/> only this object writes history, bookmarks and downloads (sync goes through
/// <see cref="LiveHistory"/> and <see cref="LiveBookmarks"/>). Of profile.json only the extensions part is held (<see cref="Extensions"/>); the rest is not:
/// everyone who writes there reads and writes at once.
/// A password-protected profile lives in its own <see cref="OpenedVault"/>: once the last tab leaves, it is sealed.
/// </summary>
internal sealed class OtherProfile
{
    private readonly ProfileFiles _files;
    private readonly BrowsingHistory _history = new();
    private readonly BookmarkStore _bookmarks = new();
    private readonly DownloadList _downloads = new();
    private readonly SessionUsers _tabs = new();
    private EngineHost? _engine;
    private Task? _ready;
    private bool _loaded, _closed, _ended, _keeping;
    /// <summary>Invisible page: while a file is downloading the engine does not exit, although there are no tabs.</summary>
    private CoreWebView2Controller? _keeper;

    public ProfileInfo Profile { get; }
    public TabContext Context { get; }
    /// <summary>Password-protected profile while this object is responsible for it; null: no password or already handed over (<see cref="TakeVault"/>).</summary>
    public OpenedVault? Vault { get; private set; }
    /// <summary>Files of a password-protected profile: everything about it is written only here.</summary>
    public VaultFiles? PrivateFiles => _files as VaultFiles;
    /// <summary>The data of a password-protected profile is being unpacked: progress is shown in place of its first page; null: nothing to show.</summary>
    public OpenProgress? Opening { get; set; }

    public OtherProfile(ProfileInfo profile, OpenedVault? vault = null)
    {
        if (profile.HasPassword != (vault != null)) throw new InvalidOperationException("A password-protected profile is opened only decrypted.");
        Profile = profile;
        Vault = vault;
        _files = vault != null ? vault.Files : new FolderFiles(ProfileStore.ProfileDir(profile.Id));
        _downloads.Owner = Context = new TabContext(
            new ProfilePageStore(PageOwnerKind.OtherProfile, profile, _files, _history, _bookmarks, () => Session.Ui.MutedSites, Session.SaveSoon),
            EngineHost.None, _downloads, profile) { Other = this };
        Extensions = new ProfileExtensions(Context, _files);
        if (vault == null) // with a password it goes to the cloud when it becomes the main one
        {
            _history.Changed += () => SyncHub.OtherChanged(profile.Id);
            _bookmarks.Changed += () => { if (LiveBookmarks != null) SyncHub.OtherChanged(profile.Id); }; // reading the file is not a change
        }
        _downloads.Changed += OnDownloads;
        if (vault == null) return;
        if (!vault.Work.Unpacked.IsCompleted) Opening = new OpenProgress(unpack: vault.Work.Progress);
        _ = Engine; // waits for unpacking
        _ = WatchUnpackAsync(vault);
    }

    /// <summary>Hands over the decrypted profile: the recipient seals it. This object's engine and tabs close as usual.</summary>
    public OpenedVault? TakeVault()
    {
        var vault = Vault;
        Vault = null;
        return vault;
    }

    private async Task WatchUnpackAsync(OpenedVault vault)
    {
        try
        {
            await Task.Yield(); // not inside the constructor: the profile is not in the list of open ones yet
            try { await vault.Work.Unpacked; }
            catch (OperationCanceledException) { return; } // already closed
            catch (Exception ex)
            {
                PrivateJournal.LogGeneral("Site data of a password-protected profile was not unpacked", ex);
                if (Vault != vault || App.IsExiting) return; // handed to the main one, which has its own check
                CloseData();
                MainWindow.CloseTabsOf(Context); // the last one closed: the work folder is deleted, the archive is the old one
                await App.SayNotOpened(Profile);
                return;
            }
            Opening?.Done(OpenStage.Data);
            MainWindow.UpdateLoadingOf(Context);
            if (Vault == vault && !App.IsExiting && vault.TellRecovered()) await App.SayRecovered(Profile);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>History while this object owns the file; null: the file may be read and written directly.</summary>
    public BrowsingHistory? LiveHistory => _loaded && !_closed ? _history : null;

    /// <summary>History for the panel in this profile's window; empty before reading and after closing.</summary>
    public BrowsingHistory History => _history;

    /// <summary>Bookmarks while this object owns the file; null: the file may be read and written directly.</summary>
    public BookmarkStore? LiveBookmarks => _loaded && !_closed ? _bookmarks : null;

    /// <summary>Bookmarks for this profile's window; empty before reading and after closing.</summary>
    public BookmarkStore Bookmarks => _bookmarks;

    /// <summary>Extensions for this profile's window: states, pinned ones and the environment that runs them.</summary>
    public ProfileExtensions Extensions { get; }

    /// <summary>Notification history for this profile's window; changed only by <see cref="ClosedNotifications"/>.</summary>
    public ObservableCollection<NotificationRecord> Notifications { get; } = new();

    /// <summary>The notification history is read: from now on the list in memory is the whole history. Stays true while the data is being handed over.</summary>
    public bool HasNotifications => _loaded;

    /// <summary>Address of this profile's app, to open it from the notification history; null: there is no such app any more.</summary>
    public string? AppUrl(string? id)
    {
        if (id == null || _closed) return null;
        SaveQueue.Flush();
        return ProfileStore.LoadData(_files).Sites.FirstOrDefault(s => s.Id == id)?.Url;
    }

    private void LoadNotifications(ProfileData data)
    {
        Notifications.Clear();
        foreach (var r in data.Notifications.Take(Notifier.HistorySize))
        {
            r.AppIcon = r.SiteId?.StartsWith("ext:", StringComparison.Ordinal) == true
                ? ExtensionLibrary.Find(r.SiteId[4..]) is { } extension ? ExtensionsHub.Icon(extension) : null
                : data.Sites.FirstOrDefault(s => s.Id == r.SiteId) is { } app ? BackgroundProfiles.AppIcon(_files, app) : null;
            Notifications.Add(r);
        }
    }

    /// <summary>Files are being read: they must not be changed until reading ends.</summary>
    public bool IsLoading => _ready != null && !_loaded && !_closed;

    /// <summary>The engine; first access starts it, so ask only when a page is needed now.</summary>
    public EngineHost Engine
    {
        get
        {
            if (_engine != null) return _engine;
            if (_closed || App.IsExiting) return EngineHost.None;
            if (Vault is { } vault) _engine = EngineHosts.Open(vault.Work.Path, isPrivate: true, vault.Work.Unpacked, vault.Work.Progress);
            else if (PrivateFiles != null) return EngineHost.None;
            else _engine = EngineHosts.Open(ProfileStore.PlainWebDir(Profile), isPrivate: false);
            _engine.Died += OnDied;
            _ = ReadyAsync(); // read while the engine starts
            return _engine;
        }
    }

    /// <summary>The data is read: before the first page, or its visit has nowhere to be written.</summary>
    public Task ReadyAsync() => _ready ??= LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            ClosedNotifications.Flush(Profile.Id); // those that arrived before this read must be in the file
            var (history, bookmarks, downloads, data) = await Task.Run(() =>
            {
                SaveQueue.Flush(); // the profile may have just been left
                return (BrowsingHistory.Load(_files), BookmarkStore.Load(_files), DownloadList.Load(_files), ProfileStore.LoadData(_files));
            });
            if (_closed) return;
            _history.Reload(_files, history);
            _bookmarks.Reload(_files, bookmarks);
            Extensions.Loaded(data);
            LoadNotifications(data);
            _loaded = true;
            ClosedNotifications.Loaded(this);
            _downloads.Reload(_files, downloads);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (!_loaded) _ready = null; // the next one who needs the data reads again
        }
    }

    // ───────────────────────────── tabs ─────────────────────────────

    /// <param name="tab">A tab, a window of this profile, or a temporary seat while there are none yet.</param>
    public void Enter(object tab)
    {
        if (!_ended) _tabs.Enter(tab);
    }

    /// <summary>A tab was closed (its page is already gone). After the last one the profile is released, or, if a file is downloading, once it is done.</summary>
    public void Leave(object tab)
    {
        if (!_tabs.Leave(tab)) return;
        try { PageWindow.CloseAll(Context); }
        catch (Exception ex) { Journal.Log(ex); }
        // Paused downloads are resumed: there are no tabs left to continue them from, and cancelling silently is not allowed.
        if (!_closed && _tabs.IsEmpty)
            foreach (var d in _downloads.Items.Where(d => d.State == DownloadState.Paused && d.Operation is { CanResume: true }).ToList())
                Steps.Each(() => Downloads.Resume(d));
        EndIfUnused();
    }

    internal void EndIfUnused()
    {
        if (_ended || !_tabs.IsEmpty || !_closed && _downloads.ActiveCount > 0) return;
        _ended = true;
        CloseData();
        if (_engine is { } engine)
        {
            engine.Died -= OnDied;
            Steps.Each(engine.Release); // its background apps are running, the engine stays. An error here will not leave the profile decrypted
        }
        if (TakeVault() is { } vault)
        {
            OpenTrace.Step("last tab of a password-protected profile closed: sealing in the background");
            ProfileSealing.Start(vault, EngineHosts.ExitedAsync(vault.Work.Path, 30));
        }
        ImageDrag.Forget(Context);
    }

    /// <summary>The profile's files no longer belong to this object: everything is written, downloads are interrupted, pages write nowhere.</summary>
    /// <param name="forEdit">A password is being set: late icons are not written to the folder either.</param>
    public void CloseData(bool forEdit = false)
    {
        if (_closed) return;
        _closed = true;
        void Do(Action step) { try { step(); } catch (Exception ex) { Journal.Log(ex); } }
        Do(Extensions.Stop); // first: an extension may have unwritten bookmark edits
        if (forEdit) ((ProfilePageStore)Context.Store).CloseForEdit();
        else Context.Store.Close();
        Do(() => _history.Reload(null));
        Do(() => _bookmarks.Reload(null));
        Do(() => _downloads.Reload(null));
        Do(() => ClosedNotifications.Flush(Profile.Id));
        Do(CloseKeeper);
        OtherProfiles.Remove(this);
        if (PrivateFiles == null) SyncHub.OtherChanged(Profile.Id);
        EndIfUnused();
    }

    private void OnDied() => OtherProfiles.OnDied(this);

    // ───────────────────────────── downloads ─────────────────────────────

    private void OnDownloads()
    {
        if (_closed) return;
        if (_downloads.HasUnfinished) _ = KeepAsync();
        else UiThread.Post(() => // not from inside a download event: the list is about to close
        {
            if (_closed || _downloads.HasUnfinished) return;
            CloseKeeper();
            EndIfUnused();
        });
    }

    private async Task KeepAsync()
    {
        if (_keeping || _keeper != null || _engine is not { } engine || MainWindow.Primary?.WindowHandle is not { } parent) return;
        _keeping = true;
        try
        {
            var page = await engine.CreatePageAsync(parent);
            page.IsVisible = false;
            _keeper = page;
            if (_closed || !_downloads.HasUnfinished) CloseKeeper();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _keeping = false; }
    }

    private void CloseKeeper()
    {
        var page = _keeper;
        _keeper = null;
        try { page?.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }
}

/// <summary>
/// Notifications of profiles that are not open now, into their history. Both a profile's tabs and its background apps write here: profile.json
/// has a single writer. Written to disk in a batch, a second after the first. While the profile has a window or a tab, the history also lives in
/// <see cref="OtherProfile.Notifications"/>, and that list is written whole.
/// </summary>
internal static class ClosedNotifications
{
    /// <summary>Not written yet. An empty list: the history in memory has changed.</summary>
    private static readonly Dictionary<string, List<NotificationRecord>> Pending = new();
    private static DispatcherQueueTimer? _timer;

    public static void Add(string profileId, NotificationRecord record, ImageSource? icon = null)
    {
        if (!Session.Ui.NotifyHistory) return;
        record.ShrinkAvatar();
        record.AppIcon = icon;
        if (!Pending.TryGetValue(profileId, out var list)) Pending[profileId] = list = new();
        if (OtherProfiles.Find(profileId) is { HasNotifications: true } live) ProfileStore.PutNotification(live.Notifications, record, Notifier.HistorySize);
        else ProfileStore.PutNotification(list, record, Notifier.HistorySize);
        StartTimer();
    }

    private static void StartTimer()
    {
        if (_timer == null)
        {
            _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) =>
            {
                foreach (var id in Pending.Keys.ToList()) Flush(id);
                if (Pending.Count > 0) _timer!.Start(); // a profile is still being read
            };
        }
        if (!_timer.IsRunning) _timer.Start();
    }

    /// <summary>The profile's file is read: what arrived meanwhile joins its history.</summary>
    public static void Loaded(OtherProfile other)
    {
        if (!Pending.TryGetValue(other.Profile.Id, out var list)) return;
        foreach (var record in Enumerable.Reverse(list)) ProfileStore.PutNotification(other.Notifications, record, Notifier.HistorySize);
        list.Clear(); // the timer is running: it writes the list from memory
    }

    /// <summary>"Clear" in the profile's window.</summary>
    public static void Clear(OtherProfile other)
    {
        other.Notifications.Clear();
        Pending[other.Profile.Id] = [];
        Flush(other.Profile.Id);
    }

    /// <summary>Write now: the profile is about to be opened, deleted or encrypted.</summary>
    public static void Flush(string profileId)
    {
        var other = OtherProfiles.Find(profileId);
        if (other is { IsLoading: true }) return; // the read would not see it, and the list from memory would then erase it; written after the read
        if (!Pending.Remove(profileId, out var list)) return;
        try
        {
            // With a password, only into its encrypted files; once sealed, the notification is not remembered at all.
            ProfileFiles? files = other?.PrivateFiles;
            if (files == null)
            {
                if (Session.Config.Profiles.FirstOrDefault(p => p.Id == profileId) is not { HasPassword: false }) return;
                files = new FolderFiles(ProfileStore.ProfileDir(profileId));
            }
            if (other is { HasNotifications: true }) ProfileStore.SaveNotifications(files, other.Notifications);
            else ProfileStore.AddNotifications(files, list, Notifier.HistorySize);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
