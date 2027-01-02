using System.Numerics;
using Microsoft.UI.Dispatching;

namespace MyBrowser.Next;

/// <summary>
/// Edge panel and app popup: when the panel slides out and hides, what opens on click
/// and where the popup is placed (behavior like EdgeController in the WPF version).
/// </summary>
/// <summary>Which panel the popup was opened from: origin, monitor, panel rectangle on screen and its edge.</summary>
public sealed record PopupAnchor(PopupSource Source, Native.Monitor Monitor, Native.RECT Rect, EdgeSide Side);

/// <summary>The "⋯" button of the sidebar: where it is on screen, which apps are behind it, how they look and which window it is in.</summary>
public sealed record MoreAnchor(Native.RECT Rect, IReadOnlyList<Site> Extras, TileLook Look, nint Hwnd);

/// <summary>What is under the cursor while files are dragged over a panel: an app (delay: open it) or "⋯".</summary>
public sealed record DragTarget(object Key, Action Open, Action<bool>? Highlight = null, TimeSpan? Delay = null);

public sealed class EdgeController : IDisposable
{
    private static readonly TimeSpan DragOpenDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DragOpenAliveDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FlyoutLeaveDelay = TimeSpan.FromMilliseconds(350);

    private static readonly TimeSpan LeaveDelay = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan SharedEdgeExtra = TimeSpan.FromMilliseconds(230);
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(2);
    /// <summary>How far the popup slides out on animation (as in the WPF version).</summary>
    private const double SlideDistance = 70;

    private readonly UiSettings _s;
    private IReadOnlyList<Site> _sites = [];
    /// <summary>
    /// Edge panel: its own copy on every suitable monitor (a window does not move between monitors, they have
    /// different scales), only one can be open. <see cref="_panel"/> is the "current" one: the open one or the one on the cursor's monitor.
    /// </summary>
    private readonly List<EdgePanelWindow> _panels = new();
    private volatile EdgePanelWindow[] _panelsView = [];
    private EdgePanelWindow _panel = null!;
    private readonly AppPopupWindow _popup = new();
    /// <summary>Windows of other programs that opened on top of the popup.</summary>
    private readonly PopupGuests _guests;
    private readonly DispatcherQueueTimer _timer;
    private readonly Native.MouseWatcher _mouse;
    private readonly Action<string> _openInBrowser;
    private readonly Action _showBrowser;

    private List<Native.Monitor> _monitors = new();
    private DateTime _monitorsAt;
    private DateTime? _hoverSince, _leftSince;
    private PopupAnchor? _anchor;
    private readonly ExtraFlyout _extra = new();
    private PopupSource? _extraSource;
    private DateTime? _extraOutSince;
    private DragTarget? _dragTarget;
    private DateTime _dragSince;
    private bool _dragFired, _dragActive;
    /// <summary>Apps in separate windows (the "Separate window" layout).</summary>
    private readonly Dictionary<Site, SiteWindow> _windows = new();

    /// <summary>Sidebar of the main window (null: window not visible): its place matters for the popup and "outside" clicks.</summary>
    public Func<PopupAnchor?>? SidebarAnchor { get; set; }
    /// <summary>The sidebar's "⋯" (null: there is none or the window is not visible).</summary>
    public Func<MoreAnchor?>? SidebarMore { get; set; }
    /// <summary>What on the sidebar is under the cursor while files are dragged over it.</summary>
    public Func<Native.POINT, DragTarget?>? SidebarDragTarget { get; set; }

    public EdgeController(UiSettings settings, Action<string> openInBrowser, Action showBrowser)
    {
        _s = settings;
        _openInBrowser = openInBrowser;
        _showBrowser = showBrowser;

        _panel = NewPanel();
        // The panel is above the popup, as on opening: first the popup goes under the foreign window, then the panel between them.
        _guests = new PopupGuests(_popup.Hwnd, window =>
        {
            Native.PlaceUnder(_popup.Hwnd, window);
            _panel.PlaceUnder(window);
        }, () =>
        {
            Native.RaiseTopmost(_popup.Hwnd);
            _panel.BringToTop();
        });

        _extra.SiteClicked += site =>
        {
            var source = _extraSource;
            CloseFlyout();
            if (source != null) OpenFrom(site, source.Value);
        };
        // An app was added, removed or moved behind "⋯": the panel is rebuilt.
        // Like on a settings change, in place: an open panel does not disappear (for example after "Additional" from its own menu).
        Apps.Changed += () =>
        {
            CloseFlyout();
            Redraw(preview: false);
        };

        _popup.ApplySettings(settings);
        _popup.CloseClicked += () =>
        {
            if (_popup.Site is not { } site) return;
            var fromEdge = _anchor?.Source == PopupSource.Edge;
            HidePopup();
            // Closed by the cross: the page is unloaded unless the app is told to stay in memory.
            if (!site.KeepAlive) site.Unload();
            // The edge panel slides away at once together with the popup (as in the WPF version) instead of waiting for the cursor to leave.
            if (fromEdge && _panel.IsOpen && !_panel.MenuOpen)
            {
                CloseFlyout();
                _panel.Retract();
                _leftSince = null;
            }
        };
        _popup.ReloadClicked += () => _popup.Site?.View?.Reload();
        _popup.ExpandClicked += () =>
        {
            if (_popup.Site is not { } site) return;
            var url = site.View?.Source?.ToString() is { Length: > 0 } u && u != "about:blank" ? u : site.StartUrl;
            HidePopup();
            _panel.Retract();
            _openInBrowser(url);
            LeaveForBrowser(site);
        };
        _popup.LayoutChosen += layout =>
        {
            if (_popup.Site is not { } site) return;
            if (_anchor is not { } a) return;
            site.SetPlace(a.Source, new PopupPlace { Layout = layout });
            // "Separate window": the popup hides, the app opens in its own window on the taskbar.
            if (layout == PopupLayout.Fullscreen) OpenWindow(site, a);
            else PlacePopup(site, a);
        };
        _popup.PlaceChangedByUser += SavePlace;

        RefreshMonitors();
        // A monitor was connected or disconnected, resolution, scale or taskbar changed: monitors are reread at once
        // (not after 2 s) and once more a bit later: Windows reports the change before it has finished computing work areas.
        _ = SystemWindow.Handle; // a hidden window receives these Windows messages: create it if not yet there
        SystemWindow.DisplayChanged += () =>
        {
            _monitorsAt = DateTime.MinValue;
            _ = Task.Delay(700).ContinueWith(_ => UiThread.Post(() => _monitorsAt = DateTime.MinValue));
        };
        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(30);
        _timer.Tick += (_, _) =>
        {
            _far = false;
            Tick();
            // The cursor is far from the edge and nothing is open: poll less often (100 ms, as in the WPF version; 250 in the power saving mode), near the edge 30 ms.
            var every = TimeSpan.FromMilliseconds(!_far ? 30 : EcoMode.IsOn ? 250 : 100);
            if (_timer.Interval != every) _timer.Interval = every;
        };
        _timer.Start();

        // Windows let the mouse through everywhere except the panel and popup: shadow and transparent margins do not block clicking what is under them.
        _mouse = new Native.MouseWatcher(p =>
        {
            foreach (var pn in _panelsView) pn.SetInteractive(pn.HitTest(p));
            _popup.SetInteractive(_popup.HitTest(p));
            _extra.SetInteractive(_extra.HitTest(p));
        }, OnGlobalClick);
    }

