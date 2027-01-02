using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// The browser window (plan stage 2): its own header with tabs and window buttons, the address bar, the sidebar
/// with apps, tab pages. The look is that of MainWindow.xaml of the WPF version; no anti-flicker hacks.
/// </summary>
public sealed partial class MainWindow : Window
{
    public DialogHost Dialogs => _dialogs;

    private readonly UiSettings _ui;
    private readonly nint _hwnd;
    private readonly OverlappedPresenter _presenter;
    private readonly FullScreenGuard _fullScreenGuard;

    private readonly TabStrip _strip;
    private readonly Grid _pages = new();
    private PageView? _home; // not WebView2: its Close() would be called instead of ours (PageView.Close)
    private bool _homeReady;
    private BrowserTab? _active; // null — the start page is open

    private Grid _sidebar = null!, _corner = null!;
    private ScrollViewer _sidebarScroll = null!;
    private StackPanel _sitesPanel = null!;
    private Grid _profileButton = null!;
    private readonly Grid _profileBadge = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<AppTile> _tiles = new();
    /// <summary>The edge panel and app popup — one for all windows.</summary>
    private static EdgeController? _edge;

    private StackPanel _windowButtons = null!;
    private Grid _back = null!, _forward = null!, _reload = null!, _maxButton = null!, _historyButton = null!;
    private FontIcon _maxGlyph = null!;
    private TextBox _address = null!;

    /// <summary>
    /// An invisible element that holds focus while pages are swapped. Without it WinUI, hiding the focused page,
    /// moved focus to the address bar by itself: the full address flashed there and a selection stayed (docs/ARCHITECTURE.md, item 37).
    /// </summary>
    private readonly ContentControl _focusHolder = new()
    {
        IsTabStop = true, TabIndex = int.MaxValue, Width = 0, Height = 0, UseSystemFocusVisuals = false,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
    };
    private Border _addressFrame = null!;
    private FocusWave _addressWave = null!;
    private bool _windowActive;
    private Grid _addressInner = null!;
    private TextBlock _addressTitle = null!;
    private LinkStatus _linkStatus = null!;

