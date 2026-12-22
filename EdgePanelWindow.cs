using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using WinRT.Interop;
using WinUIEx;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Всплывающая панель — панель-«чёлка» с приложениями у края экрана (вид — как EdgePanel в WPF-версии).
/// Окно стоит на месте и всегда размером с открытую панель (плюс место под тень); при открытии и закрытии меняется
/// только контур — его анимирует композиция в своём потоке. Тень — в этом же окне. Вне контура окно сквозное для мыши.
/// </summary>
public sealed class EdgePanelWindow : Window
{
    private const double HandleLength = 84, HandleDepth = 5, SlideDistance = 10, GripLength = 7, GripReach = 7;

    private readonly nint _hwnd;
    private readonly Grid _scaled = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid _surfaceHost = new();
    private readonly Grid _body = new();
    private readonly StackPanel _stack = new();
    private readonly StackPanel _sitesPanel = new();
    private readonly Grid _openCell = new HandGrid();
    private readonly MoveGrip _gripStart = new(), _gripEnd = new();
    private readonly Dictionary<Site, AppTile> _tiles = new();
    private MoreTile? _more;
    private List<Site> _extras = new();

    private readonly Compositor _c;
    /// <summary>
    /// Тень — у отдельного спрайта, по маске из формы панели. Не LayerVisual: слой с тенью при частичной перерисовке
    /// (там, где шла анимация наведения) пропадал целиком — оставались светлые прямоугольники.
    /// </summary>
    private readonly SpriteVisual _layer;
    private readonly CompositionVisualSurface _shapeSurface;
    private readonly ShapeVisual _shapes;
    /// <summary>Контур: у заливки, обрезки содержимого и света — свои геометрии (меняются в <see cref="SetContour"/>).</summary>
    private CompositionPathGeometry _fillGeometry, _bodyClipGeometry, _glowClipGeometry;
    private readonly CompositionSpriteShape _fill, _glowShape;
    private readonly CompositionGeometricClip _bodyClip;
    private readonly DropShadow _shadow;
    private readonly ShapeVisual _glow;
    private readonly CompositionRadialGradientBrush _light;

    private UiSettings _s = new();
    /// <summary>Край, под который собрана раскладка. Настройки общие: край в них меняется раньше, чем панель перестроена.</summary>
    private EdgeSide _builtSide;
    /// <summary>Панель собрана под другой край — показывать нельзя, сначала <see cref="Configure"/>.</summary>
    public bool Stale => _builtSide != _s.EdgeSide;
    private List<Site> _sites = new();
    private double _openLength, _openDepth, _pad;
    private Size _size;
    private double _k = 1, _scale = 1;
    private Native.RECT _windowRect;
    /// <summary>Левый верхний угол содержимого (панель + место под тень) на экране; окно может быть обрезано границей монитора.</summary>
    private Native.POINT _origin;
    private readonly PixelFit _fit;
    /// <summary>Идёт скрытая перестройка (<see cref="RelayoutHidden"/>): <see cref="Park"/> окно не показывает.</summary>
    private bool _holdCloak;
    private int _relayout;

    /// <summary>Открытый контур в пикселях экрана — его читает поток хука мыши.</summary>
    private volatile Vector2[]? _hitPolygon;

    public event Action<Site>? SiteClicked;
    public event Action? OpenClicked;
    /// <summary>Иконки сейчас — размеры и цвета (для списка «⋯»).</summary>
    public TileLook TileStyle { get; private set; } = new();
    /// <summary>Масштаб панели («размер панели»).</summary>
    public double Scale => _k;
    /// <summary>Скругление списка «⋯»: как у панели, но не больше четверти плитки сверху.</summary>
    public double FlyoutRadius => Math.Min(_s.PanelRadius, Math.Clamp(_s.TileSize, 24, 96) / 2 + 4);
    public IReadOnlyList<Site> Extras => _extras;
    public bool MenuOpen => AppMenu.IsOpen;
    /// <summary>Панель взяли за ручку, ведут (курсор в пикселях экрана), отпустили.</summary>
    public event Action? MoveStarted, MoveEnded;
    public event Action<Native.POINT>? MoveDragged;

    /// <summary>Панель тащат за ручку.</summary>
    public bool Moving { get; private set; }

    public bool IsOpen { get; private set; }
    public Native.Monitor? Monitor { get; private set; }
    public bool IsVisible => Monitor != null;

    /// <summary>Прямоугольник открытой панели на экране, в пикселях (без места под тень).</summary>
    public Native.RECT ScreenRect { get; private set; }