    /// <summary>Apps of the open profile; app pages of the previous profile are closed.</summary>
    public void SetSites(IReadOnlyList<Site> sites)
    {
        HidePopup();
        foreach (var site in _windows.Keys.ToList()) CloseWindow(site);
        foreach (var old in _sites) old.Unload();
        _sites = sites;
        // The number of icons changed, and with it the panel size: hide it, it comes back at the edge with the new size.
        ReconfigurePanels();
        _sitesSetAt = Environment.TickCount64;
    }

    private long _sitesSetAt;

    /// <summary>
    /// "Load at once" app pages go into the hidden popup when the open page is already shown. Not earlier than 1.5 s after
    /// <see cref="SetSites"/>: while the window is just being created, adding a page to the hidden popup fails (0x800F1000 in the log).
    /// </summary>
    public async Task PreloadSitesAsync()
    {
        var sites = _sites;
        var preload = sites.Where(x => x.Preload && !x.IsAlive).ToList();
        if (preload.Count == 0) return;
        if (1500 - (Environment.TickCount64 - _sitesSetAt) is > 0 and var wait) await Task.Delay((int)wait);
        if (_sites != sites || App.IsExiting) return;
        foreach (var site in preload)
            try { _popup.Preload(site); } catch (Exception ex) { Journal.Log(ex); }
        OpenTrace.Step($"\"load at once\" apps: {preload.Count}");
    }

    /// <summary>
    /// Dragging the panel by the handle. Snapping to the edge center and corners within this many pixels (at 100% scale);
    /// the edge changes only when another one is closer to the cursor by at least SideHysteresis, so the panel does not jitter at a corner.
    /// </summary>
    private const double SnapDistance = 24, SideHysteresis = 30;
    private bool _moving;
    /// <summary>Where the panel was grabbed: fraction of the length from the start (top or left).</summary>
    private double _grabAt;

    /// <summary>The panel is active: "always" or "when the browser is in the tray" and no browser window is visible (WPF: _isInTray).</summary>
    private bool Enabled => _s.EdgeMode switch
    {
        EdgeMode.Off => false,
        EdgeMode.OnlyInTray => MainWindow.AllHidden,
        _ => true,
    };

    /// <summary>Panels stand at the edges: active, or shown for a couple of seconds after a settings change (preview, also in "in tray" mode).</summary>
    private bool Shown => Enabled || _s.EdgeMode != EdgeMode.Off && DateTime.UtcNow < _previewUntil;

    private DateTime _previewUntil;
    /// <summary>When to remove a slid-in panel after it is turned off.</summary>
    private DateTime _hideAt;

    private EdgePanelWindow NewPanel()
    {
        var w = new EdgePanelWindow();
        w.Configure(_s, _sites);
        w.SiteClicked += site =>
        {
            if (EdgeAnchor() is { } a) Open(site, a);
        };
        w.OpenClicked += () =>
        {
            HidePopup();
            _panel.Retract();
            _showBrowser();
        };
        w.MoveStarted += BeginMove;
        w.MoveDragged += MoveTo;
        w.MoveEnded += EndMove;
        _panels.Add(w);
        _panelsView = _panels.ToArray();
        return w;
    }

    /// <summary>The panel on this monitor (null: none there, the monitor does not fit or something is full screen on it).</summary>
    private EdgePanelWindow? PanelOn(Native.Monitor m) => _panels.FirstOrDefault(x => x.Monitor?.Handle == m.Handle);

    /// <summary>Puts its own panel at the monitor edge if there is none yet (takes a free one or makes a new one).</summary>
    private EdgePanelWindow EnsurePanel(Native.Monitor m)
    {
        if (PanelOn(m) is { } have)
        {
            if (have.Stale && !have.IsOpen) have.Configure(_s, _sites);
            return have;
        }
        var w = _panels.FirstOrDefault(x => x.Monitor == null && x != _swapTo) ?? NewPanel();
        // While the panel was hidden it could have been dragged to another edge (MoveTo rebuilds only visible ones): with the old
        // layout it would come out clipped and without icons.
        if (w.Stale) w.Configure(_s, _sites);
        w.Park(m);
        return w;
    }

    /// <summary>Apps or settings changed: all panels hide and reconfigure, then stand at the edges again.</summary>
    private void ReconfigurePanels()
    {
        _swapTo = null;
        foreach (var w in _panels)
        {
            if (w.IsVisible) w.HideNow();
            w.Configure(_s, _sites);
        }
        if (Shown) SyncPanels();
    }

    /// <summary>One panel per suitable monitor; extra ones (monitor disconnected, settings narrowed) are hidden.</summary>
    private void SyncPanels()
    {
        foreach (var w in _panels)
        {
            if (w.Monitor is not { } cur) continue;
            var fresh = _monitors.FirstOrDefault(x => x.Handle == cur.Handle);
            if (!Shown || fresh == null || !Eligible(fresh)) w.HideNow();
            else if (!w.IsOpen || fresh != cur) w.Park(fresh); // the monitor's size or scale changed: the open one also stands anew
        }
        if (!Shown) return;
        foreach (var m in _monitors.Where(Eligible))
            if (!Native.FullscreenOn(m)) EnsurePanel(m);
    }

