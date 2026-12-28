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
/// Отдельное окно приложения — раскладка попапа «Отдельным окном» (как AppWindow в WPF-версии): обычное окно Windows,
/// есть на панели задач, сворачивается, становится оконным и переносится между мониторами. Запоминает, куда и как его
/// поставили (<see cref="Site.Window"/>); без сохранённого — открывается развёрнутым на весь экран.
/// Своя шапка 34: значок и название (за них окно двигают), кнопки «Расположение», «Обновить», «Открыть в браузере»,
/// свернуть, развернуть, закрыть; правая кнопка по шапке — своё меню окна, в нём же автообновление страницы (отсчёт — рядом
/// с названием). Страница приложения лежит в окне как обычный элемент (без снимков и подложек).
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
    /// <summary>Куда окно ставится при открытии (пока <see cref="_placing"/>): смена масштаба при переезде не меняет его размер.</summary>
    private Native.RECT? _placingRect;

    public Site Site { get; }

    /// <summary>С какой панели открыто: от этого зависит, чью запомненную раскладку менять.</summary>
    public PopupSource Source { get; set; }

    public event Action<SiteWindow, PopupLayout>? LayoutRequested;
    public event Action<SiteWindow>? ExpandRequested;
    /// <summary>Окно закрыли крестиком (страница ещё в окне — её можно забрать).</summary>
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

        // Своя шапка, как WindowChrome у WPF-версии: заголовка Windows нет, рамка изменения размера есть.
        _presenter = OverlappedPresenter.Create();
        _presenter.SetBorderAndTitleBar(true, false);
        var scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        _presenter.PreferredMinimumWidth = (int)(420 * scale);
        _presenter.PreferredMinimumHeight = (int)(360 * scale);
        AppWindow.SetPresenter(_presenter);
        // Наименьший размер — по масштабу монитора, где окно сейчас; при открытии окно встаёт точно на своё место.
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
        Grid.SetRow(Dialogs, 1); // окна-вопросы страницы приложения — над ней, в этом окне (ScriptDialogs.HostFor)
        _root.Children.Add(Dialogs);
        Content = _root;
        MainWindow.AttachProfileHotkey(_root); // Alt+S, когда клавиатура у рамки окна, а не у страницы

        BuildCaptionMenu();

        _lastState = _presenter.State;
        _root.SizeChanged += (_, _) => UpdateCaption();
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange || e.DidPresenterChange) UpdateMaxButton();
            // «Развернуть» / «оконное» пишется на диск сразу (как в WPF-версии), а не только при закрытии окна.
            var state = _presenter.State;
            var stateChanged = state != _lastState;
            _lastState = state;
            if (e.DidSizeChange || e.DidPositionChange || e.DidPresenterChange) Remember(save: e.DidPresenterChange || stateChanged);
        };
        // Страница не должна погибнуть вместе с окном: хозяин (EdgeController) забирает её до закрытия.
        // Alt+F4 и «Закрыть окно» на панели задач приходят сюда; свой крестик в шапке — через CloseByUser.
        AppWindow.Closing += (_, _) => ReportClosedByUser();
        // Window.Close() (свой крестик) не поднимает AppWindow.Closing — на всякий случай сообщаем и здесь,
        // иначе хозяин считает окно открытым: плитка «открыто», а следующее нажатие попадает в закрытое окно.
        Closed += (_, _) =>
        {
            IsClosed = true;
            _autoReloadTimer?.Stop();
            ReportClosedByUser();
        };
    }

    private bool _reported;
    /// <summary>Окно уже закрыто (его нельзя показать снова — нужно новое).</summary>
    public bool IsClosed { get; private set; }

    private void ReportClosedByUser()
    {
        if (_closingQuietly || _reported) return;
        _reported = true;
        if (!IsClosed) Remember(save: true);
        ClosedByUser?.Invoke(this);
    }

    /// <summary>Крестик в шапке: как закрытие окна пользователем (страница уходит хозяину), потом окно закрывается.</summary>
    private void CloseByUser()
    {
        ReportClosedByUser();
        _closingQuietly = true;
        Close();
    }

    /// <summary>
    /// Кладёт страницу приложения в окно. Пока содержимое окна не загружено (окно только что создано и не показано),
    /// WebView2 в него не добавляется (0x800F1000) — тогда страница переезжает, как только окно загрузится.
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
            // Страница приходит спрятанной: новая создаётся свёрнутой (EnsureView), а из попапа — свёрнутой после его закрытия
            // или прозрачной посреди проявления. Попап показывает её сам (Show), окно — здесь.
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

    /// <summary>Имя и значок приложения в шапке; значок окна на панели задач и в Alt+Tab — значок приложения.</summary>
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
        title.SizeChanged += (_, _) => UpdateCaption(); // отсчёт появился, исчез или сдвинулся вместе с названием
        _header.Children.Add(title);
        UpdateTitle();
        // Переименовали, догрузился значок — шапка, заголовок и значок на панели задач меняются сразу.
        Site.Changed += UpdateTitle;
        Closed += (_, _) => Site.Changed -= UpdateTitle;

        // Кнопки шапки — серые, как WindowButton WPF-версии; крестик под курсором краснеет.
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
        // Крестик нажимается до самого угла окна, а выглядит как остальные кнопки (28 из 34 px высоты, 4 px от края).
        var close = Look.ExtendToCorner((Grid)_buttons.Children[^1], top: (HeaderHeight - 28) / 2, right: 4);
        close.VerticalAlignment = VerticalAlignment.Top;
        foreach (var b in _buttons.Children.OfType<Grid>().Where(x => x != max))
            Hint.Attach(b, (string)b.Tag, this, HintSide.Below);
        Hint.Attach(max, () => _presenter.State == OverlappedPresenterState.Maximized ? L.T("common.restore_window") : L.T("common.maximize"),
            this, () => HintSide.Below);
        Grid.SetColumn(_buttons, 1);
        _header.Children.Add(_buttons);
    }

    // ───────────────────────────── шапка ─────────────────────────────

    /// <summary>
    /// Заголовок окна — вся шапка левее кнопок, кроме отсчёта автообновления (он нажимается): перетаскивание, прилипание
    /// к краям и двойной щелчок делает сама Windows (так же, как у основного окна), меню — своё (<see cref="ShowCaptionMenu"/>).
    /// </summary>
    private void UpdateCaption()
    {
        if (_root.XamlRoot is not { } xr || _buttons.ActualWidth <= 0) return;
        var k = xr.RasterizationScale;
        try
        {
            var left = _buttons.TransformToVisual(null).TransformPoint(new Windows.Foundation.Point(0, 0)).X;
            var timerWidth = AutoReloadOn ? _autoReloadButton.Width + _autoReloadButton.Margin.Left : 0;
            // Длинное название обрезается, а не выталкивает отсчёт под кнопки (36 — отступ и значок слева).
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

    // ───────────────────────────── меню шапки ─────────────────────────────

    private CaptionMenuHook? _captionHook;
    private DateTime _captionMenuAt;

    /// <summary>Правая кнопка по шапке и Alt+Пробел — своё меню вместо системного (два пути, как в MainWindow.BuildCaptionMenu).</summary>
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

    /// <summary>Меню окна в точке шапки (в пикселях разметки). Два пути вызова не должны показать его дважды.</summary>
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
            // Окно закрывается после обработки щелчка: меню — часть этого окна.
            new(L.T("common.close"), false, () => DispatcherQueue.TryEnqueue(CloseByUser)) { Glyph = "\uE8BB", Keys = "Alt+F4" },
        };
        Look.Menu(items).ShowAt(_root, new FlyoutShowOptions
        {
            Position = new Windows.Foundation.Point(x, y), Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft,
        });
    }

    // ───────────────────────────── автообновление ─────────────────────────────

    private int _autoReloadSeconds;
    private DateTime _autoReloadAtUtc;
    private DispatcherQueueTimer? _autoReloadTimer;
    private Grid _autoReloadButton = null!;
    private TextBlock _autoReloadText = null!;

    private bool AutoReloadOn => _autoReloadSeconds > 0;

    /// <summary>Отсчёт до обновления справа от названия; щелчок выключает автообновление (как у вкладки).</summary>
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

    /// <summary>Автообновление страницы, пока окно открыто (0 — выключить). Как у вкладки, между запусками не хранится.</summary>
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

    // ───────────────────────────── место окна ─────────────────────────────

    /// <summary>
    /// Ставит окно при открытии точно в этот прямоугольник (пиксели). Если окно при этом переехало на монитор с другим
    /// масштабом, WinUI пересчитал бы размер пропорцией масштабов — запомненный размер окна сбился бы.
    /// </summary>
    private void PlaceAt(RectInt32 r)
    {
        var rect = new Native.RECT { Left = r.X, Top = r.Y, Right = r.X + r.Width, Bottom = r.Y + r.Height };
        _placingRect = rect;
        AppWindow.MoveAndResize(r);
        DpiGuard.Recheck(_hwnd, rect);
    }

    /// <summary>Записывает текущее положение в <see cref="Site.Window"/> (свёрнутое не считается).</summary>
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
    /// Показывает окно там, куда его поставил пользователь; если положения нет (или тот монитор отключён) —
    /// разворачивает на весь экран на мониторе <paramref name="monitor"/>. Окно уже открыто — только выводит вперёд.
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

        // Вызвали на другом мониторе: окно встаёт на то же место того монитора и занимает ту же долю экрана
        // (место пересчитывается под его разрешение); развёрнутое — разворачивается на нём.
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
        if (saved != null && !saved.Maximized && !normalOk) saved = null;   // окно было на отключённом мониторе

        _placing = true;
        // Окно ставится и разворачивается ещё до показа и скрытым (DWM cloak): не видно ни прыжка, ни анимации
        // разворачивания, ни первого пустого кадра. Показываем, когда окно уже нарисовано.
        Native.Cloak(_hwnd, true);
        try
        {
            if (saved is { Maximized: false })
                PlaceAt(new RectInt32(saved.Left, saved.Top, saved.Width, saved.Height));
            else
            {
                // Развёрнутое: ставим рамку на нужный монитор, а потом разворачиваем — так оно развернётся именно там.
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
        // Кадром позже: первый кадр уже у DWM.
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(120);
        timer.IsRepeating = false;
        timer.Tick += (_, _) => Native.Cloak(_hwnd, false);
        timer.Start();
        UpdateMaxButton();
    }

    private void FocusPage() => Site.View?.Focus(FocusState.Programmatic);

    /// <summary>Забирает страницу из окна и закрывает его, не считая это закрытием крестиком.</summary>
    public void ReleaseAndClose()
    {
        if (!IsClosed) Remember(save: true);
        if (Site.View is { } v) _host.Children.Remove(v);
        _closingQuietly = true;
        Close();
    }

    /// <summary>Выход из программы: страница закрывается штатно (движок дописывает данные).</summary>
    public void Shutdown()
    {
        _closingQuietly = true;
        try { Site.View?.Close(); } catch (Exception ex) { Journal.Log(ex); }
        try { Close(); } catch { /* уже закрыто */ }
    }
}