    public EdgePanelWindow()
    {
        Title = "MyBrowser — всплывающая панель";
        SystemBackdrop = new TransparentTintBackdrop();

        _body.Children.Add(_stack);
        _scaled.Children.Add(_surfaceHost);
        _scaled.Children.Add(_body);
        // Корень — Canvas: он не обрезает содержимое по своему размеру. Пока WinUI не догнал новый размер окна,
        // Grid обрезал бы панель по прежнему (так панель «резалась» при переносе к другому краю).
        var root = new Canvas { Background = new SolidColorBrush(Colors.Transparent) };
        root.Children.Add(_scaled);
        Content = root;

        _hwnd = WindowNative.GetWindowHandle(this);
        _fit = new PixelFit(_scaled);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.SetBorderAndTitleBar(false, false);
            op.IsResizable = false;
            op.IsMaximizable = false;
            op.IsMinimizable = false;
            op.IsAlwaysOnTop = true;
        }
        // После настроек WinUI: они возвращают окну рамку, а от неё — белые полосы по краям.
        Native.MakeOverlay(_hwnd, noActivate: true);
        Native.SetClickThrough(_hwnd, true);
        // Переехала на монитор с другим масштабом: окно — обратно на посчитанное место. Сменили масштаб самого
        // монитора — панель встаёт заново, уже по новому масштабу.
        DpiGuard.Attach(_hwnd, () => IsVisible ? _windowRect : null, scale =>
        {
            if (Monitor is not { } m || Math.Abs(scale - _scale) < 0.001) return;
            UiThread.Post(() =>
            {
                if (Monitor?.Handle != m.Handle) return;
                if (Native.Monitors().FirstOrDefault(x => x.Handle == m.Handle) is { } fresh) Park(fresh);
            });
        });

        // Композиция: тень и заливка по контуру (слой с тенью), над ними — свет под курсором, обрезанный по контуру.
        _c = Motion.VisualOf(_surfaceHost).Compositor;
        _fillGeometry = _c.CreatePathGeometry();
        _bodyClipGeometry = _c.CreatePathGeometry();
        _glowClipGeometry = _c.CreatePathGeometry();
        _fill = _c.CreateSpriteShape(_fillGeometry);
        _shapes = _c.CreateShapeVisual();
        _shapes.Shapes.Add(_fill);
        _shadow = _c.CreateDropShadow();
        _shadow.Color = Colors.Black;
        _shapeSurface = _c.CreateVisualSurface();
        _shapeSurface.SourceVisual = _shapes;
        _shadow.Mask = _c.CreateSurfaceBrush(_shapeSurface);
        _layer = _c.CreateSpriteVisual();
        _layer.Shadow = _shadow;
        _light = _c.CreateRadialGradientBrush();
        _light.MappingMode = CompositionMappingMode.Absolute;
        _light.EllipseRadius = new Vector2(120, 120);
        // Свет — заливка той же формы, что и панель: за её контур (на тень) он не выходит.
        _glowShape = _c.CreateSpriteShape(_glowClipGeometry);
        _glowShape.FillBrush = _light;
        _glow = _c.CreateShapeVisual();
        _glow.Shapes.Add(_glowShape);
        _glow.Opacity = 0;
        var container = _c.CreateContainerVisual();
        container.Children.InsertAtTop(_layer);
        container.Children.InsertAtTop(_shapes);
        container.Children.InsertAtTop(_glow);
        ElementCompositionPreview.SetElementChildVisual(_surfaceHost, container);
        _bodyClip = _c.CreateGeometricClip(_bodyClipGeometry);
        Motion.VisualOf(_body).Clip = _bodyClip;
        Motion.SetOpacity(_body, 0);

        // Свет под курсором: проявляется при наведении и следует за мышью.
        root.PointerMoved += (_, e) =>
        {
            var p = e.GetCurrentPoint(_surfaceHost).Position;
            _light.EllipseCenter = new Vector2((float)p.X, (float)p.Y);
        };
        root.PointerEntered += (_, e) =>
        {
            var p = e.GetCurrentPoint(_surfaceHost).Position;
            _light.EllipseCenter = new Vector2((float)p.X, (float)p.Y);
            if (_s.PanelGlass) FadeGlow(1, 150);
        };
        root.PointerExited += (_, _) => FadeGlow(0, 240);

