using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace MyBrowser.Next;

// Plan stage 9: several browser windows (like MainWindow.Windows.cs of the WPF version). The primary window is created by App: it holds
// apps, tray, notifications, downloads, extension engine and bookmark sync; the cross only hides it if
// other windows are open. Extra ones (Ctrl+N, chrome.windows.create) have their own tabs, start page, address bar,
// bookmarks, pinned extensions and sidebar; the cross closes them with their tabs.
// After a restart all windows return: where they were and with their tabs (CollectWindows, RestoreWindows).
public sealed partial class MainWindow
{
    /// <summary>All open browser windows; the primary is first.</summary>
    internal static readonly List<MainWindow> All = new();

    /// <summary>No browser window is visible (all in tray): for the edge panel's "when the browser is in tray".</summary>
    internal static bool AllHidden => All.All(w => w._closed || !w.AppWindow.IsVisible);
    internal static MainWindow? Primary => All.FirstOrDefault(w => w._isPrimary);

    /// <summary>The Windows window of this browser window (the primary one hosts invisible pages of background profiles).</summary>
    internal nint WindowHandle => _hwnd;

    private readonly bool _isPrimary;
    private bool _closed;
    /// <summary>The primary window was hidden by the cross only because other windows were open (not "close to tray").</summary>
    private bool _closedAway;
    /// <summary>An extra window was minimized to tray: "Open" from the tray (and the panel) returns it with the primary one.</summary>
    private bool _inTray;

    /// <summary>Last active window — any one and a regular one (not incognito, not another profile's).</summary>
    private static MainWindow? _lastActive, _lastRegular;
    /// <summary>Window from whose sidebar an app popup (or the "⋯" list) was opened.</summary>
    private static MainWindow? _sidebarWindow;

    /// <summary>Window id for extensions (chrome.windows): the primary has <see cref="ExtVw"/>, extra ones the following.</summary>
    private readonly int _vw;
    private static int _vwSeq = ExtVw;

    private bool Shown => !_closed && AppWindow.IsVisible && _presenter.State != OverlappedPresenterState.Minimized;

    /// <summary>
    /// The regular window in use: the last active of the visible ones, otherwise the primary. Incognito and other profile windows never appear here: links from other
    /// programs, apps, extensions and everything the program opens itself do not go there. If they are needed too — <see cref="FocusedAny"/>.
    /// </summary>
    internal static MainWindow? Focused =>
        _lastRegular is { _closed: false } w && w.AppWindow.IsVisible ? w : Primary;

    /// <summary>The window is on screen: not hidden in tray, not minimized, not closed.</summary>
    internal bool IsOnScreen => !_closed && AppWindow.IsVisible && _presenter.State != Microsoft.UI.Windowing.OverlappedPresenterState.Minimized;

    private static MainWindow? SidebarWindow =>
        _sidebarWindow is { _closed: false } w && w.Shown ? w : Primary;

    /// <summary>The sidebar "⋯" button: of the window whose button the cursor is over, otherwise the window whose panel was used last.</summary>
    private static MoreAnchor? AnySidebarMore()
    {
        var p = Native.Cursor();
        foreach (var w in All)
            if (w != SidebarWindow && w.SidebarMoreAnchor() is { } a && a.Rect.Contains(p) && Native.BelongsTo(Native.RootWindowAt(p), w._hwnd))
            {
                _sidebarWindow = w;
                return a;
            }
        return SidebarWindow?.SidebarMoreAnchor();
    }

    // ───────────────────────────── new window ─────────────────────────────

    /// <summary>
    /// Opens one more browser window next to window <paramref name="from"/> (restored — offset, maximized — maximized on
    /// the same monitor) or on the monitor under the cursor. <paramref name="urls"/> — the new window's tabs; without them — the start page
    /// with the cursor in the address bar.
    /// </summary>
    /// <param name="monitor">Monitor of the new window ("New window on another monitor", moving a tab to a monitor); null — next to <paramref name="from"/>.</param>
    /// <param name="adopt">A tab moving into the new window (already removed from the previous one).</param>
    /// <param name="at">Screen point where the dragged-out tab was released: the window is placed so the tab is under the cursor.</param>
    /// <param name="maximized">Maximized or restored; null — by the "How new windows open" setting.</param>
    /// <param name="incognito">Incognito window: an open session or a new one (<see cref="IncognitoSession"/>).</param>
    /// <param name="profile">A window of this profile, not open now (MainWindow.ProfileWindow.cs); with a password — already decrypted, otherwise there is no window.</param>
    /// <param name="showLast">The last of <paramref name="urls"/> is on screen, not the first (<see cref="OpenUrls"/>).</param>
    public static MainWindow? OpenWindow(MainWindow? from = null, IReadOnlyList<string>? urls = null, bool focused = true, Native.Monitor? monitor = null,
        BrowserTab? adopt = null, Native.POINT? at = null, bool? maximized = null, bool showLast = false, bool incognito = false,
        ProfileInfo? profile = null)
    {
        if (Primary == null || Session.Profile == null || App.IsExiting || App.IsSwitching) return null;
        MainWindow w;
        if (incognito) TraceIncognito();
        var seat = incognito || profile != null ? new object() : null;
        TabContext? owner = null;
        try
        {
            if (incognito) owner = IncognitoSession.Enter(seat!);
            else if (profile != null)
            {
                owner = OtherProfiles.Enter(profile, seat!);
                // It cannot be opened now, or the tab still has the old owner (the engine did not survive) — in this window it would be foreign.
                if (owner == null || adopt != null && adopt.Context != owner)
                {
                    owner?.Other?.Leave(seat!);
                    return null;
                }
            }
            w = new MainWindow(Session.Ui, primary: false, owner) { _seat = seat };
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (seat == null) return null;
            owner?.Other?.Leave(seat);
            if (!incognito) return null;
            IncognitoSession.Leave(seat);
            SayIncognitoFailed(from);
            return null;
        }
        using var instantly = Motion.Instantly();
        try
        {
            w.CloakUntilDrawn();
            var max = w.PlaceNew(from, monitor, at, maximized ?? Session.Ui.NewWindowsMaximized);
            if (max) w._presenter.Maximize(); // maximizing shows the window by itself
            w.Activate();
            if (focused) Native.SetForegroundWindow(w._hwnd); // opened from the taskbar — the window must come on top
            else if (from != null) from.BringToFront();
            w.StartSecondary(urls, adopt, showLast);
        }
        catch (Exception ex) { Journal.Log(ex); }
        w.RevealWhenDrawn(front: focused);
        return w;
    }