    /// <summary>The panel was dragged to another edge or place: the open settings page shows the new values.</summary>
    public event Action<EdgeSide, double>? PlacementChanged;

    /// <summary>
    /// Panel settings changed (the shared <c>_s</c> object is already updated): the panel and popup are reconfigured.
    /// <paramref name="preview"/>: show the panel at the edge for a couple of seconds, so it is visible what changed.
    /// </summary>
    public void ApplySettings(bool preview)
    {
        CloseFlyout();
        _popup.ApplySettings(_s);
        Redraw(preview);
    }

    /// <summary>Panels are redrawn for current settings and apps without disappearing from the screen.</summary>
    private void Redraw(bool preview)
    {
        // Preview goes before SyncPanels: in "when the browser is in the tray" mode the panel is visible with the browser open too.
        if (preview && _s.EdgeMode != EdgeMode.Off) _previewUntil = DateTime.UtcNow.AddSeconds(2.5);
        RefreshMonitors();
        if (!Shown)
        {
            // Turned off: the open panel slides away smoothly (Tick), the rest are reconfigured hidden.
            foreach (var w in _panels) if (!w.IsOpen) { if (w.IsVisible) w.HideNow(); w.Configure(_s, _sites); }
            return;
        }
        Native.Monitor Fresh(Native.Monitor x) => _monitors.FirstOrDefault(y => y.Handle == x.Handle) ?? x;

        // Which panel will be open: for preview, the one on the cursor's monitor (as in the WPF version), otherwise the already open one.
        Native.Monitor? open = null;
        if (preview)
        {
            var p = Native.Cursor();
            open = _monitors.FirstOrDefault(x => x.Bounds.Contains(p) && Eligible(x))
                   ?? (_panel.Monitor is { } cur && Eligible(cur) ? Fresh(cur) : null)
                   ?? _monitors.FirstOrDefault(m => m.IsPrimary && Eligible(m)) ?? _monitors.FirstOrDefault(Eligible);
        }
        else if (_panel.IsOpen && _panel.Monitor is { } cur) open = Fresh(cur);
        if (open != null && Native.FullscreenOn(open)) open = null;

        // Panels are redrawn in place rather than hidden and slid out again (as in the WPF version): the open one via a spare window
        // that replaces it once drawn (as when moving to another edge), closed ones invisibly in their frame.
        if (open != null && PanelOn(open) is { } shown && shown != _panel) _panel = shown;
        foreach (var w in _panels)
        {
            if (w == _swapTo || open != null && w == _panel && w.Monitor?.Handle == open.Handle) continue;
            if (w.Monitor is { } wm) _ = w.RelayoutHidden(_s, _sites, Fresh(wm), open: false);
            else w.Configure(_s, _sites);
        }
        if (open == null) return;
        if (_panel.Monitor?.Handle != open.Handle) _panel = EnsurePanel(open);
        SwapPanel(open);
    }

    private bool Eligible(Native.Monitor m) => _s.EdgeMonitors switch
    {
        EdgeMonitors.PrimaryOnly => m.IsPrimary,
        EdgeMonitors.AllExceptPrimary => !m.IsPrimary,
        _ => true,
    };

    private void RefreshMonitors()
    {
        _monitors = Native.Monitors();
        _monitorsAt = DateTime.UtcNow;
        SyncPanels();
        if (!_panel.IsVisible && _panels.FirstOrDefault(x => x.IsVisible) is { } any) _panel = any;
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        // The panel is dragged by the handle: it is open and stands where it is led.
        if (_moving)
        {
            _hoverSince = _leftSince = null;
            return;
        }

        // Files are being dragged: over an app icon a tooltip "Open in …", a delay opens its popup.
        // A started drag goes on while the button is held: the opened popup becomes the active window, and over the panel
        // the cursor is the usual "cannot drop" one, by which the drag can no longer be recognized.
        // A picture from a page is dragged by the program itself: that is known for sure, such a transfer cannot be recognized by the cursor.
        var dragging = Native.DragInProgress() || ((_dragActive || ImageDrag.Active) && Native.MouseButtonDown());
        _dragActive = dragging;
        if (dragging)
        {
            DragTick(now, Native.Cursor());
        }
        else if (_dragTarget != null) EndDrag();
        FlyoutTick(now, Native.Cursor(), dragging);
        if (!Shown)
        {
            // Turned off, or the browser window left the tray ("when the browser is in the tray"): the panel's popup closes, panels are removed.
            if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) HidePopup();
            // An open panel first slides away smoothly, then the window is removed completely (as in the WPF version).
            foreach (var w in _panels)
            {
                if (w.IsOpen) { w.Retract(); _hideAt = now + TimeSpan.FromMilliseconds(_s.AnimationMs + 200); }
                else if (w.IsVisible && now >= _hideAt) w.HideNow();
            }
            return;
        }
        if (now - _monitorsAt >= RefreshEvery) RefreshMonitors();