        BuildOpenCell();
        foreach (var grip in new[] { _gripStart, _gripEnd })
        {
            Hint.Attach(grip, () => "Перетащите, чтобы передвинуть панель", this, () => HintSideFor(_s.EdgeSide));
            grip.PointerEntered += (_, _) => GripMark(grip, true);
            grip.PointerExited += (_, _) => GripMark(grip, Moving);
            grip.PointerPressed += (_, e) =>
            {
                if (!IsOpen || Moving || !e.GetCurrentPoint(grip).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                Hint.HideNow();
                StartMove(grip);
            };
        }
        AppWindow.Show(false);
        Native.Cloak(_hwnd, true);
    }

    // ───────────────────────────── настройка и размеры ─────────────────────────────

    public void Configure(UiSettings s, IEnumerable<Site> sites)
    {
        _s = s;
        _builtSide = s.EdgeSide;
        _sites = sites.Where(x => !x.IsExtra).ToList();
        _extras = sites.Where(x => x.IsExtra).ToList();
        var vertical = s.EdgeSide is EdgeSide.Left or EdgeSide.Right;

        var tile = Math.Clamp(s.TileSize, 24, 96);
        var gap = Math.Clamp(s.TileGap, 0, 40);
        var cell = tile + gap;
        var icon = Math.Clamp(s.IconSize, 12, 64);
        var pad = Math.Clamp(s.PanelPadding, 0, 40);
        var panelColor = ColorText.Parse(s.PanelColor, Colors.Black);
        var look = new TileLook
        {
            Owner = this,
            HintSide = HintSideFor(s.EdgeSide),
            Vertical = vertical,
            Side = s.EdgeSide,
            Tile = tile,
            CellWidth = vertical ? tile : cell,
            CellHeight = vertical ? cell : tile,
            Icon = icon,
            Highlight = icon + 8,
            HoverColor = ColorText.Lighten(panelColor, 22),
            Badge = Math.Clamp(s.BadgeSize, 10, 28),
            BadgeColor = ColorText.Parse(s.BadgeColor, Color.FromArgb(255, 0xE5, 0x48, 0x4D)),
            PanelColor = panelColor,
            FlyoutColor = TileLook.FlyoutColorOf(s),
            MoreGlyph = Math.Clamp(s.OpenButtonSize, 8, 32),
            BadgeCorner = s.BadgeCorner,
            BadgeInset = Math.Max(0, (tile - icon) / 2 - 6),
            LoadedStyle = s.LoadedStyle,
            ActiveStyle = s.ActiveStyle,
            ActiveBarColor = ColorText.Parse(s.ActiveBarColor, Colors.White),
            ActiveBarLength = Math.Clamp(s.ActiveBarLength, 4, 40),
            ActiveBackdropColor = WithAlpha(ColorText.Parse(s.ActiveBackdropColor, Colors.White), s.ActiveBackdropOpacity, 0.02),
            ActiveBackdropSize = Math.Round((icon + 8) * Math.Clamp(s.ActiveBackdropSize, 50, 160) / 100),
        };

        // Иконки приложений: те же квадратики, что в WPF-версии.
        TileStyle = look;
        foreach (var t in _tiles.Values) t.Detach();
        _tiles.Clear();
        _more?.Detach();
        _more = null;
        _sitesPanel.Children.Clear();
        _sitesPanel.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        foreach (var site in _sites)
        {
            var t = new AppTile(site, look);
            t.Clicked += () => SiteClicked?.Invoke(site);
            t.ContextRequested += AppMenu.Show;
            _tiles[site] = t;
            _sitesPanel.Children.Add(t.Cell);
        }

        _stack.Children.Clear();
        _stack.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        // Ручки на концах панели: за них её перетаскивают к другому краю или вдоль края. Браться можно ещё на GripReach
        // дальше — в отступе у конца панели; поперёк — короткая чёрточка, видная при наведении.
        foreach (var grip in new[] { _gripStart, _gripEnd })
        {
            var inner = grip == _gripStart; // у начальной ручки значки — дальше по панели
            grip.Width = vertical ? tile : GripLength + GripReach;
            grip.Height = vertical ? GripLength + GripReach : tile;
            var outward = inner ? -GripReach : 0;
            var outwardEnd = grip == _gripEnd ? -GripReach : 0;
            grip.Margin = vertical ? new Thickness(0, outward, 0, outwardEnd) : new Thickness(outward, 0, outwardEnd, 0);
            var mark = grip.Mark;
            mark.Width = vertical ? 14 : 3;
            mark.Height = vertical ? 3 : 14;
            // Чёрточка ближе к краю экрана и прижата к соседнему значку (а не посередине ручки).
            mark.HorizontalAlignment = vertical
                ? (s.EdgeSide == EdgeSide.Left ? HorizontalAlignment.Left : HorizontalAlignment.Right)
                : (inner ? HorizontalAlignment.Right : HorizontalAlignment.Left);
            mark.VerticalAlignment = vertical
                ? (inner ? VerticalAlignment.Bottom : VerticalAlignment.Top)
                : (s.EdgeSide == EdgeSide.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom);
            const double toEdge = 4, toIcon = -2; // отрицательный — заходит в зазор ячейки значка
            mark.Margin = s.EdgeSide switch
            {
                EdgeSide.Left => inner ? new Thickness(toEdge, 0, 0, toIcon) : new Thickness(toEdge, toIcon, 0, 0),
                EdgeSide.Right => inner ? new Thickness(0, 0, toEdge, toIcon) : new Thickness(0, toIcon, toEdge, 0),
                EdgeSide.Top => inner ? new Thickness(0, toEdge, toIcon, 0) : new Thickness(toIcon, toEdge, 0, 0),
                _ => inner ? new Thickness(0, 0, toIcon, toEdge) : new Thickness(toIcon, 0, 0, toEdge),
            };
        }
        _stack.Children.Add(_gripStart);
        _stack.Children.Add(_sitesPanel);
        if (_extras.Count > 0)
        {
            // «⋯» — за ней дополнительные приложения; список открывается при наведении.
            _more = new MoreTile(look);
            _more.SetExtras(_extras);
            _sitesPanel.Children.Add(_more.Cell);
        }
        _stack.Children.Add(_openCell);
        _stack.Children.Add(_gripEnd);

        // Кнопка «Открыть браузер» — в такой же ячейке, расстояние до неё задаётся отдельно.
        var openShift = Math.Clamp(s.OpenButtonGap, 0, 60) - gap;
        _openCell.Width = look.CellWidth;
        _openCell.Height = look.CellHeight;
        _openCell.Margin = vertical ? new Thickness(0, openShift, 0, 0) : new Thickness(openShift, 0, 0, 0);
        _openTile.Width = _openTile.Height = tile;
        _openGlyph.FontSize = Math.Clamp(s.OpenButtonSize, 8, 36);

        // Содержимое прижато к краю экрана, отступ от края — как у дальнего края.
        _stack.HorizontalAlignment = s.EdgeSide switch
        {
            EdgeSide.Left => HorizontalAlignment.Left,
            EdgeSide.Right => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center,
        };
        _stack.VerticalAlignment = s.EdgeSide switch
        {
            EdgeSide.Top => VerticalAlignment.Top,
            EdgeSide.Bottom => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center,
        };

        // Размер открытой панели по числу ячеек.
        var count = _sites.Count + 1 + (_extras.Count > 0 ? 1 : 0);
        _openDepth = tile + 2 * pad;
        var shoulder = s.PanelNotch ? Math.Min(16, _openDepth * 0.36) : 0;
        _openLength = Math.Max(cell, count * cell + openShift) + 2 * GripLength + 2 * pad + 2 * shoulder;

        // Окно больше панели на место под тень со всех сторон, кроме края экрана.
        _pad = Math.Ceiling(Math.Clamp(s.PanelShadowSize, 0, 150)) + 2;
        _size = s.EdgeSide switch
        {
            EdgeSide.Left or EdgeSide.Right => new Size(_openDepth + _pad, _openLength + 2 * _pad),
            _ => new Size(_openLength + 2 * _pad, _openDepth + _pad),
        };
        _scaled.Width = _size.Width;
        _scaled.Height = _size.Height;
        _k = Math.Clamp(s.EdgeScale, 0.5, 3);
        _fit.Set(_k, _scale);
        _stack.Margin = s.EdgeSide switch
        {
            EdgeSide.Left => new Thickness(pad, 0, 0, 0),
            EdgeSide.Right => new Thickness(0, 0, pad, 0),
            EdgeSide.Top => new Thickness(0, pad, 0, 0),
            _ => new Thickness(0, 0, 0, pad),
        };

        var fillColor = WithAlpha(panelColor, s.PanelOpacity, 0.05);
        _fill.FillBrush = _c.CreateColorBrush(fillColor);
        _shadow.BlurRadius = (float)Math.Clamp(s.PanelShadowSize, 0, 150);
        _shadow.Opacity = (float)Math.Clamp(s.PanelShadowOpacity, 0, 1);
        _shapes.Size = _layer.Size = _glow.Size = _shapeSurface.SourceSize = new Vector2((float)_size.Width, (float)_size.Height);
        // На светлой панели свет — тёмный отблеск, на тёмной — белый.
        var lightColor = panelColor.R * 0.3 + panelColor.G * 0.59 + panelColor.B * 0.11 > 150 ? Color.FromArgb(255, 60, 70, 90) : Colors.White;
        var a = (byte)Math.Round(60 * Math.Clamp(s.GlowIntensity, 0, 1));
        _light.ColorStops.Clear();
        _light.ColorStops.Add(_c.CreateColorGradientStop(0f, Color.FromArgb(a, lightColor.R, lightColor.G, lightColor.B)));
        _light.ColorStops.Add(_c.CreateColorGradientStop(0.45f, Color.FromArgb((byte)(a / 3), lightColor.R, lightColor.G, lightColor.B)));
        _light.ColorStops.Add(_c.CreateColorGradientStop(1f, Color.FromArgb(0, lightColor.R, lightColor.G, lightColor.B)));

        SnapToState();
        if (Monitor != null) Park(Monitor);
    }

