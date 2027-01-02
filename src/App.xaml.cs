using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

public partial class App : Application
{
    private static MainWindow? _main;
    private static EdgeController? _edge;
    private static bool _exiting, _switching;
    public static bool IsExiting => _exiting;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Journal.Log(e.Exception);
            ErrorReports.Report(e.Exception);
            e.Handled = true;
        };
        // Errors from background threads and forgotten tasks go to the log too (or the program could vanish without a record).
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString());
            Journal.Log(ex);
            ErrorReports.Report(ex, fatal: e.IsTerminating);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Journal.Log(e.Exception);
            ErrorReports.Report(e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>The browser window was not created: say so in our own window and exit (WPF: FailStart) instead of vanishing silently.</summary>
    private static async Task FailStartAsync(string heading, string text)
    {
        try { await DialogWindow.RunAsync(d => d.Info(heading, text)); }
        catch (Exception ex) { Journal.Log(ex); }
        _exiting = true;
        try { Session.Close(); } catch { /* there may have been no data */ }
        Current.Exit();
    }

    /// <summary>
    /// "--export / --import": a progress window with megabytes and percent (as in the WPF version), the transfer itself runs in the background; then the program
    /// restarts and shows the result (<see cref="Program.RunTransfer"/>).
    /// </summary>
    private static async Task RunTransferAsync(string command, string path)
    {
        var export = command == "--export";
        var title = export ? L.T("transfer.export_title") : L.T("transfer.import_title");
        var done = false;
        try
        {
            var window = await DialogWindow.OpenAsync();
            var (status, _) = window.Dialogs.Progress(title, L.T("transfer.waiting_app_close"));
            var ui = DispatcherQueue.GetForCurrentThread();
            var lastPercent = -1;
            await Task.Run(() => Program.RunTransfer(command, path,
                text => ui.TryEnqueue(() => status.Text = text),
                (bytes, total) =>
                {
                    var percent = total > 0 ? (int)(bytes * 100 / total) : 100;
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    ui.TryEnqueue(() => status.Text = L.T("transfer.progress", ("done", $"{bytes / (1024 * 1024):N0}"), ("total", $"{total / (1024 * 1024):N0}"), ("percent", percent)));
                }));
            done = true;
            window.Close();
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            // The window did not open: do the transfer anyway.
            if (!done) await Task.Run(() => Program.RunTransfer(command, path));
        }
        Current.Exit();
    }

    /// <summary>Whether the WebView2 Runtime browser engine is installed.</summary>
    private static bool HasWebView2()
    {
        try { return !string.IsNullOrEmpty(Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return false;
        }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Program.Transfer is { } transfer)
        {
            await RunTransferAsync(transfer.Command, transfer.Path);
            return;
        }
        Program.Listen(DispatcherQueue.GetForCurrentThread(), () => _main?.BringToFront(), ExitApp, MainWindow.NewWindowFromLaunch, MainWindow.HandleLaunch);
        if (!HasWebView2())
        {
            await FailStartAsync(L.T("app.webview2_missing_title"),
                L.T("app.webview2_missing_text"));
            return;
        }
        try
        {
            using (var me = System.Diagnostics.Process.GetCurrentProcess())
                OpenTrace.Begin("program start", System.Diagnostics.Stopwatch.GetTimestamp() - (long)((DateTime.Now - me.StartTime).TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
            OpenTrace.Step("Windows App SDK interface ready");
            // First run after moving from the WPF version: a backup of the data next to it.
            await NextStore.EnsureBackupAsync();
            // Work folders of password-protected profiles left over after a crash: seal them before anything else.
            // Then finish an interrupted password setup or removal.
            await Task.Run(() =>
            {
                ProfileRecovery.SealOrphans();
                PasswordChange.SettleAll();
            });
            if (_exiting) return;
            OpenTrace.Step("previous session checked (backup, unsealed folders)");
            Session.Load();
            OpenTrace.Step("settings read");
            if (Session.Config.ErrorReports == true) ErrorReports.Allow(ErrorConsent.Version);
            Engine.HardwareAcceleration = Session.Ui.HardwareAcceleration;

            UiThread.Init();
            Engine.Died += () => _ = RecoverEngineAsync();
            Engine.PreparingChanged += () => { foreach (var w in MainWindow.All) try { w.UpdateLoading(); } catch (Exception ex) { Journal.Log(ex); } };
            // Profile data is read while the window is being built.
            var start = Session.StartProfile();
            var ready = start != null ? Session.PrepareAsync(start) : null;
            try { _main = new MainWindow(Session.Ui); }
            catch (Exception ex)
            {
                Journal.Log(ex);
                ErrorReports.Report(ex, fatal: true);
                await FailStartAsync(L.T("app.start_failed_title"), L.T("app.start_failed_text", ("error", ex.Message)));
                return;
            }
            OpenTrace.Step("window built");
            // "Start minimized to tray": the window is built (pages need an owner) but does not appear on screen.
            // "--monitor N", "--window", "--window-per-monitor" and URLs show the window anyway.
            if (MainWindow.StartsHidden) _main.ActivateHidden(); else _main.Activate();
            OpenTrace.Step(MainWindow.StartsHidden ? "window created hidden (tray)" : "window shown");
            MainWindow.TraceFrame("first window frame drawn");
            // Startup order (docs/ARCHITECTURE.md, item 62): window look, bookmarks, tabs in the first frame, everything else after it.
            if (start != null)
            {
                var prepared = await ready!;
                if (_exiting || _finishing) return;
                OpenProfile(start, ready: prepared);
            }
            _main.RevealWhenDrawn(front: MainWindow.All.Count == 1); // with several windows, RestoreWindows has decided which is on top
            await MainWindow.NextFrameAsync();
            if (_exiting || _finishing) return;
            MainWindow.ApplyLaunchArgsAfterStart(); // "--window …", URLs, "--window-per-monitor"
            // The edge panel takes up to a second to build on the UI thread, which the page needs too (the program itself serves the start page), so it comes after.
            // If an app or profile was clicked earlier, it waits (MainWindow.EdgeReadyAsync).
            await Task.WhenAny(MainWindow.FirstPageShown, Task.Delay(2500));
            await MainWindow.NextFrameAsync();
            OpenTrace.Step("building the edge panel");
            if (_exiting || _finishing) return;
            _edge = new EdgeController(Session.Ui, url => (MainWindow.Focused ?? _main).OpenUrl(url), () => (MainWindow.Focused ?? _main).BringToFront());
            Downloads.OpenPopup = () => _edge?.OpenPopup ?? 0;
            Apps.Edge = _edge;
            MainWindow.SetEdge(_edge);
            if (Session.Profile != null) _edge.SetSites(Apps.All);
            OpenTrace.Step("edge panel built");
#if DEMO
            // The screenshots build: no sync, updates, default browser and taskbar list, only the pictures and exit.
            if (Session.Profile != null)
            {
                await DemoShots.RunAsync(_main, _edge);
                ExitApp();
                return;
            }
#endif
            MainWindow.ApplySleep();
            SyncHub.Start();
            _ = IncognitoSession.CleanUp();
            IncognitoTemplates.Later(TimeSpan.FromSeconds(30)); // once the open page, apps and extensions have started
            _ = Task.Run(() => ImageDrag.CleanUp(TimeSpan.Zero)); // images dragged last time
            // First run: preset apps get logos from their sites (as when adding from the catalog).
            if (Session.FirstRun) foreach (var site in Apps.All.ToList()) _ = Apps.FetchIconAsync(site);
            // Notifications of other profiles a bit later, so as not to slow the start of the open one.
            BackgroundProfiles.ParentWindow = () => MainWindow.Primary?.WindowHandle ?? 0;
            RefreshBackgroundLater(TimeSpan.FromSeconds(5));
            Updater.Start();
            // The "New window" item on the taskbar icon (also set after the engine starts, which sets its own list).
            AppIdentity.SetJumpList();
            _ = Task.Run(DefaultBrowser.Refresh);
            AppIdentity.ReapplyJumpListLater(DispatcherQueue.GetForCurrentThread());
            // The settings file was corrupted and restored: say so, so that something missing is not a mystery.
            if (Store.LoadProblem is { } problem)
                DispatcherQueue.GetForCurrentThread().TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = Notice.Info(L.T("app.settings_restored_title"), problem));
            if (Session.ReadOnly)
                DispatcherQueue.GetForCurrentThread().TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = Notice.Info(L.T("app.settings_unreadable_title"),
                    L.T("app.settings_unreadable_text")));
            else if (Session.Config.ErrorReports == null) ErrorConsent.AskWhenVisible();
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            ErrorReports.Report(ex);
            _main?.RevealWhenDrawn(); // the window must not stay invisible
        }
    }

    /// <summary>Background profiles start after the open page, apps and extensions of the open profile (no longer than 15 s).</summary>
    private static async void RefreshBackgroundLater(TimeSpan atLeast = default)
    {
        try
        {
            await Task.WhenAll(Task.Delay(atLeast), Task.WhenAny(MainWindow.RestLoaded, Task.Delay(TimeSpan.FromSeconds(15))));
            BackgroundProfiles.Refresh(); // notices by itself if the profile is changing again or the program is exiting
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Question dialogs go in the browser window currently being used.</summary>
    private static DialogHost Dialogs => (MainWindow.FocusedAny ?? _main!).Dialogs;

    /// <summary>The password-protected profile open in the windows as the current one.</summary>
    private static OpenedVault? _sealed;

    /// <summary>Opens a profile: its data, its own engine, apps on the panels and tabs.</summary>
    private static void OpenProfile(ProfileInfo profile, VaultFiles? files = null, WorkFolder? work = null, Session.Prepared? ready = null)
    {
        using var instantly = Motion.Instantly(); // the whole new look in one frame
        OpenTrace.Step($"opening profile: main: {(profile.IsDefault ? "yes" : "no")}, password-protected: {(profile.HasPassword ? "yes" : "no")}");
        // While a password-protected profile is open, errors go to its encrypted files, not the shared log, and are not sent.
        PrivateJournal.Opened(files);
        Session.Open(profile, files, ready);
        OpenTrace.Step($"profile data read: tabs {Session.Data.Tabs.Count}, windows {Session.Data.Windows.Count}, apps {Session.Data.Sites.Count}");
        TabContext.OpenProfile(profile, Session.Files!, Engine.Open(profile, work?.Path, work?.Unpacked, work?.Progress));
        Apps.Load(TabContext.Open, Session.Data.Sites);
        _main!.OpenProfile(profile, Apps.All, ready?.Frames ?? SavedFrames.None);
        _edge?.SetSites(Apps.All); // at startup the panel is built later and takes the apps itself
        OpenTrace.Step("apps, bookmarks and tabs built");
        MainWindow.TraceFrame("frame with tabs drawn");
        MainWindow.RestoreWindows();
        MainWindow.ProfileChangedInIncognito();
        SyncHub.ProfileChanged(profile.Id);
    }

    /// <summary>
    /// Opens a profile: without a password from its folders, with a password from the decrypted files <paramref name="files"/> (read in advance);
    /// its engine is unpacked in the background while pages wait. The previous profile is already closed.
    /// </summary>
    /// <param name="ready">Data read in advance (<see cref="Session.PrepareAsync"/>). If present, the profile opens without a single await: the old
    /// interface is replaced with the new one in one frame.</param>
    /// <param name="live">The password-protected profile is already decrypted, it was open as tabs (<see cref="OtherProfiles.Take"/>): from now on the window is responsible for it.</param>
    private static async Task<bool> OpenAnyAsync(ProfileInfo p, byte[]? key, VaultFiles? files = null, Session.Prepared? ready = null, OpenedVault? live = null)
    {
        var opened = live;
        if (live != null) (_sealed, files) = (live, live.Files); // before the first await: exit will not miss it
        try
        {
            OtherProfiles.Release(p.Id); // Session handles its files from now on
            MainWindow.HandOverWindows(p); // its own windows become ordinary ones
            if (!p.HasPassword)
            {
                if (ready == null)
                {
                    var switching = _switching;
                    _switching = true; // there is no profile now: while we read, nobody opens another
                    try { ready = await Session.PrepareAsync(p); }
                    finally { _switching = switching; }
                    if (_exiting) return false;
                }
                OpenProfile(p, ready: ready);
                return true;
            }
            if (key == null) return false;
            files ??= await ProfileSealing.OpenFilesAsync(p, key);
            if (files == null) return false;
            ready ??= await Session.PrepareAsync(p, files);
            if (_exiting)
            {
                if (opened == null) await Task.Run(files.Close); // one already decrypted is sealed by exit itself
                return false;
            }
            // From here to the end there are no awaits: the work folder is created only together with the open profile, and exit will not miss it.
            _sealed = opened ??= OpenedVault.Open(p, files, key);
            SyncHub.SetKey(p.Id, key);
            opened.ForgetKey(); // only sync needs the key from now on
            OpenProfile(p, files, opened.Work, ready);
            WatchUnpack(opened);
            return true;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (opened != null && _sealed == opened) await CloseCurrentAsync();
            else if (opened == null && files != null) await Task.Run(files.Close);
            return false;
        }
    }

    /// <summary>The profile interface is already open and the engine folder is being unpacked: if it fails, we cannot stay in the profile, the main one opens.</summary>
    private static async void WatchUnpack(OpenedVault opened)
    {
        try
        {
            try
            {
                await opened.Work.Unpacked;
                if (_sealed == opened && !_exiting && opened.TellRecovered())
                    await SayRecovered(opened.Profile);
                return;
            }
            catch (OperationCanceledException) { return; } // the profile has already been left
            catch (Exception ex) { PrivateJournal.LogGeneral("Site data of the password-protected profile was not unpacked", ex); }
            OpenTrace.Step("engine was not unpacked");
            while (_switching && !_exiting) await Task.Delay(100); // the profile is still opening or is just being closed
            if (_exiting || _finishing || _sealed != opened) return;
            await Track(ReturnToMainAsync(opened.Profile));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Closes the profile whose engine was not unpacked (nothing is written to its archive) and opens the main one.</summary>
    private static async Task ReturnToMainAsync(ProfileInfo failed)
    {
        _switching = true;
        OpenTrace.Begin("back to main: engine was not unpacked");
        try
        {
            await CloseCurrentAsync();
            if (_exiting) return;
            var main = Session.Config.Profiles.First(p => p.IsDefault);
            await BackgroundProfiles.StopAsync(main.Id);
            if (_exiting) return;
            if (!await OpenAnyAsync(main, null)) { _switching = false; ExitApp(); return; }
            Session.SaveSoon();
            _ = Dialogs.Info(L.T("profiles.open_failed_title"), NotOpenedText(failed));
        }
        finally { _switching = false; }
        RefreshBackgroundLater();
    }

    internal static Task SayRecovered(ProfileInfo p) =>
        Dialogs.Info(L.T("profiles.named_title", ("name", p.Name)), L.T("profiles.recovered_text"));

    internal static Task SayNotOpened(ProfileInfo p) => Dialogs.Info(L.T("profiles.open_failed_title"), NotOpenedText(p));

    private static string NotOpenedText(ProfileInfo p) => ProfileSealing.SealFailed(p.Id) || ProfileRecovery.HasLeftovers(p.Id)
        ? L.T("profiles.open_failed_busy_text", ("name", p.Name))
        : p.HasPassword ? L.T("profiles.open_failed_password_text", ("name", p.Name))
        : L.T("profiles.open_failed_text", ("name", p.Name));

    /// <summary>
    /// Closes the open profile: data is saved, pages are closed. For a password-protected profile the rest goes on in the background
    /// (<see cref="ProfileSealing.Start"/>): wait for the engine, finish writing storage, seal the work folder.
    /// </summary>
    private static async Task CloseCurrentAsync(bool waitEngine = false)
    {
        await PrepareCloseAsync();
        if (CloseNow(waitEngine) is not { } engineGone) return;
        await engineGone;
        if (waitEngine) await Task.Run(() => SaveQueue.Flush());
        await Task.Yield(); // deferred actions of closed pages run while the profile is closed, not in the next one
    }

    /// <summary>Everything that must be awaited before closing the profile; it is still open and on screen.</summary>
    private static async Task PrepareCloseAsync()
    {
        await SyncHub.PauseAsync();
        if (_sealed != null) await Engine.SettleAsync();
        // Already deferred page actions run while their profile is open. Those that appear during closing check that the page is alive.
        var idle = new TaskCompletionSource();
        if (Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
            .TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, idle.SetResult)) await Task.WhenAny(idle.Task, Task.Delay(100));
        OpenTrace.Step("closing previous: sync stopped");
    }

    /// <summary>
    /// Closes the profile without awaits: only one caller closes it (profile switch or exit), the second sees there is nothing to close and gets null.
    /// The screen is not redrawn until the caller yields the thread, so a new profile opened right after replaces the old one in one frame.
    /// </summary>
    /// <returns>Engine shutdown, if <paramref name="waitEngine"/>. For a password-protected profile sealing waits for it (<see cref="ProfileSealing"/>).</returns>
    private static Task? CloseNow(bool waitEngine = false)
    {
        var (old, leaving) = (Session.Profile, _sealed);
        _sealed = null;
        if (old == null && leaving == null) return null;
        using var instantly = Motion.Instantly();
        SyncHub.ForgetKeys();
        if (leaving != null) PrivateJournal.Closing(leaving.Files);
        // A failure in one step does not cancel the others: the engine folder must be sealed in any case.
        void Do(Action step) { try { step(); } catch (Exception ex) { Journal.Log(ex); } }
        Do(Session.Close); // tabs of all windows are saved, extra windows close (as in the WPF version)
        TabContext.CloseProfile(forEdit: waitEngine); // the engine is awaited only for a password change
        Do(MainWindow.ProfileIsClosing);
        Do(() => MainWindow.CloseSecondaries(MainWindow.SwitchMonitor));
        Do(() => _edge?.SetSites([]));
        Do(() => _main!.CloseProfile());
        Do(MainWindow.ProfileChangedInIncognito); // incognito windows stay, but the closed profile's bookmarks, apps and tablo do not
        if (old != null) Do(() => SyncHub.ProfileChanged(old.Id));
        OpenTrace.Step("closing previous: data saved, pages closed");
        if (leaving != null) ProfileSealing.Start(leaving, EngineGoneAsync(leaving));
        else if (waitEngine) return Engine.CloseAndWaitAsync();
        else Engine.Close();
        return Task.CompletedTask;
    }

    /// <summary>The engine of the open password-protected profile shuts down; the window may not have taken it yet, then it is the engine of its tabs.</summary>
    private static Task EngineGoneAsync(OpenedVault vault)
    {
        try { Engine.Close(); }
        catch (Exception ex) { Journal.Log(ex); } // the folder must be sealed in any case
        return EngineHosts.ExitedAsync(vault.Work.Path, 30);
    }

    /// <summary>When "Open" was clicked with the last password and how long the check took: opening time is counted from here (OpenTrace).</summary>
    private static (long From, TimeSpan Took) _passwordAccepted;

    /// <summary>Asks for the profile password; returns the private key (wipe after use) or null.</summary>
    public static async Task<byte[]?> AskKeyAsync(ProfileInfo p, string heading, string hint)
    {
        if (_main == null) return null;
        byte[]? key = null;
        var password = await Dialogs.AskPassword(heading, hint,
            pw =>
            {
                var from = System.Diagnostics.Stopwatch.GetTimestamp();
                key = ProfileVault.Unlock(p.Crypto!, pw);
                _passwordAccepted = (from, System.Diagnostics.Stopwatch.GetElapsedTime(from));
                return key == null ? L.T("password.wrong") : null;
            });
        return password == null ? null : key;
    }

    /// <summary>
    /// Profile switch (password-protected: after entering the password): data of the open one is saved, its pages are closed,
    /// the new one opens with its own engine, apps and tabs. Window, panels and interface settings stay.
    /// </summary>
    public static Task SwitchProfileAsync(ProfileInfo target) => target == Session.Profile ? Task.CompletedTask : OpenInsteadAsync(target);

    /// <summary>When the engine crashed (last few times), so as not to reopen the profile endlessly if it crashes at once.</summary>
    private static readonly List<DateTime> EngineDeaths = new();

    /// <summary>
    /// The engine crashed: pages stay grey and do not recover by themselves. The profile is reopened, tabs and apps come back.
    /// </summary>
    private static async Task RecoverEngineAsync()
    {
        // Some short work is in progress (decrypting another profile): after it; if the profile changed meanwhile, there is nothing to restore.
        var dead = TabContext.Open;
        while (_switching && !_exiting) await Task.Delay(200);
        if (TabContext.Open != dead || dead.IsClosed) return;
        if (_exiting || _finishing || _main == null || Session.Profile is not { } profile) return;
        EngineDeaths.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(5));
        EngineDeaths.Add(DateTime.UtcNow);
        if (EngineDeaths.Count > 3)
        {
            await Dialogs.Info(L.T("app.engine_dead_title"), L.T("app.engine_dead_text"));
            return;
        }
        await OpenInsteadAsync(profile);
    }

    /// <summary>Closes the open profile and opens <paramref name="target"/> (the same one after an engine crash).</summary>
    private static async Task OpenInsteadAsync(ProfileInfo target)
    {
        if (_edge == null) await MainWindow.EdgeReadyAsync(); // first second of startup: the window is visible while the edge panel is still being built
        if (_switching || _exiting || _main == null || _edge == null) return;
        var again = target == Session.Profile;
        if (!again && !await MainWindow.MayLeaveProfileAsync()) return;
        byte[]? key = null;
        if (target.HasPassword)
        {
            // Open as tabs: the password has already been entered.
            key = OtherProfiles.CopyKey(target.Id);
            if (key != null) _passwordAccepted = (System.Diagnostics.Stopwatch.GetTimestamp(), TimeSpan.Zero);
            else key = await AskKeyAsync(target, L.T("profiles.named_title", ("name", target.Name)), again
                ? L.T("profiles.engine_died_password_hint") : L.T("profiles.enter_password_hint"));
            if (key == null)
            {
                if (!again) return;
                target = Session.Config.Profiles.First(p => p.IsDefault); // this profile's pages are already dead, we cannot stay in it
            }
        }
        if (_switching || _exiting || !Session.Config.Profiles.Contains(target)) // while the password was being entered (the profile may even have been deleted)
        {
            if (key != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            return;
        }
        _switching = true;
        if (key != null)
        {
            OpenTrace.Begin("profile switch: to a password-protected profile", _passwordAccepted.From);
            OpenTrace.Step($"password dialog closed (the password check itself: {_passwordAccepted.Took.TotalMilliseconds:0} ms)");
        }
        else OpenTrace.Begin(target.IsDefault ? "profile switch: to main" : "profile switch: to another without a password");
        // The profile opens on the monitor where it was chosen. If the engine crashed, windows return to their places.
        MainWindow.SwitchMonitor = again ? null : MainWindow.FocusedMonitor();
        await Track(SwitchAsync(target, key, again));
        RefreshBackgroundLater(); // the previous profile (if enabled for it) keeps delivering notifications in the background
    }

    /// <summary>The profile switch in progress: exit waits until it stops (it checks <see cref="_exiting"/> itself).</summary>
    private static Task? _switch;

    private static async Task Track(Task work)
    {
        _switch = work;
        try { await work; }
        catch (Exception ex) { Journal.Log(ex); }
        finally { if (_switch == work) _switch = null; }
    }

    private static async Task SwitchAsync(ProfileInfo target, byte[]? key, bool again)
    {
        VaultFiles? files = null;
        Session.Prepared? ready = null;
        OpenedVault? live = null;
        TabContext? tabs = null;
        try
        {
            _main!.ShowProfileBadge(target); // immediate response
            var failed = false;
            if (!again)
            {
                // Everything that has to be awaited happens while the old profile is still on screen: no empty window between it and the new one.
                // The profile was running in the background: its pages are closed, notification history is written; the opening engine waits for it.
                await BackgroundProfiles.StopAsync(target.Id);
                // Its tabs are still visible in these windows, but the files are no longer theirs; for a password-protected profile the work folder and key move too.
                (live, tabs) = OtherProfiles.Take(target.Id);
                if (live != null) OpenTrace.Step("password-protected profile already decrypted: it was open as a tab");
                else if (key != null && !_exiting)
                {
                    files = await ProfileSealing.OpenFilesAsync(target, key);
                    failed = files == null;
                    OpenTrace.Step(failed ? "data.vault not read" : "data.vault read");
                }
                if (_exiting) return;
                if (!failed)
                {
                    await SyncHub.PauseAsync(); // the new profile's data is read in advance, nobody must change it afterwards
                    ready = await Session.PrepareAsync(target, live?.Files ?? files);
                    OpenTrace.Step("new profile data read in advance, the previous one still on screen");
                }
                if (_exiting) return;
                if (Session.Profile != null)
                {
                    await PrepareCloseAsync();
                    if (_exiting) return;
                    CloseNow(); // from here until the new interface is ready there are no awaits: an empty window never reaches the screen
                }
            }
            else if (Session.Profile != null) await CloseCurrentAsync();
            if (_exiting) return;
            if (again) await BackgroundProfiles.StopAsync(target.Id);
            OpenTrace.Step("previous profile closed");
            var (mine, given) = (files, live);
            (files, live) = (null, null); // the open profile is responsible for them from now on
            if (failed || !await OpenAnyAsync(target, key, mine, ready, given))
            {
                if (_exiting) return;
                OpenTrace.Step("profile did not open");
                var main = Session.Config.Profiles.First(p => p.IsDefault);
                if (target.IsDefault || !await OpenAnyAsync(main, null)) { _switching = false; ExitApp(); return; }
                _ = Dialogs.Info(L.T("profiles.open_failed_title"), NotOpenedText(target));
            }
            Session.SaveSoon();
        }
        finally
        {
            // It was not opened in time (exit): the files may hold unwritten data from the previous session.
            if (files is { } unused) await Task.Run(unused.Close);
            if (live != null)
            {
                if (tabs != null) MainWindow.CloseTabsOf(tabs); // while they are alive, the engine will not shut down
                ProfileSealing.Start(live, EngineHosts.ExitedAsync(live.Work.Path, 30));
            }
            // A profile without a password did not open because of an error, and its windows belong to nobody now: close them, URLs go to Ctrl+Shift+T.
            else if (tabs != null && !_exiting && Session.Profile != target) MainWindow.CloseBrokenWindows(tabs);
            if (key != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            _switching = false;
            MainWindow.SwitchMonitor = null;
        }
    }

    /// <summary>The profile is being switched, or its password changed, or it is being deleted: no other can be opened now.</summary>
    public static bool IsSwitching => _switching;

    /// <summary>Something is running that cannot be abandoned midway: exit waits longer than for a profile switch.</summary>
    private static bool _mustFinish;

    /// <summary>
    /// Setting and removing a password, deleting a profile: while <paramref name="work"/> runs, no profile opens and exit waits for the end
    /// (ask no questions inside). false: something else is already running or the program is closing, <paramref name="work"/> was not started.
    /// </summary>
    public static async Task<bool> RunAloneAsync(Func<Task> work)
    {
        if (_switching || _exiting || _finishing) return false;
        _switching = _mustFinish = true;
        try { await Track(work()); }
        finally { _switching = _mustFinish = false; }
        return true;
    }

    /// <summary>Open the profile after a password change (<paramref name="key"/> for a password-protected profile).</summary>
    public static Task<bool> ReopenAsync(ProfileInfo p, byte[]? key) => OpenAnyAsync(p, key);

    public static Task CloseProfileForEditAsync() => CloseCurrentAsync(waitEngine: true);

    /// <summary>Normal exit: save tabs and settings, close pages (the engine finishes writing data) and all windows.</summary>
    public static void ExitApp()
    {
        if (_exiting || _finishing) return;
        if (!_switching && SyncHub.CanFinish)
        {
            _finishing = true;
            _ = SyncAndExitAsync();
        }
        else Exit();
    }

    private static bool _finishing;

    /// <summary>Windows are hidden at once, while the program spends up to 6 more seconds sending tabs and everything unsent to the cloud.</summary>
    private static async Task SyncAndExitAsync()
    {
        try
        {
            Session.Save(); // window positions are remembered while the windows are visible
            MainWindow.HideAll();
            MainWindow.MuteAll();
            await SyncHub.FinishAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        Exit();
    }

    private static void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        // A password-protected profile was just left, its folder is still being encrypted: exit waits for it (otherwise "closed with an error" and unwritten data is lost).
        // A profile switch is in progress: it stops first.
        if (OpenedVault.All.Count > 0 || ProfileSealing.Used || _switch != null || VaultFiles.HasPending)
            _ = ExitSealedAsync();
        else if (IncognitoSession.IsUsed) _ = ExitIncognitoAsync();
        else ExitNow();
    }

    /// <summary>Exit with incognito open: windows are hidden and its folder is deleted now, not at the next start.</summary>
    private static async Task ExitIncognitoAsync()
    {
        try
        {
            Session.Save(); // window positions are remembered while the windows are visible
            MainWindow.HideAll();
            await MainWindow.EndIncognitoAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        ExitNow();
    }

    /// <summary>Exit with a password-protected profile open: the window hides, the profile is closed and sealed, then exit.</summary>
    private static async Task ExitSealedAsync()
    {
        try
        {
            try { SyncHub.Stop(); } catch (Exception ex) { Journal.Log(ex); }
            try { BackgroundProfiles.CloseAll(); } catch (Exception ex) { Journal.Log(ex); }
            MainWindow.HideAll();
            // Not waiting long enough is fine too: the next start finishes an interrupted password change (PasswordChange.SettleAll).
            if (_switch is { } changing) await Task.WhenAny(changing, Task.Delay(_mustFinish ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(45)));
            OtherProfiles.CloseAll(); // ongoing downloads no longer keep password-protected profiles open
            await CloseCurrentAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        // Windows of other profiles close on any error above: while even one page is alive, the engine will not shut down and the profile cannot be sealed.
        try { await MainWindow.EndIncognitoAsync(); }
        catch (Exception ex) { Journal.Log(ex); }
        // Whatever happens above, every decrypted profile gets sealed, including one whose tabs for some reason did not close.
        try
        {
            foreach (var vault in OpenedVault.All) ProfileSealing.Start(vault, EngineHosts.ExitedAsync(vault.Work.Path, 30));
            foreach (var id in ProfileSealing.PendingIds) await ProfileSealing.WaitAsync(id);
        }
        catch (Exception ex) { Journal.Log(ex); }
        try
        {
            await Task.Run(() =>
            {
                VaultFiles.FlushPending();
                SaveQueue.Flush();
            });
            await AskUnsavedAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        ExitNow();
    }

    /// <summary>
    /// Data of a closed password-protected profile was never written (no space): it exists only in memory and is lost on exit, so the user decides.
    /// Meanwhile writing retries by itself (VaultFiles); on success the window closes. No answer for 3 minutes: exit, so it does not hang forever.
    /// The window does not hold up Windows shutdown: the program does not object to it.
    /// </summary>
    private static async Task AskUnsavedAsync()
    {
        while (VaultFiles.HasPending)
        {
            var opening = DialogWindow.OpenAsync();
            if (await Task.WhenAny(opening, Task.Delay(TimeSpan.FromSeconds(15))) != opening) break;
            var window = await opening;
            var exit = false;
            try
            {
                var question = window.Dialogs.Ask(L.T("app.data_not_saved_title"),
                    L.T("app.data_not_saved_text"), 460,
                    L.T("common.retry"), L.T("app.exit_anyway_button"));
                var until = DateTime.UtcNow + TimeSpan.FromMinutes(3);
                while (!question.IsCompleted && VaultFiles.HasPending && DateTime.UtcNow < until) await Task.WhenAny(question, Task.Delay(500));
                exit = question.IsCompleted ? await question == 1 : VaultFiles.HasPending;
            }
            finally { window.Close(); }
            if (exit) break;
            await Task.Run(VaultFiles.FlushPending);
        }
        if (VaultFiles.HasPending) Journal.LogGeneral("Exit: data of the last session of a password-protected profile was not written to disk and is lost");
    }

    private static void ExitNow()
    {
        try { SyncHub.Stop(); }
        catch (Exception ex) { Journal.Log(ex); }
        try { BackgroundProfiles.CloseAll(); }
        catch (Exception ex) { Journal.Log(ex); }
        Session.Close();
        TabContext.CloseProfile();
        OtherProfiles.CloseAll();
        Hint.Close();
        try { _edge?.Dispose(); }
        catch (Exception ex) { Journal.Log(ex); }
        try { MainWindow.ShutdownAll(); }
        catch (Exception ex) { Journal.Log(ex); }
        EngineHosts.CloseWindows();
        SaveQueue.Flush();
        OpenTrace.Flush();
        Current.Exit();
    }
}