    /// <summary>
    /// Places a new window; returns whether to maximize it (like PlaceNew of the WPF version). <paramref name="max"/> — by the
    /// "How new windows open" setting: maximized — on the monitor of window <paramref name="from"/> (or under the cursor), restored from restored —
    /// same size with an offset, a dragged-out tab — the window under the cursor.
    /// </summary>
    private bool PlaceNew(MainWindow? from, Native.Monitor? target, Native.POINT? at, bool max)
    {
        _placing = true;
        try
        {
            var source = from is { Shown: true } ? from : FocusedAny is { Shown: true } f ? f : null;
            var monitors = Native.Monitors();
            if (at is { } p)
            {
                var m = monitors.FirstOrDefault(x => x.Work.Contains(p)) ?? monitors.FirstOrDefault(x => x.IsPrimary);
                if (max)
                {
                    // Maximized — the whole screen of the monitor where the tab was released.
                    if (m != null) CenterOn(m);
                    return true;
                }
                // Restored — a window of normal size (as the previous one if it is restored), the tab under the cursor.
                var k = m?.Scale ?? 1;
                var size = source is { _pageFullScreen: false } && source._presenter.State != OverlappedPresenterState.Maximized ? source.AppWindow.Size : default;
                var w = size.Width > 300 ? size.Width : (int)(1100 * k);
                var h = size.Height > 200 ? size.Height : (int)(760 * k);
                AppWindow.MoveAndResize(new RectInt32(p.X - (int)(110 * k), p.Y - (int)(16 * k), w, h));
                return false;
            }
            if (target != null)
            {
                CenterOn(target);
                return max;
            }
            Native.Monitor? monitor = null;
            if (source != null)
            {
                if (!max && !source._pageFullScreen && source._presenter.State != OverlappedPresenterState.Maximized)
                {
                    // Restored from restored — same size, a bit right and down (as in the WPF version).
                    var (pos, size) = (source.AppWindow.Position, source.AppWindow.Size);
                    AppWindow.MoveAndResize(new RectInt32(pos.X + 32, pos.Y + 32, size.Width, size.Height));
                    return false;
                }
                monitor = Native.MonitorOf(source._hwnd);
            }
            var cursor = Native.Cursor();
            monitor ??= monitors.FirstOrDefault(m => m.Bounds.Contains(cursor)) ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            if (monitor != null) CenterOn(monitor);
            return max;
        }
        finally { _placing = false; }
    }