    private static Color WithAlpha(Color c, double opacity, double min) =>
        Color.FromArgb((byte)Math.Round(255 * Math.Clamp(opacity, min, 1)), c.R, c.G, c.B);

    private double Center => _pad + _openLength / 2;
    private double ClosedLength => Math.Min(HandleLength, _openLength);
    private double ClosedDepth => _s.ShowHandle ? HandleDepth : 0;
    private double Duration => Math.Clamp(_s.AnimationMs, 0, 2000);

    private CompositionPath PathFor(double length, double depth) =>
        NotchShape.Path(_s.EdgeSide, length, depth, Center, _size, _s.PanelRadius, _s.PanelNotch);

    // ───────────────────────────── место на экране ─────────────────────────────

    /// <summary>Ставит панель (пока закрытую) к краю монитора со сдвигом из настроек.</summary>
    public void Park(Native.Monitor m)
    {
        Monitor = m;
        _scale = m.Scale;
        // Единица интерфейса панели — k × масштаб этого монитора, даже пока WinUI ещё не заметил переезд.
        _fit.Set(_k, m.Scale);
        var f = _k * m.Scale;
        var vertical = _s.EdgeSide is EdgeSide.Left or EdgeSide.Right;
        int w = (int)Math.Ceiling((vertical ? _openDepth : _openLength) * f);
        int h = (int)Math.Ceiling((vertical ? _openLength : _openDepth) * f);
        int pad = (int)Math.Round(_pad * f);

        // Вдоль края — в пределах рабочей области (не заезжая под панель задач), сдвиг от центра к углам.
        var offset = Math.Clamp(_s.EdgeOffset, -1, 1);
        int Along(int start, int length, int size) => start + (int)Math.Round(Math.Max(0, length - size) * (offset + 1) / 2);

        int x, y;
        switch (_s.EdgeSide)
        {
            case EdgeSide.Left: x = m.Bounds.Left; y = Along(m.Work.Top, m.Work.Height, h); break;
            case EdgeSide.Right: x = m.Bounds.Right - w; y = Along(m.Work.Top, m.Work.Height, h); break;
            case EdgeSide.Top: y = m.Bounds.Top; x = Along(m.Work.Left, m.Work.Width, w); break;
            default: y = m.Bounds.Bottom - h; x = Along(m.Work.Left, m.Work.Width, w); break;
        }
        ScreenRect = new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };

        // Содержимое — панель плюс место под тень (кроме стороны края экрана).
        var full = _s.EdgeSide switch
        {
            EdgeSide.Left => new Native.RECT { Left = x, Top = y - pad, Right = x + w + pad, Bottom = y + h + pad },
            EdgeSide.Right => new Native.RECT { Left = x - pad, Top = y - pad, Right = x + w, Bottom = y + h + pad },
            EdgeSide.Top => new Native.RECT { Left = x - pad, Top = y, Right = x + w + pad, Bottom = y + h + pad },
            _ => new Native.RECT { Left = x - pad, Top = y - pad, Right = x + w + pad, Bottom = y + h },
        };
        // Окно — не дальше границ монитора: у угла тень и панель не заходят на соседний монитор.
        var win = new Native.RECT
        {
            Left = Math.Max(full.Left, m.Bounds.Left), Top = Math.Max(full.Top, m.Bounds.Top),
            Right = Math.Min(full.Right, m.Bounds.Right), Bottom = Math.Min(full.Bottom, m.Bounds.Bottom),
        };
        _origin = new Native.POINT { X = full.Left, Y = full.Top };
        _fit.Offset(full.Left - win.Left, full.Top - win.Top);
        _windowRect = win;
        Native.PlaceTopmost(_hwnd, win.Left, win.Top, win.Width, win.Height);
        DpiGuard.Recheck(_hwnd, win); // при переезде на другой монитор Windows могла подправить размер
        DpiGuard.RecheckSoon(_hwnd, () => IsVisible && Monitor?.Handle == m.Handle ? _windowRect : null);
        if (!_holdCloak) Native.Cloak(_hwnd, false);