        // While a popup from this panel is open, the panel stays open next to it.
        if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) { _hoverSince = _leftSince = null; return; }

        var p = Native.Cursor();
        if (_panel.IsOpen)
        {
            var scale = _panel.Monitor?.Scale ?? 1;
            if (_panel.ScreenRect.Inflate((int)(10 * scale)).Contains(p) || _panel.MenuOpen || (_extraSource == PopupSource.Edge && _extra.HitTest(p)) || now < _previewUntil)
                _leftSince = null;
            else if ((_leftSince ??= now) <= now - LeaveDelay)
            {
                CloseFlyout();
                _panel.Retract();
                _leftSince = null;
            }
            return;
        }

        // Each suitable monitor has its own closed panel at the edge; the "current" one is where the cursor is.
        var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(p));
        if (m == null || !Eligible(m)) return;
        var target = m;

        // A game, video or presentation in full screen: no panel on this monitor at all until the window leaves.
        if (Native.FullscreenOn(target))
        {
            if (PanelOn(target) is { } hidden) hidden.HideNow();
            _hoverSince = null;
            return;
        }
        var here = EnsurePanel(target);
        if (here != _panel)
        {
            _panel = here;
            _hoverSince = null;
        }

        var host = _panel.Monitor;
        if (host == null || m?.Handle != host.Handle || (Native.MouseButtonDown() && !dragging) || !InTriggerZone(host, p))
        {
            _hoverSince = null;
            _far = !dragging && _extraSource == null && host != null && FarFromEdge(host, p);
            return;
        }

        // If there is another monitor past the edge, the cursor crosses the edge on the way there: wait until it lingers.
        var hover = TimeSpan.FromMilliseconds(Math.Clamp(_s.HoverDelayMs, 0, 1000));
        var delay = AtScreenEdge(host, p) && HasNeighbour(host, p) ? hover + SharedEdgeExtra : hover;
        if ((_hoverSince ??= now) > now - delay) return;
        _hoverSince = null;
        _panel.Expand();
    }

    /// <summary>The cursor is 150 px (at 100 %) beyond the trigger zone: polling can be less frequent.</summary>
    private bool _far;
    private bool FarFromEdge(Native.Monitor m, Native.POINT p)
    {
        var reach = (Math.Clamp(_s.TriggerDistance, 0, 400) + 150) * m.Scale;
        return _s.EdgeSide switch
        {
            EdgeSide.Left => p.X - m.Bounds.Left > reach,
            EdgeSide.Right => m.Bounds.Right - 1 - p.X > reach,
            EdgeSide.Top => p.Y - m.Bounds.Top > reach,
            _ => m.Bounds.Bottom - 1 - p.Y > reach,
        };
    }

    private bool InTriggerZone(Native.Monitor m, Native.POINT p)
    {
        var r = _panel.ScreenRect;
        var reach = (int)Math.Round(Math.Clamp(_s.TriggerDistance, 0, 400) * m.Scale);
        return _s.EdgeSide switch
        {
            EdgeSide.Left => p.Y >= r.Top && p.Y < r.Bottom && p.X - m.Bounds.Left <= reach,
            EdgeSide.Right => p.Y >= r.Top && p.Y < r.Bottom && m.Bounds.Right - 1 - p.X <= reach,
            EdgeSide.Top => p.X >= r.Left && p.X < r.Right && p.Y - m.Bounds.Top <= reach,
            _ => p.X >= r.Left && p.X < r.Right && m.Bounds.Bottom - 1 - p.Y <= reach,
        };
    }

    private bool AtScreenEdge(Native.Monitor m, Native.POINT p) => _s.EdgeSide switch
    {
        EdgeSide.Left => p.X <= m.Bounds.Left,
        EdgeSide.Right => p.X >= m.Bounds.Right - 1,
        EdgeSide.Top => p.Y <= m.Bounds.Top,
        _ => p.Y >= m.Bounds.Bottom - 1,
    };

    private bool HasNeighbour(Native.Monitor m, Native.POINT p)
    {
        var probe = _s.EdgeSide switch
        {
            EdgeSide.Left => new Native.POINT { X = m.Bounds.Left - 1, Y = p.Y },
            EdgeSide.Right => new Native.POINT { X = m.Bounds.Right, Y = p.Y },
            EdgeSide.Top => new Native.POINT { X = p.X, Y = m.Bounds.Top - 1 },
            _ => new Native.POINT { X = p.X, Y = m.Bounds.Bottom },
        };
        return _monitors.Any(x => x.Handle != m.Handle && x.Bounds.Contains(probe));
    }

    // ───────────────────────────── app popup ─────────────────────────────

    private PopupAnchor? EdgeAnchor() =>
        _panel.Monitor is { } m ? new PopupAnchor(PopupSource.Edge, m, _panel.ScreenRect, _s.EdgeSide) : null;

    /// <summary>A click on an app on the main window's sidebar.</summary>
    public void OpenFromSidebar(Site site)
    {
        if (SidebarAnchor?.Invoke() is { } a) Open(site, a);
    }

    /// <summary>
    /// Open an app from anywhere (by notification): from the sidebar if the browser window is on screen,
    /// otherwise from the edge panel, and if it is off, in the browser itself.
    /// </summary>
    public void OpenAnywhere(Site site, bool browserOnScreen)
    {
        if (browserOnScreen && SidebarAnchor?.Invoke() is { } side)
        {
            Open(site, side);
            return;
        }
        if (Enabled)
        {
            RefreshMonitors();
            var p = Native.Cursor();
            var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(p) && Eligible(x)) ?? _monitors.FirstOrDefault(Eligible);
            if (m != null)
            {
                _panel = EnsurePanel(m);
                _panel.Expand();
                Open(site, EdgeAnchor()!);
                return;
            }
        }
        _openInBrowser(site.StartUrl);
    }

    /// <summary>A click on an app: open it; if already open from this panel, hide the popup.</summary>
    private void Open(Site site, PopupAnchor anchor)
    {
        if (site.PlaceFor(anchor.Source)?.Layout == PopupLayout.Fullscreen)
        {
            OpenWindow(site, anchor);
            return;
        }
        if (_popup.Site == site && _anchor?.Source == anchor.Source)
        {
            HidePopup();
            return;
        }
        // Opened from another panel: the edge panel hides.
        if (anchor.Source == PopupSource.Sidebar && _panel.IsOpen) _panel.Retract();
        _anchor = anchor;
        // The app was open in a separate window: the page returns to the popup.
        CloseWindow(site);
        // Each app has its own place: on switching, the popup moves to the new app's place.
        PlacePopup(site, anchor);
        _popup.Animated = _s.PopupAnimation;
        if (!_popup.IsOpen) _guests.Start();
        _popup.Show(site, SlideVector(anchor, +1, site));
        FileDropHint.Raise();
        if (anchor.Source == PopupSource.Edge)
        {
            _panel.BringToTop();
            _panel.ExcludeShadow(_popup.PopupRect, AppPopupWindow.Radius);
        }
    }

    // ───────────────────────────── the "⋯" list ─────────────────────────────

    /// <summary>The "⋯" button of the panel the list was opened from, on screen (null: it is gone).</summary>
    private Native.RECT? FlyoutAnchor() => _extraSource == PopupSource.Edge
        ? (_panel.IsOpen ? _panel.MoreRect : null)
        : SidebarMore?.Invoke()?.Rect;

    /// <summary>The list opens when the cursor is over the "⋯" button and closes when it has left both the button and the list.</summary>
    private void FlyoutTick(DateTime now, Native.POINT p, bool dragging)
    {
        if (_extra.IsOpen)
        {
            if (FlyoutAnchor() is not { } anchor) { CloseFlyout(); return; }
            var scale = _panel.Monitor?.Scale ?? 1;
            var over = AppMenu.IsOpen || anchor.Inflate(2).Contains(p) || _extra.CardRect.Inflate((int)(4 * scale)).Contains(p);
            if (over) _extraOutSince = null;
            else if ((_extraOutSince ??= now) < now - FlyoutLeaveDelay) CloseFlyout();
            return;
        }
        if (dragging) return; // while dragging files the list is opened by DragTick (after a delay)
        if (_panel.MoreAt(p)) OpenFlyout(PopupSource.Edge);
        else if (SidebarMore?.Invoke() is { } sm && sm.Rect.Contains(p) && Native.BelongsTo(Native.RootWindowAt(p), sm.Hwnd))
            OpenFlyout(PopupSource.Sidebar);
    }

    /// <summary>Open the "⋯" list (files are dragged over the sidebar button and lingered).</summary>
    public void OpenExtraFlyout(PopupSource source) => OpenFlyout(source);

    private void OpenFlyout(PopupSource source)
    {
        if (_extra.IsOpen && _extraSource == source) return;
        if (source == PopupSource.Edge)
        {
            if (_panel.Monitor is not { } m || _panel.Extras.Count == 0 || _panel.MoreRect is not { } r) return;
            _extra.Open(_panel.Extras, _panel.TileStyle, _panel.Scale, m, r, _s.EdgeSide, _panel.FlyoutRadius);
        }
        else
        {
            if (SidebarMore?.Invoke() is not { } sm || Native.MonitorOf(sm.Hwnd) is not { } m || sm.Extras.Count == 0) return;
            _extra.Open(sm.Extras, sm.Look, 1, m, sm.Rect, EdgeSide.Left, Math.Min(_s.PanelRadius, sm.Look.Tile / 2 + 4));
        }
        _extraSource = source;
        _extraOutSince = null;
    }

    private void CloseFlyout()
    {
        if (!_extra.IsOpen) return;
        _extra.Dismiss();
        _extraSource = null;
    }

    // ───────────────────────────── files over panels ─────────────────────────────

    private void DragTick(DateTime now, Native.POINT p)
    {
        DragTarget? target = null;
        if (_panel.SiteAt(p) is { } site)
            target = SiteTarget(site, PopupSource.Edge, on => _panel.HighlightSite(on ? site : null));
        else if (_panel.MoreAt(p))
            target = new DragTarget("edge-more", () => OpenFlyout(PopupSource.Edge), on => _panel.HighlightMore(on));
        if (target == null && _extra.TileAt(p) is { } tile && _extraSource is { } source)
            target = SiteTarget(tile.Site, source, tile.Highlight);
        target ??= SidebarDragTarget?.Invoke(p);

        if (target?.Key is Site hinted) FileDropHint.Show(hinted.Name);
        else FileDropHint.Hide();

        if (!Equals(target?.Key, _dragTarget?.Key))
        {
            _dragTarget?.Highlight?.Invoke(false);
            _dragTarget = target;
            _dragSince = now;
            _dragFired = false;
            target?.Highlight?.Invoke(true);
            return;
        }
        if (target != null && !_dragFired && now - _dragSince >= (target.Delay ?? DragOpenDelay))
        {
            _dragFired = true;
            target.Open();
        }
    }

    /// <summary>App icon under dragged files: a delay opens it (the page accepts the files itself).</summary>
    public DragTarget SiteTarget(Site site, PopupSource source, Action<bool> highlight) =>
        new(site, () => OpenFrom(site, source, fromDrag: true), highlight, site.IsAlive ? DragOpenAliveDelay : DragOpenDelay);

    private void EndDrag()
    {
        _dragTarget?.Highlight?.Invoke(false);
        _dragTarget = null;
        _dragFired = false;
        FileDropHint.Hide();
    }

    /// <summary>Open an app from panel <paramref name="source"/> (if already open from it, do nothing while dragging).</summary>
    private void OpenFrom(Site site, PopupSource source, bool fromDrag = false)
    {
        var anchor = source == PopupSource.Edge ? EdgeAnchor() : SidebarAnchor?.Invoke();
        if (anchor == null) return;
        if (fromDrag)
        {
            CloseFlyout();
            // The picture is dragged from this same app: it will not accept it onto itself, and moving its page mid-transfer is not allowed.
            if (site.View != null && ReferenceEquals(site.View, PageView.DragSource)) return;
            if ((_popup.Site == site && _anchor?.Source == source) || _windows.ContainsKey(site)) return;
        }
        Open(site, anchor);
    }

    /// <summary>Which panel the app popup was opened from; null: the app is not in a popup.</summary>
    /// <remarks>A separate window: from the panel it was opened from (links from it follow that panel's setting).</remarks>
    public PopupSource? SourceOf(Site site) =>
        _windows.TryGetValue(site, out var w) ? w.Source : _popup.IsOpen && _popup.Site == site ? _anchor?.Source : null;

    /// <summary>Window of the open popup (0: closed).</summary>
    public nint OpenPopup => _popup.IsOpen ? _popup.Hwnd : 0;

    /// <summary>The app popup closes (for example, a link opened in an external browser: the popup must not cover it).</summary>
    public void ClosePopup() => HidePopup();

    /// <summary>Closes the popup and the "⋯" list if opened from this panel (the browser window was minimized: from the sidebar).</summary>
    public void ClosePopupFrom(PopupSource source)
    {
        if (_popup.IsOpen && _anchor?.Source == source) HidePopup();
        if (_extraSource == source) CloseFlyout();
    }

    /// <summary>An app is being removed or unloaded from memory: the popup and the window where it is open close.</summary>
    public void Release(Site site)
    {
        CloseWindow(site);
        if (_popup.Site == site) HidePopup();
    }

    /// <summary>Load the app page into memory in advance without showing it.</summary>
    public void Preload(Site site)
    {
        if (!site.IsAlive) _popup.Preload(site);
    }

    // ───────────────────────────── dragging the panel by the handle ─────────────────────────────

    private void BeginMove()
    {
        if (_panel.Monitor == null) return;
        if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) HidePopup();
        _moving = true;
        var r = _panel.ScreenRect;
        var p = Native.Cursor();
        var vertical = _s.EdgeSide is EdgeSide.Left or EdgeSide.Right;
        var length = vertical ? r.Height : r.Width;
        var along = vertical ? p.Y - r.Top : p.X - r.Left;
        _grabAt = length > 0 ? Math.Clamp(along / (double)length, 0, 1) : 0.5;
    }

    /// <summary>
    /// The panel follows the cursor on its monitor: pressed to the edge closest to the cursor, and along the edge the point
    /// where it was grabbed stays under the cursor. Near the edge center and corners it snaps to them.
    /// </summary>
    private void MoveTo(Native.POINT cursor)
    {
        if (!_moving || _panel.Monitor is not { } m) return;
        var b = m.Bounds;
        var p = new Native.POINT
        {
            X = Math.Clamp(cursor.X, b.Left, b.Right - 1),
            Y = Math.Clamp(cursor.Y, b.Top, b.Bottom - 1),
        };

        double Distance(EdgeSide side) => side switch
        {
            EdgeSide.Left => p.X - b.Left,
            EdgeSide.Right => b.Right - 1 - p.X,
            EdgeSide.Top => p.Y - b.Top,
            _ => b.Bottom - 1 - p.Y,
        };
        var current = _s.EdgeSide;
        var nearest = new[] { EdgeSide.Top, EdgeSide.Bottom, EdgeSide.Left, EdgeSide.Right }.MinBy(Distance);
        var side = Distance(nearest) + SideHysteresis * m.Scale < Distance(current) ? nearest : current;

        var vertical = side is EdgeSide.Left or EdgeSide.Right;
        var length = _panel.LengthPx(m);
        var (start, room) = vertical ? (m.Work.Top, m.Work.Height - length) : (m.Work.Left, m.Work.Width - length);
        room = Math.Max(0, room);
        var at = (vertical ? p.Y : p.X) - _grabAt * length - start;

        var snap = SnapDistance * m.Scale;
        if (Math.Abs(at - room / 2.0) <= snap) at = room / 2.0;
        else if (at <= snap) at = 0;
        else if (room - at <= snap) at = room;
        at = Math.Clamp(at, 0, room);
        var offset = room > 0 ? Math.Round(at / room * 2 - 1, 3) : 0;

        if (side == _s.EdgeSide && Math.Abs(offset - _s.EdgeOffset) < 0.0005) return;
        var sideChanged = side != _s.EdgeSide;
        _s.EdgeSide = side;
        _s.EdgeOffset = offset;
        Native.Monitor Fresh(Native.Monitor x) => _monitors.FirstOrDefault(y => y.Handle == x.Handle) ?? x;

        if (sideChanged)
        {
            // Another edge means another layout and window size. The visible window is not rebuilt: the new look is prepared
            // invisibly in a spare window, which replaces the old one once drawn.
            SwapPanel(m);
            // Closed panels of other monitors (tabs) are rebuilt invisibly too: they disappear for a split second.
            foreach (var w in _panels)
                if (w != _panel && w != _swapTo && w.Monitor is { } wm && !w.IsOpen)
                    _ = w.RelayoutHidden(_s, _sites, Fresh(wm), open: false);
            return;
        }
        // Same edge: windows only move. If the new edge is still being prepared, that one moves.
        if (_swapTo is { } pending) pending.MoveAlong(m);
        else _panel.MoveAlong(m);
        foreach (var w in _panels)
            if (w != _panel && w != _swapTo && w.Monitor is { } wm && !w.IsOpen) w.MoveAlong(Fresh(wm));
    }

    /// <summary>A spare window where the panel at the new edge is prepared (until shown).</summary>
    private EdgePanelWindow? _swapTo;

    private async void SwapPanel(Native.Monitor m)
    {
        var old = _panel;
        var next = _swapTo ??= _panels.FirstOrDefault(x => x.Monitor == null && x != old) ?? NewPanel();
        try
        {
            if (!await next.RelayoutHidden(_s, _sites, m, open: true) || _swapTo != next) return;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return;
        }
        // The new window is on screen: the old one hides (show first, then hide: no empty frame).
        _swapTo = null;
        if (_panel == old) _panel = next;
        old.HideNow();
    }

    private void EndMove()
    {
        if (!_moving) return;
        _moving = false;
        _leftSince = _hoverSince = null;
        PlacementChanged?.Invoke(_s.EdgeSide, _s.EdgeOffset);
        Session.SaveSoon(); // edge and offset are in interface settings (config.json)
    }

    // ───────────────────────────── separate app window ─────────────────────────────

    private void OpenWindow(Site site, PopupAnchor anchor)
    {
        if (_popup.Site == site) HidePopup();
        // The window is already closed (for some reason closing was not reported): forget it, a new one opens.
        if (_windows.TryGetValue(site, out var stale) && stale.IsClosed) _windows.Remove(site);
        if (!_windows.TryGetValue(site, out var w))
        {
            w = new SiteWindow(site);
            w.LayoutRequested += OnWindowLayout;
            w.ExpandRequested += window =>
            {
                var url = window.Site.View?.Source?.ToString() is { Length: > 0 } u && u != "about:blank" ? u : window.Site.StartUrl;
                var site = window.Site;
                CloseWindow(site);
                _openInBrowser(url);
                LeaveForBrowser(site);
            };
            w.ClosedByUser += window =>
            {
                // Cross: the page is unloaded unless the app is told to stay in memory.
                var closed = window.Site;
                if (_windows.TryGetValue(closed, out var cur) && cur == window) _windows.Remove(closed);
                else return; // this window has already been replaced by another
                closed.IsInPopup = false;
                if (closed.KeepAlive) _popup.Keep(closed);
                else closed.Unload();
            };
            _windows[site] = w;
        }
        w.Source = anchor.Source;
        site.IsInPopup = true;
        if (_panel.IsOpen) _panel.Retract();
        w.ShowOn(anchor.Monitor);
        // The page goes into the window once it is shown: WebView2 cannot be added to a not yet loaded window (0x800F1000),
        // and the first press used to open nothing.
        w.Adopt();
    }

    /// <summary>
    /// The app was opened in the browser: the page continues in a tab, and its own copy is unloaded, or there are two live pages
    /// (double sounds and notifications). It stays only for an app "kept in memory permanently" (for its notifications).
    /// </summary>
    private void LeaveForBrowser(Site site)
    {
        if (site.KeepAlive) { _popup.Keep(site); return; }
        // After the popup has left (its animation takes a fraction of a second): otherwise the page vanishes from it before one's eyes.
        _ = Task.Delay(400).ContinueWith(_ => UiThread.Post(() =>
        {
            if (_popup.Site == site || _windows.ContainsKey(site)) return; // managed to open again
            _popup.Release(site);
            site.Unload();
        }));
    }

    /// <summary>Closes the app's separate window after taking the page from it (it returns to the popup or goes to the browser).</summary>
    private void CloseWindow(Site site)
    {
        if (!_windows.Remove(site, out var w)) return;
        w.ReleaseAndClose();
        site.IsInPopup = false;
    }

    /// <summary>Another layout was chosen in the window: the window closes, the app opens as a popup from the panel it was from.</summary>
    private void OnWindowLayout(SiteWindow window, PopupLayout layout)
    {
        if (layout == PopupLayout.Fullscreen) return;
        var site = window.Site;
        var source = window.Source;
        site.SetPlace(source, new PopupPlace { Layout = layout });
        var monitor = Native.MonitorOf(window.Hwnd);
        CloseWindow(site);

        var anchor = source == PopupSource.Sidebar ? SidebarAnchor?.Invoke() : null;
        if (anchor == null && Enabled)
        {
            if (_panel.Monitor == null || !_panel.IsVisible)
            {
                RefreshMonitors();
                var target = (monitor != null ? _monitors.FirstOrDefault(x => x.Handle == monitor.Handle && Eligible(x)) : null)
                             ?? _monitors.FirstOrDefault(Eligible);
                if (target != null) _panel = EnsurePanel(target);
            }
            anchor = EdgeAnchor();
            // Opened from the edge panel with the chosen layout.
            if (anchor != null && anchor.Source != source && site.PlaceFor(anchor.Source)?.Layout is null or PopupLayout.Fullscreen)
                site.SetPlace(anchor.Source, new PopupPlace { Layout = layout });
            if (anchor != null && !_panel.IsOpen) _panel.Expand();
        }
        if (anchor == null) { _openInBrowser(site.StartUrl); return; }
        Open(site, anchor);
    }

    private void HidePopup()
    {
        if (!_popup.IsOpen) return;
        _popup.Animated = _s.PopupAnimation;
        if (_guests.Stop()) _panel.BringToTop();
        _popup.HidePopup(_anchor is { } a ? SlideVector(a, +1) * 0.5f : Vector3.Zero);
        _panel.ExcludeShadow(null, 0);
    }

    /// <summary>Where the popup slides out from and back to: from the panel side.</summary>
    private Vector3 SlideVector(PopupAnchor anchor, int sign, Site? site = null)
    {
        var d = (float)(SlideDistance * sign);
        return _s.PopupSlide switch
        {
            PopupSlide.FromLeft => new Vector3(-d, 0, 0),
            PopupSlide.FromRight => new Vector3(d, 0, 0),
            PopupSlide.FromTop => new Vector3(0, -d, 0),
            PopupSlide.FromBottom => new Vector3(0, d, 0),
            // "Auto": from the side of the panel it was opened from (with any layout).
            _ => anchor.Side switch
            {
                EdgeSide.Left => new Vector3(-d, 0, 0),
                EdgeSide.Right => new Vector3(d, 0, 0),
                EdgeSide.Top => new Vector3(0, -d, 0),
                _ => new Vector3(0, d, 0),
            },
        };
    }

    /// <summary>Places the popup: at the remembered place (for this panel) or by layout, relative to the panel.</summary>
    private void PlacePopup(Site site, PopupAnchor anchor)
    {
        var m = anchor.Monitor;
        var saved = site.PlaceFor(anchor.Source);
        var layout = saved?.Layout ?? PopupLayout.CenterCompact;
        if (layout == PopupLayout.Fullscreen) layout = PopupLayout.CenterCompact; // separate window: stage 9 of the plan
        _popup.CurrentLayout = layout;
        var work = m.Work;

        Native.RECT rect;
        if (saved is { RelX: { } rx, RelY: { } ry, RelW: { } rw, RelH: { } rh } && rw > 0 && rh > 0)
        {
            int w = Math.Max((int)(AppPopupWindow.MinW * m.Scale), (int)Math.Round(rw * work.Width));
            int h = Math.Max((int)(AppPopupWindow.MinH * m.Scale), (int)Math.Round(rh * work.Height));
            int x = work.Left + (int)Math.Round(rx * work.Width), y = work.Top + (int)Math.Round(ry * work.Height);
            rect = new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        }
        else rect = LayoutRect(m, layout, anchor.Rect, anchor.Side);
        _popup.Place(ClampTo(work, rect), m.Scale);
        if (_popup.IsOpen && anchor.Source == PopupSource.Edge) _panel.ExcludeShadow(_popup.PopupRect, AppPopupWindow.Radius);
    }

    /// <summary>
    /// The popup lies wholly within the monitor work area: a place remembered on another monitor or partly dragged
    /// past the edge returns to the screen on opening (as in the WPF version).
    /// </summary>
    private static Native.RECT ClampTo(Native.RECT work, Native.RECT r)
    {
        int w = Math.Min(r.Width, work.Width), h = Math.Min(r.Height, work.Height);
        int x = Math.Clamp(r.Left, work.Left, work.Right - w), y = Math.Clamp(r.Top, work.Top, work.Bottom - h);
        return new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    /// <summary>Popup size and place for a layout, as in the WPF version.</summary>
    private static Native.RECT LayoutRect(Native.Monitor m, PopupLayout layout, Native.RECT panel, EdgeSide side)
    {
        var vertical = side is EdgeSide.Left or EdgeSide.Right;
        var k = m.Scale;
        var work = m.Work;
        var gap = (int)Math.Round(10 * k);
        static int Clamp(int v, int min, int max) => max < min ? min : Math.Clamp(v, min, max);
        Native.RECT R(int x, int y, int w, int h) => new() { Left = x, Top = y, Right = x + w, Bottom = y + h };

        if (layout == PopupLayout.CenterCompact)
        {
            int w = (int)Math.Round((vertical ? 460 : 520) * k);
            int h = (int)Math.Round(Math.Min((vertical ? 900 : 760) * k, work.Height * (vertical ? 0.86 : 0.72)));
            int cy = Clamp(panel.Top + panel.Height / 2 - h / 2, work.Top + gap, work.Bottom - h - gap);
            int cx = Clamp(panel.Left + panel.Width / 2 - w / 2, work.Left + gap, work.Right - w - gap);
            return side switch
            {
                EdgeSide.Left => R(panel.Right + gap, cy, w, h),
                EdgeSide.Right => R(panel.Left - gap - w, cy, w, h),
                EdgeSide.Top => R(cx, panel.Bottom + gap, w, h),
                _ => R(cx, panel.Top - gap - h, w, h),
            };
        }

        if (layout is PopupLayout.WideCenter or PopupLayout.TallCenter)
        {
            double sw = work.Width, sh = work.Height, cw, ch;
            if (layout == PopupLayout.WideCenter)
            {
                ch = sh * 0.8;
                cw = Math.Min(sw * 0.7, Math.Max(ch * 1.45, sw * 0.5));
            }
            else
            {
                ch = sh * 0.9;
                cw = Math.Min(ch * 0.62, sw * 0.45);
            }
            int w = (int)cw, h = (int)ch;
            return R(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h);
        }

        // Wide "from the edge start": all space from the panel to the opposite screen edge.
        if (!vertical)
        {
            var depth = side == EdgeSide.Top ? work.Bottom - panel.Bottom : panel.Top - work.Top;
            int w = (int)(work.Width * 0.65), h = depth - 2 * gap;
            return R(work.Left + gap, side == EdgeSide.Top ? panel.Bottom + gap : panel.Top - gap - h, w, h);
        }
        else
        {
            var depth = side == EdgeSide.Left ? work.Right - panel.Right : panel.Left - work.Left;
            int w = (int)((depth - 2 * gap) * 0.75), h = work.Height - 2 * gap;
            return R(side == EdgeSide.Left ? panel.Right + gap : panel.Left - gap - w, work.Top + gap, w, h);
        }
    }

    /// <summary>The popup was moved or resized: the place is remembered as fractions of the monitor work area.</summary>
    private void SavePlace()
    {
        if (_popup.Site is not { } site || _anchor is not { } anchor) return;
        var r = _popup.PopupRect;
        var center = new Native.POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 };
        var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(center)) ?? anchor.Monitor;
        if (m == null || m.Work.Width <= 0 || m.Work.Height <= 0) return;
        site.SetPlace(anchor.Source, new PopupPlace
        {
            Layout = _popup.CurrentLayout,
            Width = r.Width / m.Scale,
            Height = r.Height / m.Scale,
            X = r.Left,
            Y = r.Top,
            RelX = (r.Left - m.Work.Left) / (double)m.Work.Width,
            RelY = (r.Top - m.Work.Top) / (double)m.Work.Height,
            RelW = r.Width / (double)m.Work.Width,
            RelH = r.Height / (double)m.Work.Height,
        });
        if (anchor.Source == PopupSource.Edge) _panel.ExcludeShadow(_popup.PopupRect, AppPopupWindow.Radius);
    }

    /// <summary>A click anywhere on screen: outside the popup and panel, the popup hides.</summary>
    private void OnGlobalClick(Native.POINT p)
    {
        // The app menu (right click on an icon on either panel): its item does not close the open popup.
        if (!_popup.IsOpen || _popup.MenuOpen || AppMenu.IsOpen || PageMenu.IsOpen) return;
        // A system dialog ("Save as") is open from the popup: it waits for an answer, the popup stays under it.
        if (!Native.IsWindowEnabled(_popup.Hwnd)) return;
        if (_popup.HitTest(p)) return;
        if (_panel.IsVisible && _panel.ScreenRect.Contains(p)) return;
        if (_extra.HitTest(p)) return;
        // A click on the browser's sidebar is not "outside" either: apps are switched there.
        if (SidebarAnchor?.Invoke() is { } side && side.Rect.Contains(p)) return;
        var root = Native.RootWindowAt(p);
        // The popup's own windows (menus, tooltips, page dialogs) and engine page windows are not "outside".
        if (Native.BelongsTo(root, _popup.Hwnd)) return;
        if (Native.ProcessName(root) == "msedgewebview2") return;
        if (_guests.Contains(root)) return;
        // The popup and edge panel close simultaneously: the panel does not wait for the popup animation to finish.
        var fromEdge = _anchor?.Source == PopupSource.Edge;
        HidePopup();
        if (fromEdge && _panel.IsOpen && !_panel.MenuOpen)
        {
            CloseFlyout();
            _panel.Retract();
            _leftSince = null;
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _mouse.Dispose();
        _guests.Dispose();
        FileDropHint.Close();
        try { _extra.Shutdown(); } catch (Exception ex) { Journal.Log(ex); }
        foreach (var w in _windows.Values.ToList())
            try { w.Shutdown(); } catch (Exception ex) { Journal.Log(ex); }
        _windows.Clear();
        try { _popup.Shutdown(); } catch (Exception ex) { Journal.Log(ex); }
        foreach (var w in _panels)
            try { w.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }
}
