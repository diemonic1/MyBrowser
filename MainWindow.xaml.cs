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
/// Окно браузера (этап 2 плана): своя шапка со вкладками и кнопками окна, строка адреса, боковая панель
/// с приложениями, страницы вкладок. Вид — как у MainWindow.xaml WPF-версии; костылей против мигания нет.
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
    private WebView2? _home;
    private bool _homeReady;
    private BrowserTab? _active; // null — открыта стартовая страница

    private Grid _sidebar = null!, _corner = null!;
    private ScrollViewer _sidebarScroll = null!;
    private StackPanel _sitesPanel = null!;
    private Grid _profileButton = null!;
    private readonly Grid _profileBadge = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly List<AppTile> _tiles = new();
    /// <summary>Всплывающая панель и попап приложений — одни на все окна.</summary>
    private static EdgeController? _edge;

    private StackPanel _windowButtons = null!;
    private Grid _back = null!, _forward = null!, _reload = null!, _maxButton = null!, _historyButton = null!;
    private FontIcon _maxGlyph = null!;
    private TextBox _address = null!;

    /// <summary>
    /// Невидимый элемент, который держит фокус, пока страницы меняются местами. Без него WinUI, пряча страницу с фокусом,
    /// сам переводил фокус в строку адреса: в ней мелькал полный адрес и оставалось выделение (docs/ARCHITECTURE.md, п. 37).
    /// </summary>
    private readonly ContentControl _focusHolder = new()
    {
        IsTabStop = true, TabIndex = int.MaxValue, Width = 0, Height = 0, UseSystemFocusVisuals = false,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
    };
    private Border _addressFrame = null!;
    private Grid _addressInner = null!;
    private TextBlock _addressTitle = null!;
    private LinkStatus _linkStatus = null!;

    /// <param name="primary">Основное окно (его создаёт App; держит приложения, трей, уведомления, расширения) или дополнительное (Ctrl+N).</param>
    /// <param name="owner">Владелец страниц окна инкогнито (<see cref="IncognitoSession"/>) или окна другого профиля (<see cref="OtherProfiles"/>); null — обычное.</param>
    public MainWindow(UiSettings ui, bool primary = true, TabContext? owner = null)
    {
        InitializeComponent();
        _ui = ui;
        _owner = owner; // до построения: от него зависят кнопки и заголовок
        _isPrimary = primary;
        _vw = primary ? ExtVw : ++_vwSeq;
        All.Add(this);
        _hwnd = WindowNative.GetWindowHandle(this);
        if (IsIncognito) SetTitle(IncognitoTitle); // до первого показа: кнопка на панели задач появляется с ним

        // Своя шапка, как WindowChrome у WPF-версии: заголовка Windows нет, рамка изменения размера есть.
        _presenter = OverlappedPresenter.Create();
        _presenter.SetBorderAndTitleBar(true, false);
        var scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        _presenter.PreferredMinimumWidth = (int)(760 * scale);
        _presenter.PreferredMinimumHeight = (int)(480 * scale);
        AppWindow.SetPresenter(_presenter);
        _fullScreenGuard = new FullScreenGuard(_hwnd);
        // Окно перенесли на монитор с другим масштабом: наименьший размер — по его масштабу (раньше считался один раз).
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
            if (!StartsHidden) CloakUntilDrawn(); // PlaceAtStartup разворачивает окно, а это его показывает
            PlaceAtStartup();
        }

        _strip = new TabStrip(this, ui);
        Build();
        Root.SizeChanged += (_, _) => UpdateCaption();
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange || e.DidPresenterChange) UpdateMaxButton();
            if (e.DidSizeChange || e.DidPresenterChange || e.DidVisibilityChange)
                OpenTrace.Step($"окно {_vw}: {(AppWindow.IsVisible ? "видно" : "скрыто")}, {_presenter.State}, {AppWindow.Size.Width}x{AppWindow.Size.Height}");
            if (e.DidSizeChange || e.DidPositionChange || e.DidPresenterChange) RememberPlace();
            if (e.DidVisibilityChange)
            {
                // Накрытое обновит кнопку, когда выйдет на экран (Reveal).
                if (AppWindow.IsVisible && !_cloaked) RefreshTaskbarButton(); else TraceTaskbar("видимость сменилась");
            }
            // Окно свернули (в том числе Win+↓) или убрали в трей: попап с его боковой панели не висит над пустым местом.
            if ((e.DidPresenterChange || e.DidVisibilityChange) && !Shown && (_sidebarWindow ?? Primary) == this) _edge?.ClosePopupFrom(PopupSource.Sidebar);
        };
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated)
            {
                _lastActive = this;
                if (IsRegular) _lastRegular = this;
            }
            else _linkStatus?.Clear(); // ушли в другую программу — адрес ссылки не висит над страницей
        };
        if (primary)
        {
            Session.Tabs = CollectAllTabs;
            Session.Windows = CollectWindows;
            Closed += (_, _) => App.ExitApp();
        }
        else Closed += (_, _) => OnSecondaryClosed();
    }

    // ───────────────────────────── разметка ─────────────────────────────

    private void Build()
    {
        Root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        Root.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(_strip.RowHeight) });
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(42) });
        Root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto }); // панель закладок
        Root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });

        BuildFrame();
        BuildSidebar();
        BuildTitleBar();
        BuildToolbar();
        BuildContent();
        BuildBookmarkBar();
        BuildOverlays(); // над страницей: история и подсказки строки адреса
        BuildPageExtras();
        BuildTopLayers(); // над всем: копия закладки при перетаскивании и окна вопросов
        BuildKeys();
        BuildCaptionMenu();
        PlaceSideButtons();
        SizeTitleButtons();
        UpdateBookmarksBar();
    }

    /// <summary>Левый верхний угол (профиль) и боковая панель с приложениями.</summary>
    private void BuildSidebar()
    {
        var width = SidebarHasApps ? Math.Clamp(_ui.SidebarWidth, 44, 120) * Math.Clamp(_ui.SidebarScale, 0.5, 3) : 44;

        // Угол над боковой панелью: аватарка профиля. За угол, как и за шапку, окно перетаскивают.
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

        // Кнопки над приложениями. Боковая панель скрыта — они стоят в шапке справа (PlaceSideButtons).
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

    /// <summary>Шапка: вкладки во всю высоту строки и кнопки окна справа.</summary>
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
        // После перекладки: у новой вкладки размер появится только на следующем проходе разметки.
        _strip.LayoutChanged += Session.SaveSoon; // вкладку открыли, закрыли или переставили
        _strip.LayoutChanged += () => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateCaption);
        bar.Children.Add(BuildTabRow());

        _windowButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(8, 0, 0, 0),
        };
        var buttons = _windowButtons;
        Grid.SetColumn(buttons, 1);

        // «Свернуть в трей»: скруглённый квадрат со стрелкой вниз — как в WPF-версии.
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
        // Кнопки — в 4 px от верха и 6 px от правого края; крестик нажимается и на этих отступах, до самого угла.
        foreach (var b in buttons.Children.OfType<FrameworkElement>()) b.VerticalAlignment = VerticalAlignment.Bottom;
        Look.ExtendToCorner((Grid)buttons.Children[^1], top: 4, right: 6);
        // Кнопки боковой панели, когда она скрыта, — левее «Свернуть в трей».
        _titleButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Bottom, Visibility = Visibility.Collapsed,
        };
        buttons.Children.Insert(0, _titleButtons);
        buttons.Children.Insert(0, _deviceButton); // чьи вкладки показаны — левее всех (MainWindow.DeviceTabs.cs)
        // Кнопок стало больше или меньше (значок синхронизации появляется сам) — пересчитать, за что в шапке тянуть окно.
        buttons.SizeChanged += (_, _) => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateCaption);
        bar.Children.Add(buttons);
        Root.Children.Add(bar);
    }

    private StackPanel _sideButtons = null!, _titleButtons = null!;
    private Grid _gearButton = null!;
    private bool _buttonsInTitle, _quickHidden;

    /// <summary>Кнопки боковой панели сверху вниз. В окне инкогнито нет ни синхронизации, ни уведомлений, ни истории профиля; в окне другого
    /// профиля есть его история.</summary>
    private Grid[] SideButtons => IsIncognito ? [_gearButton] : IsOther ? [_gearButton, _historyButton] : [_syncButton, _gearButton, _bellButton, _historyButton];

    /// <summary>Видны ли приложения на боковой панели (панель есть, и приложения на ней не выключены).</summary>
    private bool SidebarHasApps => _ui.ShowSidebarPanel && _ui.ShowSidebar;

    /// <summary>Подсказки кнопок боковой панели: справа от панели, а когда они в шапке — под ними.</summary>
    private HintSide SideHint => _ui.ShowSidebarPanel ? HintSide.Right : HintSide.Below;

    /// <summary>
    /// Боковая панель есть — кнопки на ней (профиль — в углу над ней), скруглён левый верхний угол страницы. Панели нет — убираются
    /// и она, и скругление, а кнопки стоят в шапке: справа налево профиль, синхронизация, настройки, уведомления, история.
    /// </summary>
    private void PlaceSideButtons()
    {
        if (_pageFullScreen) return; // панели спрятаны; встанут по местам при выходе из полного экрана
        var side = _ui.ShowSidebarPanel;
        _corner.Visibility = _sidebar.Visibility = side ? Visibility.Visible : Visibility.Collapsed;
        _contentBg.CornerRadius = _contentClip.CornerRadius = new CornerRadius(side ? 10 : 0, 0, 0, 0);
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
        // Сверху вниз на панели. Все четыре можно убрать настройкой — они остаются в меню профиля (ShowProfileMenu).
        Grid[] buttons = quick ? SideButtons : [];
        foreach (var b in buttons) (b.Width, b.Height) = side ? (38, 34) : (34, TitleButtonHeight);
        _profileButton.Margin = new Thickness(0, side ? 3 : 0, 0, 0);
        if (side) _corner.Children.Add(_profileButton);
        foreach (var b in side ? buttons : buttons.Reverse()) (side ? _sideButtons : _titleButtons).Children.Add(b);
        if (!side)
        {
            _titleButtons.Children.Add(_profileButton);
            // Тонкая черта отделяет их от кнопок окна.
            _titleButtons.Children.Add(new Rectangle
            {
                Width = 1, Height = 16, Margin = new Thickness(6, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center,
                Fill = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF)),
            });
        }
        _titleButtons.Visibility = side ? Visibility.Collapsed : Visibility.Visible;
        SizeTitleButtons();
        UpdateSyncButton(); // кнопки убрали или вернули — кольцо вокруг значка профиля
    }

    /// <summary>Высота кнопок в шапке: обычно 30, при невысоких вкладках меньше — над кнопками ещё 4 px.</summary>
    private double TitleButtonHeight => Math.Min(30, _strip.RowHeight - 4);

    /// <summary>Подогнать кнопки шапки под её высоту («Высота вкладок»).</summary>
    private void SizeTitleButtons()
    {
        var height = TitleButtonHeight;
        var window = _windowButtons.Children.OfType<Grid>().Where(b => b != _deviceButton).ToList();
        foreach (var b in window) b.Height = height;
        window[^1].Height = height + 4; // крестик нажимается до самого верха (Look.ExtendToCorner)
        if (_buttonsInTitle) foreach (var b in _titleButtons.Children.OfType<Grid>()) b.Height = height;
        // В углу над боковой панелью у значка профиля сверху 3 px.
        _profileButton.Height = _buttonsInTitle ? height : Math.Min(30, _strip.RowHeight - 3);
    }

    private void AddWindowButton(Panel panel, FrameworkElement button, string tip)
    {
        Hint.Attach(button, tip, this, HintSide.Below);
        panel.Children.Add(button);
    }

    /// <summary>Панель навигации: назад, вперёд, обновить и строка адреса.</summary>
    private void BuildToolbar()
    {
        var bar = new Grid { Margin = new Thickness(8, 0, 12, 0) };
        Grid.SetRow(bar, 1);
        Grid.SetColumn(bar, 1);
        for (var i = 0; i < 3; i++) bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // перевод страницы
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // расширения
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // кнопка загрузок

        _back = NavButton("", L.T("main_window.back_tip"), () => CurrentView?.CoreWebView2?.GoBack(), 0);
        _forward = NavButton("", L.T("main_window.forward_tip"), () => CurrentView?.CoreWebView2?.GoForward(), 1);
        _reload = NavButton("", L.T("main_window.reload_tip"), ReloadOrStop, 2, () => IsLoading ? L.T("main_window.stop_tip") : L.T("main_window.reload_tip"));
        bar.Children.Add(_back);
        bar.Children.Add(_forward);
        bar.Children.Add(_reload);
        WrapReloadButton(bar);

        // Строка адреса — полупрозрачная «пилюля»: сквозь неё виден фон панели. Рамки при фокусе нет.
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
        inner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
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
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
            {
                if (AddressFocused) _address.SelectAll(); // фокус уже ушёл — выделять нечего
            });
        };
        _address.LostFocus += (_, _) =>
        {
            HideSuggestions();
            // Набранное руками остаётся до Enter/Esc; нетронутый адрес снова сокращается до сайта.
            if (!AddressTyped) ShowAddress();
            else UpdateAddressTitle();
            UpdateSearchButtonsVisibility();
        };
        _address.TextChanged += (_, _) =>
        {
            UpdateAddressTitle();
            OnAddressTextChanged();
        };
        inner.Children.Add(_address);
        InitSuggest(inner);

        // Как в Яндексе: по центру строки — заголовок открытой страницы (только надпись), пока курсор не в строке.
        _addressTitle = new TextBlock
        {
            FontSize = 14, Foreground = new SolidColorBrush(Color.FromArgb(0xB3, 0xFF, 0xFF, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        };
        inner.Children.Add(_addressTitle);
        inner.SizeChanged += (_, _) => UpdateAddressTitle();
        frame.Child = inner;
        bar.Children.Add(frame);
        BuildTranslateButton(bar);
        BuildExtensionsBar(bar);
        BuildOwnerChip(bar);
        BuildDownloadsButton(bar);
        Root.Children.Insert(Root.Children.IndexOf(_titleBar), bar); // под шапкой: смайлики вкладок свисают на строку адреса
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

    /// <summary>Место страниц: левый верхний угол скруглён, на подложке цвета страницы.</summary>
    private void BuildContent()
    {
        var content = _content = new Grid();
        Grid.SetRow(content, 3);
        Grid.SetColumn(content, 1);
        var corner = new CornerRadius(10, 0, 0, 0);
        content.Children.Add(_contentBg = new Border { CornerRadius = corner, Background = new SolidColorBrush(Look.ContentBg) });
        // Страницы обрезаются по тому же скруглению (в WinUI страница — часть окна, обрезка работает как у любого элемента).
        content.Children.Add(_contentClip = new Border { CornerRadius = corner, Child = _pages });
        content.Children.Add(BuildLoading()); // над страницей: подключённая, но ещё пустая страница закрыла бы надпись

        // Адрес ссылки под курсором — внизу слева, как в WPF-версии; мышь проходит насквозь.
        _linkStatus = LinkStatus.For(content);
        ZoomPopup.Attach(_pages, content);
        Root.Children.Add(content);
    }

    private StackPanel _loading = null!;
    private FontIcon _loadingSpinner = null!;
    private LoadBar _loadingBar = null!;
    private TextBlock _loadingText = null!;
    private bool _loadingShown;

    /// <summary>На месте страницы, пока профиль открывается, — что именно готовится и сколько уже распаковано.</summary>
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
            Margin = new Thickness(0, 16, 0, 0), // высота места под полоску: значок с надписью остаются ровно посередине
        };
        _loading.Children.Add(_loadingSpinner);
        _loading.Children.Add(_loadingText);
        _loading.Children.Add(_loadingBar = new LoadBar());
        _loadingBar.Moved += UpdateLoading;
        return _loading;
    }

    /// <summary>Открытие профиля или инкогнито в этом окне; null — ничего не открывается: обычные вкладки, переходы и ещё одно окно открытого профиля.</summary>
    private OpenProgress? _opening;
    private long _openingSince, _loadingShownAt;
    /// <summary>Первая страница, которая так и не подключилась к движку: на её месте — что случилось.</summary>
    private WebView2? _failed;

    /// <summary>Быстрое открытие надписью не мигает: она появляется, если к этому времени показывать ещё нечего.</summary>
    private const int LoadingAfterMs = 300;

    /// <summary>Окно начинает открывать профиль или инкогнито. Вызывать сразу после <see cref="CreateHome"/>.</summary>
    private void StartOpening()
    {
        var context = WindowContext;
        var opening = _opening = new OpenProgress(IsIncognito, context.SessionExtensions != null, context.Engine.Unpacking);
        _openingSince = Environment.TickCount64;
        if (_loadingShown && _openingSince - _loadingShownAt < 100) HideLoading(); // показана в этом же кадре, пока окно меняло профиль, — её никто не видел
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
        catch (OperationCanceledException) { /* профиль закрыли раньше, чем подготовился движок */ }
        catch { /* движок не запустился: в журнале это уже есть, а скажет об этом страница, которой он нужен */ }
    }

    private async Task ShowInTimeAsync(OpenProgress opening)
    {
        await Task.Delay(LoadingAfterMs + 20);
        if (_opening == opening) UpdateLoading();
    }

    /// <summary>Страница подключена: движок этого окна работает.</summary>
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

    /// <summary>Первой странице окна есть что показать — или показывать нечего и ждать её незачем.</summary>
    private void FirstPageReady()
    {
        if (_firstPage.TrySetResult()) OpenTrace.Step($"окно {_vw}: первой странице есть что показать");
        if (_opening == null) return;
        _opening = null;
        UpdateLoading();
    }

    /// <summary>Страница не подключилась и со второго раза. Во время открытия на её месте была бы пустота — вместо неё сказано, что случилось.</summary>
    private void Fail(WebView2? view)
    {
        if (view == null || _opening == null || view != CurrentView) return;
        _failed = view;
        UpdateLoading();
    }

    /// <summary>
    /// Надпись и полоска — только пока открывается профиль или инкогнито, до тех пор, пока первой странице окна есть что показать. Обычная
    /// загрузка страницы ничего поверх неё не показывает: о ней говорит значок вкладки.
    /// </summary>
    internal void UpdateLoading()
    {
        if (_loading == null || _closed) return;
        // Вкладка профиля с паролем, чьи данные ещё распаковываются.
        var other = _active is { IsSettings: false, Drawn: false } tab ? tab.Context.Other?.Opening : null;
        var opening = other ?? _opening;
        var none = CurrentView == null;
        var failed = !none && _failed == CurrentView;
        // Профиля ещё нет или его данные распаковываются — это надолго, надпись сразу. Уже показана — не пропадает.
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
        if (_opening != null) OpenTrace.Step($"окно {_vw}: показана надпись об открытии");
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

    /// <summary>Стартовая уже что-то показывает (или не открылась).</summary>
    private bool _homeDrawn;

    /// <summary>Открытие профиля в этом окне: первая страница показана; стартовой пора подключаться; стартовая загружена.</summary>
    private TaskCompletionSource _firstPage = Signal(), _homeGo = Signal(), _homeLoaded = Signal();

    /// <summary>Кто ждёт, продолжает позже, а не внутри того, кто сообщил: иначе панель у края строилась бы прямо в обработчике страницы.</summary>
    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Всё, что открывается после первой страницы (стартовая, приложения, расширения), запущено.</summary>
    private TaskCompletionSource _restLoaded = Signal();
    internal static Task RestLoaded => Primary?._restLoaded.Task ?? Task.CompletedTask;

    /// <summary>В основном окне первой странице уже есть что показать.</summary>
    internal static Task FirstPageShown => Primary?._firstPage.Task ?? Task.CompletedTask;

    private void MarkDrawn(WebView2 view, BrowserTab? tab)
    {
        if (tab != null)
        {
            if (tab.Drawn) return;
            tab.Drawn = true;
            if (tab.Context.Other is { Opening: not null } other)
            {
                other.Opening = null; // дальше его страницы грузятся как обычные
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
    /// Странице есть что показать, когда её разметка прочитана. Большая страница рисуется раньше, по частям, — тогда через 0,7 с после первых данных.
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

    // ───────────────────────────── окно показывается уже нарисованным ─────────────────────────────

    private bool _cloaked, _frontOnReveal;

    /// <summary>
    /// Окно создаётся накрытым (DWM cloak): Windows считает его показанным, но на экране его нет, пока не нарисован первый кадр
    /// (<see cref="RevealWhenDrawn"/>). Что бы ни случилось, через 5 с оно появится.
    /// </summary>
    private void CloakUntilDrawn()
    {
        if (_cloaked) return;
        _cloaked = true;
        TraceTaskbar("накрываю");
        _frontOnReveal = false;
        Native.Cloak(_hwnd, true);
        RevealAfter(5000);
    }

    /// <summary>Готово к показу: появится, когда сделанное сейчас нарисуется. <paramref name="front"/> — и встанет поверх, с фокусом.</summary>
    internal void RevealWhenDrawn(bool front = false)
    {
        if (!_cloaked) return;
        _frontOnReveal |= front;
        var frames = 0;
        void Next(object? sender, object e)
        {
            // Rendering приходит перед кадром: на третьем два кадра уже отданы (во втором — то, что пересчиталось по размерам первого).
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
        OpenTrace.Step($"окно {_vw}: появилось на экране нарисованным");
        RefreshTaskbarButton();
        if (_frontOnReveal && Shown) Native.SetForegroundWindow(_hwnd);
    }

    private int _taskbarRefresh;

    /// <summary>
    /// Окно вышло на экран. Однажды его кнопка на панели задач осталась шириной со значок, без подписи (docs/ARCHITECTURE.md, п. 64). Панель
    /// пересчитывает кнопку, когда меняется заголовок, поэтому, когда всё успокоится, он один раз ненадолго становится длиннее на пробел: кнопка
    /// при этом не пропадает и не переезжает.
    /// </summary>
    private async void RefreshTaskbarButton()
    {
        var refresh = ++_taskbarRefresh;
        TraceTaskbar("окно вышло на экран");
        try
        {
            await Task.Delay(1200); // анимация новой кнопки кончилась
            if (Stale()) return;
            var title = Title;
            // После последнего « - » панель задач ничего не показывает (п. 40), поэтому пробел — перед ним.
            var label = title.EndsWith(TitleSuffix, StringComparison.Ordinal) ? title[..^TitleSuffix.Length] : title;
            var longer = label + "\u00A0" + title[label.Length..];
            Title = longer;
            await Task.Delay(300);
            if (_closed || App.IsExiting || Title != longer) return; // страница уже поставила свой
            Title = title;
            TraceTaskbar("подпись пересчитана");
        }
        catch (Exception ex) { Journal.Log(ex); } // окно закрывается

        bool Stale() => refresh != _taskbarRefresh || _closed || App.IsExiting || _cloaked || !AppWindow.IsVisible;
    }

    /// <summary>
    /// Всё, от чего зависит кнопка на панели задач, — в журнал открытия: по нему разбирать, если она снова останется без подписи. От заголовка —
    /// только длина, а у профиля с паролем и её нет.
    /// </summary>
    private void TraceTaskbar(string what)
    {
        var title = Session.Profile is { HasPassword: true } || WindowContext.Profile is { HasPassword: true } || _active?.Context.Profile is { HasPassword: true } ? "не пишется" : Title.Length + " зн.";
        OpenTrace.Step($"кнопка окна {_vw}: {what}; накрыто — {(Native.IsCloaked(_hwnd) ? "да" : "нет")}, показано — {(AppWindow.IsVisible ? "да" : "нет")}, "
            + $"{_presenter.State}, заголовок — {title}");
    }

    /// <summary>Сделанное сейчас нарисовано (и в скрытом окне); не дольше секунды.</summary>
    internal static async Task NextFrameAsync()
    {
        var drawn = new TaskCompletionSource();
        var frames = 0;
        void Next(object? sender, object e) { if (++frames >= 3) drawn.TrySetResult(); }
        CompositionTarget.Rendering += Next;
        try { await Task.WhenAny(drawn.Task, Task.Delay(1000)); }
        finally { CompositionTarget.Rendering -= Next; }
    }

    // ───────────────────────────── профиль и приложения ─────────────────────────────

    /// <summary>Панель у края, как только она построена: при запуске окно на экране раньше неё. null — программа закрывается.</summary>
    internal static async Task<EdgeController?> EdgeReadyAsync()
    {
        for (var i = 0; i < 100 && _edge == null && !App.IsExiting; i++) await Task.Delay(50);
        return App.IsExiting ? null : _edge;
    }

    public static void SetEdge(EdgeController edge)
    {
        _edge = edge;
        // Окна и открытые в них настройки могли появиться раньше панели (порядок запуска).
        foreach (var w in All) w.WatchEdgePlacement();
        // Попап с боковой панели открывается у того окна, с чьей панели его открыли (по умолчанию — основного).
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
    /// Показывает открытый профиль (Session): его аватарка, приложения на боковой панели, стартовая страница и вкладки,
    /// которые были открыты, когда из профиля уходили.
    /// </summary>
    /// <param name="frames">Картинки рамки, с которыми профиль закрыли.</param>
    public void OpenProfile(ProfileInfo profile, IReadOnlyList<Site> sites, SavedFrames frames)
    {
        ShowProfileBadge(profile);
        BuildSites(sites);
        ExtensionsHub.Pinned = Session.Data.PinnedExtensions;
        RenderExtensionsBar(); // закреплённые видны сразу, а запускаются расширения позже
        var home = CreateHome();
        StartOpening();
        _savedFrames = frames;
        OpenFrame();
        RestoreSession();
        if (_reopenSettings) { _reopenSettings = false; OpenSettings(); }
        _ = StartHomeAsync(home);
        _ = LoadRestAsync(home);
        // Автоимпорт закладок — сразу при открытии профиля (раньше первая проверка была через 10 минут и при коротких запусках не случалась).
        if (_isPrimary) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = SyncBookmarksAsync());
        // Копия вкладки, которую выносят мышью из полосы, — окно создаётся заранее, когда программа ничем не занята.
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            try { if (!App.IsExiting) TabGhost.Prepare(); } catch (Exception ex) { Journal.Log(ex); }
        });
        _ = ShowTransferResultAsync();
    }

    /// <summary>
    /// Что открывается после первой страницы, по порядку: стартовая (если открыта вкладка), приложения «загружать сразу», расширения. Каждый шаг
    /// ждёт предыдущего, но не дольше предела: зависший сайт остальное не держит.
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
            if (edge != null) await Task.WhenAny(edge.PreloadSitesAsync(), Task.Delay(300)); // сразу после запуска им ещё рано — расширения не ждут
            if (_home != home) return;
            await StartExtensionsAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { rest.TrySetResult(); }
    }

    /// <summary>Первой странице есть что показать, или с готовности движка прошло 4 с. false — профиль или окно уже закрыли.</summary>
    private async Task<bool> FirstPageAsync(PageView home)
    {
        var first = _firstPage;
        if (_active is { IsSettings: true }) return true;
        try { await home.Context.Engine.Env; } catch { return _home == home; } // не запустился — об этом скажут те, кому он нужен
        await Task.WhenAny(first.Task, Task.Delay(4000));
        return _home == home;
    }

    /// <summary>Приложения на боковой панели; щелчок открывает попап приложения у боковой панели.</summary>
    private void BuildSites(IReadOnlyList<Site> sites)
    {
        _sites = sites;
        _notifier.LoadHistory(Session.Data.Notifications ?? new());
        foreach (var r in _notifier.History) r.AppIcon = FindSite(r.SiteId)?.Icon;
        RebuildSidebar();
    }

    /// <summary>Где боковая панель на экране — от неё открывается попап; null, если окна не видно.</summary>
    private PopupAnchor? SidebarAnchor()
    {
        if (!SidebarHasApps || !AppWindow.IsVisible || _presenter.State == OverlappedPresenterState.Minimized) return null;
        if (_sidebar.XamlRoot == null || Native.MonitorOf(_hwnd) is not { } m) return null;
        return new PopupAnchor(PopupSource.Sidebar, m, Native.ElementRect(_sidebar, _hwnd), EdgeSide.Left);
    }

    // ───────────────────────────── стартовая страница и вкладки ─────────────────────────────

    /// <summary>Чьи страницы открывает само окно: «+», строка адреса, закладки, история. Ссылки со страницы берут владельца страницы.</summary>
    internal TabContext WindowContext => _owner ?? TabContext.Open;

    /// <summary>Чья вкладка, если она в этом окне особая.</summary>
    internal TabOwner? OwnerOf(BrowserTab tab) => _strip.SpecialOwner(tab);

    private WebView2? CurrentView => _active?.View ?? _home;

    /// <summary>
    /// Стартовая страница — не вкладка (как в WPF-версии): она на месте страниц, пока не открыта ни одна вкладка
    /// или нажат «+». Переход с неё по ссылке открывает новую вкладку, а сама она остаётся стартовой.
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

    /// <summary>Подключает стартовую к движку. Открыта вкладка — после её страницы, чтобы не отнимать у неё время; понадобилась раньше — сразу.</summary>
    private async Task StartHomeAsync(PageView home)
    {
        var attached = false;
        try
        {
            if (_active is { IsSettings: false }) await Task.WhenAny(_homeGo.Task, FirstPageAsync(home));
            if (_home != home) return;
            OpenTrace.Step($"окно {_vw}: подключаю стартовую");
            var engine = home.Context.Engine; // запускается, пока читаются данные
            await home.Context.ReadyAsync();
            if (_home != home) return;
            await engine.AttachAsync(home);
            attached = true;
            if (_home != home) return; // профиль уже сменили
            EngineStarted(home.Context);
            var cw = home.CoreWebView2;
            AttachCommon(home, null);
            AttachImageMenu(cw, home.Context, () => home, address => OpenTab(address, home.Context, activate: true), () => this, fromApp: false);
            AttachPasteImageSearch(cw, home.Context);
            SearchDroppedImage(home, () => this);
            var ownNavigation = true; // самый первый переход — загрузка самой стартовой; дальше любой чужой адрес — ссылка
            cw.NavigationStarting += (_, e) =>
            {
                if (ownNavigation) { ownNavigation = false; return; }
                if (e.Cancel) return; // уже обработано (ссылка на настройки — AttachPageExtras)
                if (e.IsRedirected || UrlUtil.IsStartPage(e.Uri, _ui.StartUrl)) return;
                e.Cancel = true;
                var target = e.Uri;
                DispatcherQueue.TryEnqueue(() => { if (_home == home && !TryOpenInBackground(null, target, home.Context)) OpenTab(target, home.Context, activate: true); });
            };
            OpenTrace.Once("стартовая: подключена");
            cw.NavigationCompleted += (_, _) => { OpenTrace.Once("стартовая: загружена"); _homeReady = true; _homeLoaded.TrySetResult(); _startLoadedAt = DateTime.UtcNow; if (_active == null) QueueTint(); };
            if (home.Context.SessionExtensions is { } extensions)
            {
                await extensions.ReadyAsync();
                if (_home != home) return;
            }
            cw.Navigate(UrlUtil.TryNormalizeSite(_ui.StartUrl) ?? UiSettings.DefaultStartUrl);
            if (_active == null) FocusAttachedPage(home);
        }
        catch (OperationCanceledException) when (LeftAlone(home)) { /* профиль закрыли раньше, чем подготовился движок */ }
        catch (Exception ex)
        {
            Journal.Log(ex);
            Fail(home);
            MarkDrawn(home, null); // показывать нечего, но и ждать тоже
            if (!attached && ex is TimeoutException) LoadWhenLate(home, () => _home == home && !LeftAlone(home), () => _ = StartHomeAsync(home));
        }
    }

    /// <summary>
    /// Подключение отменено, и это правильно: страницу или профиль закрыли, или его данные не распаковались (об этом скажет App). Отмена у живой
    /// страницы — ошибка: однажды стартовая инкогнито так оставалась чёрной, и в журнале не было ничего.
    /// </summary>
    private bool LeftAlone(PageView page) =>
        _closed || App.IsExiting || page.Gone.IsCompleted || page.Context.IsClosed || !page.Context.Engine.Env.IsCompletedSuccessfully || page.Context.Engine.IsClosed;

    /// <summary>Пока страница подключалась к движку, фокус ей было не отдать. Подключилась — отдать, если его никуда больше не перевели.</summary>
    private void FocusAttachedPage(WebView2 view)
    {
        if (_focusHolder.FocusState != FocusState.Unfocused) view.Focus(FocusState.Programmatic);
    }

    /// <summary>Открывает адрес в новой вкладке (после открытой) и показывает окно.</summary>
    public void OpenUrl(string url) => OpenUrl(url, WindowContext);

    /// <param name="context">Чья страница просит открыть адрес.</param>
    internal void OpenUrl(string url, TabContext context)
    {
        OpenTab(url, context, activate: true);
        BringToFront();
    }

    /// <summary>
    /// Открывает вкладку. <paramref name="url"/> — null: страница подключается к движку, но никуда не переходит
    /// (дальше с ней работает вызвавший — например, отправляет картинку в поиск); ждать — <see cref="BrowserTab.Loaded"/>.
    /// </summary>
    /// <param name="context">Чья вкладка: владелец страницы, с которой её открыли, а если открывает само окно — <see cref="WindowContext"/>.</param>
    private BrowserTab OpenTab(string? url, TabContext context, bool activate, BrowserTab? after = null, bool hold = false, PageView? view = null)
    {
        // Сессия инкогнито, чья страница просит вкладку, успела кончиться (или начаться заново после падения движка) — вкладка будет в идущей.
        object? seat = null;
        if (view == null && !IsIncognito && context.IsIncognito && context != IncognitoSession.Current) context = IncognitoSession.Enter(seat = new object());
        // То же с другим профилем. Открыть его уже нельзя — вкладка останется пустой, но не откроется в чужом профиле.
        var otherSeat = new object();
        if (view == null && context is { Other: not null, IsClosed: true, Profile: { } owner }) context = OtherProfiles.Enter(owner, otherSeat) ?? context;
        // view — страница, которую уже создали и поставили в окно (OpenBlankAsync).
        var tab = view == null ? new BrowserTab(context) : new BrowserTab(view);
        Hold(tab); // уйдёт в RemoveTab
        context.Other?.Leave(otherSeat);
        if (seat != null) IncognitoSession.Leave(seat);
        (tab.Url, tab.Loading, tab.Owner, tab.Held) = (url ?? "", true, this, hold && !activate);
        tab.Drawn = url == null; // страницу открывает вызвавший, она может остаться и пустой — ждать нечего
        if (view == null) _pages.Children.Add(tab.View);
        var anchor = after ?? _active;
        var index = anchor != null ? _strip.Tabs.ToList().IndexOf(anchor) + 1 : _strip.Tabs.Count;
        _strip.Add(tab, index);
        if (activate) Activate(tab);
        tab.Loaded = LoadTabAsync(tab, url);
        if (view == null && context is { Other: not null, IsClosed: true })
            UiThread.Post(() => // не раньше, чем вкладку получит вызвавший
            {
                if (tab.Removed || App.IsExiting) return;
                var host = Host(tab);
                host.CloseTabNow(tab);
                _ = host._dialogs.Info(L.T("tabs.open_failed_title"), L.T("tabs.open_failed_profile_closing", ("name", context.Name)));
            });
        return tab;
    }

    /// <summary>
    /// Вкладка в фоне (средняя кнопка по ссылке или закладке, «Открыть все»): страница грузится сразу — к открытию она готова,
    /// но видео, аудио и звук страницы не запускаются, пока вкладку не покажут (<see cref="BrowserTab.Held"/>, WPF: PreloadTabAsync).
    /// Название до загрузки — из закладки (или сайт), значок — сохранённый для этого адреса.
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
    /// Пока фоновую вкладку не показывали (страница скрыта), её видео и аудио не запускаются: play() ждёт, то, что
    /// запустилось само (autoplay), ставится на паузу, звук Web Audio (AudioContext) приостановлен. При первом показе
    /// (visibilitychange → visible, или вызов __mbReleaseHold из Activate) всё отложенное запускается. Скрипт работает и в рамках
    /// (встроенные плееры). Если страница вдруг не скрыта — ничего не держит.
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

    /// <summary>Фоновую вкладку показали впервые: отложенное видео и звук запускаются, новым страницам скрипт придержки не нужен.</summary>
    private static void ReleaseHold(BrowserTab tab)
    {
        if (!tab.Held) return;
        tab.Held = false;
        if (TryCore(tab.View) is not { } cw) return; // страница ещё создаётся — LoadTabAsync увидит, что держать уже не нужно
        try
        {
            if (tab.HoldScriptId is { } id) cw.RemoveScriptToExecuteOnDocumentCreated(id);
            tab.HoldScriptId = null;
            // Обычно страница сама отпускает всё при показе (visibilitychange); вызов — на случай, если событие не пришло.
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

    /// <summary>Запись в историю владельца вкладки: она открыла страницу (стартовая и пустые не записываются).</summary>
    private void RecordHistory(BrowserTab tab)
    {
        if (tab.Removed || !IsSaved(tab.Url) || UrlUtil.IsStartPage(tab.Url, _ui.StartUrl)) return;
        tab.Context.Store.RecordVisit(tab.Url, tab.Title, null);
    }

    /// <summary>
    /// Страницу перестали ждать, и на её месте ошибка, а она всё-таки подключилась: загрузить, как будто ошибки не было. Звать, только пока на
    /// страницу ничего не подписано, — иначе всё подписалось бы дважды.
    /// </summary>
    private async void LoadWhenLate(PageView view, Func<bool> stillNeeded, Action load)
    {
        await Task.WhenAny(view.Connected, view.Gone);
        if (!view.Connected.IsCompleted || !stillNeeded()) return;
        Journal.Log(new Exception("Страница подключилась к движку позже, чем её ждали: загружаю"));
        if (_failed == view) _failed = null;
        UpdateLoading();
        load();
    }

    /// <summary>Вкладка с ошибкой ожила: открывается адрес, который на ней просили последним.</summary>
    private void LoadLate(BrowserTab tab, string? url)
    {
        var w = Host(tab);
        if (w._failed == tab.View) { w._failed = null; w.UpdateLoading(); }
        // Без адреса вкладку открывает другая страница; ей уже ответили, что окна не будет, но адрес у вкладки есть.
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
            var engine = tab.Context.Engine; // запускается, пока читаются данные
            await tab.Context.ReadyAsync();
            if (tab.Removed) return;
            await engine.AttachAsync(tab.View);
            attached = true;
            if (tab.Removed) return;
            Host(tab).EngineStarted(tab.Context);
            var cw = tab.View.CoreWebView2;
            // Вкладку можно перенести в другое окно — обработчики обращаются к окну, где она сейчас (Host), а не к этому.
            AttachCommon(tab.View, tab);
            AttachImageMenu(cw, tab.Context, () => tab.View, address => Host(tab).OpenTab(address, tab.Context, activate: true, after: tab), () => Host(tab), fromApp: false, tab);
            SearchDroppedImage(tab.View, () => Host(tab)); // стартовая бывает и обычной вкладкой
            WireTabAudio(tab, cw);
            WireTranslation(tab, cw);
            // Страница закрывает себя сама (window.close() после входа): движок спрашивает только о том, что ей закрывать можно.
            cw.WindowCloseRequested += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!tab.Removed) Host(tab).CloseTab(tab); });
            cw.NavigationStarting += (_, _) => { var w = Host(tab); tab.Loading = true; w._strip.Refresh(tab); w.UpdateReloadGlyph(); };
            OpenTrace.Once("вкладка: первая подключена");
            cw.NavigationCompleted += (_, e) =>
            {
                OpenTrace.Once("вкладка: первая загружена");
                var w = Host(tab);
                tab.Loading = false;
                w._strip.Refresh(tab);
                w.UpdateReloadGlyph();
                if (e.IsSuccess) w.RecordHistory(tab);
                CaptureLoaded(tab);
                DomainIcon.Run(cw, e); // сайт без своего значка — значок основного домена или логотип со страницы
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
                // Одностраничные сайты меняют адрес без новой загрузки — во вкладках это тоже посещение.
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
                    // Страница-закладка — значок и за её адресом: у страниц одного сайта он бывает свой.
                    // Адрес закладки может отличаться от адреса вкладки (Notion переадресует на другой домен) — пишем за адресом закладки.
                    foreach (var saved in store.Bookmarks?.UrlsOfPage(url) ?? []) BookmarkIcons.SavePage(store.Files, saved, png);
                }
                catch (Exception ex) { Journal.Log(ex); }
            };
            if (tab.Held)
            {
                try
                {
                    var id = await cw.AddScriptToExecuteOnDocumentCreatedAsync(HoldMediaScript);
                    // Пока скрипт добавлялся, вкладку уже открыли — новым страницам он не нужен.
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
        catch (OperationCanceledException) when (tab.Removed || LeftAlone(tab.View)) { /* профиль или вкладку закрыли раньше, чем подготовился движок: адрес и название вкладки не трогаем — они сохранятся */ }
        catch (Exception ex)
        {
            Journal.Log(ex);
            // Страница не создалась — так и сказать на вкладке, а не крутить загрузку вечно (WPF: «Ошибка: …»).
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

    /// <summary>Страница загрузилась на экране: первый снимок для карточки при наведении — когда она дорисуется.</summary>
    private async void CaptureLoaded(BrowserTab tab)
    {
        await Task.Delay(1500);
        if (!tab.Removed && !tab.Loading && Host(tab) is { Shown: true } w && w._active == tab) await TabPreview.CaptureAsync(tab);
    }

    /// <summary>Общее у стартовой страницы и вкладок: адрес ссылки, новые окна, кнопки «назад» и «вперёд».</summary>
    private void AttachCommon(PageView view, BrowserTab? tab)
    {
        var cw = view.CoreWebView2;
        cw.Settings.IsStatusBarEnabled = false;
        WatchDrawn(view, tab);
        PageMenu.Attach(cw); // раньше расширений: они добавляют пункты в то же меню
        AttachExtensions(view, tab);
        WireDownloads(cw, view.Context, tab);
        WireTabNotifications(cw, tab);
        AttachPageExtras(cw, view.Context, tab, null);
        if (tab == null) TabloPage.OnWallpaper(cw, () => { if (_home == view) { OpenTrace.Step("стартовая: обои загрузились"); RetakeFrame(); } });
        TabloPage.Attach(cw, keeps: view.Context.Kind == PageOwnerKind.OpenProfile, bookmarks: view.Context.Other == null, (url, newTab) => DispatcherQueue.TryEnqueue(() =>
        {
            if (tab == null ? _home != view : tab.Removed) return; // страницу уже закрыли, а профиль могли и сменить
            var w = Host(tab);
            if (tab == w._active) w.OpenFromAddress(url, newTab, view.Context); // страница, на которой щёлкнули, — та, что на экране
        }));
        cw.ContainsFullScreenElementChanged += (_, _) => DispatcherQueue.TryEnqueue(() => Host(tab).SetPageFullScreen(view, cw.ContainsFullScreenElement));
        cw.StatusBarTextChanged += (_, _) => { if (Host(tab) is var w && view == w.CurrentView) w.ShowLinkStatus(cw.StatusBarText); };
        cw.HistoryChanged += (_, _) => { if (Host(tab) is var w && view == w.CurrentView) w.UpdateNavButtons(); };
        var hint = new PictureHint(cw);
        cw.ContentLoading += (_, _) => PageWindow.ClosePictureOf(view); // перешли на другую страницу
        // Ссылки «в новом окне» — новой вкладкой рядом с этой, всплывающие окна сайтов — окном (PageWindow).
        cw.NewWindowRequested += (sender, e) =>
        {
            var w = Host(tab);
            if (AppLinks.Is(e.Uri)) // приложению вкладка не нужна
            {
                e.Handled = true;
                w._backgroundHost = null;
                var (link, from, byUser) = (e.Uri, AppLinks.OpenerOf(cw, e), e.IsUserInitiated);
                DispatcherQueue.TryEnqueue(() => Host(tab).OpenAppLink(link, from, byUser, view.Context));
                return;
            }
            // Средняя кнопка и Ctrl+щелчок — вкладка в фоне, открытая остаётся на месте (скрипт клавиш шлёт «bgopen» заранее).
            // Это обычный переход по адресу: связь с открывшей страницей ему не нужна.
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
    /// Окно, которое открыла страница (ссылка target=_blank, window.open, окно входа Google или Microsoft): новая вкладка получает
    /// настоящее новое окно движка (<c>e.NewWindow</c>), а не просто адрес — у неё остаётся связь с открывшей страницей
    /// (window.opener, postMessage), и вход через всплывающее окно возвращается в сайт (WPF: OnNewWindow). Окно, которое страница
    /// открыла сама, без щелчка, экран не забирает: вкладка появляется в фоне.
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
            // Окно, открытое страницей без щелчка, встаёт в фоне — и, как любая фоновая вкладка, молчит до показа.
            var tab = OpenTab(null, context, activate: e.IsUserInitiated, after: after ?? _active, hold: true);
            if (!string.IsNullOrEmpty(url) && url != "about:blank") { tab.Url = url; tab.Loading = true; _strip.Refresh(tab); }
            if (tab.Loaded != null) await tab.Loaded;
            if (!tab.Removed && TryCore(tab.View) is { } created) e.NewWindow = created;
            else e.Handled = true; // страница не создалась (название вкладки — «Ошибка: …») или вкладку уже закрыли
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

    /// <summary>Открывает вкладку (null — стартовую страницу): её страница видна, остальные спрятаны.</summary>
    private void Activate(BrowserTab? tab, bool focusAddress = false)
    {
        var old = _active;
        // Уходят со вкладки — снимок для карточки при наведении: движок спрячет страницу только через 200 мс.
        if (old != null && old != tab && !_closingTab) _ = TabPreview.CaptureAsync(old);
        // Видео во весь экран осталось на прежней странице: иначе новая висела бы без панелей, а Esc доставался бы ей, а не видео.
        if (old != tab) LeavePageFullScreen();
        _active = tab;
        ShowDevice(null); // открыли свою вкладку — в полосе снова свои
        CloseOverlays(); // перешли на другую страницу — панели над страницей больше не нужны
        ShowOwnerParts();
        if (tab != null)
        {
            _recent.Remove(tab);
            _recent.Add(tab);
            LoadPending(tab);
            ReleaseHold(tab);
        }
        if (old != tab) Session.SaveSoon();
        if (tab == null) _homeGo.TrySetResult(); // стартовую открыли раньше, чем до неё дошла очередь
        UpdateLoading();
        if (CurrentView is not { } view) return; // профиль закрывается — показывать нечего
        if (tab is { IsSettings: true } or { Drawn: true } || tab == null && _homeDrawn) FirstPageReady(); // ждать загрузки не нужно
        // Фокус уходит с прежней страницы (или из строки адреса) до того, как её спрячут, — см. _focusHolder.
        if (focusAddress) TakeAddressFocus();
        else _focusHolder.Focus(FocusState.Programmatic);
        // Сначала показать новую страницу, потом спрятать прежнюю — между ними не мелькает пустота.
        UIElement shown = tab?.Page ?? view;
        // Вкладка только что переехала из другого окна — её покажет SettleAsync.
        shown.Visibility = tab is { Settling: true } ? Visibility.Collapsed : Visibility.Visible;
        foreach (UIElement child in _pages.Children)
            if (child != shown) child.Visibility = Visibility.Collapsed;
        foreach (var t in _strip.Tabs)
        {
            var active = t == tab;
            if (t.IsActive == active) continue;
            t.IsActive = active;
            _strip.Refresh(t);
        }
        if (old != tab) ShowLinkStatus(null, now: true);
        SetTitle(tab != null ? TitleOf(tab) : StartTitle);
        TraceTaskbar("заголовок поставлен");
        // «+» — только когда он ведёт в новое место: в режиме «одна» с открытой стартовой он не нужен (этап 4 плана).
        _strip.NewTabAllowed = tab != null || _ui.StartMode == StartTabMode.Multiple;
        UpdateReloadGlyph();
        QueueTint(); // стартовая — окрашенная рамка, вкладка — сплошной цвет
        ShowAddress(force: true); // другая страница — набранное для прежней не нужно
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

    /// <summary>Заголовок окна (панель задач, Alt+Tab) — заголовок страницы, без него — её сайт (как в WPF-версии).
    /// В конце — « - MyBrowser»: панель задач Windows 11 отрезает от заголовка всё после последнего « - », считая это
    /// названием программы, и без него пропадал бы кусок названия страницы. Стартовая — просто «MyBrowser».
    /// Открыта вкладка инкогнито — «Инкогнито»: ни сайта, ни названия на панели задач, в Alt+Tab и у других программ.</summary>
    private static string TitleOf(BrowserTab tab)
    {
        if (tab.Context.IsIncognito && !tab.IsSettings) return IncognitoTitle + TitleSuffix;
        if (!string.IsNullOrWhiteSpace(tab.Title)) return tab.Title.Trim() + TitleSuffix;
        var host = UrlUtil.HostOf(tab.Url);
        return host.Length > 0 ? host + TitleSuffix : "MyBrowser";
    }

    private const string TitleSuffix = " - MyBrowser";

    /// <summary>Единственное место, где окну ставится заголовок: у инкогнито он всегда один, без сайта и программы.</summary>
    private void SetTitle(string title) => Title = IsIncognito ? IncognitoTitle : title;

    /// <summary>Закрыть вкладку. Последняя вкладка инкогнито, а загрузка не закончена — сначала вопрос.</summary>
    private void CloseTab(BrowserTab tab)
    {
        // Пока отвечали, вкладку могли закрыть или перенести в другое окно.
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

    /// <summary>Вкладка уходит из окна (закрыли или перенесли в другое): если она открыта — открыть другую.</summary>
    /// <param name="leaving">Вкладку уносят в другое окно: дополнительное окно без вкладок закроется — новую стартовую вкладку в нём не открывать.</param>
    private void ActivateInsteadOf(BrowserTab tab, bool leaving = false)
    {
        var tabs = _strip.Tabs;
        var index = tabs.ToList().IndexOf(tab);
        _recent.Remove(tab);
        if (tab != _active || index < 0) return;
        // Что открыть вместо закрытой — по настройке, как в WPF-версии; закрыли последнюю — стартовая страница.
        var others = tabs.Where(x => x != tab).ToList();
        if (others.Count == 0 && leaving && !_isPrimary) { Activate(null); return; }
        if (others.Count == 0 || _ui.TabCloseTarget == TabCloseTarget.NewTab) { OpenStart(focusAddress: false); return; }
        Activate(_ui.TabCloseTarget == TabCloseTarget.Rightmost ? others[^1]
            : _recent.LastOrDefault() ?? others[Math.Min(index, others.Count - 1)]);
    }

    private string StartUrl => UrlUtil.TryNormalizeSite(_ui.StartUrl) ?? UiSettings.DefaultStartUrl;

    /// <summary>
    /// «+», Ctrl+T, закрыли последнюю вкладку: стартовая. В режиме «одна» — та самая единственная (не вкладка),
    /// в режиме «сколько угодно» — новая стартовая вкладка, как в Chrome (WPF: OpenStartAsync).
    /// </summary>
    private void OpenStart(bool focusAddress = true)
    {
        if (_ui.StartMode == StartTabMode.Single) { Activate(null, focusAddress); return; }
        var tab = OpenTab(StartUrl, WindowContext, activate: false);
        Activate(tab, focusAddress);
    }

    /// <summary>Сменили «Сколько стартовых вкладок» (WPF: ApplyStartMode).</summary>
    private void ApplyStartMode()
    {
        if (_ui.StartMode == StartTabMode.Multiple)
        {
            // Была открыта единственная стартовая — на её месте стартовая вкладка.
            if (_active == null) OpenStart(focusAddress: false);
            else _strip.NewTabAllowed = true;
            return;
        }
        // «Одна»: стартовые вкладки закрываются, их место занимает единственная стартовая.
        var starts = _strip.Tabs.Where(t => !t.IsSettings && t.Context == WindowContext && UrlUtil.IsStartPage(t.Url, _ui.StartUrl)).ToList();
        var showHome = _active == null || starts.Contains(_active);
        if (showHome) Activate(null);
        foreach (var t in starts) RemoveTab(t);
        if (!showHome && _active != null) Activate(_active);
    }

    /// <remarks>Ошибка на одном шаге не отменяет остальных: незакрытая страница держала бы движок, а профиль с паролем остался бы расшифрованным.</remarks>
    private void RemoveTab(BrowserTab tab) => Steps.Each(
        () => IncognitoSession.CancelDownloadsWithout([tab]),
        () => UnregisterExtTab(tab),
        () => PageWindow.ClosePictureOf(tab.View),
        () => _strip.Remove(tab),
        () => _pages.Children.Remove(tab.View),
        () => { if (tab.AutoReloadSeconds > 0) { tab.AutoReloadSeconds = 0; UpdateAutoReloadLabel(); } },
        () => { try { MediaControls.Detach(tab.View.CoreWebView2); } catch { /* страницы ещё нет */ } },
        () => { if (tab.IsSettings) SettingsTabRemoved(tab); },
        () => tab.View.Close(),
        () => IncognitoSession.Leave(tab), // вкладка инкогнито в обычном окне; последняя — сессия кончается
        () => tab.Context.Other?.Leave(tab));

    private void CycleTab(int direction)
    {
        var tabs = _strip.Tabs;
        if (tabs.Count == 0) return;
        var current = _active != null ? tabs.ToList().IndexOf(_active) : -1;
        var next = current < 0 ? (direction > 0 ? 0 : tabs.Count - 1) : (current + direction + tabs.Count) % tabs.Count;
        Activate(tabs[next]);
    }

    // ───────────────────────────── строка адреса ─────────────────────────────

    private void FocusAddress()
    {
        TakeAddressFocus();
        _address.SelectAll();
    }

    /// <summary>Программа сама ставит курсор в строку адреса — только по действию человека (новая вкладка, сочетание клавиш).</summary>
    private void TakeAddressFocus()
    {
        _addressWanted = true;
        try { _address.Focus(FocusState.Keyboard); }
        finally { _addressWanted = false; }
    }

    /// <summary>_addressWanted — фокус просит программа по действию человека; _addressAllowed — строка получила фокус законно и ещё не отдала его.</summary>
    private bool _addressWanted, _addressAllowed, _pointerOverAddress;

    /// <summary>
    /// Строка адреса берёт фокус только от человека: щелчок, Tab или <see cref="TakeAddressFocus"/>. Сам WinUI отдаёт его первому
    /// подходящему элементу окна — например, при запуске, — и в строке выделялся полный адрес (docs/ARCHITECTURE.md, п. 37).
    /// </summary>
    private void GuardAddressFocus()
    {
        static bool Down(VirtualKey k) =>
            Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        _address.PointerEntered += (_, _) => _pointerOverAddress = true;
        _address.PointerExited += (_, _) => _pointerOverAddress = false;
        _address.GettingFocus += (_, e) =>
        {
            // Уже разрешённый фокус возвращается сам: закрылось меню строки, окно снова стало активным.
            if (_addressAllowed || _addressWanted || _pointerOverAddress && e.FocusState == FocusState.Pointer
                || Down(VirtualKey.Tab) && !Down(VirtualKey.Menu) && !Down(VirtualKey.Control))
            {
                _addressAllowed = true;
                return;
            }
            // Не вышло перенаправить — фокус вернёт GotFocus.
            if (e.TrySetNewFocusedElement(_focusHolder) || e.TryCancel()) PassFocusToPage();
        };
        Root.GotFocus += (_, _) =>
        {
            if (!AddressFocused) _addressAllowed = false; // фокус взял другой элемент окна
        };
    }

    private void RejectAddressFocus()
    {
        _focusHolder.Focus(FocusState.Programmatic);
        PassFocusToPage();
    }

    /// <summary>Фокус, который не взяла строка адреса, — открытой странице (если она ещё подключается, его отдаст FocusAttachedPage).</summary>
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
            _programmaticText = _address.Text; // набранное отправлено: дальше строка снова следует за страницей
            OpenFromAddress(AddressTarget(text), newTab: false, ActiveContext);
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            ShowAddress(force: true);
            CurrentView?.Focus(FocusState.Programmatic);
        }
    }

    /// <summary>Что набрано в строке: адрес сайта или поиск выбранной поисковой системой. (Настройки и страницы расширений — этапы 11–12.)</summary>
    /// <summary>Куда ведёт набранное: настройки, страница расширения (chrome-extension://), сайт или поиск — общее правило UrlUtil.NormalizeAddress.</summary>
    private string AddressTarget(string text) => AppLinks.IsTyped(text) ? text.Trim() : UrlUtil.NormalizeAddress(text, _ui.SearchEngine);

    /// <summary>Открывает адрес из строки: на открытой вкладке (на стартовой странице — в новой) или в новой вкладке.</summary>
    /// <param name="context">Чьей будет новая вкладка; на открытой адрес открывает её владелец.</param>
    private void OpenFromAddress(string url, bool newTab, TabContext context)
    {
        HideSuggestions();
        if (UrlUtil.IsSettings(url))
        {
            OpenSettings(UrlUtil.IsSiteData(url) ? "site_data" : null);
            return;
        }
        if (AppLinks.Is(url)) { OpenAppLink(url, null, byUser: true, context); return; }
        if (_active == null || _active.IsSettings || newTab) // вкладка «Настройки» — не страница: адрес открывается новой вкладкой
        {
            OpenTab(url, context, activate: true, after: _active);
            return;
        }
        var tab = _active;
        if (tab.View.CoreWebView2 is { } cw) cw.Navigate(url);
        else if (tab.Loaded != null)
        {
            // Страница ещё ждёт движок — уйдёт сразу на новый адрес, как только готова (LoadTabAsync). Адрес — уже у вкладки: закроют профиль
            // раньше — он сохранится.
            tab.NextUrl = tab.Url = url;
            tab.Title = "";
            _strip.Refresh(tab);
            ShowAddress(force: true);
            Session.SaveSoon();
        }
        tab.View.Focus(FocusState.Programmatic);
    }

    /// <summary>Из строки адреса инкогнито копируем сами: само поле положило бы адрес и в журнал буфера Windows. false — вкладка обычная.</summary>
    private bool CopyAddress()
    {
        if (!ActiveContext.IsIncognito || _address.SelectedText is not { Length: > 0 } text) return false;
        CopyText(text, incognito: true);
        return true;
    }

    private bool AddressFocused => _address.FocusState != FocusState.Unfocused;

    /// <summary>В строке текст, набранный руками (отличается от того, что туда поставила программа).</summary>
    private bool AddressTyped => _address.Text != _programmaticText;

    /// <summary>Адрес открытой страницы: в строке — полностью, пока в ней курсор, иначе коротко (без https:// и www).</summary>
    private void ShowAddress(bool force = false)
    {
        // Страница сменила свой адрес, пока человек набирает свой, — набранное не стираем.
        if (!force && AddressTyped) { UpdateAddressTitle(); return; }
        var url = _active?.Url ?? "";
        SetAddressText(AddressFocused ? url : Short(url));
        if (!AddressFocused) _address.Select(0, 0); // тот же текст выделения не сбрасывает
        UpdateAddressTitle();
    }

    /// <summary>
    /// Коротко, как в Яндекс Браузере и WPF-версии: только сайт, без https:// и www («youtube.com»).
    /// Целиком адрес виден, когда курсор в строке.
    /// </summary>
    private static string Short(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || u.Host.Length == 0) return url;
        string host;
        try { host = new System.Globalization.IdnMapping().GetUnicode(u.Host); } catch { host = u.Host; }
        if (host.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) host = host[4..];
        return u.IsDefaultPort ? host : host + ":" + u.Port;
    }

    /// <summary>Заголовок страницы по центру строки — если он есть, курсор не в строке и он не повторяет адрес.</summary>
    private void UpdateAddressTitle()
    {
        var title = _active?.Title?.Trim();
        if (string.IsNullOrEmpty(title) || AddressFocused || string.Equals(title, _address.Text, StringComparison.OrdinalIgnoreCase))
        {
            _addressTitle.Visibility = Visibility.Collapsed;
            return;
        }
        _addressTitle.Text = title;
        // Отступ с обеих сторон — шире адреса слева: надпись остаётся по центру и не заходит на адрес.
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

    /// <summary>Адрес ссылки под курсором (null — убрать); переключение вкладки прячет сразу.</summary>
    private void ShowLinkStatus(string? text, bool now = false)
    {
        if (now) _linkStatus.Clear();
        else _linkStatus.Set(text);
    }

    // ───────────────────────────── окно ─────────────────────────────

    /// <summary>
    /// Где в шапке «заголовок окна»: вся строка вкладок и угол над боковой панелью, кроме вкладок, «+» и кнопок окна.
    /// Перетаскивание за заголовок, прилипание к краям, двойной щелчок и меню окна делает сама Windows —
    /// как у WindowChrome в WPF-версии. (Своё перетаскивание из обработчика нажатия WinUI не работает: WinUI
    /// уже забрал нажатие, и Windows включала режим «окно едет за мышью до следующего щелчка».)
    /// </summary>
    private void UpdateCaption()
    {
        // Окно уже закрыли (полоса вкладок закрытого окна ещё досылает перестройку) — шапки у него больше нет.
        if (_closed || AppWindow == null || Root.XamlRoot is not { } root) return;
        var k = root.RasterizationScale;
        RectInt32 R(Windows.Foundation.Rect r) => new(
            (int)Math.Round(r.X * k), (int)Math.Round(r.Y * k), (int)Math.Round(r.Width * k), (int)Math.Round(r.Height * k));
        Windows.Foundation.Rect Bounds(FrameworkElement e) =>
            e.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight));
        try
        {
            // Заголовок — только промежутки между нажимаемым (исключения Passthrough у окна без заголовка
            // Windows не учитывала: кнопки и вкладки тоже становились заголовком).
            var busy = new FrameworkElement[] { _profileButton }.Where(e => e.ActualWidth > 0).Append(_windowButtons)
                .Select(Bounds).Select(r => (L: r.Left, R: r.Right)).ToList();
            // Вкладки и «+» — одним куском по их местам в раскладке (см. TabStrip.InteractiveSpan).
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
            if (_pageFullScreen) caption.Clear(); // шапки нет: верх видео — не заголовок окна
            var source = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            source.SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, caption.ToArray());
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private CaptionMenuHook? _captionHook;

    /// <summary>Правая кнопка по шапке окна — своё меню (в оформлении программы) вместо системного меню Windows.</summary>
    private void BuildCaptionMenu()
    {
        // Основной путь — события InputNonClientPointerSource (у окна со своей шапкой WinUI забирает мышь над ней,
        // и до подкласса окна WM_NCRBUTTONUP может не дойти); подкласс оставлен запасным путём.
        try
        {
            var source = Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            var rightDown = false;
            source.PointerPressed += (_, e) =>
            {
                rightDown = Native.RightButtonDown();
                // Щелчок по шапке (пустое место, кнопки окна) закрывает открытую папку закладок, как щелчок в любом месте окна.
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

    /// <summary>Меню окна в точке шапки (в пикселях разметки). Два пути вызова не должны показать его дважды.</summary>
    private void ShowCaptionMenu(double x, double y)
    {
        if (DateTime.UtcNow - _captionMenuAt < TimeSpan.FromMilliseconds(400)) return;
        _captionMenuAt = DateTime.UtcNow;
        {
            var maximized = _presenter.State == OverlappedPresenterState.Maximized;
            Hint.HideNow();
            // Порядок — как в меню шапки WPF-версии (ShowWindowMenu).
            var items = new List<Look.MenuItem>
            {
                new(L.T("common.new_window"), false, () => OpenWindow(from: this, profile: SameOwner)) { Glyph = "\uE737", Keys = "Ctrl+N" },
            };
            // Мониторов больше одного — «Новое окно на другом мониторе».
            if (NextMonitor() != null)
                items.Add(new(L.T("main_window.menu_new_window_other_monitor"), false, () => { if (NextMonitor() is { } m) OpenWindow(from: this, monitor: m, profile: SameOwner); }) { Glyph = "\uE7F4" });
            items.Add(new(L.T("shortcuts.incognito_window"), false, () => OpenIncognito(this)) { Icon = IncognitoMask.Line(16, Look.Text), Keys = "Ctrl+Shift+N" });
            // В окне другого профиля — только его вкладки.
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

    // ───────────────────────────── полноэкранное видео ─────────────────────────────

    private bool IsLoading => _active is BrowserTab { Loading: true };

    /// <summary>Пока страница грузится, кнопка останавливает загрузку, иначе обновляет.</summary>
    private void ReloadOrStop()
    {
        if (CurrentView?.CoreWebView2 is not { } cw) return;
        if (IsLoading) cw.Stop(); else cw.Reload();
    }

    /// <summary>Пока страница грузится, «Обновить» становится «Остановить» (крестик).</summary>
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
    private bool _pageFullScreen;
    private WebView2? _fullScreenView; // чья страница во весь экран
    private readonly List<UIElement> _hiddenByFullScreen = new();

    /// <summary>Страница просит полный экран (видео): прячем все панели, страница занимает монитор целиком; обратно — когда просит выйти.</summary>
    private void SetPageFullScreen(WebView2 view, bool on)
    {
        // Запоздалый выход прежней страницы не должен сбить полный экран новой.
        if (view != (on ? CurrentView : _fullScreenView)) return;
        if (on == _pageFullScreen) return;
        _pageFullScreen = on;
        _fullScreenView = on ? view : null;
        CloseOverlays();
        if (on)
        {
            foreach (UIElement child in Root.Children)
                if (child != _content && child.Visibility == Visibility.Visible) { _hiddenByFullScreen.Add(child); child.Visibility = Visibility.Collapsed; }
            Grid.SetRow(_content, 0); Grid.SetColumn(_content, 0);
            Grid.SetRowSpan(_content, 4); Grid.SetColumnSpan(_content, 2);
            _contentBg.CornerRadius = _contentClip.CornerRadius = new CornerRadius(0);
            _fullScreenGuard.Enter();
        }
        else
        {
            _fullScreenGuard.Leave();
            foreach (var child in _hiddenByFullScreen) child.Visibility = Visibility.Visible;
            _hiddenByFullScreen.Clear();
            Grid.SetRow(_content, 3); Grid.SetColumn(_content, 1);
            Grid.SetRowSpan(_content, 1); Grid.SetColumnSpan(_content, 1);
            PlaceSideButtons();
            UpdateBookmarksBar(); // за время просмотра настройка или вкладка могли смениться
        }
    }

    /// <summary>Выйти из полного экрана самим (уходят на другую вкладку, окно — в трей): вернуть панели и сказать об этом странице.</summary>
    private void LeavePageFullScreen()
    {
        if (!_pageFullScreen || _fullScreenView is not { } view) return;
        SetPageFullScreen(view, false);
        try { _ = view.CoreWebView2?.ExecuteScriptAsync("document.fullscreenElement && document.exitFullscreen()"); }
        catch (Exception ex) { Journal.Log(ex); } // страница закрывается
    }

    private void ToggleMaximize()
    {
        if (_presenter.State == OverlappedPresenterState.Maximized) _presenter.Restore();
        else _presenter.Maximize();
    }

    private void UpdateMaxButton()
    {
        if (_maxGlyph == null) return;
        _maxGlyph.Glyph = _presenter.State == OverlappedPresenterState.Maximized ? "" : "";
    }

    /// <summary>В трей: окно прячется, остаётся всплывающая панель (её кнопка «Открыть браузер» возвращает окно).</summary>
    private void HideToTray()
    {
        Hint.HideNow();
        // Видео во весь экран: сначала выйти из полного экрана (как в WPF-версии), иначе окно вернётся из трея без панелей.
        LeavePageFullScreen();
        if (!_isPrimary) _inTray = true; // вернётся по «Открыть» из трея вместе с основным
        AppWindow.Hide();
        if (!All.Any(w => w.AppWindow.IsVisible)) SyncHub.Leave();
    }

    /// <summary>Строит окно, не показывая его: накрыто (cloak) на время первого кадра, потом спрятано как «в трей».</summary>
    public void ActivateHidden()
    {
        _builtHidden = true;
        Native.Cloak(_hwnd, true);
        Activate();
        AppWindow.Hide();
        Native.Cloak(_hwnd, false);
    }

    /// <summary>Окно построено, но на экране ещё не было.</summary>
    private bool _builtHidden;

    public void BringToFront()
    {
        _closedAway = false;
        _inTray = false;
        if (_builtHidden)
        {
            _builtHidden = false;
            OpenTrace.Begin("первый показ окон из трея");
            TraceFrame("кадр показанного окна нарисован");
        }
        if (_isPrimary) ShowTrayWindows(); // сначала они, потом основное — оно окажется сверху
        if (_maximizeOnShow)
        {
            _maximizeOnShow = false;
            CloakUntilDrawn(); // нарисовано оно ещё под другой размер — на экран выйдет, когда перерисуется
            _presenter.Maximize(); // показывает окно сразу развёрнутым
        }
        else if (!AppWindow.IsVisible) AppWindow.Show();
        if (_presenter.State == OverlappedPresenterState.Minimized) _presenter.Restore(); // в прежнем состоянии (развёрнутым, если было)
        Activate();
        Native.ForceForeground(_hwnd); // поверх и с фокусом, даже когда Windows не даёт его перехватить
        RevealWhenDrawn(front: true);
    }

    /// <summary>Выход: страницы закрываются штатно (движок дописывает данные).</summary>
    public void Shutdown()
    {
        foreach (var t in _strip.Tabs.ToList())
            try { t.View.Close(); } catch (Exception ex) { Journal.Log(ex); }
        try { _home?.Close(); } catch (Exception ex) { Journal.Log(ex); }
        try { Close(); } catch { /* уже закрыто */ }
    }
}