        // Открытый контур в пикселях экрана — для проверки «курсор над панелью».
        var poly = NotchShape.Polygon(_s.EdgeSide, _openLength, _openDepth, Center, _size, _s.PanelRadius, _s.PanelNotch);
        _hitPolygon = poly.Select(p => new Vector2(full.Left + p.X * (float)f, full.Top + p.Y * (float)f)).ToArray();
    }

    /// <summary>
    /// Перестраивает панель под новые настройки (другой край) и ставит на монитор <paramref name="m"/> невидимо, а показывает,
    /// когда новый вид уже нарисован. Если перестраивать видимое окно, Windows сразу даёт ему новый размер, а WinUI
    /// перерисовывает содержимое позже — несколько кадров видно прежнюю панель, обрезанную по новому окну.
    /// Возвращает false, если перестройку отменили (панель спрятали или начали новую).
    /// </summary>
    public async Task<bool> RelayoutHidden(UiSettings s, IEnumerable<Site> sites, Native.Monitor m, bool open)
    {
        var v = ++_relayout;
        _holdCloak = true;
        Native.Cloak(_hwnd, true);
        Hint.HideNow();
        IsOpen = open;
        if (!open) SetInteractive(false);
        Configure(s, sites);
        Park(m);
        try
        {
            Content.UpdateLayout();
            // Два кадра XAML (раскладка и отрисовка) и отправка кадра композиции — тогда новый вид уже у Windows.
            await NextFrame();
            await NextFrame();
            await _c.RequestCommitAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        if (v != _relayout || Monitor == null) return false;
        _holdCloak = false;
        Native.Cloak(_hwnd, false);
        if (IsOpen) BringToTop();
        return true;
    }

    /// <summary>Ставит панель на место заново (вдоль того же края): окно только передвигается, вид не меняется.</summary>
    public void MoveAlong(Native.Monitor m) => Park(m);

    private static Task NextFrame()
    {
        var done = new TaskCompletionSource();
        EventHandler<object>? h = null;
        h = (_, _) =>
        {
            CompositionTarget.Rendering -= h;
            done.TrySetResult();
        };
        CompositionTarget.Rendering += h;
        return done.Task;
    }

    /// <summary>Длина открытой панели вдоль края на мониторе <paramref name="m"/>, в пикселях.</summary>
    public int LengthPx(Native.Monitor m) => (int)Math.Ceiling(_openLength * _k * m.Scale);

    /// <summary>Курсор (пиксели экрана) над открытой панелью. Вызывается из потока хука мыши.</summary>
    public bool HitTest(Native.POINT p) =>
        IsOpen && _hitPolygon is { } poly && NotchShape.Contains(poly, new Vector2(p.X, p.Y));

    /// <summary>Делает окно сквозным для мыши или нет (из потока хука мыши — тоже можно).</summary>
    public void SetInteractive(bool on) => Native.SetClickThrough(_hwnd, !on);

    /// <summary>Поднимает окно поверх остальных (другие «поверх всех» окна могли его перекрыть).</summary>
    public void BringToTop()
    {
        if (IsVisible) Native.RaiseTopmost(_hwnd);
    }

    /// <summary>Ставит панель сразу под окно другой программы (<see cref="PopupGuests"/>).</summary>
    public void PlaceUnder(nint window)
    {
        if (IsVisible) Native.PlaceUnder(_hwnd, window);
    }

    /// <summary>
    /// Тень панели не ложится на попап приложения: в его прямоугольнике (пиксели экрана) тень вырезана.
    /// null — тень целиком.
    /// </summary>
    public void ExcludeShadow(Native.RECT? popup, double radius)
    {
        if (popup is not { } r || !IsVisible)
        {
            _layer.Clip = null;
            return;
        }
        var f = _k * _scale;
        var hole = new Rect((r.Left - _origin.X) / f, (r.Top - _origin.Y) / f, r.Width / f, r.Height / f);
        var device = CanvasDevice.GetSharedDevice();
        var all = CanvasGeometry.CreateRectangle(device, 0, 0, (float)_size.Width, (float)_size.Height);
        var cut = CanvasGeometry.CreateRoundedRectangle(device, (float)hole.X, (float)hole.Y, (float)hole.Width, (float)hole.Height,
            (float)radius, (float)radius);
        var clip = all.CombineWith(cut, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
        var geometry = _c.CreatePathGeometry(new CompositionPath(clip));
        _layer.Clip = _c.CreateGeometricClip(geometry);
    }

    // ───────────────────────────── открытие и закрытие ─────────────────────────────

    public void Expand()
    {
        if (IsOpen) return;
        IsOpen = true;
        BringToTop();
        AnimateContour(_openLength, _openDepth, Duration);
        AnimateBody(open: true, Duration);
    }

    public void Retract(bool instant = false)
    {
        Hint.HideNow();
        if (!IsOpen && !instant) return;
        IsOpen = false;
        SetInteractive(false);
        var ms = instant ? 0 : Math.Max(160, Duration * 0.78);
        AnimateContour(ClosedLength, ClosedDepth, ms);
        AnimateBody(open: false, ms);
        FadeGlow(0, 120);
    }

    /// <summary>Панель убирается совсем (на мониторе игра или видео во весь экран).</summary>
    public void HideNow()
    {
        _relayout++;
        _holdCloak = false;
        Hint.HideNow();
        IsOpen = false;
        SetInteractive(false);
        SnapToState();
        Native.Cloak(_hwnd, true);
        Monitor = null;
    }

    private void SnapToState()
    {
        SetContour(IsOpen ? PathFor(_openLength, _openDepth) : PathFor(ClosedLength, ClosedDepth));
        Motion.SetOpacity(_body, IsOpen ? 1 : 0);
        Motion.SetTranslation(_body, IsOpen ? Vector3.Zero : SlideOffset);
    }

    /// <summary>
    /// Ставит контур сразу, без анимации, — новой геометрией. Прежнюю посреди анимации не поправить: StopAnimation("Path")
    /// замораживает промежуточный контур, а присвоенный следом Path не применяется — панель застревала на экране
    /// полуоткрытой, без иконок (программа для скриншотов накрывала экран, пока панель задвигалась).
    /// </summary>
    private void SetContour(CompositionPath path)
    {
        _fill.Geometry = _fillGeometry = _c.CreatePathGeometry(path);
        _bodyClip.Geometry = _bodyClipGeometry = _c.CreatePathGeometry(path);
        _glowShape.Geometry = _glowClipGeometry = _c.CreatePathGeometry(path);
    }

    private Vector3 SlideOffset => _s.EdgeSide switch
    {
        EdgeSide.Left => new Vector3((float)-SlideDistance, 0, 0),
        EdgeSide.Right => new Vector3((float)SlideDistance, 0, 0),
        EdgeSide.Top => new Vector3(0, (float)-SlideDistance, 0),
        _ => new Vector3(0, (float)SlideDistance, 0),
    };

    /// <summary>Пружина без перелёта (как SpringMotion в WPF-версии): быстрый старт, мягкая остановка.</summary>
    private CompositionEasingFunction Spring => _c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.7f), new Vector2(0.2f, 1f));

    private void AnimateContour(double length, double depth, double ms)
    {
        var path = PathFor(length, depth);
        if (ms <= 1) { SetContour(path); return; }
        foreach (var g in new[] { _fillGeometry, _bodyClipGeometry, _glowClipGeometry })
        {
            var a = _c.CreatePathKeyFrameAnimation();
            a.InsertKeyFrame(1f, path, Spring);
            a.Duration = TimeSpan.FromMilliseconds(ms);
            g.StartAnimation("Path", a);
        }
    }

    /// <summary>Содержимое проявляется и чуть выезжает из-за края вместе с контуром.</summary>
    private void AnimateBody(bool open, double ms)
    {
        var v = Motion.VisualOf(_body);
        if (ms <= 1)
        {
            Motion.SetOpacity(_body, open ? 1 : 0);
            Motion.SetTranslation(_body, open ? Vector3.Zero : SlideOffset);
            return;
        }
        var fade = _c.CreateScalarKeyFrameAnimation();
        if (open)
        {
            fade.InsertKeyFrame(0.3f, 0f);
            fade.InsertKeyFrame(1f, 1f, Spring);
        }
        else
        {
            fade.InsertKeyFrame(0.6f, 0f, Spring);
            fade.InsertKeyFrame(1f, 0f);
        }
        fade.Duration = TimeSpan.FromMilliseconds(ms);
        v.StartAnimation("Opacity", fade);
        Motion.Translate(_body, open ? Vector3.Zero : SlideOffset, TimeSpan.FromMilliseconds(ms));
    }

    private void FadeGlow(float to, double ms)
    {
        var a = _c.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1f, to, _c.CreateCubicBezierEasingFunction(new Vector2(0.2f, 0.8f), new Vector2(0.3f, 1f)));
        a.Duration = TimeSpan.FromMilliseconds(ms);
        _glow.StartAnimation("Opacity", a);
    }

    /// <summary>Подсказка — со стороны от края экрана, у которого панель.</summary>
    private static HintSide HintSideFor(EdgeSide side) => side switch
    {
        EdgeSide.Left => HintSide.Right,
        EdgeSide.Right => HintSide.Left,
        EdgeSide.Top => HintSide.Below,
        _ => HintSide.Above,
    };

    // ───────────────────────────── иконки под курсором ─────────────────────────────

    /// <summary>Приложение, над иконкой которого курсор (пиксели экрана); только пока панель открыта.</summary>
    public Site? SiteAt(Native.POINT p) =>
        IsOpen ? _tiles.Values.FirstOrDefault(t => t.ScreenRect(_hwnd).Contains(p))?.Site : null;

    public bool MoreAt(Native.POINT p) => IsOpen && _more != null && _more.ScreenRect(_hwnd).Contains(p);

    /// <summary>Кнопка «⋯» на экране (для места списка); пуста, если дополнительных приложений нет.</summary>
    public Native.RECT? MoreRect => _more is { } m ? m.ScreenRect(_hwnd) : null;

    /// <summary>Подсветка иконки, над которой тащат файлы (null — снять).</summary>
    public void HighlightSite(Site? site)
    {
        foreach (var (s, t) in _tiles) t.Highlight(s == site);
    }

    public void HighlightMore(bool on) => _more?.Highlight(on);

    // ───────────────────────────── перетаскивание за ручку ─────────────────────────────

    /// <summary>
    /// Ведёт панель, пока кнопка зажата. Курсор читается из системы (панель под ним переезжает сама, а раскладка
    /// при смене края перестраивается — события нажатой ручки при этом пропали бы).
    /// </summary>
    private void StartMove(MoveGrip grip)
    {
        Moving = true;
        MoveStarted?.Invoke();
        GripMark(grip, true);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(8);
        timer.Tick += (_, _) =>
        {
            if (!Native.MouseButtonDown())
            {
                timer.Stop();
                Moving = false;
                GripMark(_gripStart, false);
                GripMark(_gripEnd, false);
                MoveEnded?.Invoke();
                return;
            }
            MoveDragged?.Invoke(Native.Cursor());
        };
        timer.Start();
    }

    private static void GripMark(MoveGrip grip, bool on) => Motion.Fade(grip.Mark, on ? 0.55f : 0f, TimeSpan.FromMilliseconds(160));

    /// <summary>Ручка: невидимая полоса с курсором «двигать»; чёрточка проявляется при наведении.</summary>
    private sealed partial class MoveGrip : Grid
    {
        public Border Mark { get; } = new()
        {
            CornerRadius = new CornerRadius(1.5),
            Background = new SolidColorBrush(Color.FromArgb(255, 0xB8, 0xB8, 0xC4)),
            IsHitTestVisible = false,
        };

        public MoveGrip()
        {
            Background = new SolidColorBrush(Colors.Transparent);
            ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.SizeAll);
            Children.Add(Mark);
            Motion.SetOpacity(Mark, 0);
        }
    }

    // ───────────────────────────── кнопка «Открыть браузер» ─────────────────────────────

    private readonly Grid _openTile = new();
    private readonly FontIcon _openGlyph = new()
    {
        Glyph = "",
        FontFamily = new FontFamily("Segoe Fluent Icons,Segoe MDL2 Assets"),
        Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB8, 0xB8, 0xC4)),
        HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private void BuildOpenCell()
    {
        _openCell.Background = new SolidColorBrush(Colors.Transparent);
        _openTile.HorizontalAlignment = HorizontalAlignment.Center;
        _openTile.VerticalAlignment = VerticalAlignment.Center;
        _openTile.Children.Add(_openGlyph);
        _openCell.Children.Add(_openTile);
        Hint.Attach(_openCell, () => "Открыть браузер", this, () => HintSideFor(_s.EdgeSide));
        AppTile.AttachScale(_openCell, _openTile, releaseTo: 1f);
        _openCell.Tapped += (_, _) => OpenClicked?.Invoke();
    }

}
