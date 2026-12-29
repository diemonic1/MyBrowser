using Microsoft.UI;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Separate app window: the "Separate window" popup layout (like AppWindow in the WPF version): an ordinary Windows window,
/// present on the taskbar, minimizes, can be restored down and moved between monitors. Remembers where and how it was
/// placed (<see cref="Site.Window"/>); without a saved place it opens maximized.
/// Own header 34: icon and title (the window is dragged by them), buttons "Layout", "Reload", "Open in browser",
/// minimize, maximize, close; right click on the header opens the window's own menu, which also has page auto-reload (the countdown is next
/// to the title). The app page lies in the window as an ordinary element (no snapshots or backings).
/// </summary>
public sealed class SiteWindow : Window
{
    private Microsoft.UI.Windowing.OverlappedPresenterState _lastState;
    private const double HeaderHeight = 34;

    private readonly nint _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly Grid _root = new() { Background = Look.Brush(Look.ContentBg) };
    private readonly Grid _header = new() { Background = Look.Brush(Look.Bar) };
    private readonly Grid _host = new() { Background = Look.Brush(Look.ContentBg) };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Stretch };
    private readonly Grid _layoutButton, _maxButton;
    private readonly FontIcon _maxGlyph;

    private bool _placing, _closingQuietly;
    /// <summary>Where the window is placed on opening (while <see cref="_placing"/>): a scale change on the move does not change its size.</summary>
    private Native.RECT? _placingRect;

    public Site Site { get; }

    /// <summary>Which panel it was opened from: decides whose remembered layout to change.</summary>
    public PopupSource Source { get; set; }

    public event Action<SiteWindow, PopupLayout>? LayoutRequested;
    public event Action<SiteWindow>? ExpandRequested;
    /// <summary>The window was closed with the cross (the page is still in it and can be taken).</summary>
    public event Action<SiteWindow>? ClosedByUser;

    public nint Hwnd => _hwnd;
    public Panel Host => _host;
    public DialogHost Dialogs { get; } = new();
    public bool IsOpen => AppWindow.IsVisible;

    public SiteWindow(Site site)
    {
        Site = site;
        Title = site.Name;
        _hwnd = WindowNative.GetWindowHandle(this);

        // Own header, like WindowChrome of the WPF version: no Windows title bar, the resize border exists.
        _presenter = OverlappedPresenter.Create();
        _presenter.SetBorderAndTitleBar(true, false);
        var scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        _presenter.PreferredMinimumWidth = (int)(420 * scale);
        _presenter.PreferredMinimumHeight = (int)(360 * scale);
        AppWindow.SetPresenter(_presenter);
        // Minimum size follows the scale of the monitor the window is on now; on opening it lands exactly in its place.
        DpiGuard.Attach(_hwnd, () => _placing ? _placingRect : null, k => UiThread.Post(() =>
        {
            _presenter.PreferredMinimumWidth = (int)(420 * k);
            _presenter.PreferredMinimumHeight = (int)(360 * k);
        }));
        Native.DarkFrame(_hwnd, 0x00111111);
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); }
        catch (Exception ex) { Journal.Log(ex); }

        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(HeaderHeight) });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        BuildHeader(out _layoutButton, out _maxButton, out _maxGlyph);
        _root.Children.Add(_header);
        Grid.SetRow(_host, 1);
        _root.Children.Add(_host);
        ZoomPopup.Attach(_host, _host);
        Grid.SetRow(Dialogs, 1); // question windows of the app page are above it, in this window (ScriptDialogs.HostFor)
        _root.Children.Add(Dialogs);
        Content = _root;
        MainWindow.AttachProfileHotkey(_root); // Alt+S when the keyboard is on the window frame, not the page

        BuildCaptionMenu();

        _lastState = _presenter.State;
        _root.SizeChanged += (_, _) => UpdateCaption();
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange || e.DidPresenterChange) UpdateMaxButton();
            // "Maximize" / "restore down" is written to disk at once (as in the WPF version), not only on window close.
            var state = _presenter.State;
            var stateChanged = state != _lastState;
            _lastState = state;
            if (e.DidSizeChange || e.DidPositionChange || e.DidPresenterChange) Remember(save: e.DidPresenterChange || stateChanged);
        };
        // The page must not die with the window: the owner (EdgeController) takes it before closing.
        // Alt+F4 and "Close window" on the taskbar come here; our own cross in the header goes through CloseByUser.
        AppWindow.Closing += (_, _) => ReportClosedByUser();
        // Window.Close() (our own cross) does not raise AppWindow.Closing; report here too just in case,
        // otherwise the owner thinks the window is open: the tile is "open" and the next press lands in a closed window.
        Closed += (_, _) =>
        {
            IsClosed = true;
            _autoReloadTimer?.Stop();
            ReportClosedByUser();
        };
    }

    private bool _reported;
    /// <summary>The window is already closed (it cannot be shown again, a new one is needed).</summary>
    public bool IsClosed { get; private set; }

    private void ReportClosedByUser()
    {
        if (_closingQuietly || _reported) return;
        _reported = true;
        if (!IsClosed) Remember(save: true);
        ClosedByUser?.Invoke(this);
    }

    /// <summary>Cross in the header: like the user closing the window (the page goes to the owner), then the window closes.</summary>
    private void CloseByUser()
    {
        ReportClosedByUser();
        _closingQuietly = true;
        Close();
    }

    /// <summary>
    /// Puts the app page into the window. Until the window content is loaded (the window is just created and not shown),
    /// WebView2 cannot be added to it (0x800F1000); then the page moves as soon as the window loads.
    /// </summary>
    public void Adopt()
    {
        if (_root.IsLoaded) { MovePage(); return; }
        void OnLoaded(object s, RoutedEventArgs e)
        {
            _root.Loaded -= OnLoaded;
            MovePage();
        }
        _root.Loaded += OnLoaded;
    }

    private void MovePage()
    {
        if (IsClosed || _closingQuietly) return;
        try
        {
            // The page arrives hidden: a new one is created collapsed (EnsureView), one from the popup is collapsed after it closes
            // or transparent in mid-fade. The popup shows it itself (Show), the window does it here.
            var view = Site.MoveTo(_host);
            PageHost.MoveTo(view, _hwnd);
            view.Visibility = Visibility.Visible;
            Motion.SetOpacity(view, 1);
            view.Focus(FocusState.Programmatic);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private readonly Grid _titleIcon = new() { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) };
    private readonly TextBlock _titleText = new()
    {
        FontSize = 12.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontFamily = Look.UiFont,
        Foreground = Look.Brush(Look.Text), VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private object? _shownIcon;
    private string? _shownName;
    private nint _taskbarIcon;

    /// <summary>App name and icon in the header; the window icon on the taskbar and in Alt+Tab is the app icon.</summary>
    private void UpdateTitle()
    {
        if (_shownName == Site.Name && ReferenceEquals(_shownIcon, Site.Icon) && _titleIcon.Children.Count > 0) return;
        _shownName = Site.Name;
        _shownIcon = Site.Icon;
        Title = Site.Name;
        _titleText.Text = Site.Name;
        _titleIcon.Children.Clear();
        if (Site.Icon != null)
            _titleIcon.Children.Add(new Image { Source = Site.Icon, Width = 16, Height = 16 });
        else
        {
            _titleIcon.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8),
                Background = Look.Brush(Site.LetterColor),
                Child = new TextBlock
                {
                    Text = Site.Letter, FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    Foreground = Look.Brush(Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            });
        }
        try
        {
            if (Site.IconPng() is { } png && Native.IconFromPng(png) is var h && h != 0)
            {
                AppWindow.SetIcon(Microsoft.UI.Win32Interop.GetIconIdFromIcon(h));
                if (_taskbarIcon != 0) Native.DestroyIcon(_taskbarIcon);
                _taskbarIcon = h;
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void BuildHeader(out Grid layoutButton, out Grid maxButton, out FontIcon maxGlyph)
    {
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var title = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0) };
        title.Children.Add(_titleIcon);
        title.Children.Add(_titleText);
        title.Children.Add(BuildAutoReloadButton());
        title.SizeChanged += (_, _) => UpdateCaption(); // the countdown appeared, vanished or moved with the title
        _header.Children.Add(title);
        UpdateTitle();
        // Renamed or an icon arrived: header, title and taskbar icon change at once.
        Site.Changed += UpdateTitle;
        Closed += (_, _) => Site.Changed -= UpdateTitle;

        // Header buttons are gray, like WindowButton of the WPF version; the cross turns red under the cursor.
        layoutButton = Look.IconButton("", 34, 28, 12, L.T("app_popup.layout_button"), ShowLayoutMenu, Look.Muted);
        _buttons.Children.Add(layoutButton);
        _buttons.Children.Add(Look.IconButton("", 34, 28, 12, L.T("common.reload"), () => Site.View?.Reload(), Look.Muted));
        _buttons.Children.Add(Look.IconButton("", 34, 28, 12, L.T("common.open_in_browser"), () => ExpandRequested?.Invoke(this), Look.Muted));
        _buttons.Children.Add(new Border { Width = 1, Height = 16, Background = Look.Brush(Look.Line2), Margin = new Thickness(4, 0, 4, 0) });
        _buttons.Children.Add(Look.IconButton("", 34, 28, 10, L.T("common.minimize"), () => _presenter.Minimize(), Look.Muted));
        var max = Look.IconButton("", 34, 28, 10, L.T("common.maximize"), ToggleMaximize, Look.Muted);
        maxButton = max;
        maxGlyph = (FontIcon)max.Children[^1];
        _buttons.Children.Add(max);
        _buttons.Children.Add(Look.IconButton("", 34, 28, 10, L.T("common.close"), CloseByUser, Look.Muted,
            Color.FromArgb(0x4D, 0xFF, 0x57, 0x57), Color.FromArgb(255, 0xFF, 0x8A, 0x8A)));
        // The cross is clickable up to the window corner but looks like the other buttons (28 of 34 px height, 4 px from the edge).
        var close = Look.ExtendToCorner((Grid)_buttons.Children[^1], top: (HeaderHeight - 28) / 2, right: 4);
        close.VerticalAlignment = VerticalAlignment.Top;
        foreach (var b in _buttons.Children.OfType<Grid>().Where(x => x != max))
            Hint.Attach(b, (string)b.Tag, this, HintSide.Below);
        Hint.Attach(max, () => _presenter.State == OverlappedPresenterState.Maximized ? L.T("common.restore_window") : L.T("common.maximize"),
            this, () => HintSide.Below);
        Grid.SetColumn(_buttons, 1);
        _header.Children.Add(_buttons);
    }

    // ───────────────────────────── header ─────────────────────────────

    /// <summary>
    /// The window title area is the whole header left of the buttons, except the auto-reload countdown (it is clickable): dragging, snapping
    /// to edges and double click are done by Windows itself (as for the main window), the menu is our own (<see cref="ShowCaptionMenu"/>).
    /// </summary>
    private void UpdateCaption()
    {
        if (_root.XamlRoot is not { } xr || _buttons.ActualWidth <= 0) return;
        var k = xr.RasterizationScale;
        try
        {
            var left = _buttons.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            var timerWidth = AutoReloadOn ? _autoReloadButton.Width + _autoReloadButton.Margin.Left : 0;
            // A long title is trimmed instead of pushing the countdown under the buttons (36 is the padding and icon on the left).
            _titleText.MaxWidth = Math.Max(0, left - 36 - timerWidth - 8);
            RectInt32 Zone(double from, double to) =>
                new((int)Math.Round(from * k), 0, Math.Max(0, (int)Math.Round(to * k) - (int)Math.Round(from * k)), (int)Math.Round(HeaderHeight * k));
            RectInt32[] zones = [Zone(0, left)];
            if (AutoReloadOn && _autoReloadButton.ActualWidth > 0)
            {
                var x = _autoReloadButton.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
                zones = [Zone(0, x), Zone(x + _autoReloadButton.ActualWidth, left)];
            }
            Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                .SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, zones);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void ToggleMaximize()
    {
        if (_presenter.State == OverlappedPresenterState.Maximized) _presenter.Restore();
        else _presenter.Maximize();
    }

    private void UpdateMaxButton() =>
        _maxGlyph.Glyph = _presenter.State == OverlappedPresenterState.Maximized ? "" : "";

    private IEnumerable<Look.MenuItem> LayoutItems() =>
        PopupLayouts.Menu.Select(i => new Look.MenuItem(i.Text, i.Layout == PopupLayout.Fullscreen, () => LayoutRequested?.Invoke(this, i.Layout)));

    private void ShowLayoutMenu() => Look.Menu(LayoutItems()).ShowAt(_layoutButton);

    // ───────────────────────────── header menu ─────────────────────────────

    private CaptionMenuHook? _captionHook;
    private DateTime _captionMenuAt;

    /// <summary>Right click on the header and Alt+Space open our menu instead of the system one (two paths, as in MainWindow.BuildCaptionMenu).</summary>
    private void BuildCaptionMenu()
    {
        void Show(double px, double py) => DispatcherQueue.TryEnqueue(() =>
        {
            var k = _root.XamlRoot?.RasterizationScale ?? 1;
            ShowCaptionMenu(px / k, py / k);
        });
        try
        {
            var source = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var rightDown = false;
            source.PointerPressed += (_, _) => rightDown = Native.RightButtonDown();
            source.PointerReleased += (_, e) =>
            {
                if (!rightDown) return;
                rightDown = false;
                Show(e.Point.X, e.Point.Y);
            };
        }
        catch (Exception ex) { Journal.Log(ex); }
        _captionHook = new CaptionMenuHook(_hwnd, (x, y) => Show(x, y),
            () => DispatcherQueue.TryEnqueue(() => ShowCaptionMenu(6, HeaderHeight)));
    }

    /// <summary>Window menu at a header point (in layout pixels). Two call paths must not show it twice.</summary>
    private void ShowCaptionMenu(double x, double y)
    {
        if (IsClosed || _root.XamlRoot == null || DateTime.UtcNow - _captionMenuAt < TimeSpan.FromMilliseconds(400)) return;
        _captionMenuAt = DateTime.UtcNow;
        Hint.HideNow();
        var maximized = _presenter.State == OverlappedPresenterState.Maximized;
        var items = new List<Look.MenuItem>
        {
            new(L.T("common.reload"), false, () => Site.View?.Reload()) { Glyph = "\uE72C", Enabled = Site.IsAlive },
            MainWindow.AutoReloadMenuItem(_autoReloadSeconds, SetAutoReload) with { Glyph = "\uE916" },
            Look.MenuItem.Separator,
            new(L.T("common.open_in_browser"), false, () => ExpandRequested?.Invoke(this)) { Glyph = "\uE740" },
            new(L.T("app_popup.layout_button"), false, () => { }) { Glyph = "\uE700", Sub = LayoutItems().ToList() },
            Look.MenuItem.Separator,
            new(L.T("common.minimize"), false, () => _presenter.Minimize()) { Glyph = "\uE921" },
            new(maximized ? L.T("common.restore_window") : L.T("common.maximize"), false, ToggleMaximize) { Glyph = maximized ? "\uE923" : "\uE922" },
            Look.MenuItem.Separator,
            // The window closes after the click is handled: the menu is part of this window.
            new(L.T("common.close"), false, () => DispatcherQueue.TryEnqueue(CloseByUser)) { Glyph = "\uE8BB", Keys = "Alt+F4" },
        };
        Look.Menu(items).ShowAt(_root, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(x, y), Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        });
    }

    // ───────────────────────────── auto-reload ─────────────────────────────

    private int _autoReloadSeconds;
    private DateTime _autoReloadAtUtc;
    private DispatcherQueueTimer? _autoReloadTimer;
    private Grid _autoReloadButton = null!;
    private TextBlock _autoReloadText = null!;

    private bool AutoReloadOn => _autoReloadSeconds > 0;

    /// <summary>Countdown to reload to the right of the title; a click turns auto-reload off (as for a tab).</summary>
    private Grid BuildAutoReloadButton()
    {
        _autoReloadText = new TextBlock
        {
            FontSize = 12, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Muted), VerticalAlignment = VerticalAlignment.Center,
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        content.Children.Add(new FontIcon { Glyph = "\uE72C", FontFamily = Look.IconFont, FontSize = 10, Foreground = Look.Brush(Look.Muted) });
        content.Children.Add(_autoReloadText);
        _autoReloadButton = Look.Button(content, 58, 24, "", () => SetAutoReload(0));
        _autoReloadButton.Margin = new Thickness(8, 0, 0, 0);
        _autoReloadButton.VerticalAlignment = VerticalAlignment.Center;
        _autoReloadButton.Visibility = Visibility.Collapsed;
        Hint.Attach(_autoReloadButton, L.T("auto_reload.on_tip"), this, HintSide.Below);
        return _autoReloadButton;
    }

    /// <summary>Page auto-reload while the window is open (0: turn off). As for a tab, not kept between launches.</summary>
    private void SetAutoReload(int seconds)
    {
        _autoReloadSeconds = seconds;
        _autoReloadAtUtc = DateTime.UtcNow.AddSeconds(seconds);
        if (AutoReloadOn)
        {
            if (_autoReloadTimer == null)
            {
                _autoReloadTimer = DispatcherQueue.CreateTimer();
                _autoReloadTimer.Interval = TimeSpan.FromMilliseconds(250);
                _autoReloadTimer.Tick += (_, _) => AutoReloadTick();
            }
            _autoReloadTimer.Start();
            _autoReloadText.Text = MainWindow.AutoReloadLeft(_autoReloadAtUtc);
        }
        else
        {
            _autoReloadTimer?.Stop();
            Hint.HideNow();
        }
        _autoReloadButton.Visibility = AutoReloadOn ? Visibility.Visible : Visibility.Collapsed;
        UpdateCaption();
    }

    private void AutoReloadTick()
    {
        if (IsClosed || !AutoReloadOn) { _autoReloadTimer?.Stop(); return; }
        if (DateTime.UtcNow >= _autoReloadAtUtc)
        {
            _autoReloadAtUtc = DateTime.UtcNow.AddSeconds(_autoReloadSeconds);
            try { Site.View?.CoreWebView2?.Reload(); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        var text = MainWindow.AutoReloadLeft(_autoReloadAtUtc);
        if (_autoReloadText.Text != text) _autoReloadText.Text = text;
    }

    // ───────────────────────────── window placement ─────────────────────────────

    /// <summary>
    /// Puts the window on opening exactly into this rectangle (pixels). If it moved to a monitor with another
    /// scale, WinUI would recompute the size by the scale ratio and the remembered window size would be lost.
    /// </summary>
    private void PlaceAt(RectInt32 r)
    {
        var rect = new Native.RECT { Left = r.X, Top = r.Y, Right = r.X + r.Width, Bottom = r.Y + r.Height };
        _placingRect = rect;
        AppWindow.MoveAndResize(r);
        DpiGuard.Recheck(_hwnd, rect);
    }

    /// <summary>Writes the current position into <see cref="Site.Window"/> (minimized does not count).</summary>
    private void Remember(bool save)
    {
        if (_placing || !AppWindow.IsVisible || _presenter.State == OverlappedPresenterState.Minimized) return;
        var (pos, size) = (AppWindow.Position, AppWindow.Size);
        if (size.Width <= 0 || size.Height <= 0 || pos.X <= -30000) return;
        var place = Site.Window ?? new WindowPlace();
        place.Maximized = _presenter.State == OverlappedPresenterState.Maximized;
        place.MonitorX = pos.X + size.Width / 2;
        place.MonitorY = pos.Y + size.Height / 2;
        if (!place.Maximized) (place.Left, place.Top, place.Width, place.Height) = (pos.X, pos.Y, size.Width, size.Height);
        Site.Window = place;
        if (save) Session.SaveSoon();
    }

    /// <summary>
    /// Shows the window where the user put it; if there is no position (or that monitor is disconnected),
    /// maximizes it on monitor <paramref name="monitor"/>. If already open, only brings it forward.
    /// </summary>
    public void ShowOn(Native.Monitor? monitor)
    {
        if (AppWindow.IsVisible)
        {
            if (_presenter.State == OverlappedPresenterState.Minimized) _presenter.Restore();
            Activate();
            Native.SetForegroundWindow(_hwnd);
            FocusPage();
            return;
        }

        var monitors = Native.Monitors();
        var saved = Site.Window;
        Native.Monitor? OnScreen(int x, int y) => monitors.FirstOrDefault(m => m.Work.Contains(new Native.POINT { X = x, Y = y }));

        // Called on another monitor: the window takes the same place there and the same share of the screen
        // (the place is recomputed for its resolution); a maximized one maximizes there.
        if (saved != null && monitor != null && OnScreen(saved.MonitorX, saved.MonitorY) is { } from && from.Handle != monitor.Handle)
        {
            var copy = new WindowPlace { Maximized = saved.Maximized };
            var fw = from.Work;
            var tw = monitor.Work;
            int MapX(int x) => tw.Left + (int)Math.Round((x - fw.Left) * (double)tw.Width / fw.Width);
            int MapY(int y) => tw.Top + (int)Math.Round((y - fw.Top) * (double)tw.Height / fw.Height);
            copy.MonitorX = tw.Left + tw.Width / 2;
            copy.MonitorY = tw.Top + tw.Height / 2;
            if (saved is { Width: > 100, Height: > 100 })
            {
                copy.Width = Math.Min(tw.Width, (int)Math.Round(saved.Width * (double)tw.Width / fw.Width));
                copy.Height = Math.Min(tw.Height, (int)Math.Round(saved.Height * (double)tw.Height / fw.Height));
                copy.Left = Math.Clamp(MapX(saved.Left), tw.Left, tw.Right - copy.Width);
                copy.Top = Math.Clamp(MapY(saved.Top), tw.Top, tw.Bottom - copy.Height);
            }
            saved = copy;
        }

        var normalOk = saved is { Width: > 100, Height: > 100 } && OnScreen(saved.Left + 40, saved.Top + 20) != null;
        var maxMonitor = saved is { Maximized: true } ? OnScreen(saved.MonitorX, saved.MonitorY) : null;
        if (saved != null && !saved.Maximized && !normalOk) saved = null;   // the window was on a disconnected monitor

        _placing = true;
        // The window is placed and maximized before being shown and while cloaked (DWM cloak): no jump, no maximize
        // animation, no first empty frame is seen. Shown once the window is drawn.
        Native.Cloak(_hwnd, true);
        try
        {
            if (saved is { Maximized: false })
                PlaceAt(new RectInt32(saved.Left, saved.Top, saved.Width, saved.Height));
            else
            {
                // Maximized: put the frame on the right monitor, then maximize, so it maximizes right there.
                var target = maxMonitor ?? monitor ?? Native.Monitors().FirstOrDefault(m => m.IsPrimary);
                if (normalOk && OnScreen(saved!.Left + 40, saved.Top + 20)?.Handle == target?.Handle)
                    PlaceAt(new RectInt32(saved.Left, saved.Top, saved.Width, saved.Height));
                else if (target != null)
                {
                    var w = Math.Min((int)(1200 * target.Scale), target.Work.Width);
                    var h = Math.Min((int)(800 * target.Scale), target.Work.Height);
                    PlaceAt(new RectInt32(target.Work.Left + (target.Work.Width - w) / 2, target.Work.Top + (target.Work.Height - h) / 2, w, h));
                }
                _placingRect = null;
                _presenter.Maximize();
            }
        }
        finally { _placing = false; _placingRect = null; }

        Activate();
        Native.SetForegroundWindow(_hwnd);
        FocusPage();
        // A frame later: the first frame is already with DWM.
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(120);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Native.Cloak(_hwnd, false);
        timer.Start();
        UpdateMaxButton();
    }

    private void FocusPage() => Site.View?.Focus(FocusState.Programmatic);

    /// <summary>Takes the page out of the window and closes it, not counting it as closing with the cross.</summary>
    public void ReleaseAndClose()
    {
        if (!IsClosed) Remember(save: true);
        if (Site.View is { } v) _host.Children.Remove(v);
        _closingQuietly = true;
        Close();
    }

    /// <summary>Program exit: the page closes properly (the engine finishes writing data).</summary>
    public void Shutdown()
    {
        _closingQuietly = true;
        try { Site.View?.Close(); } catch (Exception ex) { Journal.Log(ex); }
        try { Close(); } catch { /* already closed */ }
    }
}