    /// <param name="primary">The primary window (created by App; holds apps, tray, notifications, extensions) or an extra one (Ctrl+N).</param>
    /// <param name="owner">Page owner of an incognito window (<see cref="IncognitoSession"/>) or another profile's window (<see cref="OtherProfiles"/>); null — regular.</param>
    public MainWindow(UiSettings ui, bool primary = true, TabContext? owner = null)
    {
        InitializeComponent();
        _ui = ui;
        _owner = owner; // before building: buttons and title depend on it
        _isPrimary = primary;
        _vw = primary ? ExtVw : ++_vwSeq;
        All.Add(this);
        _hwnd = WindowNative.GetWindowHandle(this);
        if (IsIncognito) SetTitle(IncognitoTitle); // before the first show: the taskbar button appears with it

        // Own header, like WindowChrome of the WPF version: no Windows title bar, there is a resize border.
        _presenter = OverlappedPresenter.Create();
        _presenter.SetBorderAndTitleBar(true, false);
        var scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        _presenter.PreferredMinimumWidth = (int)(760 * scale);
        _presenter.PreferredMinimumHeight = (int)(480 * scale);
        AppWindow.SetPresenter(_presenter);
        _fullScreenGuard = new FullScreenGuard(_hwnd);
        // The window was moved to a monitor with another scale: the minimum size follows its scale (it used to be computed once).
        DpiGuard.Attach(_hwnd, () => _placingRect, k => UiThread.Post(() =>
        {
            _presenter.PreferredMinimumWidth = (int)(760 * k);
            _presenter.PreferredMinimumHeight = (int)(480 * k);
        }));
        Native.DarkFrame(_hwnd, 0x00111111);
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); }
        catch (Exception ex) { Journal.Log(ex); }

        if (primary)
        {
            _closedAway = StartsHidden && !StartsInTray;
            if (!StartsHidden) CloakUntilDrawn(); // PlaceAtStartup maximizes the window, and that shows it
            PlaceAtStartup();
        }

        _strip = new TabStrip(this, ui);
        Build();
        Root.SizeChanged += (_, _) => { UpdateCaption(); PlaceSide(); };
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange || e.DidPresenterChange) UpdateMaxButton();
            if (e.DidSizeChange || e.DidPresenterChange || e.DidVisibilityChange)
                OpenTrace.Step($"window {_vw}: {(AppWindow.IsVisible ? "visible" : "hidden")}, {_presenter.State}, {AppWindow.Size.Width}x{AppWindow.Size.Height}");
            if (e.DidSizeChange || e.DidPositionChange || e.DidPresenterChange) RememberPlace();
            if (e.DidVisibilityChange)
            {
                // A cloaked one updates the button when it comes on screen (Reveal).
                if (AppWindow.IsVisible && !_cloaked) RefreshTaskbarButton(); else TraceTaskbar("visibility changed");
            }
            // The window was minimized (Win+↓ included) or sent to tray: the popup from its sidebar must not hang over empty space.
            if ((e.DidPresenterChange || e.DidVisibilityChange) && !Shown && (_sidebarWindow ?? Primary) == this) _edge?.ClosePopupFrom(PopupSource.Sidebar);
        };
        Activated += (_, e) =>
        {
            _windowActive = e.WindowActivationState != WindowActivationState.Deactivated;
            UpdateAddressWave();
            if (_windowActive)
            {
                _lastActive = this;
                if (IsRegular) _lastRegular = this;
            }
            else _linkStatus?.Clear(); // switched to another program — the link address does not hang over the page
        };
        if (primary)
        {
            Session.Tabs = CollectAllTabs;
            Session.Windows = CollectWindows;
            Closed += (_, _) => App.ExitApp();
        }
        else Closed += (_, _) => OnSecondaryClosed();
    }

    // ───────────────────────────── layout ─────────────────────────────

    private void Build()
    {
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_strip.RowHeight) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // bookmarks bar
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        BuildFrame();
        BuildContent(); // below the bars: in full screen they slide out over the page
        BuildPeek();
        BuildSidebar();
        BuildTitleBar();
        BuildToolbar();
        BuildBookmarkBar();
        BuildOverlays(); // above the page: history and address bar suggestions
        BuildPageExtras();
        BuildTopLayers(); // above everything: the bookmark copy while dragging and dialogs
        BuildKeys();
        BuildCaptionMenu();
        PlaceSideButtons();
        SizeTitleButtons();
        UpdateBookmarksBar();
    }

    /// <summary>Top left corner (profile) and the sidebar with apps.</summary>
    private void BuildSidebar()
    {
        var width = SidebarHasApps ? Math.Clamp(_ui.SidebarWidth, 44, 120) * Math.Clamp(_ui.SidebarScale, 0.5, 3) : 44;

        // The corner above the sidebar: profile avatar. The window is dragged by the corner as well as by the header.
        var cornerGrid = _corner = new Grid { Width = width, Background = new SolidColorBrush(Colors.Transparent) };
        _profileButton = Look.Button(_profileBadge, 34, 30, "", ShowProfileMenu);
        _profileButton.Margin = new Thickness(0, 3, 0, 0);
        _profileButton.HorizontalAlignment = HorizontalAlignment.Center;
        _profileButton.VerticalAlignment = VerticalAlignment.Center;
        _profileButton.Visibility = Visibility.Collapsed;
        Hint.Attach(_profileButton, () => IsIncognito ? L.T("incognito.mode") : IsOther ? L.T("profiles.window_tip", ("name", WindowContext.Name)) : ProfileTip(), this, () => HintSide.Below);
        cornerGrid.Children.Add(_profileButton);
        Root.Children.Add(cornerGrid);

        _sidebar = new Grid { Width = width, Background = new SolidColorBrush(Colors.Transparent) };
        Grid.SetRow(_sidebar, 1);
        Grid.SetRowSpan(_sidebar, 3);
        _sidebar.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _sidebar.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        // Buttons above the apps. If the sidebar is hidden, they are at the right of the header (PlaceSideButtons).
        var top = _sideButtons = new StackPanel { Margin = new Thickness(0, 0, 0, 6) };
        _historyButton = Look.IconButton("", 38, 34, 15, "", ToggleHistory);
        _historyButton.HorizontalAlignment = HorizontalAlignment.Center;
        Hint.Attach(_historyButton, () => L.T("main_window.history_tip"), this, () => SideHint);
        BuildSyncButton();
        var gear = _gearButton = Look.IconButton("\uE713", 38, 34, 15, "", () => OpenSettings());
        gear.HorizontalAlignment = HorizontalAlignment.Center;
        Hint.Attach(gear, () => L.T("settings.title"), this, () => SideHint);
        BuildBellButton();
        foreach (var b in SideButtons) top.Children.Add(b);
        _sidebar.Children.Add(top);

        var scroll = _sidebarScroll = new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Visibility = SidebarHasApps ? Visibility.Visible : Visibility.Collapsed,
        };
        _sitesPanel = new StackPanel
        {
            Margin = new Thickness(0, 0, 0, 8),
            VerticalAlignment = _ui.SidebarAlign switch
            {
                SidebarAlign.Top => VerticalAlignment.Top,
                SidebarAlign.Center => VerticalAlignment.Center,
                _ => VerticalAlignment.Bottom,
            },
        };
        scroll.Content = _sitesPanel;
        Grid.SetRow(scroll, 1);
        _sidebar.Children.Add(scroll);
        Root.Children.Add(_sidebar);
    }

    /// <summary>Header: tabs over the full row height and window buttons on the right.</summary>
    private Grid _titleBar = null!;

    private void BuildTitleBar()
    {
        var bar = _titleBar = new Grid();
        Grid.SetColumn(bar, 1);
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _strip.Preview = new TabPreview(Root);
        _strip.Activated += tab => Activate(tab);
        _strip.CloseRequested += CloseTab;
        _strip.MenuRequested += ShowTabMenu;
        _strip.DraggedOutside += OnTabDraggedOutside;
        _strip.DraggedBack += TabGhost.Hide;
        _strip.DroppedOutside += OnTabDroppedOutside;
        _strip.NewTabClicked += () => OpenStart();
        // After relayout: a new tab gets its size only on the next layout pass.
        _strip.LayoutChanged += Session.SaveSoon; // a tab was opened, closed or moved
        _strip.LayoutChanged += () => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateCaption);
        bar.Children.Add(BuildTabRow());

        _windowButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0),
        };
        var buttons = _windowButtons;
        Grid.SetColumn(buttons, 1);

        // "Minimize to system tray": a rounded square with a down arrow — as in the WPF version.
        var stroke = new SolidColorBrush(Look.Muted);
        var trayIcon = new Canvas { Width = 11, Height = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        trayIcon.Children.Add(new Rectangle { Width = 11, Height = 11, RadiusX = 2.4, RadiusY = 2.4, StrokeThickness = 1, Stroke = stroke });
        trayIcon.Children.Add(new Microsoft.UI.Xaml.Shapes.Path
        {
            StrokeThickness = 1, Stroke = stroke, StrokeLineJoin = PenLineJoin.Round,
            StrokeStartLineCap = PenLineCap.Round, StrokeEndLineCap = PenLineCap.Round,
            Data = (Geometry)Microsoft.UI.Xaml.Markup.XamlBindingHelper.ConvertValue(typeof(Geometry), "M2.75,4.4 L5.5,7.15 L8.25,4.4"),
        });
        AddWindowButton(buttons, Look.Button(trayIcon, 34, 30, "", HideToTray),
            L.T("main_window.to_tray_tip"));
        AddWindowButton(buttons, Look.IconButton("", 34, 30, 10, "", () => _presenter.Minimize(), Look.Muted), L.T("common.minimize"));
        _maxButton = Look.IconButton("", 34, 30, 10, "", ToggleMaximize, Look.Muted);
        _maxGlyph = (FontIcon)_maxButton.Children[^1];
        Hint.Attach(_maxButton, () => _presenter.State == OverlappedPresenterState.Maximized ? L.T("common.restore_window") : L.T("common.maximize"),
            this, () => HintSide.Below);
        buttons.Children.Add(_maxButton);
        AddWindowButton(buttons, Look.IconButton("", 34, 30, 10, "", RequestClose, Look.Muted,
            hoverBackground: Color.FromArgb(0x4D, 0xFF, 0x57, 0x57), hoverForeground: Color.FromArgb(255, 0xFF, 0x8A, 0x8A)), L.T("common.close"));
        // Buttons are 4 px from the top and 6 px from the right edge; the cross is clickable on these margins too, to the very corner.
        foreach (var b in buttons.Children.OfType<FrameworkElement>()) b.VerticalAlignment = VerticalAlignment.Bottom;
        Look.ExtendToCorner((Grid)buttons.Children[^1], top: 4, right: 6);
        // Sidebar buttons, when it is hidden, go left of "Minimize to system tray".
        _titleButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed,
        };
        buttons.Children.Insert(0, _titleButtons);
        buttons.Children.Insert(0, _deviceButton); // whose tabs are shown — leftmost (MainWindow.DeviceTabs.cs)
        // More or fewer buttons (the sync icon appears by itself) — recompute what of the header drags the window.
        buttons.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateCaption);
        bar.Children.Add(buttons);
        Root.Children.Add(bar);
    }

    private StackPanel _sideButtons = null!, _titleButtons = null!;
    private Grid _gearButton = null!;
    private bool _buttonsInTitle, _quickHidden;

    /// <summary>Sidebar buttons top to bottom. An incognito window has no sync, notifications or profile history; another profile's window
    /// has its history.</summary>
    private Grid[] SideButtons => IsIncognito ? [_gearButton] : IsOther ? [_gearButton, _historyButton] : [_syncButton, _gearButton, _bellButton, _historyButton];

    /// <summary>Whether apps are visible on the sidebar (the sidebar exists and apps on it are not turned off).</summary>
    private bool SidebarHasApps => _ui.ShowSidebarPanel && _ui.ShowSidebar;

    /// <summary>Tooltips of sidebar buttons: right of the sidebar, and below when they are in the header.</summary>
    private HintSide SideHint => _ui.ShowSidebarPanel ? HintSide.Right : HintSide.Below;

    /// <summary>
    /// Sidebar present — buttons are on it (profile in the corner above), the top left corner of the page is rounded. No sidebar — both it
    /// and the rounding are removed, and the buttons are in the header: right to left profile, sync, settings, notifications, history.
    /// </summary>
    private void PlaceSideButtons()
    {
        if (_pageFullScreen) return; // panels are hidden; they get in place on leaving full screen
        var side = _ui.ShowSidebarPanel;
        _corner.Visibility = _sidebar.Visibility = side ? Visibility.Visible : Visibility.Collapsed;
        _contentBg.CornerRadius = _contentClip.CornerRadius = new CornerRadius(side ? 10 : 0, _side != null ? 10 : 0, 0, 0);
        var quick = _ui.ShowQuickButtons;
        if (_buttonsInTitle == !side && _quickHidden == !quick) return;
        _buttonsInTitle = !side;
        _quickHidden = !quick;
        Hint.HideNow();
        _syncFlyout?.Hide();
        _history?.Hide();
        _notifyPanel?.Hide();
        _corner.Children.Clear();
        _sideButtons.Children.Clear();
        _titleButtons.Children.Clear();
        // Top to bottom on the sidebar. All four can be removed by a setting — they stay in the profile menu (ShowProfileMenu).
        // History stays in another profile's window: whose history it is matters there.
        Grid[] buttons = quick ? SideButtons : IsOther ? [_historyButton] : [];
        foreach (var b in buttons) (b.Width, b.Height) = side ? (38, 34) : (34, TitleButtonHeight);
        _profileButton.Margin = new Thickness(0, side ? 3 : 0, 0, 0);
        if (side) _corner.Children.Add(_profileButton);
        foreach (var b in side ? buttons : buttons.Reverse()) (side ? _sideButtons : _titleButtons).Children.Add(b);
        if (!side)
        {
            _titleButtons.Children.Add(_profileButton);
            // A thin line separates them from the window buttons.
            _titleButtons.Children.Add(new Rectangle
            {
                Width = 1, Height = 16, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF)),
            });
        }
        _titleButtons.Visibility = side ? Visibility.Collapsed : Visibility.Visible;
        SizeTitleButtons();
        UpdateSyncButton(); // buttons removed or returned — the ring around the profile icon
    }

    /// <summary>Header button height: usually 30, less with low tabs — 4 px more above the buttons.</summary>
    private double TitleButtonHeight => Math.Min(30, _strip.RowHeight - 4);

    /// <summary>Fit header buttons to its height ("Tab height").</summary>
    private void SizeTitleButtons()
    {
        var height = TitleButtonHeight;
        var window = _windowButtons.Children.OfType<Grid>().Where(b => b != _deviceButton).ToList();
        foreach (var b in window) b.Height = height;
        window[^1].Height = height + 4; // the cross is clickable to the very top (Look.ExtendToCorner)
        if (_buttonsInTitle) foreach (var b in _titleButtons.Children.OfType<Grid>()) b.Height = height;
        // In the corner above the sidebar the profile icon has 3 px on top.
        _profileButton.Height = _buttonsInTitle ? height : Math.Min(30, _strip.RowHeight - 3);
    }

    private void AddWindowButton(Panel panel, FrameworkElement button, string tip)
    {
        Hint.Attach(button, tip, this, HintSide.Below);
        panel.Children.Add(button);
    }

    private Grid _toolbar = null!;

    /// <summary>Navigation bar: back, forward, reload and the address bar.</summary>
    private void BuildToolbar()
    {
        var bar = _toolbar = new Grid { Margin = new Thickness(8, 0, 12, 0) };
        Grid.SetRow(bar, 1);
        Grid.SetColumn(bar, 1);
        for (var i = 0; i < 3; i++) bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // page translation
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // extensions
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // downloads button

        _back = NavButton("", L.T("main_window.back_tip"), () => CurrentView?.CoreWebView2?.GoBack(), 0);
        _forward = NavButton("", L.T("main_window.forward_tip"), () => CurrentView?.CoreWebView2?.GoForward(), 1);
        _reload = NavButton("", L.T("main_window.reload_tip"), ReloadOrStop, 2, () => IsLoading ? L.T("main_window.stop_tip") : L.T("main_window.reload_tip"));
        bar.Children.Add(_back);
        bar.Children.Add(_forward);
        bar.Children.Add(_reload);
        WrapReloadButton(bar);

        // The address bar is a semi-transparent "pill": the panel background shows through. No focus border.
        var frame = new Border
        {
            Height = 32, Margin = new Thickness(10, 0, 0, 0), CornerRadius = new CornerRadius(16),
            Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)),
        };
        _addressFrame = frame;
        Grid.SetColumn(frame, 3);
        var inner = new Grid { Margin = new Thickness(16, 0, 10, 0) };
        _addressInner = inner;
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _address = new TextBox
        {
            PlaceholderText = L.T("main_window.address_placeholder"),
            FontSize = 14, BorderThickness = new Thickness(0), MinHeight = 0, Padding = new Thickness(0, 0, 6, 0),
            VerticalAlignment = VerticalAlignment.Center, IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            SelectionHighlightColor = Look.Brush(Look.SelectionColor),
            SelectionHighlightColorWhenNotFocused = Look.Brush(Look.SelectionColor),
        };
        Look.BareTextBox(_address);
        _address.KeyDown += Address_KeyDown;
        _address.CopyingToClipboard += (_, e) => { if (CopyAddress()) e.Handled = true; };
        _address.CuttingToClipboard += (_, e) => { if (!CopyAddress()) return; e.Handled = true; _address.SelectedText = ""; };
        GuardAddressFocus();
        _address.GotFocus += (_, _) =>
        {
            if (!_addressAllowed) { RejectAddressFocus(); return; }
            ShowAddress();
            UpdateSearchButtonsVisibility();
            UpdateAddressWave();
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (AddressFocused) _address.SelectAll(); // focus already left — nothing to select
            });
        };
        _address.LostFocus += (_, _) =>
        {
            HideSuggestions();
            // Typed text stays until Enter/Esc; an untouched address shrinks to the site again.
            if (!AddressTyped) ShowAddress();
            else UpdateAddressTitle();
            UpdateSearchButtonsVisibility();
            UpdateAddressWave();
        };
        _address.TextChanged += (_, _) =>
        {
            UpdateAddressTitle();
            OnAddressTextChanged();
        };
        inner.Children.Add(_address);
        InitSuggest(inner);

        // As in Yandex: the open page title in the middle of the bar (just a label) while the cursor is not in the bar.
        _addressTitle = new TextBlock
        {
            FontSize = 14, Foreground = new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        };
        inner.Children.Add(_addressTitle);
        inner.SizeChanged += (_, _) => UpdateAddressTitle();
        var waveHost = new Border();
        _addressWave = new FocusWave(waveHost, frame.CornerRadius.TopLeft);
        var layers = new Grid();
        layers.Children.Add(waveHost);
        layers.Children.Add(inner);
        frame.Child = layers;
        bar.Children.Add(frame);
        BuildTranslateButton(bar);
        BuildOwnerChip(BuildExtensionsBar(bar));
        BuildDownloadsButton(bar);
        Root.Children.Insert(Root.Children.IndexOf(_titleBar), bar); // below the header: tab emoji hang over onto the address bar
        Root.Children.Add(_focusHolder);
    }

    private Grid NavButton(string glyph, string tip, Action click, int column, Func<string>? tipNow = null)
    {
        var b = Look.IconButton(glyph, 32, 30, 13, tip, click);
        b.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(b, column);
        if (tipNow != null) Hint.Attach(b, tipNow, this, () => HintSide.Below);
        else Hint.Attach(b, tip, this, HintSide.Below);
        return b;
    }

    /// <summary>Page area: the top left corner is rounded, on a backing of the page color.</summary>
    private void BuildContent()
    {
        var content = _content = new Grid();
        Grid.SetRow(content, 3);
        Grid.SetColumn(content, 1);
        var corner = new CornerRadius(10, 0, 0, 0);
        content.Children.Add(_contentBg = new Border { CornerRadius = corner, Background = new SolidColorBrush(Look.ContentBg) });
        // Pages are clipped by the same rounding (in WinUI a page is part of the window, clipping works as for any element).
        content.Children.Add(_contentClip = new Border { CornerRadius = corner, Child = _pages });
        content.Children.Add(BuildLoading()); // above the page: a connected but still empty page would cover the label

        // Link address under the cursor — bottom left, as in the WPF version; the mouse passes through.
        _linkStatus = LinkStatus.For(content);
        ZoomPopup.Attach(_pages, content);
        Root.Children.Add(content);
    }

    private StackPanel _loading = null!;
    private FontIcon _loadingSpinner = null!;
    private LoadBar _loadingBar = null!;
    private TextBlock _loadingText = null!;
    private bool _loadingShown;

    /// <summary>In place of the page while a profile is opening — what exactly is being prepared and how much is unpacked.</summary>
    private StackPanel BuildLoading()
    {
        _loadingSpinner = new FontIcon
        {
            Glyph = "\uE72C", FontFamily = Look.IconFont, FontSize = 22, Width = 24, Height = 24, Foreground = Look.Brush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        _loadingText = new TextBlock
        {
            FontSize = 13, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Muted), HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center, MaxWidth = 460,
        };
        _loading = new StackPanel
        {
            Spacing = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false, Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 16, 0, 0), // height of the progress bar's room: icon and label stay exactly in the middle
        };
        _loading.Children.Add(_loadingSpinner);
        _loading.Children.Add(_loadingText);
        _loading.Children.Add(_loadingBar = new LoadBar());
        _loadingBar.Moved += UpdateLoading;
        return _loading;
    }

    /// <summary>A profile or incognito is opening in this window; null — nothing opens: ordinary tabs, navigations and one more window of the open profile.</summary>
    private OpenProgress? _opening;
    private long _openingSince, _loadingShownAt;
    /// <summary>The first page that never connected to the engine: what happened is shown in its place.</summary>
    private WebView2? _failed;

    /// <summary>A quick open does not flash the label: it appears if there is still nothing to show by then.</summary>
    private const int LoadingAfterMs = 300;

    /// <summary>The window starts opening a profile or incognito. Call right after <see cref="CreateHome"/>.</summary>
    private void StartOpening()
    {
        var context = WindowContext;
        var opening = _opening = new OpenProgress(IsIncognito, context.SessionExtensions != null, context.Engine.Unpacking);
        _openingSince = Environment.TickCount64;
        if (_loadingShown && _openingSince - _loadingShownAt < 100) HideLoading(); // shown in this same frame while the window changed profile — nobody saw it
        UpdateLoading();
        _ = WatchOpeningAsync(opening, context);
    }

    private async Task WatchOpeningAsync(OpenProgress opening, TabContext context)
    {
        try
        {
            var showing = ShowInTimeAsync(opening);
            await context.Engine.Env;
            opening.Done(OpenStage.Data);
            UpdateLoading();
            if (context.SessionExtensions is { } extensions)
            {
                await extensions.ReadyAsync();
                opening.Done(OpenStage.Extensions);
                UpdateLoading();
            }
            await showing;
        }
        catch (OperationCanceledException) { /* the profile was closed before the engine was ready */ }
        catch { /* the engine did not start: already in the log, and the page that needs it will say so */ }
    }

    private async Task ShowInTimeAsync(OpenProgress opening)
    {
        await Task.Delay(LoadingAfterMs + 20);
        if (_opening == opening) UpdateLoading();
    }

    /// <summary>A page is connected: this window's engine works.</summary>
    private void EngineStarted(TabContext context)
    {
        if (context.Other?.Opening is { } other)
        {
            other.Done(OpenStage.Engine);
            UpdateLoading();
        }
        if (_opening == null || context != WindowContext) return;
        _opening.Done(OpenStage.Engine);
        UpdateLoading();
    }

    /// <summary>The window's first page has something to show — or there is nothing to show and no point waiting.</summary>
    private void FirstPageReady()
    {
        if (_firstPage.TrySetResult()) OpenTrace.Step($"window {_vw}: the first page has something to show");
        if (_opening == null) return;
        _opening = null;
        UpdateLoading();
    }

    /// <summary>A page failed to connect the second time too. During opening there would be emptiness in its place — instead it says what happened.</summary>
    private void Fail(WebView2? view)
    {
        if (view == null || _opening == null || view != CurrentView) return;
        _failed = view;
        UpdateLoading();
    }

    /// <summary>
    /// Label and progress bar — only while a profile or incognito opens, until the window's first page has something to show. An ordinary
    /// page load shows nothing over it: the tab icon tells about it.
    /// </summary>
    internal void UpdateLoading()
    {
        if (_loading == null || _closed) return;
        // A tab of a password-protected profile whose data is still being unpacked.
        var other = _active is { IsSettings: false, Drawn: false } tab ? tab.Context.Other?.Opening : null;
        var opening = other ?? _opening;
        var none = CurrentView == null;
        var failed = !none && _failed == CurrentView;
        // No profile yet or its data is being unpacked — that takes long, label at once. Already shown — stays.
        var show = none || failed || other != null || _opening != null && _active is not { IsSettings: true }
            && (_loadingShown || WindowContext.Engine.Preparing || Environment.TickCount64 - _openingSince >= LoadingAfterMs);
        _loadingBar.Watch(show && !none && !failed ? opening : null);
        if (show) _loadingText.Text = none ? L.T("open_progress.profile") : failed ? FailedText : opening!.Text;
        _loadingSpinner.Visibility = failed ? Visibility.Collapsed : Visibility.Visible;
        if (_loadingShown == show) return;
        if (!show) { HideLoading(); return; }
        _loadingShown = true;
        _loading.Visibility = Visibility.Visible;
        _loadingShownAt = Environment.TickCount64;
        if (_opening != null) OpenTrace.Step($"window {_vw}: opening label shown");
        TabStrip.Spin(_loadingSpinner);
        Motion.VisualOf(_loadingSpinner).CenterPoint = new System.Numerics.Vector3(12, 12, 0);
    }

    private void HideLoading()
    {
        _loadingShown = false;
        _loading.Visibility = Visibility.Collapsed;
        Motion.VisualOf(_loadingSpinner).StopAnimation("RotationAngleInDegrees");
    }

    private static readonly string FailedText = L.T("main_window.engine_not_responding");

    /// <summary>The start page already shows something (or did not open).</summary>
    private bool _homeDrawn;

    /// <summary>Profile opening in this window: first page shown; time to connect the start page; start page loaded.</summary>
    private TaskCompletionSource _firstPage = Signal(), _homeGo = Signal(), _homeLoaded = Signal();

    /// <summary>The waiter continues later, not inside whoever reported: otherwise the edge panel would be built right in the page handler.</summary>
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Everything opened after the first page (start page, apps, extensions) is started.</summary>
    private TaskCompletionSource _restLoaded = Signal();
    internal static Task RestLoaded => Primary?._restLoaded.Task ?? Task.CompletedTask;

    /// <summary>The primary window's first page already has something to show.</summary>
    internal static Task FirstPageShown => Primary?._firstPage.Task ?? Task.CompletedTask;

    private void MarkDrawn(WebView2 view, BrowserTab? tab)
    {
        if (tab != null)
        {
            if (tab.Drawn) return;
            tab.Drawn = true;
            if (tab.Context.Other is { Opening: not null } other)
            {
                other.Opening = null; // from here its pages load as ordinary ones
                UpdateLoadingOf(tab.Context);
            }
        }
        else
        {
            if (_home != view || _homeDrawn) return;
            _homeDrawn = true;
            if (WindowContext.Other is { Opening: not null } other)
            {
                other.Opening = null;
                UpdateLoadingOf(WindowContext);
            }
        }
        var w = Host(tab);
        if (view != w.CurrentView) return;
        w.FirstPageReady();
    }

    /// <summary>
    /// A page has something to show once its markup is read. A big page renders earlier, in parts — then 0.7 s after the first data.
    /// </summary>
    private void WatchDrawn(WebView2 view, BrowserTab? tab)
    {
        var cw = view.CoreWebView2;
        cw.DOMContentLoaded += (_, _) => MarkDrawn(view, tab);
        cw.NavigationCompleted += (_, _) => MarkDrawn(view, tab);
        cw.ContentLoading += async (_, _) =>
        {
            if (tab?.Drawn ?? _homeDrawn) return;
            await Task.Delay(700);
            if (tab == null ? _home == view : !tab.Removed) MarkDrawn(view, tab);
        };
    }

    // ───────────────────────────── the window is shown already rendered ─────────────────────────────

    private bool _cloaked, _frontOnReveal;

    /// <summary>
    /// The window is created cloaked (DWM cloak): Windows considers it shown, but it is not on screen until the first frame is rendered
    /// (<see cref="RevealWhenDrawn"/>). Whatever happens, it appears within 5 s.
    /// </summary>
    private void CloakUntilDrawn()
    {
        if (_cloaked) return;
        _cloaked = true;
        TraceTaskbar("cloaking");
        _frontOnReveal = false;
        Native.Cloak(_hwnd, true);
        RevealAfter(5000);
    }

    /// <summary>Ready to show: appears once what was just done is rendered. <paramref name="front"/> — and comes on top with focus.</summary>
    internal void RevealWhenDrawn(bool front = false)
    {
        if (!_cloaked) return;
        _frontOnReveal |= front;
        var frames = 0;
        void Next(object? sender, object e)
        {
            // Rendering comes before a frame: on the third, two frames are already out (the second holds what was recalculated from the first's sizes).
            if (_cloaked && ++frames < 3) return;
            CompositionTarget.Rendering -= Next;
            Reveal();
        }
        CompositionTarget.Rendering += Next;
        RevealAfter(1000);
    }

    private void RevealAfter(int ms)
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(ms);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Reveal();
        timer.Start();
    }

    private void Reveal()
    {
        if (!_cloaked) return;
        _cloaked = false;
        if (_closed) return;
        Native.Cloak(_hwnd, false);
        OpenTrace.Step($"window {_vw}: appeared on screen rendered");
        RefreshTaskbarButton();
        if (_frontOnReveal && Shown) Native.SetForegroundWindow(_hwnd);
    }

    private int _taskbarRefresh;

    /// <summary>
    /// The window came on screen. Once its taskbar button stayed icon-wide, without a caption (docs/ARCHITECTURE.md, item 64). The taskbar
    /// recomputes the button when the title changes, so once everything settles the title becomes a space longer once, briefly: the button
    /// neither vanishes nor moves.
    /// </summary>
    private async void RefreshTaskbarButton()
    {
        var refresh = ++_taskbarRefresh;
        TraceTaskbar("window came on screen");
        try
        {
            await Task.Delay(1200); // the new button animation is over
            if (Stale()) return;
            var title = Title;
            // The taskbar shows nothing after the last " - " (item 40), so the space goes before it.
            var label = title.EndsWith(TitleSuffix, StringComparison.Ordinal) ? title[..^TitleSuffix.Length] : title;
            var longer = label + "\u00A0" + title[label.Length..];
            Title = longer;
            await Task.Delay(300);
            if (_closed || App.IsExiting || Title != longer) return; // the page has already set its own
            Title = title;
            TraceTaskbar("caption recomputed");
        }
        catch (Exception ex) { Journal.Log(ex); } // the window is closing

        bool Stale() => refresh != _taskbarRefresh || _closed || App.IsExiting || _cloaked || !AppWindow.IsVisible;
    }

    /// <summary>
    /// Everything the taskbar button depends on goes to the open trace: to investigate if it stays captionless again. Of the title
    /// only the length, and for a password-protected profile not even that.
    /// </summary>
    private void TraceTaskbar(string what)
    {
        var title = Session.Profile is { HasPassword: true } || WindowContext.Profile is { HasPassword: true } || _active?.Context.Profile is { HasPassword: true } ? "not recorded" : Title.Length + " chars";
        OpenTrace.Step($"window button {_vw}: {what}; cloaked — {(Native.IsCloaked(_hwnd) ? "yes" : "no")}, shown — {(AppWindow.IsVisible ? "yes" : "no")}, "
            + $"{_presenter.State}, title — {title}");
    }

    /// <summary>What was just done is rendered (in a hidden window too); no longer than a second.</summary>
    internal static async Task NextFrameAsync()
    {
        var drawn = new TaskCompletionSource();
        var frames = 0;
        void Next(object? sender, object e) { if (++frames >= 3) drawn.TrySetResult(); }
        CompositionTarget.Rendering += Next;
        try { await Task.WhenAny(drawn.Task, Task.Delay(1000)); }
        finally { CompositionTarget.Rendering -= Next; }
    }

    // ───────────────────────────── profile and apps ─────────────────────────────

    /// <summary>The edge panel once built: at start the window is on screen before it. null — the program is closing.</summary>
    internal static async Task<EdgeController?> EdgeReadyAsync()
    {
        for (var i = 0; i < 100 && _edge == null && !App.IsExiting; i++) await Task.Delay(50);
        return App.IsExiting ? null : _edge;
    }

    public static void SetEdge(EdgeController edge)
    {
        _edge = edge;
        // Windows and settings open in them could appear before the panel (startup order).
        foreach (var w in All) w.WatchEdgePlacement();
        // The popup from a sidebar opens at the window whose sidebar it was opened from (the primary by default).
        edge.SidebarAnchor = () => SidebarWindow?.SidebarAnchor();
        edge.SidebarMore = AnySidebarMore;
        edge.SidebarDragTarget = p =>
        {
            foreach (var w in All)
                if (w.SidebarDragTarget(p) is { } t) { _sidebarWindow = w; return t; }
            return null;
        };
    }

    /// <summary>
    /// Shows the open profile (Session): its avatar, sidebar apps, start page and the tabs
    /// that were open when the profile was left.
    /// </summary>
    /// <param name="frames">Frame pictures the profile was closed with.</param>
    public void OpenProfile(ProfileInfo profile, IReadOnlyList<Site> sites, SavedFrames frames)
    {
        ShowProfileBadge(profile);
        BuildSites(sites);
        RenderExtensionsBar(); // pinned ones are visible at once, and extensions start later
        var home = CreateHome();
        StartOpening();
        _savedFrames = frames;
        OpenFrame();
        RestoreSession();
        if (_reopenSettings) { _reopenSettings = false; OpenSettings(); }
        _ = StartHomeAsync(home);
        _ = LoadRestAsync(home);
        // Bookmark auto-import — right when the profile opens (the first check used to be 10 minutes later and never happened in short runs).
        if (_isPrimary) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = SyncBookmarksAsync());
        // The copy of a tab dragged out of the strip — its window is created in advance while the program is idle.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try { if (!App.IsExiting) TabGhost.Prepare(); } catch (Exception ex) { Journal.Log(ex); }
        });
        _ = ShowTransferResultAsync();
    }

    /// <summary>
    /// What opens after the first page, in order: the start page (if a tab is open), "load at startup" apps, extensions. Each step
    /// waits for the previous one but no longer than a limit: a hung site does not hold the rest.
    /// </summary>
    private async Task LoadRestAsync(PageView home)
    {
        var rest = _restLoaded = Signal();
        try
        {
            if (!await FirstPageAsync(home)) return;
            _homeGo.TrySetResult();
            if (_active != null) await Task.WhenAny(_homeLoaded.Task, Task.Delay(1500));
            var edge = await EdgeReadyAsync();
            if (_home != home) return;
            if (edge != null) await Task.WhenAny(edge.PreloadSitesAsync(), Task.Delay(300)); // too early for them right after launch — extensions do not wait
            if (_home != home) return;
            await StartExtensionsAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { rest.TrySetResult(); }
    }

    /// <summary>The first page has something to show, or 4 s passed since the engine was ready. false — the profile or window is already closed.</summary>
    private async Task<bool> FirstPageAsync(PageView home)
    {
        var first = _firstPage;
        if (_active is { IsSettings: true }) return true;
        try { await home.Context.Engine.Env; } catch { return _home == home; } // did not start — those who need it will say so
        await Task.WhenAny(first.Task, Task.Delay(4000));
        return _home == home;
    }

    /// <summary>Apps on the sidebar; a click opens the app popup at the sidebar.</summary>
    private void BuildSites(IReadOnlyList<Site> sites)
    {
        _sites = sites;
        _notifier.LoadHistory(Session.Data.Notifications ?? new());
        foreach (var r in _notifier.History) r.AppIcon = r.SiteId?.StartsWith("ext:") == true
            ? ExtensionLibrary.Find(r.SiteId[4..]) is { } extension ? ExtensionsHub.Icon(extension) : null
            : FindSite(r.SiteId)?.Icon;
        RebuildSidebar();
    }

    /// <summary>Where the sidebar is on screen — the popup opens from it; null if the window is not visible.</summary>
    private PopupAnchor? SidebarAnchor()
    {
        if (!SidebarHasApps || !AppWindow.IsVisible || _presenter.State == OverlappedPresenterState.Minimized) return null;
        if (_sidebar.XamlRoot == null || Native.MonitorOf(_hwnd) is not { } m) return null;
        return new PopupAnchor(PopupSource.Sidebar, m, Native.ElementRect(_sidebar, _hwnd), EdgeSide.Left);
    }

    // ───────────────────────────── start page and tabs ─────────────────────────────

    /// <summary>Whose pages the window itself opens: "+", address bar, bookmarks, history. Links from a page take the page's owner.</summary>
    internal TabContext WindowContext => _owner ?? TabContext.Open;

    /// <summary>Whose tab it is, if it is special in this window.</summary>
    internal TabOwner? OwnerOf(BrowserTab tab) => _strip.SpecialOwner(tab);

    private WebView2? CurrentView => _active?.View ?? _home;

    /// <summary>
    /// The start page is not a tab (as in the WPF version): it is in the page area while no tab is open
    /// or "+" was pressed. A navigation from it by a link opens a new tab, and it stays the start page.
    /// </summary>
    private PageView CreateHome()
    {
        TabloPage.Warm();
        var home = new PageView(WindowContext);
        _home = home;
        _homeReady = _homeDrawn = false;
        (_firstPage, _homeGo, _homeLoaded) = (Signal(), Signal(), Signal());
        _pages.Children.Insert(0, home);
        return home;
    }

    /// <summary>Connects the start page to the engine. A tab is open — after its page, not to take its time; needed earlier — at once.</summary>
    private async Task StartHomeAsync(PageView home)
    {
        var attached = false;
        try
        {
            if (_active is { IsSettings: false }) await Task.WhenAny(_homeGo.Task, FirstPageAsync(home));
            if (_home != home) return;
            OpenTrace.Step($"window {_vw}: connecting the start page");
            var engine = home.Context.Engine; // starts while data is being read
            await home.Context.ReadyAsync();
            if (_home != home) return;
            await engine.AttachAsync(home);
            attached = true;
            if (_home != home) return; // the profile has already changed
            EngineStarted(home.Context);
            var cw = home.CoreWebView2;
            AttachCommon(home, null);
            AttachImageMenu(cw, home.Context, () => home, address => OpenTab(address, home.Context, activate: true), () => this, fromApp: false);
            AttachPasteImageSearch(cw, home.Context);
            SearchDroppedImage(home, () => this);
            var ownNavigation = true; // the very first navigation loads the start page itself; any foreign address after it is a link
            cw.NavigationStarting += (_, e) =>
            {
                if (ownNavigation) { ownNavigation = false; return; }
                if (e.Cancel) return; // already handled (a settings link — AttachPageExtras)
                if (e.IsRedirected || UrlUtil.IsStartPage(e.Uri, _ui.StartUrl)) return;
                e.Cancel = true;
                var target = e.Uri;
                DispatcherQueue.TryEnqueue(() => { if (_home == home && !TryOpenInBackground(null, target, home.Context)) OpenTab(target, home.Context, activate: true); });
            };
            OpenTrace.Once("start page: connected");
            cw.NavigationCompleted += (_, _) => { OpenTrace.Once("start page: loaded"); _homeReady = true; _homeLoaded.TrySetResult(); _startLoadedAt = DateTime.UtcNow; if (_active == null) QueueTint(); };
            if (home.Context.SessionExtensions is { } extensions)
            {
                await extensions.ReadyAsync();
                if (_home != home) return;
            }
            cw.Navigate(UrlUtil.TryNormalizeSite(_ui.StartUrl) ?? UiSettings.DefaultStartUrl);
            if (_active == null) FocusAttachedPage(home);
            _owner?.Other?.Extensions.Start(); // after the first page, as in the open profile
        }
        catch (OperationCanceledException) when (LeftAlone(home)) { /* the profile was closed before the engine was ready */ }
        catch (Exception ex)
        {
            Journal.Log(ex);
            Fail(home);
            MarkDrawn(home, null); // nothing to show, but nothing to wait for either
            if (!attached && ex is TimeoutException) LoadWhenLate(home, () => _home == home && !LeftAlone(home), () => _ = StartHomeAsync(home));
        }
    }

    /// <summary>
    /// Connecting was cancelled, and rightly: the page or profile was closed, or its data did not unpack (App reports that). A cancel for a live
    /// page is an error: once the incognito start page stayed black that way, with nothing in the log.
    /// </summary>
    private bool LeftAlone(PageView page) =>
        _closed || page.LeftAlone;

    /// <summary>Focus could not be given while the page was connecting to the engine. Connected — give it, if it was not moved elsewhere.</summary>
    private void FocusAttachedPage(WebView2 view)
    {
        if (_focusHolder.FocusState != FocusState.Unfocused) view.Focus(FocusState.Programmatic);
    }

    /// <summary>Opens an address in a new tab (after the open one) and shows the window.</summary>
    public void OpenUrl(string url) => OpenUrl(url, WindowContext);

    /// <param name="context">Whose page asks to open the address.</param>
    internal void OpenUrl(string url, TabContext context)
    {
        OpenTab(url, context, activate: true);
        BringToFront();
    }

    /// <summary>
    /// Opens a tab. <paramref name="url"/> — null: the page connects to the engine but does not navigate
    /// (the caller works with it further — e.g. sends an image to search); wait on <see cref="BrowserTab.Loaded"/>.
    /// </summary>
    /// <param name="context">Whose tab: the owner of the page it was opened from, and if the window itself opens — <see cref="WindowContext"/>.</param>
    private BrowserTab OpenTab(string? url, TabContext context, bool activate, BrowserTab? after = null, bool hold = false, PageView? view = null)
    {
        // The incognito session whose page asks for a tab has ended (or restarted after an engine crash) — the tab goes into the running one.
        object? seat = null;
        if (view == null && !IsIncognito && context.IsIncognito && context != IncognitoSession.Current) context = IncognitoSession.Enter(seat = new object());
        // The same with another profile. It can no longer be opened — the tab stays empty but does not open in a foreign profile.
        var otherSeat = new object();
        if (view == null && context is { Other: not null, IsClosed: true, Profile: { } owner }) context = OtherProfiles.Enter(owner, otherSeat) ?? context;
        // view — a page already created and put into the window (OpenBlankAsync).
        var tab = view == null ? new BrowserTab(context) : new BrowserTab(view);
        Hold(tab); // released in RemoveTab
        context.Other?.Leave(otherSeat);
        if (seat != null) IncognitoSession.Leave(seat);
        (tab.Url, tab.Loading, tab.Owner, tab.Held) = (url ?? "", true, this, hold && !activate);
        tab.Drawn = url == null; // the caller opens the page, it may stay empty — nothing to wait for
        if (view == null) _pages.Children.Add(tab.View);
        var anchor = after ?? _active;
        var index = anchor != null ? _strip.Tabs.ToList().IndexOf(anchor) + 1 : _strip.Tabs.Count;
        _strip.Add(tab, index);
        if (activate) Activate(tab);
        tab.Loaded = LoadTabAsync(tab, url);
        if (view == null && context is { Other: not null, IsClosed: true })
            UiThread.Post(() => // not before the caller gets the tab
            {
                if (tab.Removed || App.IsExiting) return;
                var host = Host(tab);
                host.CloseTabNow(tab);
                _ = host._dialogs.Info(L.T("tabs.open_failed_title"), L.T("tabs.open_failed_profile_closing", ("name", context.Name)));
            });
        return tab;
    }

    /// <summary>
    /// A background tab (middle click on a link or bookmark, "Open all"): the page loads at once — ready by opening time,
    /// but video, audio and page sound do not start until the tab is shown (<see cref="BrowserTab.Held"/>, WPF: PreloadTabAsync).
    /// Title before loading — from the bookmark (or the site), icon — the one saved for this address.
    /// </summary>
    private BrowserTab OpenBackgroundTab(string url, string? title, TabContext context, BrowserTab? after)
    {
        var tab = OpenTab(url, context, activate: false, after: after, hold: true);
        tab.Title = string.IsNullOrWhiteSpace(title) ? UrlUtil.HostOf(url) : title.Trim();
        _strip.Refresh(tab);
        _ = PendingIconAsync(tab);
        Session.SaveSoon();
        return tab;
    }

    /// <summary>
    /// While a background tab has not been shown (page hidden), its video and audio do not start: play() waits, what
    /// started by itself (autoplay) is paused, Web Audio sound (AudioContext) is suspended. On first show
    /// (visibilitychange → visible, or the __mbReleaseHold call from Activate) everything postponed starts. The script works in frames
    /// too (embedded players). If the page is somehow not hidden — it holds nothing.
    /// </summary>
    internal const string HoldMediaScript = """
        (function () {
          if (document.visibilityState !== 'hidden' || window.__mbReleaseHold) return;
          var P = HTMLMediaElement.prototype, play = P.play, held = true, waiting = [], contexts = [];
          P.play = function () {
            if (!held) return play.apply(this, arguments);
            var el = this;
            return new Promise(function (res, rej) { waiting.push([el, res, rej]); });
          };
          function stop(e) {
            var el = e.target;
            if (!held || !(el instanceof HTMLMediaElement)) return;
            el.pause();
            waiting.push([el, null, null]);
          }
          window.addEventListener('play', stop, true);
          var AC = window.AudioContext, resume = AC && AC.prototype.resume;
          if (AC) {
            AC.prototype.resume = function () {
              if (!held) return resume.apply(this, arguments);
              var c = this;
              return new Promise(function (res, rej) { contexts.push([c, res, rej]); });
            };
            var Held = new Proxy(AC, {
              construct: function (t, a, nt) {
                var c = Reflect.construct(t, a, nt);
                if (held) { try { c.suspend(); } catch (e) {} contexts.push([c, null, null]); }
                return c;
              }
            });
            if (window.webkitAudioContext === AC) window.webkitAudioContext = Held;
            window.AudioContext = Held;
          }
          function release() {
            if (!held) return;
            held = false;
            document.removeEventListener('visibilitychange', onVisible);
            window.removeEventListener('play', stop, true);
            var list = waiting, seen = [];
            waiting = [];
            list.forEach(function (w) {
              var p = seen.indexOf(w[0]) >= 0 && !w[0].paused ? Promise.resolve() : play.call(w[0]);
              seen.push(w[0]);
              if (w[1]) p.then(w[1], w[2]); else p.catch(function () {});
            });
            var cs = contexts;
            contexts = [];
            cs.forEach(function (w) {
              var p = w[0].state === 'closed' ? Promise.resolve() : resume.call(w[0]);
              if (w[1]) p.then(w[1], w[2]); else p.catch(function () {});
            });
          }
          function onVisible() { if (document.visibilityState === 'visible') release(); }
          document.addEventListener('visibilitychange', onVisible);
          window.__mbReleaseHold = release;
        })();
        """;

    /// <summary>A background tab was shown for the first time: postponed video and sound start, new pages do not need the hold script.</summary>
    private static void ReleaseHold(BrowserTab tab)
    {
        if (!tab.Held) return;
        tab.Held = false;
        if (TryCore(tab.View) is not { } cw) return; // the page is still being created — LoadTabAsync will see nothing needs holding
        try
        {
            if (tab.HoldScriptId is { } id) cw.RemoveScriptToExecuteOnDocumentCreated(id);
            tab.HoldScriptId = null;
            // Normally the page releases everything on show itself (visibilitychange); the call is in case the event did not come.
            _ = cw.ExecuteScriptAsync("window.__mbReleaseHold && window.__mbReleaseHold()");
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async Task PendingIconAsync(BrowserTab tab)
    {
        try
        {
            var icon = await tab.Context.IconForAsync(tab.Url);
            if (icon != null && !tab.Removed && tab.Icon.Source == null) Host(tab)._strip.SetIcon(tab, icon);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Record into the tab owner's history: it opened a page (start and empty ones are not recorded).</summary>
    private void RecordHistory(BrowserTab tab)
    {
        if (tab.Removed || !IsSaved(tab.Url) || UrlUtil.IsStartPage(tab.Url, _ui.StartUrl)) return;
        tab.Context.Store.RecordVisit(tab.Url, tab.Title, null);
    }

    /// <summary><see cref="PageView.LoadWhenLate"/>, and the error label in this window is removed.</summary>
    private void LoadWhenLate(PageView view, Func<bool> stillNeeded, Action load) => view.LoadWhenLate(stillNeeded, () =>
    {
        if (_failed == view) _failed = null;
        UpdateLoading();
        load();
    });

    /// <summary>A tab with an error came alive: the last address asked of it is opened.</summary>
    private void LoadLate(BrowserTab tab, string? url)
    {
        var w = Host(tab);
        if (w._failed == tab.View) { w._failed = null; w.UpdateLoading(); }
        // Without an address another page opens the tab; it was already told there is no window, but the tab has an address.
        url ??= IsSaved(tab.Url) ? tab.Url : null;
        tab.Title = "";
        tab.Loading = true;
        w._strip.Refresh(tab);
        if (tab == w._active) { w.UpdateReloadGlyph(); w.SetTitle(TitleOf(tab)); }
        tab.Loaded = LoadTabAsync(tab, url);
    }

    private async Task LoadTabAsync(BrowserTab tab, string? url)
    {
        var attached = false;
        try
        {
            var engine = tab.Context.Engine; // starts while data is being read
            await tab.Context.ReadyAsync();
            if (tab.Removed) return;
            await engine.AttachAsync(tab.View);
            attached = true;
            if (tab.Removed) return;
            Host(tab).EngineStarted(tab.Context);
            var cw = tab.View.CoreWebView2;
            // The tab can be moved to another window — handlers address the window where it is now (Host), not this one.
            AttachCommon(tab.View, tab);
            AttachImageMenu(cw, tab.Context, () => tab.View, address => Host(tab).OpenTab(address, tab.Context, activate: true, after: tab), () => Host(tab), fromApp: false, tab);
            SearchDroppedImage(tab.View, () => Host(tab)); // the start page can also be an ordinary tab
            WireTabAudio(tab, cw);
            WireTranslation(tab, cw);
            // The page closes itself (window.close() after sign-in): the engine asks only about what it is allowed to close.
            cw.WindowCloseRequested += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!tab.Removed) Host(tab).CloseTab(tab); });
            cw.NavigationStarting += (_, _) => { var w = Host(tab); tab.Loading = true; w._strip.Refresh(tab); w.UpdateReloadGlyph(); };
            OpenTrace.Once("tab: first connected");
            cw.NavigationCompleted += (_, e) =>
            {
                OpenTrace.Once("tab: first loaded");
                var w = Host(tab);
                tab.Loading = false;
                w._strip.Refresh(tab);
                w.UpdateReloadGlyph();
                if (e.IsSuccess) w.RecordHistory(tab);
                CaptureLoaded(tab);
                DomainIcon.Run(cw, e); // a site without its own icon — the main domain icon or a logo from the page
            };
            cw.DocumentTitleChanged += (_, _) =>
            {
                var w = Host(tab);
                tab.Title = cw.DocumentTitle ?? "";
                w._strip.Refresh(tab);
                tab.Context.Store.UpdateTitle(tab.Url, tab.Title);
                if (tab == w._active) { w.UpdateAddressTitle(); w.SetTitle(TitleOf(tab)); }
            };
            cw.SourceChanged += (_, _) =>
            {
                var w = Host(tab);
                tab.Url = cw.Source ?? "";
                w._strip.Refresh(tab);
                if (tab == w._active) { w.ShowAddress(); w.UpdateStar(); }
                // Single-page sites change the address without a new load — in tabs that is a visit too.
                w.RecordHistory(tab);
                Session.SaveSoon();
            };
            cw.FaviconChanged += async (_, _) =>
            {
                try
                {
                    using var stream = await cw.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
                    if (stream == null || stream.Size == 0) { Host(tab)._strip.SetIcon(tab, null); return; }
                    var (url, store) = (tab.Url, tab.Context.Store);
                    using var memory = new System.IO.MemoryStream();
                    await stream.AsStreamForRead().CopyToAsync(memory);
                    var png = memory.ToArray();
                    var icon = await TabIcons.DecodeAsync(png);
                    Host(tab)._strip.SetIcon(tab, icon);
                    if (tab.Removed) return;
                    TabIcons.Save(store.Files, url, png);
                    // A bookmarked page — the icon goes to its address too: pages of one site may have their own.
                    // The bookmark address may differ from the tab's (Notion redirects to another domain) — write under the bookmark address.
                    foreach (var saved in store.Bookmarks?.UrlsOfPage(url) ?? []) BookmarkIcons.SavePage(store.Files, saved, png);
                }
                catch (Exception ex) { Journal.Log(ex); }
            };
            if (tab.Held)
            {
                try
                {
                    var id = await cw.AddScriptToExecuteOnDocumentCreatedAsync(HoldMediaScript);
                    // While the script was being added, the tab was already opened — new pages do not need it.
                    if (tab.Held) tab.HoldScriptId = id;
                    else cw.RemoveScriptToExecuteOnDocumentCreated(id);
                }
                catch (Exception ex) { Journal.Log(ex); }
                if (tab.Removed) return;
            }
            if (url != null && tab.Context.SessionExtensions is { } extensions)
            {
                await extensions.ReadyAsync();
                if (tab.Removed) return;
            }
            if ((tab.NextUrl ?? url) is { } go)
            {
                tab.NextUrl = null;
                cw.Navigate(go);
            }
            else
            {
                tab.Loading = false;
                Host(tab)._strip.Refresh(tab);
            }
            if (Host(tab) is var host && tab == host._active) host.FocusAttachedPage(tab.View);
        }
        catch (OperationCanceledException) when (tab.Removed || LeftAlone(tab.View)) { /* the profile or tab was closed before the engine was ready: the tab's address and title are left alone — they are saved */ }
        catch (Exception ex)
        {
            Journal.Log(ex);
            // The page was not created — say so on the tab instead of spinning forever (WPF: "Error: …").
            if (!tab.Removed)
            {
                var w = Host(tab);
                tab.Loading = false;
                tab.Title = L.T("tabs.error_title", ("error", ex.Message));
                w._strip.Refresh(tab);
                if (tab == w._active) { w.UpdateReloadGlyph(); w.SetTitle(TitleOf(tab)); }
                w.Fail(tab.View);
                MarkDrawn(tab.View, tab);
                if (!attached && ex is TimeoutException) LoadWhenLate(tab.View, () => !tab.Removed && !Host(tab).LeftAlone(tab.View), () => LoadLate(tab, url));
            }
        }
    }

    /// <summary>The page loaded on screen: first snapshot for the hover card — once it has rendered.</summary>
    private async void CaptureLoaded(BrowserTab tab)
    {
        await Task.Delay(1500);
        if (!tab.Removed && !tab.Loading && Host(tab) is { Shown: true } w && w._active == tab) await TabPreview.CaptureAsync(tab);
    }

    /// <summary>Common to the start page and tabs: link address, new windows, "back" and "forward" buttons.</summary>
    private void AttachCommon(PageView view, BrowserTab? tab)
    {
        var cw = view.CoreWebView2;
        cw.Settings.IsStatusBarEnabled = false;
        WatchDrawn(view, tab);
        PageMenu.Attach(cw); // before extensions: they add items to the same menu
        AttachExtensions(view, tab);
        WireDownloads(cw, view.Context, tab);
        WireTabNotifications(cw, tab);
        NotifyPermission.EngineStarted(view.Context, cw);
        AttachPageExtras(cw, view.Context, tab, null);
        if (tab == null) TabloPage.OnWallpaper(cw, () => { if (_home == view) { OpenTrace.Step("start page: wallpaper loaded"); RetakeFrame(); } });
        TabloPage.Attach(cw, keeps: view.Context.Kind == PageOwnerKind.OpenProfile, bookmarks: view.Context.Other?.Bookmarks ?? Session.Bookmarks, (url, newTab) => DispatcherQueue.TryEnqueue(() =>
        {
            if (tab == null ? _home != view : tab.Removed) return; // the page is already closed, and the profile may have changed
            var w = Host(tab);
            if (tab == w._active) w.OpenFromAddress(url, newTab, view.Context); // the page clicked on is the one on screen
        }));
        view.PlainKey = key => Host(tab) is var w && view == w.CurrentView && w.OnPageKey(key);
        cw.ContainsFullScreenElementChanged += (_, _) => DispatcherQueue.TryEnqueue(() => Host(tab).SetPageFullScreen(view, cw.ContainsFullScreenElement));
        cw.StatusBarTextChanged += (_, _) => { if (Host(tab) is var w && view == w.CurrentView) w.ShowLinkStatus(cw.StatusBarText); };
        cw.HistoryChanged += (_, _) => { if (Host(tab) is var w && view == w.CurrentView) w.UpdateNavButtons(); };
        var hint = new PictureHint(cw);
        cw.ContentLoading += (_, _) => PageWindow.ClosePictureOf(view); // navigated to another page
        // "New window" links — a new tab next to this one, site pop-ups — a window (PageWindow).
        cw.NewWindowRequested += (sender, e) =>
        {
            var w = Host(tab);
            if (AppLinks.Is(e.Uri)) // a program link needs no tab
            {
                e.Handled = true;
                w._backgroundHost = null;
                var (link, from, byUser) = (e.Uri, AppLinks.OpenerOf(cw, e), e.IsUserInitiated);
                DispatcherQueue.TryEnqueue(() => Host(tab).OpenAppLink(link, from, byUser, view.Context));
                return;
            }
            // Middle button and Ctrl+click — a background tab, the open one stays (the key script sends "bgopen" beforehand).
            // This is an ordinary navigation by address: it needs no link to the opener page.
            if (w.TryOpenInBackground(tab, e.Uri, view.Context)) { e.Handled = true; return; }
            if (w.TryOpenPageWindow(e, hint, view.Context, view, w._hwnd, () =>
                {
                    var now = Host(tab);
                    now.BringToFront();
                    if (tab is { Removed: false } && now._active != tab) now.Activate(tab);
                })) return;
            _ = w.OpenLinkedTabAsync(e, view.Context, after: tab);
        };
    }

    /// <summary>
    /// A window a page opened (target=_blank link, window.open, Google or Microsoft sign-in window): the new tab gets
    /// a real new engine window (<c>e.NewWindow</c>), not just an address — it keeps the link to the opener page
    /// (window.opener, postMessage), and sign-in through a pop-up returns to the site (WPF: OnNewWindow). A window the page
    /// opened by itself, without a click, does not take over the screen: the tab appears in the background.
    /// </summary>
    internal async Task OpenLinkedTabAsync(CoreWebView2NewWindowRequestedEventArgs e, TabContext context, BrowserTab? after)
    {
        if (IsSettingsLink(e.Uri))
        {
            e.Handled = true;
            OpenSettingsLink(e.Uri);
            return;
        }
        var deferral = e.GetDeferral();
        try
        {
            var url = e.Uri;
            // A window opened by a page without a click stays in the background — and, like any background tab, is silent until shown.
            var tab = OpenTab(null, context, activate: e.IsUserInitiated, after: after ?? _active, hold: true);
            if (!string.IsNullOrEmpty(url) && url != "about:blank") { tab.Url = url; tab.Loading = true; _strip.Refresh(tab); }
            if (tab.Loaded != null) await tab.Loaded;
            if (!tab.Removed && TryCore(tab.View) is { } created) e.NewWindow = created;
            else e.Handled = true; // the page was not created (tab title — "Error: …") or the tab is already closed
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            e.Handled = true;
        }
        finally { deferral.Complete(); }
    }

    private static CoreWebView2? TryCore(WebView2 view)
    {
        try { return view.CoreWebView2; } catch { return null; }
    }

    /// <summary>Opens a tab (null — the start page): its page is visible, the rest hidden.</summary>
    private void Activate(BrowserTab? tab, bool focusAddress = false)
    {
        var old = _active;
        // Leaving a tab — a snapshot for the hover card: the engine hides the page only after 200 ms.
        if (old != null && old != tab && !_closingTab) _ = TabPreview.CaptureAsync(old);
        // Full-screen video stayed on the previous page: otherwise the new one would hang without panels, and Esc would go to it, not the video.
        if (old != tab) LeavePageFullScreen();
        if (_pageFullScreen && focusAddress) ShowPeek(byKey: true); // by F11 it stays: the address bar slides out
        if (_pageFullScreen && !_peek) focusAddress = false;
        _active = tab;
        ShowDevice(null); // an own tab was opened — the strip shows own ones again
        CloseOverlays(); // moved to another page — panels above the page are no longer needed
        ShowOwnerParts();
        if (tab != null)
        {
            _recent.Remove(tab);
            _recent.Add(tab);
            LoadPending(tab);
            ReleaseHold(tab);
        }
        if (old != tab) Session.SaveSoon();
        if (tab == null) _homeGo.TrySetResult(); // the start page was opened before its turn
        UpdateLoading();
        if (CurrentView is not { } view) return; // the profile is closing — nothing to show
        if (tab is { IsSettings: true } or { Drawn: true } || tab == null && _homeDrawn) FirstPageReady(); // no need to wait for loading
        // Focus leaves the previous page (or the address bar) before it is hidden — see _focusHolder.
        if (focusAddress) TakeAddressFocus();
        else _focusHolder.Focus(FocusState.Programmatic);
        // First show the new page, then hide the previous one — no emptiness flashes between them.
        UIElement shown = tab?.Page ?? view;
        // The tab has just moved from another window — SettleAsync will show it.
        shown.Visibility = tab is { Settling: true } ? Visibility.Collapsed : Visibility.Visible;
        foreach (UIElement child in _pages.Children)
            if (child != shown && child is not SitePermissionCard) child.Visibility = Visibility.Collapsed; // the card follows its page by itself
        foreach (var t in _strip.Tabs)
        {
            var active = t == tab;
            if (t.IsActive == active) continue;
            t.IsActive = active;
            _strip.Refresh(t);
        }
        if (old != tab) ShowLinkStatus(null, now: true);
        SetTitle(tab != null ? TitleOf(tab) : StartTitle);
        TraceTaskbar("title set");
        // "+" only when it leads somewhere new: in "one" mode with the start page open it is not needed (plan stage 4).
        _strip.NewTabAllowed = tab != null || _ui.StartMode == StartTabMode.Multiple;
        UpdateReloadGlyph();
        QueueTint(); // start page — tinted frame, tab — solid color
        ShowAddress(force: true); // another page — text typed for the previous one is not needed
        UpdateNavButtons();
        UpdateAutoReloadLabel();
        UpdateStar();
        UpdateTranslateButton();
        UpdateBookmarksBar();
        CloseBookmarkPanels();
        if (old != tab) ExtActivated();
        if (focusAddress) FocusAddress();
        else shown.Focus(FocusState.Programmatic);
    }

    /// <summary>Window title (taskbar, Alt+Tab) — the page title, without it the site (as in the WPF version).
    /// Ends with " - MyBrowser": the Windows 11 taskbar cuts off everything after the last " - ", treating it
    /// as the program name, and without it part of the page title was lost. Start page — just "MyBrowser".
    /// An incognito tab is open — "Incognito": neither site nor title on the taskbar, in Alt+Tab and for other programs.</summary>
    private static string TitleOf(BrowserTab tab)
    {
        if (tab.Context.IsIncognito && !tab.IsSettings) return IncognitoTitle + TitleSuffix;
        if (!string.IsNullOrWhiteSpace(tab.Title)) return tab.Title.Trim() + TitleSuffix;
        var host = UrlUtil.HostOf(tab.Url);
        return host.Length > 0 ? host + TitleSuffix : "MyBrowser";
    }

    private const string TitleSuffix = " - MyBrowser";

    /// <summary>The only place the window title is set: incognito always has one, without site and program.</summary>
    private void SetTitle(string title) => Title = IsIncognito ? IncognitoTitle : title;

    /// <summary>Close a tab. The last incognito tab with an unfinished download — a question first.</summary>
    private void CloseTab(BrowserTab tab)
    {
        // While answering, the tab could be closed or moved to another window.
        if (!AsksBefore([tab], () => { if (!tab.Removed) Host(tab).CloseTabNow(tab); })) CloseTabNow(tab);
    }

    private void CloseTabNow(BrowserTab tab)
    {
        var tabs = _strip.Tabs;
        var index = tabs.ToList().IndexOf(tab);
        if (index < 0) return;
        RememberClosed(tab);
        var wasActive = tab == _active;
        _closingTab = wasActive;
        try
        {
            ActivateInsteadOf(tab);
            RemoveTab(tab);
        }
        finally { _closingTab = false; }
        if (wasActive) ExtActivated();
    }

    /// <summary>A tab leaves the window (closed or moved to another): if it is open — open another.</summary>
    /// <param name="leaving">The tab is taken to another window: an extra window without tabs closes — do not open a new start tab in it.</param>
    private void ActivateInsteadOf(BrowserTab tab, bool leaving = false)
    {
        var tabs = _strip.Tabs;
        var index = tabs.ToList().IndexOf(tab);
        _recent.Remove(tab);
        if (tab != _active || index < 0) return;
        // What to open instead of the closed one — by setting, as in the WPF version; the last one closed — the start page.
        var others = tabs.Where(x => x != tab).ToList();
        if (others.Count == 0 && leaving && !_isPrimary) { Activate(null); return; }
        if (others.Count == 0 || _ui.TabCloseTarget == TabCloseTarget.NewTab) { OpenStart(focusAddress: false); return; }
        Activate(_ui.TabCloseTarget == TabCloseTarget.Rightmost ? others[^1]
            : _recent.LastOrDefault() ?? others[Math.Min(index, others.Count - 1)]);
    }

    private string StartUrl => UrlUtil.TryNormalizeSite(_ui.StartUrl) ?? UiSettings.DefaultStartUrl;

    /// <summary>
    /// "+", Ctrl+T, last tab closed: the start page. In "one" mode — the very single one (not a tab),
    /// in "any number" mode — a new start tab, as in Chrome (WPF: OpenStartAsync).
    /// </summary>
    private void OpenStart(bool focusAddress = true)
    {
        if (_ui.StartMode == StartTabMode.Single) { Activate(null, focusAddress); return; }
        var tab = OpenTab(StartUrl, WindowContext, activate: false);
        Activate(tab, focusAddress);
    }

    /// <summary>"How many start tabs" was changed (WPF: ApplyStartMode).</summary>
    private void ApplyStartMode()
    {
        if (_ui.StartMode == StartTabMode.Multiple)
        {
            // The single start page was open — a start tab takes its place.
            if (_active == null) OpenStart(focusAddress: false);
            else _strip.NewTabAllowed = true;
            return;
        }
        // "One": start tabs close, the single start page takes their place.
        var starts = _strip.Tabs.Where(t => !t.IsSettings && t.Context == WindowContext && UrlUtil.IsStartPage(t.Url, _ui.StartUrl)).ToList();
        var showHome = _active == null || starts.Contains(_active);
        if (showHome) Activate(null);
        foreach (var t in starts) RemoveTab(t);
        if (!showHome && _active != null) Activate(_active);
    }

    /// <remarks>An error at one step does not cancel the others: an unclosed page would hold the engine, and a password-protected profile would stay decrypted.</remarks>
    private void RemoveTab(BrowserTab tab) => Steps.Each(
        () => IncognitoSession.CancelDownloadsWithout([tab]),
        () => UnregisterExtTab(tab),
        () => PageWindow.ClosePictureOf(tab.View),
        () => _strip.Remove(tab),
        () => _pages.Children.Remove(tab.View),
        () => { if (tab.AutoReloadSeconds > 0) { tab.AutoReloadSeconds = 0; UpdateAutoReloadLabel(); } },
        () => { try { MediaControls.Detach(tab.View.CoreWebView2); } catch { /* no page yet */ } },
        () => { if (tab.IsSettings) SettingsTabRemoved(tab); },
        () => tab.View.Close(),
        () => IncognitoSession.Leave(tab), // incognito tab in a regular window; the last one — the session ends
        () => tab.Context.Other?.Leave(tab));

    private void CycleTab(int direction)
    {
        var tabs = _strip.Tabs;
        if (tabs.Count == 0) return;
        var current = _active != null ? tabs.ToList().IndexOf(_active) : -1;
        var next = current < 0 ? (direction > 0 ? 0 : tabs.Count - 1) : (current + direction + tabs.Count) % tabs.Count;
        Activate(tabs[next]);
    }

    // ───────────────────────────── address bar ─────────────────────────────

    private void FocusAddress()
    {
        TakeAddressFocus();
        _address.SelectAll();
    }

    /// <summary>The program itself puts the cursor into the address bar — only on a person's action (new tab, shortcut).</summary>
    private void TakeAddressFocus()
    {
        _addressWanted = true;
        try { _address.Focus(FocusState.Keyboard); }
        finally { _addressWanted = false; }
    }

    /// <summary>_addressWanted — the program asks for focus on a person's action; _addressAllowed — the bar got focus legitimately and has not given it up yet.</summary>
    private bool _addressWanted, _addressAllowed, _pointerOverAddress;

    /// <summary>
    /// The address bar takes focus only from a person: click, Tab or <see cref="TakeAddressFocus"/>. WinUI itself gives it to the first
    /// suitable element of the window — e.g. at start — and the full address was selected in the bar (docs/ARCHITECTURE.md, item 37).
    /// </summary>
    private void GuardAddressFocus()
    {
        static bool Down(VirtualKey k) =>
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        _address.PointerEntered += (_, _) => _pointerOverAddress = true;
        _address.PointerExited += (_, _) => _pointerOverAddress = false;
        _address.GettingFocus += (_, e) =>
        {
            // Already allowed focus comes back by itself: the bar menu closed, the window became active again.
            if (_addressAllowed || _addressWanted || _pointerOverAddress && e.FocusState == FocusState.Pointer
                || Down(VirtualKey.Tab) && !Down(VirtualKey.Menu) && !Down(VirtualKey.Control))
            {
                _addressAllowed = true;
                return;
            }
            // Redirect failed — GotFocus will return focus.
            if (e.TrySetNewFocusedElement(_focusHolder) || e.TryCancel()) PassFocusToPage();
        };
        Root.GotFocus += (_, _) =>
        {
            if (!AddressFocused) _addressAllowed = false; // another window element took focus
        };
    }

    private void RejectAddressFocus()
    {
        _focusHolder.Focus(FocusState.Programmatic);
        PassFocusToPage();
    }

    /// <summary>Focus the address bar did not take goes to the open page (if it is still connecting, FocusAttachedPage gives it).</summary>
    private void PassFocusToPage() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
    {
        if (_closed || _focusHolder.FocusState == FocusState.Unfocused) return;
        if (_active?.Page is { } page) page.Focus(FocusState.Programmatic);
        else if (CurrentView is { } view && TryCore(view) != null) view.Focus(FocusState.Programmatic);
    });

    private void Address_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            HideSuggestions();
            var text = _address.Text.Trim();
            if (text.Length == 0) return;
            _programmaticText = _address.Text; // the typed text is sent: from here the bar follows the page again
            OpenFromAddress(AddressTarget(text), newTab: false, ActiveContext);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            ShowAddress(force: true);
            CurrentView?.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>What is typed in the bar: a site address or a search with the chosen engine. (Settings and extension pages — stages 11–12.)</summary>
    /// <summary>Where the typed text leads: settings, an extension page (chrome-extension://), a site or a search — the shared rule UrlUtil.NormalizeAddress.</summary>
    private string AddressTarget(string text) => AppLinks.IsTyped(text) ? text.Trim() : UrlUtil.NormalizeAddress(text, _ui.SearchEngine);

    /// <summary>Opens an address from the bar: in the open tab (on the start page — in a new one) or in a new tab.</summary>
    /// <param name="context">Whose the new tab will be; in an open one its owner opens the address.</param>
    private void OpenFromAddress(string url, bool newTab, TabContext context)
    {
        HideSuggestions();
        if (UrlUtil.IsSettings(url))
        {
            OpenSettings(UrlUtil.IsSiteData(url) ? "site_data" : null);
            return;
        }
        if (AppLinks.Is(url)) { OpenAppLink(url, null, byUser: true, context); return; }
        if (_active == null || _active.IsSettings || newTab) // the "Settings" tab is not a page: the address opens in a new tab
        {
            OpenTab(url, context, activate: true, after: _active);
            return;
        }
        var tab = _active;
        if (tab.View.CoreWebView2 is { } cw) cw.Navigate(url);
        else if (tab.Loaded != null)
        {
            // The page still waits for the engine — it goes straight to the new address once ready (LoadTabAsync). The tab already has the address: if the profile
            // is closed earlier, it is saved.
            tab.NextUrl = tab.Url = url;
            tab.Title = "";
            _strip.Refresh(tab);
            ShowAddress(force: true);
            Session.SaveSoon();
        }
        tab.View.Focus(FocusState.Programmatic);
    }

    /// <summary>Copying from the incognito address bar is done by us: the field itself would put the address into the Windows clipboard history too. false — an ordinary tab.</summary>
    private bool CopyAddress()
    {
        if (!ActiveContext.IsIncognito || _address.SelectedText is not { Length: > 0 } text) return false;
        CopyText(text, incognito: true);
        return true;
    }

    /// <summary>The light wave runs only while the cursor is in the bar of the window in front.</summary>
    private void UpdateAddressWave() => _addressWave?.Set(_windowActive && AddressFocused);

    private bool AddressFocused => _address.FocusState != FocusState.Unfocused;

    /// <summary>The bar holds hand-typed text (differs from what the program put there).</summary>
    private bool AddressTyped => _address.Text != _programmaticText;

    /// <summary>Open page address: full in the bar while the cursor is in it, otherwise short (without https:// and www).</summary>
    private void ShowAddress(bool force = false)
    {
        // The page changed its address while the person types their own — do not erase the typed text.
        if (!force && AddressTyped) { UpdateAddressTitle(); return; }
        var url = _active?.Url ?? "";
        SetAddressText(AddressFocused ? url : Short(url));
        if (!AddressFocused) _address.Select(0, 0); // the same text does not reset the selection
        UpdateAddressTitle();
    }

    /// <summary>
    /// Short, as in Yandex Browser and the WPF version: only the site, without https:// and www ("youtube.com").
    /// The whole address is visible when the cursor is in the bar.
    /// </summary>
    private static string Short(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0) return url;
        string host;
        try { host = new System.Globalization.IdnMapping().GetUnicode(u.Host); } catch { host = u.Host; }
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        return u.IsDefaultPort ? host : host + ":" + u.Port;
    }

    /// <summary>Page title in the middle of the bar — if there is one, the cursor is not in the bar and it does not repeat the address.</summary>
    private void UpdateAddressTitle()
    {
        var title = _active?.Title?.Trim();
        if (string.IsNullOrEmpty(title) || AddressFocused || string.Equals(title, _address.Text, StringComparison.OrdinalIgnoreCase))
        {
            _addressTitle.Visibility = Visibility.Collapsed;
            return;
        }
        _addressTitle.Text = title;
        // Margin on both sides is wider than the address on the left: the label stays centred and does not overlap the address.
        var probe = new TextBlock { Text = _address.Text, FontSize = _address.FontSize };
        probe.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
        var side = probe.DesiredSize.Width + 24;
        _addressTitle.Margin = new Thickness(side, 0, side, 0);
        _addressTitle.Visibility = Visibility.Visible;
    }

    private void UpdateNavButtons()
    {
        var cw = CurrentView?.CoreWebView2;
        Look.SetEnabled(_back, cw?.CanGoBack == true);
        Look.SetEnabled(_forward, cw?.CanGoForward == true);
    }

    /// <summary>Link address under the cursor (null — remove); switching tabs hides it at once.</summary>
    private void ShowLinkStatus(string? text, bool now = false)
    {
        if (now) _linkStatus.Clear();
        else _linkStatus.Set(text);
    }

    // ───────────────────────────── window ─────────────────────────────

    /// <summary>
    /// Which part of the header is the "window title": the whole tab row and the corner above the sidebar, except tabs, "+" and window buttons.
    /// Dragging by the title, edge snapping, double click and the window menu are done by Windows itself —
    /// as with WindowChrome in the WPF version. (Own dragging from a WinUI press handler does not work: WinUI
    /// has already taken the press, and Windows entered "window follows the mouse until the next click" mode.)
    /// </summary>
    private void UpdateCaption()
    {
        // The window is already closed (the tab strip of a closed window still sends a rebuild) — it has no header any more.
        if (_closed || AppWindow == null || Root.XamlRoot is not { } root) return;
        var k = root.RasterizationScale;
        RectInt32 R(Windows.Foundation.Rect r) => new(
            (int)Math.Round(r.X * k), (int)Math.Round(r.Y * k), (int)Math.Round(r.Width * k), (int)Math.Round(r.Height * k));
        Windows.Foundation.Rect Bounds(FrameworkElement e) =>
            e.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight));
        try
        {
            // Title is only the gaps between clickable things (Passthrough exclusions are not honored by Windows for a window
            // without a title bar: buttons and tabs became title too).
            var busy = new FrameworkElement[] { _profileButton }.Where(e => e.ActualWidth > 0).Append(_windowButtons)
                .Select(Bounds).Select(r => (L: r.Left, R: r.Right)).ToList();
            // Tabs and "+" — as one piece by their places in the layout (see TabStrip.InteractiveSpan).
            if (_device != null)
            {
                var r = Bounds(_deviceStrip);
                busy.Add((r.Left, r.Left + _deviceStrip.InteractiveWidth));
            }
            else if (_strip.InteractiveSpan is { } span)
            {
                var origin = _strip.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
                busy.Add((origin + span.Left, origin + span.Right));
            }
            busy = busy.OrderBy(r => r.L).ToList();
            var caption = new List<RectInt32>();
            double x = 0;
            foreach (var (l, r) in busy)
            {
                if (l > x + 1) caption.Add(R(new Windows.Foundation.Rect(x, 0, l - x, _strip.RowHeight)));
                x = Math.Max(x, r);
            }
            if (Root.ActualWidth > x + 1) caption.Add(R(new Windows.Foundation.Rect(x, 0, Root.ActualWidth - x, _strip.RowHeight)));
            if (_pageFullScreen) caption.Clear(); // no header: the top of the video is not the window title
            var source = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, caption.ToArray());
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private CaptionMenuHook? _captionHook;

    /// <summary>Right button on the window header — own menu (in the program's style) instead of the Windows system menu.</summary>
    private void BuildCaptionMenu()
    {
        // The main path is InputNonClientPointerSource events (in a window with its own header WinUI takes the mouse over it,
        // and WM_NCRBUTTONUP may not reach the window subclass); the subclass is kept as a fallback.
        try
        {
            var source = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var rightDown = false;
            source.PointerPressed += (_, e) =>
            {
                rightDown = Native.RightButtonDown();
                // A click on the header (empty spot, window buttons) closes the open bookmark folder, like a click anywhere in the window.
                if (_drag == null) DispatcherQueue.TryEnqueue(CloseBookmarkPanels);
            };
            source.PointerReleased += (_, e) =>
            {
                if (!rightDown) return;
                rightDown = false;
                var scale = Root.XamlRoot?.RasterizationScale ?? 1;
                double x = e.Point.X / scale, y = e.Point.Y / scale;
                DispatcherQueue.TryEnqueue(() => ShowCaptionMenu(x, y));
            };
        }
        catch (Exception ex) { Journal.Log(ex); }
        _captionHook = new CaptionMenuHook(_hwnd, (x, y) => DispatcherQueue.TryEnqueue(() =>
        {
            var scale = Root.XamlRoot?.RasterizationScale ?? 1;
            ShowCaptionMenu(x / scale, y / scale);
        }), () => DispatcherQueue.TryEnqueue(() => ShowCaptionMenu(6, _strip.RowHeight)));
    }

    private DateTime _captionMenuAt;

    /// <summary>Window menu at a header point (layout pixels). Two call paths must not show it twice.</summary>
    private void ShowCaptionMenu(double x, double y)
    {
        if (DateTime.UtcNow - _captionMenuAt < TimeSpan.FromMilliseconds(400)) return;
        _captionMenuAt = DateTime.UtcNow;
        {
            var maximized = _presenter.State == OverlappedPresenterState.Maximized;
            Hint.HideNow();
            // Order as in the header menu of the WPF version (ShowWindowMenu).
            var items = new List<Look.MenuItem>
            {
                new(L.T("common.new_window"), false, () => OpenWindow(from: this, profile: SameOwner)) { Glyph = "\uE737", Keys = "Ctrl+N" },
            };
            // More than one monitor — "New window on another monitor".
            if (NextMonitor() != null)
                items.Add(new(L.T("main_window.menu_new_window_other_monitor"), false, () => { if (NextMonitor() is { } m) OpenWindow(from: this, monitor: m, profile: SameOwner); }) { Glyph = "\uE7F4" });
            items.Add(new(L.T("shortcuts.incognito_window"), false, () => OpenIncognito(this)) { Icon = IncognitoMask.Line(16, Look.Text), Keys = "Ctrl+Shift+N" });
            // In another profile's window — only its tabs.
            if (!IsOther) items.Add(new(L.T("main_window.menu_new_incognito_tab"), false, () => OpenInIncognitoTab("https://www.google.com/")) { Icon = IncognitoMask.Line(16, Look.Text) });
            items.Add(new(L.T("tabs.new_tab"), false, () => RunShortcut("newtab", 0)) { Glyph = "\uE710", Keys = "Ctrl+T" });
            items.Add(Look.MenuItem.Separator);
            items.Add(new(L.T("common.minimize"), false, () => _presenter.Minimize()) { Glyph = "\uE921" });
            items.Add(new(maximized ? L.T("common.restore_window") : L.T("common.maximize"), false, ToggleMaximize) { Glyph = maximized ? "\uE923" : "\uE922" });
            items.Add(new(L.T("main_window.menu_to_tray"), false, HideToTray) { Glyph = "\uE73F" });
            items.Add(Look.MenuItem.Separator);
            items.Add(new(L.T("settings.title"), false, () => OpenSettings()) { Glyph = "\uE713" });
            items.Add(new(L.T("main_window.menu_close_window"), false, RequestClose) { Glyph = "\uE8BB", Keys = "Alt+F4" });
            items.Add(new(L.T("main_window.menu_exit"), false, AskAndExit) { Glyph = "\uE7E8" });
            Look.Menu(items).ShowAt(Root, new Microsoft.UI.Xaml.Controls.Primitives.FlyoutShowOptions { Position = new Windows.Foundation.Point(x, y), Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedLeft });
        }
    }

    // ───────────────────────────── full-screen video ─────────────────────────────

    private bool IsLoading => _active is BrowserTab { Loading: true };

    /// <summary>While a page is loading the button stops it, otherwise reloads.</summary>
    private void ReloadOrStop()
    {
        if (CurrentView?.CoreWebView2 is not { } cw) return;
        if (IsLoading) cw.Stop(); else cw.Reload();
    }

    /// <summary>While a page is loading, "Reload" becomes "Stop" (a cross).</summary>
    private void UpdateReloadGlyph()
    {
        if (_reload == null) return;
        var loading = IsLoading;
        if (FindIcon(_reload) is { } icon) icon.Glyph = loading ? "\uE711" : "\uE72C";
    }

    private static FontIcon? FindIcon(DependencyObject d)
    {
        if (d is FontIcon f) return f;
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(d); i++)
            if (FindIcon(Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(d, i)) is { } r) return r;
        return null;
    }

    private Grid _content = null!;
    private Border _contentBg = null!, _contentClip = null!;
    /// <summary>The window covers the monitor, panels are hidden: for a page's video or by F11.</summary>
    private bool _pageFullScreen;
    /// <summary>Full screen by F11: stays when tabs are switched, and after a video leaves its own.</summary>
    private bool _browserFullScreen;
    private DateTime _fullScreenToggled, _pageLeftFullScreen;
    private WebView2? _fullScreenView; // whose page is full screen
    private readonly List<UIElement> _hiddenByFullScreen = new();

    /// <summary>A page asks for full screen (video): all panels are hidden, the page takes the whole monitor; back when it asks to leave.</summary>
    private void SetPageFullScreen(WebView2 view, bool on)
    {
        // A late exit of the previous page must not break the new one's full screen.
        if (view != (on ? CurrentView : _fullScreenView)) return;
        if (on == (_fullScreenView != null)) return;
        _fullScreenView = on ? view : null;
        if (on) HidePeek(animate: false); else _pageLeftFullScreen = DateTime.UtcNow;
        UpdateFullScreen();
    }

    private void UpdateFullScreen()
    {
        var on = _browserFullScreen || _fullScreenView != null;
        if (on == _pageFullScreen) return;
        _pageFullScreen = on;
        CloseOverlays();
        if (on)
        {
            // Only the panels: dialogs must be able to open over the page, and _focusHolder is needed to switch tabs.
            foreach (var child in new UIElement?[] { _corner, _sidebar, _titleBar, _toolbar, _bookmarksBar, _side })
                if (child is { Visibility: Visibility.Visible }) { _hiddenByFullScreen.Add(child); child.Visibility = Visibility.Collapsed; }
            Grid.SetRow(_content, 0); Grid.SetColumn(_content, 0);
            Grid.SetRowSpan(_content, 4); Grid.SetColumnSpan(_content, 2);
            PlaceSide();
            _contentBg.CornerRadius = _contentClip.CornerRadius = new CornerRadius(0);
            _fullScreenGuard.Enter();
        }
        else
        {
            HideFullScreenHint();
            WatchPeek(false);
            _peekVersion++; // a hiding panel must not collapse the bars that are coming back
            _peekBack.Visibility = Visibility.Collapsed;
            foreach (var part in PeekParts) Motion.SetTranslation(part, default);
            _fullScreenGuard.Leave();
            foreach (var child in _hiddenByFullScreen) child.Visibility = Visibility.Visible;
            _hiddenByFullScreen.Clear();
            Grid.SetRow(_content, 3); Grid.SetColumn(_content, 1);
            Grid.SetRowSpan(_content, 1); Grid.SetColumnSpan(_content, 1);
            PlaceSide();
            PlaceSideButtons();
            UpdateBookmarksBar(); // the setting or tab may have changed meanwhile
        }
    }

    /// <summary>Leave full screen ourselves (switching to another tab, window to tray): return panels and tell the page.</summary>
    private void LeavePageFullScreen()
    {
        if (!_pageFullScreen || _fullScreenView is not { } view) return;
        SetPageFullScreen(view, false);
        try { _ = view.CoreWebView2?.ExecuteScriptAsync("document.fullscreenElement && document.exitFullscreen()"); }
        catch (Exception ex) { Journal.Log(ex); } // the page is closing
    }

    /// <summary>F11: the open page over the whole monitor; again, or while a video is full screen, back to the window.</summary>
    private void ToggleFullScreen()
    {
        // One press may come twice (from the engine and from the page), and a held key repeats.
        var now = DateTime.UtcNow;
        var repeated = now - _fullScreenToggled < TimeSpan.FromMilliseconds(300);
        _fullScreenToggled = now;
        if (repeated || _closed) return;
        if (_pageFullScreen) { LeaveFullScreen(); return; }
        _browserFullScreen = true;
        UpdateFullScreen();
        ShowFullScreenHint();
        WatchPeek(true);
    }

    /// <summary>Back to the window, whatever the full screen was for.</summary>
    private void LeaveFullScreen()
    {
        _browserFullScreen = false;
        LeavePageFullScreen();
        UpdateFullScreen();
    }

    /// <summary>Esc leaves F11 full screen, but first it belongs to a full-screen video, an open dialog, card or bookmark folder and a drag.</summary>
    /// <returns>The key is used.</returns>
    private bool EscapeFullScreen()
    {
        if (!_browserFullScreen || _fullScreenView != null || _drag != null || _panels.Count > 0 || _dialogs is { IsOpen: true }) return false;
        if (DateTime.UtcNow - _pageLeftFullScreen < TimeSpan.FromMilliseconds(500)) return false; // the same press has just closed the video
        if (CardOpen) CloseOverlays(); else LeaveFullScreen();
        return true;
    }

    private void ToggleMaximize()
    {
        if (_pageFullScreen) { LeaveFullScreen(); return; }
        if (_presenter.State == OverlappedPresenterState.Maximized) _presenter.Restore();
        else _presenter.Maximize();
    }

    private void UpdateMaxButton()
    {
        if (_maxGlyph == null) return;
        _maxGlyph.Glyph = _presenter.State == OverlappedPresenterState.Maximized ? "" : "";
    }

    /// <summary>To tray: the window hides, the edge panel stays (its "Open browser" button brings the window back).</summary>
    private void HideToTray()
    {
        Hint.HideNow();
        // Leave full screen first (as in the WPF version), otherwise the window returns from tray without panels.
        LeaveFullScreen();
        if (!_isPrimary) _inTray = true; // returns by "Open" from the tray together with the primary one
        AppWindow.Hide();
        if (!All.Any(w => w.AppWindow.IsVisible)) SyncHub.Leave();
    }

    /// <summary>Builds the window without showing it: cloaked for the first frame, then hidden as "to tray".</summary>
    public void ActivateHidden()
    {
        _builtHidden = true;
        Native.Cloak(_hwnd, true);
        Activate();
        AppWindow.Hide();
        Native.Cloak(_hwnd, false);
    }

    /// <summary>The window is built but has not been on screen yet.</summary>
    private bool _builtHidden;

    public void BringToFront()
    {
        _closedAway = false;
        _inTray = false;
        if (_builtHidden)
        {
            _builtHidden = false;
            OpenTrace.Begin("first show of windows from tray");
            TraceFrame("frame of the shown window rendered");
        }
        if (_isPrimary) ShowTrayWindows(); // them first, then the primary — it ends up on top
        if (_maximizeOnShow)
        {
            _maximizeOnShow = false;
            CloakUntilDrawn(); // it is still rendered for another size — comes on screen once redrawn
            _presenter.Maximize(); // shows the window maximized at once
        }
        else if (!AppWindow.IsVisible) AppWindow.Show();
        if (_presenter.State == OverlappedPresenterState.Minimized) _presenter.Restore(); // to the previous state (maximized if it was)
        Activate();
        Native.ForceForeground(_hwnd); // on top and with focus, even when Windows does not let it be stolen
        RevealWhenDrawn(front: true);
    }

    /// <summary>Exit: pages close the regular way (the engine writes its data).</summary>
    public void Shutdown()
    {
        foreach (var t in _strip.Tabs.ToList())
            try { t.View.Close(); } catch (Exception ex) { Journal.Log(ex); }
        try { _home?.Close(); } catch (Exception ex) { Journal.Log(ex); }
        try { Close(); } catch { /* already closed */ }
    }
}