    /// <summary>Window frame — at the monitor center: a maximized window expands where the frame is.</summary>
    private void CenterOn(Native.Monitor monitor)
    {
        var work = monitor.Work;
        int w = Math.Min((int)(1280 * monitor.Scale), work.Width - 40), h = Math.Min((int)(820 * monitor.Scale), work.Height - 40);
        AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h));
    }

    /// <summary>The next monitor by number after the one with the window (cyclic; numbers as in settings); null — one monitor.</summary>
    private Native.Monitor? NextMonitor()
    {
        var list = NumberedMonitors();
        if (list.Count < 2) return null;
        var current = Native.MonitorOf(_hwnd)?.Handle;
        var i = list.FindIndex(m => m.Handle == current);
        return list[(i + 1) % list.Count]; // the window was not found on any (i = -1) — the first
    }

    /// <summary>The "New window" item of the taskbar icon when the arguments did not arrive over the pipe (backup signal).</summary>
    public static void NewWindowFromLaunch() => HandleLaunch(new LaunchOptions(null, false, true));

    /// <summary>
    /// The program was launched again with window arguments (described in LaunchOptions.cs; like HandleLaunch of the WPF version).
    /// --new-window: no window on screen — showing the browser is enough, otherwise one more window (with --monitor — on that monitor).
    /// --monitor without --new-window: the browser is shown and moves to that monitor. --window-per-monitor: windows where there are none.
    /// --window and --on-monitor: a window per description (<see cref="OpenLayout"/>). Addresses without --window — tabs in the window shown.
    /// </summary>
    public static void HandleLaunch(LaunchOptions o)
    {
        if (!_launchReady)
        {
            // A link was sent while the program is still starting — it opens when the profile is ready.
            _earlyLaunches.Add(o);
            return;
        }
        if (Primary is not { } primary || App.IsExiting || App.IsSwitching) return;
        if (o.Windows.Count > 0)
        {
            OpenLayout(o, starting: false);
            return;
        }
        if (o.PerMonitor)
        {
            if (!Regular.Any(w => w.Shown)) primary.BringToFront();
            OpenWindowsOnFreeMonitors();
            (Focused ?? primary).OpenUrls(o.Urls);
            return;
        }
        var monitor = o.Monitor is { } n ? MonitorByNumber(n) : null;
        if (o.NewWindow)
        {
            if (!Regular.Any(w => w.Shown))
            {
                primary.BringToFront();
                if (monitor != null) primary.MoveToMonitor(monitor);
                primary.OpenUrls(o.Urls);
                return;
            }
            OpenWindow(Focused is { Shown: true } f ? f : Regular.FirstOrDefault(w => w.Shown), o.Urls, monitor: monitor, maximized: monitor != null ? true : null);
            return;
        }
        if (monitor == null && o.Urls.Count > 0)
        {
            // Just addresses — into the window in use.
            var window = Focused ?? primary;
            window.BringToFront();
            window.OpenUrls(o.Urls);
            return;
        }
        primary.BringToFront();
        if (monitor != null && Native.MonitorOf(primary._hwnd)?.Handle != monitor.Handle) primary.MoveToMonitor(monitor);
        primary.OpenUrls(o.Urls);
    }

    /// <summary>The primary window is up and the profile open: the "--window" layout, addresses, "--window-per-monitor" — windows on the other monitors.</summary>
    public static void ApplyLaunchArgsAfterStart()
    {
        // The primary window was closed by the cross and the others could not be restored — the browser must not be left without windows.
        if (StartsHidden && !StartsInTray && RegularHidden) Primary?.BringToFront();
        ApplyOwnLaunchArgs();
        _launchReady = true;
        foreach (var early in _earlyLaunches) HandleLaunch(early);
        _earlyLaunches.Clear();
    }

    private static bool _launchReady;
    private static readonly List<LaunchOptions> _earlyLaunches = new();

    private static void ApplyOwnLaunchArgs()
    {
        var o = LaunchOptions.Current;
        if (o.Windows.Count > 0)
        {
            OpenLayout(o, starting: true);
            return;
        }
        Primary?.OpenLaunchUrls(o.Urls);
        if (o.PerMonitor) OpenWindowsOnFreeMonitors();
    }

    /// <summary>
    /// A custom window layout ("--window N address…", described in docs/LAUNCH.md). Browser windows already on screen are left alone, all
    /// layout windows are new. On program launch or with everything in tray one layout window (<see cref="LaunchOptions.MainWindow"/>) takes the primary one.
    /// "--on-monitor N" — tabs into a window already on monitor N (<see cref="WindowOn"/>), a new one only if there is none.
    /// </summary>
    /// <param name="starting">The program has just started: the primary window is already on its monitor, with no past tabs.</param>
    private static void OpenLayout(LaunchOptions o, bool starting)
    {
        if (Primary is not { } primary || Session.Profile == null) return;
        var useMain = starting || !Regular.Any(w => w.Shown);
        var mine = useMain ? o.MainWindow : null;
        // "--on-monitor": minimized windows count too — the primary does not move from another monitor unless everything is in tray.
        if (!starting && mine is { Existing: true } && !RegularHidden) mine = null;
        MainWindow? first = null;
        if (mine != null)
        {
            first = primary;
            if (!starting)
            {
                primary.BringToFront();
                if (LayoutMonitor(mine) is { } m && Native.MonitorOf(primary._hwnd)?.Handle != m.Handle) primary.MoveToMonitor(m);
            }
            if (mine.Urls.Count > 0 && starting) primary.OpenLaunchUrls(mine.Urls, showLast: mine.Existing);
            else if (mine.Urls.Count > 0) primary.OpenUrls(mine.Urls, reuse: true, showLast: mine.Existing);
            else primary.ShowStart();
        }
        foreach (var item in o.Windows)
        {
            if (ReferenceEquals(item, mine)) continue;
            var monitor = LayoutMonitor(item);
            if (item.Existing && WindowOn(monitor) is { } host)
            {
                host.BringToFront();
                host.OpenUrls(item.Urls, reuse: starting, showLast: true);
                if (first != null && first != host) first.BringToFront(); // continue working in the first layout window
                first ??= host;
                continue;
            }
            var opened = OpenWindow(first ?? Focused, item.Urls, focused: first == null, monitor: monitor,
                maximized: monitor != null ? true : null, showLast: item.Existing);
            first ??= opened;
        }
        if (o.PerMonitor) OpenWindowsOnFreeMonitors();
    }

    /// <summary>
    /// Browser window on a monitor for "--on-monitor" (null — monitor not given, any): the one in use, otherwise a visible one, otherwise minimized.
    /// Those hidden in tray do not count. For a minimized one Windows reports the monitor it was on before minimizing.
    /// </summary>
    private static MainWindow? WindowOn(Native.Monitor? monitor) =>
        Regular.Where(w => !w._closed && w.AppWindow.IsVisible && (monitor == null || Native.MonitorOf(w._hwnd)?.Handle == monitor.Handle))
            .OrderByDescending(w => w.Shown).ThenByDescending(w => w == Focused).FirstOrDefault();

    /// <summary>Monitor of a layout window; the given one is absent (disconnected) — primary; not given — null.</summary>
    private static Native.Monitor? LayoutMonitor(LaunchWindow w) =>
        w.Monitor is { } n ? MonitorByNumber(n) ?? MonitorByNumber(0) : null;

    /// <summary>Opens addresses as tabs: the first on screen, the rest after it in order in the background.</summary>
    /// <param name="reuse">A tab with the first address already exists (restored from last time) — open it, not a second one; same for the rest.</param>
    /// <param name="showLast">The last address is on screen, not the first ("--on-monitor"); tab order is the same.</param>
    private void OpenUrls(IReadOnlyList<string> urls, bool reuse = false, bool showLast = false)
    {
        BrowserTab? last = null;
        for (var i = 0; i < urls.Count; i++)
        {
            var url = urls[i];
            var show = i == (showLast ? urls.Count - 1 : 0);
            var tab = reuse ? _strip.Tabs.FirstOrDefault(t => t.Context == WindowContext && SameAddress(t.Url, url)) : null;
            if (tab != null)
            {
                if (show) Activate(tab);
            }
            else tab = show ? OpenTab(url, WindowContext, activate: true, after: last) : OpenBackgroundTab(url, null, WindowContext, last);
            last = tab;
        }
    }

    /// <summary>The start page on screen; in "any number" mode — an already open start tab, if there is one.</summary>
    private void ShowStart()
    {
        if (_ui.StartMode == StartTabMode.Multiple && _active is { IsSettings: false } a && a.Context == WindowContext && UrlUtil.IsStartPage(a.Url, _ui.StartUrl)) return;
        if (_ui.StartMode == StartTabMode.Multiple && RestoredStart() is { } tab) Activate(tab);
        else OpenStart(focusAddress: false);
    }

    private BrowserTab? RestoredStart() =>
        _strip.Tabs.FirstOrDefault(t => t != _active && !t.IsSettings && t.Context == WindowContext && UrlUtil.IsStartPage(t.Url, _ui.StartUrl));

    /// <summary>
    /// Addresses from launch arguments go to the primary window. Past tabs were not restored and there may be any number of start ones — the window opened
    /// with one start tab: next to what was asked for, it is superfluous.
    /// </summary>
    private void OpenLaunchUrls(IReadOnlyList<string> urls, bool showLast = false)
    {
        var start = LaunchOptions.RestoresSession || urls.Count == 0 ? null : _active;
        OpenUrls(urls, reuse: true, showLast: showLast);
        if (start == null || start == _active || urls.Any(u => SameAddress(u, start.Url))) return;
        _recent.Remove(start);
        RemoveTab(start);
    }

    private static bool SameAddress(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
        && x.AbsoluteUri.TrimEnd('/') == y.AbsoluteUri.TrimEnd('/');

    /// <summary>"--window-per-monitor": a maximized window on every monitor without a browser window yet.</summary>
    private static void OpenWindowsOnFreeMonitors()
    {
        foreach (var m in NumberedMonitors())
        {
            var taken = Regular.Any(w => w.Shown && Native.MonitorOf(w._hwnd)?.Handle == m.Handle);
            if (!taken) OpenWindow(Focused, monitor: m, maximized: true, focused: false);
        }
    }

    /// <summary>Moves a window to a monitor, centred; a maximized one stays maximized (like MoveToMonitor of the WPF version).</summary>
    private void MoveToMonitor(Native.Monitor m)
    {
        if (_pageFullScreen) return;
        if (_maximizeOnShow)
        {
            CenterOn(m); // the window has never been shown — it maximizes there on show
            return;
        }
        var maximized = _presenter.State == OverlappedPresenterState.Maximized;
        _placing = true;
        try
        {
            if (maximized) _presenter.Restore();
            var size = AppWindow.Size;
            var work = m.Work;
            int w = Math.Min(Math.Max(size.Width, (int)(760 * m.Scale)), work.Width - 40), h = Math.Min(Math.Max(size.Height, (int)(480 * m.Scale)), work.Height - 40);
            AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h));
            if (maximized) _presenter.Maximize();
        }
        finally { _placing = false; }
        RememberPlace();
    }

    /// <summary>The primary window was shown from the tray (or panel): extra windows minimized to tray return too.</summary>
    private static void ShowTrayWindows()
    {
        foreach (var w in All.Where(w => !w._isPrimary && w._inTray && !w._closed).ToList())
        {
            w._inTray = false;
            w._builtHidden = false;
            try
            {
                if (w._maximizeOnShow)
                {
                    w._maximizeOnShow = false;
                    w.CloakUntilDrawn();
                    w._presenter.Maximize(); // returned after a restart straight into tray: shown for the first time
                }
                else w.AppWindow.Show(false);
            }
            catch (Exception ex) { Journal.Log(ex); }
            w.RevealWhenDrawn();
        }
    }

    /// <summary>Start of an extra window: engine, apps and extensions already run in the primary one.</summary>
    private void StartSecondary(IReadOnlyList<string>? urls, BrowserTab? adopt = null, bool showLast = false, WindowState? restore = null)
    {
        if (Session.Profile is { } profile) ShowProfileBadge(profile);
        _sites = AppsHere;
        RebuildSidebar();
        UpdateBell();
        var home = CreateHome();
        if (adopt == null && (!IsRegular || restore != null)) StartOpening();
        OpenFrame();
        RenderBookmarks(); // bookmarks were read before the window appeared: it gets no "changed" event
        RenderExtensionsBar();
        UpdateSyncButton();
        UpdateDownloadsButton();
        OpenFirst();
        _ = StartHomeAsync(home); // last: if a tab is open, the start page yields its turn to it
        return;

        void OpenFirst()
        {
            if (adopt != null)
            {
                FirstPageReady(); // its page is already loaded
                AdoptTab(adopt);
                return;
            }
            if (restore != null)
            {
                RestoreTabs(restore.Tabs, restore.Active);
                return;
            }
            var list = urls?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList() ?? [];
            if (list.Count == 0)
            {
                OpenStart(focusAddress: false);
                return;
            }
            OpenUrls(list, showLast: showLast);
        }
    }

    // ───────────────────────────── closing ─────────────────────────────

    /// <summary>An extra window was closed: its pages close; if it was the last and the primary is hidden by the cross — exit.</summary>
    private void OnSecondaryClosed()
    {
        if (_closed) return;
        _closed = true;
        All.Remove(this);
        if (_lastActive == this) _lastActive = null;
        if (_lastRegular == this) _lastRegular = null;
        if (_sidebarWindow == this)
        {
            _edge?.ClosePopup();
            _sidebarWindow = null;
        }
        IncognitoSession.CancelDownloadsWithout(SessionSeats);
        // The window must leave the owner on any error: otherwise a password-protected profile would stay decrypted and the incognito session open.
        Steps.Each(ReleasePages, () =>
        {
            if (_seat is not { } seat) return;
            if (_owner?.Other is { } other) other.Leave(seat);
            else IncognitoSession.Leave(seat);
        });
        if (App.IsExiting) return;
        Session.SaveSoon(); // tabs of a closed window are no longer saved
        ExtStateChanged();
        // Extra windows in the tray count as open too: the program stays, "Open" from the tray returns them.
        if (!App.IsSwitching && Primary is { _closedAway: true } p && !p.AppWindow.IsVisible && !_ui.CloseToTray
            && !All.Any(w => !w._isPrimary && (w.AppWindow.IsVisible || w._inTray)))
            App.ExitApp();
    }

    /// <summary>Closes the window pages (tabs and start page) and everything hanging over them.</summary>
    private void ReleasePages()
    {
        // An error in panels does not prevent closing the pages: each holds its owner.
        Steps.Each(
            () => _history?.Hide(),
            HideSuggestions,
            CloseBookmarkPanels,
            () => _downloadsPanel?.Hide(),
            () => _notifyPanel?.Hide(),
            () => _extPanel?.Hide(),
            () => _extPopup?.Close(),
            () => _areaPicker?.Cancel(),
            () => (_side as ISidePanel)?.Close(),
            CloseSiteDataView,
            () => _audioTimer?.Stop(),
            ForgetFrame); // start page measurements for frame tinting stop
        foreach (var tab in _strip.Tabs.ToList())
        {
            try { RemoveTab(tab); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        var home = _home;
        _home = null;
        _homeEngine = 0;
        if (home == null) return;
        _pages.Children.Remove(home);
        try { home.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Closes all extra profile windows (profile change). Tabs are already saved by now. Incognito and other profile windows stay.</summary>
    /// <param name="monitor">Monitor of the window the profile is changed from: the primary window (the only one left) moves there; null — do not move.</param>
    public static void CloseSecondaries(Native.Monitor? monitor = null)
    {
        var wasShown = Regular.Any(w => !w._isPrimary && w.Shown);
        foreach (var w in Regular.Where(w => !w._isPrimary).ToList())
        {
            try { w.Close(); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        // Worked in an extra window while the primary is hidden: after the profile change the browser must not vanish from the screen.
        if (App.IsExiting || Primary is not { } p) return;
        if (monitor == null || Native.MonitorOf(p._hwnd)?.Handle == monitor.Handle)
        {
            if (wasShown && !p.Shown) p.BringToFront();
            return;
        }
        p.CloakUntilDrawn(); // neither the hidden window on the old monitor nor the old view on the new one flashes
        try
        {
            p.LeaveFullScreen();
            if (p._maximizeOnShow) p.MoveToMonitor(monitor); // not shown yet — maximizes right there
            if (!p.Shown) p.BringToFront();
            if (Native.MonitorOf(p._hwnd)?.Handle != monitor.Handle) p.MoveToMonitor(monitor);
        }
        catch (Exception ex) { Journal.Log(ex); }
        p.BringToFront();
        p.RevealWhenDrawn(front: true);
    }

    /// <summary>Monitor of the window the profile is being changed from; null — the profile is opened not from a window (start, engine crash, tray).</summary>
    internal static Native.Monitor? SwitchMonitor { get; set; }

    /// <summary>Monitor of the window in use; null — none on screen.</summary>
    internal static Native.Monitor? FocusedMonitor() => FocusedAny is { Shown: true } w ? Native.MonitorOf(w._hwnd) : null;

    /// <summary>
    /// Returned to a profile that had several windows: the primary goes where it was in it, otherwise it would land on the same monitor as an extra one.
    /// If no window will appear on the monitor the profile was changed from, the primary stays there.
    /// </summary>
    private void ReturnToPlace(List<WindowState> windows)
    {
        if (SwitchMonitor is not { } from || windows.Count < 2 || windows[0].Place is not { } place || !Shown) return;
        var monitors = Native.Monitors();
        Native.Monitor? Of(WindowPlace p) => monitors.FirstOrDefault(m => m.Bounds.Contains(new Native.POINT { X = p.MonitorX, Y = p.MonitorY }));
        if (!windows.Any(w => w is { Minimized: false, InTray: false, Place: { } p } && Of(p)?.Handle == from.Handle)) return;
        if (Of(place) is not { } monitor || monitor.Handle == Native.MonitorOf(_hwnd)?.Handle) return;
        var front = Native.GetForegroundWindow() == _hwnd;
        LeaveFullScreen();
        CloakUntilDrawn(); // on another monitor the window appears already with the new profile
        try
        {
            if (place.Maximized)
            {
                MoveToMonitor(monitor);
                if (_presenter.State != OverlappedPresenterState.Maximized) _presenter.Maximize();
                return;
            }
            _placing = true;
            bool placed;
            try
            {
                if (_presenter.State == OverlappedPresenterState.Maximized) _presenter.Restore();
                placed = PlaceNormal(place);
            }
            finally { _placing = false; }
            if (!placed) MoveToMonitor(monitor);
            RememberPlace();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { RevealWhenDrawn(front); }
    }

    /// <summary>Exit: pages of all windows close the regular way (the engine writes its data), windows close.</summary>
    public static void ShutdownAll()
    {
        TabGhost.Close();
        PageWindow.CloseAll();
        foreach (var w in All.Where(w => !w._isPrimary).ToList())
        {
            try { w.Close(); } // pages are closed by OnSecondaryClosed
            catch (Exception ex) { Journal.Log(ex); }
        }
        Primary?.Shutdown();
    }

    /// <summary>Hides all browser windows (exit with a password-protected profile: windows go at once, the profile is sealed after).</summary>
    public static void HideAll()
    {
        PageWindow.HideAll();
        foreach (var w in All.ToList())
            try { w.AppWindow.Hide(); } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>The program is closing but still syncing: hidden pages must not make sound.</summary>
    public static void MuteAll()
    {
        foreach (var w in All.ToList())
            foreach (var t in w._strip.Tabs)
                try { if (t.View.CoreWebView2 is { } core) core.IsMuted = true; } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Closes tabs another device asked to close; they can be restored as usual — Ctrl+Shift+T.</summary>
    public static void CloseAsked(IReadOnlyList<TabRequest> asked)
    {
        foreach (var w in Regular.Where(w => !w._closed).ToList())
            foreach (var t in w._strip.Tabs.Where(t => t.Context.Other == null && asked.Any(r => r.Id == t.Id && r.Url == t.Url)).ToList())
                w.CloseTab(t);
    }

    // ───────────────────────────── tabs of all windows ─────────────────────────────

    /// <summary>Tabs to save: the primary window's first, then the others' (as in the WPF version); the open tab number is the primary's.</summary>
    private static (List<TabState> Tabs, int Active) CollectAllTabs()
    {
        var states = new List<TabState>();
        var active = -1;
        foreach (var w in Regular.OrderBy(w => w._isPrimary ? 0 : 1))
        {
            if (w._closed) continue;
            // The "Settings" tab also returns after restart (as in the WPF version) — one, from the primary window.
            foreach (var t in w._strip.Tabs.Where(t => IsSaved(t) || (t.IsSettings && w._isPrimary)))
            {
                if (w._isPrimary && t == w._active) active = states.Count;
                states.Add(new TabState { Id = t.Id, Url = t.Url, Title = t.Title });
            }
        }
        return (states, active);
    }

    /// <summary>Windows to save: where they are and their own tabs in order; the first is the primary.</summary>
    private static List<WindowState> CollectWindows()
    {
        var states = new List<WindowState>();
        foreach (var w in Regular.Where(w => !w._closed).OrderBy(w => w._isPrimary ? 0 : 1))
        {
            var state = new WindowState { InTray = w._inTray, Front = w == _lastRegular };
            try
            {
                w.RememberPlace();
                state.Minimized = w._presenter.State == OverlappedPresenterState.Minimized;
            }
            catch (Exception ex) { Journal.Log(ex); } // the window is already closing — the last known place stays
            state.Place = w._isPrimary ? Session.Config.MainWindow : w._place;
            foreach (var t in w._strip.Tabs.Where(t => IsSaved(t) || t.IsSettings || t.Context.Other is { } o && OtherProfileTabs.CanRemember(o.Profile) && IsSaved(t.Url)))
            {
                if (t == w._active) state.Active = state.Tabs.Count;
                state.Tabs.Add(t is { IsSettings: false, Context.Other: { } other }
                    ? OtherProfileTabs.Save(other.Profile.Id, t.Id, t.Url, t.Title, t.Reaction) // even when its data is released: the profile is being switched to it
                    : new TabState { Id = t.Id, Url = t.Url, Title = t.Title, Reaction = t.Reaction });
            }
            states.Add(state);
        }
        Session.Config.SeveralWindows = states.Count > 1;
        Session.Config.MainWindowAway = states.Count > 1 && Primary is { _closedAway: true };
        return states;
    }

    /// <summary>
    /// Restores extra windows of the open profile — where they were, with their tabs (after restart, profile change, engine crash).
    /// On start in tray they wait in the tray too and appear together with the primary one.
    /// </summary>
    public static void RestoreWindows()
    {
        // Last — windows of this profile that were open next to the previous one: one of them was just in use.
        var saved = _windowsToRestore.Concat(Handover.Take(Session.Profile?.Id)).ToList();
        _windowsToRestore = new();
        DropHandover();
        MainWindow? front = null;
        foreach (var state in saved)
        {
            try
            {
                var hidden = _launchReady ? state.InTray && RegularHidden : StartsInTray;
                var w = new MainWindow(Session.Ui, primary: false);
                w.Reopen(state, hidden);
                if (state.Front && w.Shown) front = w;
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
        if (saved.Count == 0) return;
        // On top of the others — the window used last.
        front ??= Primary is { Shown: true } p ? p : null;
        if (front == null) return;
        front.Activate();
        front._frontOnReveal = true;
        Native.SetForegroundWindow(front._hwnd);
    }

    private void Reopen(WindowState state, bool hidden)
    {
        _place = state.Place;
        var max = true;
        _placing = true;
        try
        {
            if (state.Place is { } place)
            {
                max = !PlaceNormal(place);
                if (max)
                {
                    var center = new Native.POINT { X = place.MonitorX, Y = place.MonitorY };
                    var monitors = Native.Monitors();
                    // That monitor is gone — the primary one.
                    if ((monitors.FirstOrDefault(m => m.Bounds.Contains(center)) ?? monitors.FirstOrDefault(m => m.IsPrimary)) is { } monitor) CenterOn(monitor);
                    max = place.Maximized;
                }
            }
        }
        finally { _placing = false; }
        if (hidden)
        {
            _inTray = true;
            _maximizeOnShow = max;
            ActivateHidden();
        }
        else if (state.Minimized)
        {
            Native.Cloak(_hwnd, true); // do not flash on screen on the way to the taskbar
            Activate();
            if (max) _presenter.Maximize();
            _presenter.Minimize();
            Native.Cloak(_hwnd, false);
        }
        else
        {
            CloakUntilDrawn();
            if (max) _presenter.Maximize();
            Activate();
        }
        StartSecondary(null, restore: state);
        RevealWhenDrawn();
    }

    // ───────────────────────────── moving tabs between windows (stage 10) ─────────────────────────────

    /// <summary>Window where the tab is now (it may have been moved from this one); a null tab (start page) — this window.</summary>
    private MainWindow Host(BrowserTab? tab) => tab?.Owner is { _closed: false } o ? o : this;

    /// <summary>"Settings" is not an engine page, it is not moved.</summary>
    private static bool CanMove(BrowserTab tab) => !tab.IsSettings && !tab.Removed;

    /// <summary>
    /// The only tab of an extra window has nowhere to go "into a new window": the window is already alone with it. An incognito tab from a regular window
    /// does: the new window is an incognito window.
    /// </summary>
    private bool IsLoneTab(BrowserTab tab) => !_isPrimary && _strip.Tabs.Count == 1 && _strip.Tabs[0] == tab && tab.Context.IsIncognito == IsIncognito;

    /// <summary>The last tab was taken from an extra window — it closes.</summary>
    private void CloseIfEmpty()
    {
        if (!_isPrimary && _strip.Tabs.Count == 0) DispatcherQueue.TryEnqueue(() => { if (!_closed && _strip.Tabs.Count == 0) Close(); });
    }

    /// <summary>A tab leaves this window for another: the page is not closed, handlers move to the new window (<see cref="Host"/>).</summary>
    private void DetachTab(BrowserTab tab)
    {
        if (tab == _active) LeavePageFullScreen();
        tab.Settling = true;
        tab.SettleVersion++;
        ActivateInsteadOf(tab, leaving: true);
        _retryTabs.Remove(tab);
        if (_backgroundTail == tab) _backgroundTail = null;
        _strip.Detach(tab);
        PageGlass.Leave(tab.View);
        _pages.Children.Remove(tab.View);
        tab.IsActive = false;
        UpdateAutoReloadLabel();
    }

    /// <summary>A tab moves into this window (from another) and opens; <paramref name="index"/> &lt; 0 — to the end of the strip.</summary>
    private void AdoptTab(BrowserTab tab, int index = -1)
    {
        tab.Owner = this;
        // In a regular window an incognito tab holds the session itself, in an incognito window the window does; the old window still holds its own.
        if (tab.Context.IsIncognito && !IsIncognito) IncognitoSession.Enter(tab);
        else IncognitoSession.Leave(tab);
        tab.IsActive = false;
        tab.NewCell();
        tab.View.Visibility = Visibility.Collapsed;
        _pages.Children.Add(tab.View);
        PageHost.MoveTo(tab.View, _hwnd); // before focus: otherwise a click on the page would raise the old window
        _strip.Add(tab, index < 0 ? _strip.Tabs.Count : Math.Min(index, _strip.Tabs.Count));
        if (tab.AutoReloadSeconds > 0)
        {
            _autoReloadTimer ??= CreateAutoReloadTimer();
            if (!_autoReloadTimer.IsRunning) _autoReloadTimer.Start();
        }
        tab.Settling = true;
        Activate(tab);
        _ = SettleAsync(tab);
        UpdateAudio(tab);
        ExtStateChanged();
        Session.SaveSoon();
    }

    /// <summary>
    /// Shows a moved page not at once but once the engine has had time to hide it. WinUI's WebView2 passes "hide" to the engine with a 200 ms
    /// delay; a page shown in the new window earlier was never hidden for the engine — it did not render it in the new place, and the window
    /// stayed black until tabs were switched (docs/ARCHITECTURE.md, item 49).
    /// </summary>
    private async Task SettleAsync(BrowserTab tab)
    {
        var version = ++tab.SettleVersion;
        try
        {
            await Task.Delay(260);
            for (var i = 0; i < 40 && !tab.View.IsLoaded; i++) await Task.Delay(50); // the new window is still opening
            if (version != tab.SettleVersion || tab.Removed) return; // moved again meanwhile
            tab.Settling = false;
            var w = Host(tab);
            if (w._closed || w._active != tab) return;
            tab.View.Visibility = Visibility.Visible;
            w.FocusAttachedPage(tab.View);
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { if (version == tab.SettleVersion) tab.Settling = false; }
    }

    /// <summary>Moves a tab to window <paramref name="to"/> and shows it.</summary>
    private void MoveTabTo(BrowserTab tab, MainWindow to, int index = -1)
    {
        DetachTab(tab);
        to.AdoptTab(tab, index);
        to.BringToFront();
    }

    /// <summary>Whether this tab may go into this window (<see cref="TabMoves"/>).</summary>
    private bool Accepts(BrowserTab tab) => IsRegular
        || TabMoves.CanJoin(tab.Context.Kind, tab.Context.Profile?.Id, WindowContext.Kind, WindowContext.Profile?.Id) && tab.Context == WindowContext;

    /// <summary>
    /// Over whose tab strip the screen point is (a tab is dragged there); null — none. Windows may overlap — the top one is taken:
    /// it may not accept the tab (<see cref="Accepts"/>).
    /// </summary>
    private MainWindow? DropTarget(Native.POINT p)
    {
        var under = new List<MainWindow>();
        foreach (var w in All)
        {
            if (w == this || !w.Shown || w._inTray || w._strip.XamlRoot == null) continue;
            var r = Native.ElementRect(w._strip, w._hwnd);
            if (p.X >= r.Left - 10 && p.X < r.Right + 10 && p.Y >= r.Top - 10 && p.Y < r.Bottom + 10) under.Add(w);
        }
        if (under.Count < 2) return under.FirstOrDefault();
        var top = Native.Highest(under.Select(w => w._hwnd).ToList());
        return under.FirstOrDefault(w => w._hwnd == top) ?? under[0];
    }

    /// <summary>A tab is dragged outside the strip: its copy follows the cursor with a caption of what release will do.</summary>
    private void OnTabDraggedOutside(BrowserTab tab)
    {
        if (!CanMove(tab)) return;
        var hint = DropTarget(Native.Cursor()) is { } target
            ? target.Accepts(tab) ? L.T("tabs.drop_to_window")
                : target.IsOther ? L.T("tabs.drop_to_profile_denied", ("name", target.WindowContext.Name)) : L.T("tabs.drop_to_incognito_denied")
            : IsLoneTab(tab) ? null : tab.Context.IsIncognito && !IsIncognito ? L.T("common.open_in_incognito_window") : L.T("tabs.open_in_new_window");
        TabGhost.Show(tab, _strip.TabWidth, _strip.DragGrab, hint, Math.Clamp(_ui.TabTextSize, 9, 18),
            _strip.SpecialOwner(tab), _ui.SpecialTabs ?? SpecialTabStyle.Outline);
    }

    /// <summary>
    /// A tab was released outside the strip (like DropTabOutside of the WPF version): over another window's strip — it moves there
    /// (an extra window left without tabs closes), otherwise it opens as a new window where released. Incognito windows and another
    /// profile's windows do not accept a foreign tab — it stays in place. A dragged-out incognito tab is always an incognito window, and from another
    /// profile's window — one more window of it.
    /// </summary>
    private void OnTabDroppedOutside(BrowserTab tab)
    {
        TabGhost.Hide();
        if (!CanMove(tab) || !_strip.Tabs.Contains(tab)) return;
        var p = Native.Cursor();
        if (DropTarget(p) is { } target)
        {
            if (!target.Accepts(tab)) return;
            MoveTabTo(tab, target, target._strip.IndexAt(p, target._hwnd));
            CloseIfEmpty();
            return;
        }
        if (IsLoneTab(tab)) return;
        DetachTab(tab);
        if (OpenWindow(this, adopt: tab, at: p, incognito: tab.Context.IsIncognito, profile: SameOwner) == null) AdoptTab(tab); // the window did not open — the tab stays here
        else CloseIfEmpty();
    }

    /// <summary>
    /// "Move to another monitor" in the tab menu: into a browser window already open there or a new maximized one.
    /// Was the only one — the start page stays here, the window is not closed (as in the WPF version).
    /// </summary>
    private void MoveTabToOtherMonitor(BrowserTab tab)
    {
        if (!CanMove(tab) || !_strip.Tabs.Contains(tab) || NextMonitor() is not { } m) return;
        // An incognito or other profile tab is better in its own window, but a regular one will do.
        var there = All.Where(w => w != this && w.Accepts(tab) && w.Shown && !w._inTray && Native.MonitorOf(w._hwnd)?.Handle == m.Handle)
            .OrderByDescending(w => w.WindowContext == tab.Context).FirstOrDefault();
        if (there != null)
        {
            MoveTabTo(tab, there);
            return;
        }
        DetachTab(tab);
        if (OpenWindow(this, monitor: m, adopt: tab, maximized: true, incognito: tab.Context.IsIncognito, profile: SameOwner) == null) AdoptTab(tab);
    }
}
