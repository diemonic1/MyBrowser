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
    private const double HandleLength = 84, HandleDepth = 5, SlideDistance = 10, GripLength = 7;

    private readonly nint _hwnd;
    private readonly Grid _scaled = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Grid _surfaceHost = new();
    private readonly Grid _body = new();
    private readonly StackPanel _stack = new();
    private readonly StackPanel _sitesPanel = new();
    private readonly Grid _openCell = new HandGrid();
    private readonly FrameworkElement _gripStart = new Grid(), _gripEnd = new Grid();
    private readonly Dictionary<Site, Tile> _tiles = new();

    private readonly Compositor _c;
    /// <summary>
    /// Тень — у отдельного спрайта, по маске из формы панели. Не LayerVisual: слой с тенью при частичной перерисовке
    /// (там, где шла анимация наведения) пропадал целиком — оставались светлые прямоугольники.
    /// </summary>
    private readonly SpriteVisual _layer;
    private readonly CompositionVisualSurface _shapeSurface;
    private readonly ShapeVisual _shapes;
    private readonly CompositionPathGeometry _fillGeometry, _bodyClipGeometry, _glowClipGeometry;
    private readonly CompositionSpriteShape _fill;
    private readonly DropShadow _shadow;
    private readonly ShapeVisual _glow;
    private readonly CompositionRadialGradientBrush _light;

    private UiSettings _s = new();
    private List<Site> _sites = new();
    private double _openLength, _openDepth, _pad;
    private Size _size;
    private double _k = 1, _scale = 1;
    private Native.RECT _windowRect;

    /// <summary>Открытый контур в пикселях экрана — его читает поток хука мыши.</summary>
    private volatile Vector2[]? _hitPolygon;

    public event Action<Site>? SiteClicked;
    public event Action? OpenClicked;

    public bool IsOpen { get; private set; }
    public Native.Monitor? Monitor { get; private set; }
    public bool IsVisible => Monitor != null;

    /// <summary>Прямоугольник открытой панели на экране, в пикселях (без места под тень).</summary>
    public Native.RECT ScreenRect { get; private set; }

    public EdgePanelWindow()
    {
        Title = "MyBrowser Next — всплывающая панель";
        SystemBackdrop = new TransparentTintBackdrop();

        _body.Children.Add(_stack);
        _scaled.Children.Add(_surfaceHost);
        _scaled.Children.Add(_body);
        var root = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        root.Children.Add(_scaled);
        Content = root;

        _hwnd = WindowNative.GetWindowHandle(this);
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
        var glowShape = _c.CreateSpriteShape(_glowClipGeometry);
        glowShape.FillBrush = _light;
        _glow = _c.CreateShapeVisual();
        _glow.Shapes.Add(glowShape);
        _glow.Opacity = 0;
        var container = _c.CreateContainerVisual();
        container.Children.InsertAtTop(_layer);
        container.Children.InsertAtTop(_shapes);
        container.Children.InsertAtTop(_glow);
        ElementCompositionPreview.SetElementChildVisual(_surfaceHost, container);
        Motion.VisualOf(_body).Clip = _c.CreateGeometricClip(_bodyClipGeometry);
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
        AppWindow.Show(false);
        Native.Cloak(_hwnd, true);
    }

    // ───────────────────────────── настройка и размеры ─────────────────────────────

    public void Configure(UiSettings s, IEnumerable<Site> sites)
    {
        _s = s;
        _sites = sites.Where(x => !x.IsExtra).ToList();
        var vertical = s.EdgeSide is EdgeSide.Left or EdgeSide.Right;

        var tile = Math.Clamp(s.TileSize, 24, 96);
        var gap = Math.Clamp(s.TileGap, 0, 40);
        var cell = tile + gap;
        var icon = Math.Clamp(s.IconSize, 12, 64);
        var pad = Math.Clamp(s.PanelPadding, 0, 40);
        var panelColor = Config.ParseColor(s.PanelColor, Colors.Black);
        var look = new TileLook
        {
            Owner = this,
            Vertical = vertical,
            Side = s.EdgeSide,
            Tile = tile,
            CellWidth = vertical ? tile : cell,
            CellHeight = vertical ? cell : tile,
            Icon = icon,
            Highlight = icon + 8,
            HoverColor = Config.Lighten(panelColor, 22),
            Badge = Math.Clamp(s.BadgeSize, 10, 28),
            BadgeColor = Config.ParseColor(s.BadgeColor, Color.FromArgb(255, 0xE5, 0x48, 0x4D)),
            PanelColor = panelColor,
            BadgeCorner = s.BadgeCorner,
            BadgeInset = Math.Max(0, (tile - icon) / 2 - 6),
            LoadedStyle = s.LoadedStyle,
            ActiveStyle = s.ActiveStyle,
            ActiveBarColor = Config.ParseColor(s.ActiveBarColor, Colors.White),
            ActiveBarLength = Math.Clamp(s.ActiveBarLength, 4, 40),
            ActiveBackdropColor = WithAlpha(Config.ParseColor(s.ActiveBackdropColor, Colors.White), s.ActiveBackdropOpacity, 0.02),
            ActiveBackdropSize = Math.Round((icon + 8) * Math.Clamp(s.ActiveBackdropSize, 50, 160) / 100),
        };

        // Иконки приложений: те же квадратики, что в WPF-версии.
        foreach (var t in _tiles.Values) t.Detach();
        _tiles.Clear();
        _sitesPanel.Children.Clear();
        _sitesPanel.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        foreach (var site in _sites)
        {
            var t = new Tile(site, look);
            t.Clicked += () => SiteClicked?.Invoke(site);
            _tiles[site] = t;
            _sitesPanel.Children.Add(t.Cell);
        }

        _stack.Children.Clear();
        _stack.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        foreach (var grip in new[] { _gripStart, _gripEnd })
        {
            grip.Width = vertical ? tile : GripLength;
            grip.Height = vertical ? GripLength : tile;
        }
        _stack.Children.Add(_gripStart);
        _stack.Children.Add(_sitesPanel);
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
        var count = _sites.Count + 1;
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
        _scaled.RenderTransform = new ScaleTransform { ScaleX = _k, ScaleY = _k };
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

        // Окно — панель плюс место под тень (кроме стороны края экрана).
        var win = _s.EdgeSide switch
        {
            EdgeSide.Left => new Native.RECT { Left = x, Top = y - pad, Right = x + w + pad, Bottom = y + h + pad },
            EdgeSide.Right => new Native.RECT { Left = x - pad, Top = y - pad, Right = x + w, Bottom = y + h + pad },
            EdgeSide.Top => new Native.RECT { Left = x - pad, Top = y, Right = x + w + pad, Bottom = y + h + pad },
            _ => new Native.RECT { Left = x - pad, Top = y - pad, Right = x + w + pad, Bottom = y + h },
        };
        _windowRect = win;
        Native.PlaceTopmost(_hwnd, win.Left, win.Top, win.Width, win.Height);
        Native.Cloak(_hwnd, false);

        // Открытый контур в пикселях экрана — для проверки «курсор над панелью».
        var poly = NotchShape.Polygon(_s.EdgeSide, _openLength, _openDepth, Center, _size, _s.PanelRadius, _s.PanelNotch);
        _hitPolygon = poly.Select(p => new Vector2(win.Left + p.X * (float)f, win.Top + p.Y * (float)f)).ToArray();
    }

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
        var hole = new Rect((r.Left - _windowRect.Left) / f, (r.Top - _windowRect.Top) / f, r.Width / f, r.Height / f);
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
        Hint.HideNow();
        IsOpen = false;
        SetInteractive(false);
        SnapToState();
        Native.Cloak(_hwnd, true);
        Monitor = null;
    }

    private void SnapToState()
    {
        var path = IsOpen ? PathFor(_openLength, _openDepth) : PathFor(ClosedLength, ClosedDepth);
        foreach (var g in new[] { _fillGeometry, _bodyClipGeometry, _glowClipGeometry })
        {
            g.StopAnimation("Path");
            g.Path = path;
        }
        Motion.SetOpacity(_body, IsOpen ? 1 : 0);
        Motion.SetTranslation(_body, IsOpen ? Vector3.Zero : SlideOffset);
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
        foreach (var g in new[] { _fillGeometry, _bodyClipGeometry, _glowClipGeometry })
        {
            if (ms <= 1)
            {
                g.StopAnimation("Path");
                g.Path = path;
                continue;
            }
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
        Tile.AttachScale(_openCell, _openTile, releaseTo: 1f);
        _openCell.Tapped += (_, _) => OpenClicked?.Invoke();
    }

    // ───────────────────────────── иконка приложения ─────────────────────────────

    private sealed class TileLook
    {
        public Window Owner = null!;
        public bool Vertical;
        public EdgeSide Side;
        public double Tile, CellWidth, CellHeight, Icon, Highlight, Badge, BadgeInset, ActiveBarLength, ActiveBackdropSize;
        public Color HoverColor, BadgeColor, PanelColor, ActiveBarColor, ActiveBackdropColor;
        public BadgeCorner BadgeCorner;
        public LoadedStyle LoadedStyle;
        public ActiveStyle ActiveStyle;
    }

    /// <summary>Иконка приложения на панели: подсветка под курсором, отклик на нажатие, «загружено», «открыто», счётчик.</summary>
    private sealed class Tile
    {
        private readonly Site _site;
        private readonly TileLook _look;
        public readonly Grid Cell = new HandGrid { Background = new SolidColorBrush(Colors.Transparent) };
        private readonly Grid _tile = new();
        private readonly Grid _card = new();
        private readonly Ellipse _backdrop = new();
        private readonly Border _badge = new();
        private readonly TextBlock _badgeText = new();
        private readonly Border _loadedBar = new() { CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };
        private readonly Border _activeBar = new() { CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };

        public event Action? Clicked;

        public Tile(Site site, TileLook look)
        {
            _site = site;
            _look = look;
            Cell.Width = look.CellWidth;
            Cell.Height = look.CellHeight;
            Hint.Attach(Cell, () => site.Name, look.Owner, () => HintSideFor(look.Side));

            _tile.Width = _tile.Height = look.Tile;
            var highlight = new Ellipse { Width = look.Highlight, Height = look.Highlight, Fill = new SolidColorBrush(look.HoverColor) };
            _backdrop.Width = _backdrop.Height = look.ActiveBackdropSize;
            _backdrop.Fill = new SolidColorBrush(look.ActiveBackdropColor);
            if (site.Icon != null)
            {
                _card.Children.Add(new Image
                {
                    Source = site.Icon,
                    Width = look.Icon,
                    Height = look.Icon,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            else
            {
                _card.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(look.Tile / 2),
                    Background = new SolidColorBrush(site.LetterColor),
                    Child = new TextBlock
                    {
                        Text = site.Letter,
                        Foreground = new SolidColorBrush(Colors.White),
                        FontSize = 18,
                        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                    },
                });
            }

            // Счётчик прижат к иконке и не выходит за край квадратика — значит, и за край панели и экрана.
            var right = look.BadgeCorner is BadgeCorner.BottomRight or BadgeCorner.TopRight;
            var bottom = look.BadgeCorner is BadgeCorner.BottomRight or BadgeCorner.BottomLeft;
            var x = look.BadgeInset;
            _badge.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            _badge.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
            _badge.Margin = new Thickness(right ? 0 : x, bottom ? 0 : x, right ? x : 0, bottom ? x : 0);
            _badge.MinWidth = _badge.Height = look.Badge;
            _badge.CornerRadius = new CornerRadius(look.Badge / 2);
            _badge.Background = new SolidColorBrush(look.BadgeColor);
            _badge.BorderBrush = new SolidColorBrush(look.PanelColor);
            _badge.BorderThickness = new Thickness(look.Badge >= 14 ? 1.5 : 1);
            _badgeText.Foreground = new SolidColorBrush(Colors.White);
            _badgeText.FontSize = Math.Round(look.Badge * 0.57, 1);
            _badgeText.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
            _badgeText.Margin = new Thickness(3, 0, 3, 0);
            _badgeText.HorizontalAlignment = HorizontalAlignment.Center;
            _badgeText.VerticalAlignment = VerticalAlignment.Center;
            _badge.Child = _badgeText;

            _tile.Children.Add(highlight);
            _tile.Children.Add(_backdrop);
            _tile.Children.Add(_card);
            _tile.Children.Add(_badge);
            Cell.Children.Add(_tile);

            // Полоска «загружено» и чёрточка «открыто» — со стороны края экрана.
            foreach (var bar in new[] { _loadedBar, _activeBar })
            {
                bar.HorizontalAlignment = look.Side switch
                {
                    EdgeSide.Left => HorizontalAlignment.Left,
                    EdgeSide.Right => HorizontalAlignment.Right,
                    _ => HorizontalAlignment.Center,
                };
                bar.VerticalAlignment = look.Side switch
                {
                    EdgeSide.Top => VerticalAlignment.Top,
                    EdgeSide.Bottom => VerticalAlignment.Bottom,
                    _ => VerticalAlignment.Center,
                };
                bar.Margin = new Thickness(1);
                Cell.Children.Add(bar);
            }
            _loadedBar.Width = look.Vertical ? 3 : 8;
            _loadedBar.Height = look.Vertical ? 8 : 3;
            _loadedBar.Background = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF2));
            _activeBar.Width = look.Vertical ? 3 : look.ActiveBarLength;
            _activeBar.Height = look.Vertical ? look.ActiveBarLength : 3;
            _activeBar.Background = new SolidColorBrush(look.ActiveBarColor);

            Motion.AttachHover(Cell, highlight);
            AttachScale(Cell, _tile, releaseTo: 1.05f);
            Cell.Tapped += (_, _) => Clicked?.Invoke();
            site.Changed += Update;
            Update();
        }

        public void Detach() => _site.Changed -= Update;

        private void Update()
        {
            var alive = _site.IsAlive;
            _loadedBar.Visibility = alive && _look.LoadedStyle == LoadedStyle.Bar ? Visibility.Visible : Visibility.Collapsed;
            _card.Opacity = !alive && _look.LoadedStyle == LoadedStyle.Dim ? 0.45 : 1;
            var open = _site.IsInPopup;
            _activeBar.Visibility = open && _look.ActiveStyle == ActiveStyle.Bar ? Visibility.Visible : Visibility.Collapsed;
            _backdrop.Visibility = open && _look.ActiveStyle == ActiveStyle.Backdrop ? Visibility.Visible : Visibility.Collapsed;
            _badge.Visibility = _site.Badge > 0 ? Visibility.Visible : Visibility.Collapsed;
            _badgeText.Text = _site.BadgeText;
        }

        /// <summary>
        /// Как в WPF-версии: под курсором иконка чуть больше (1.05), при нажатии — меньше (0.94), отпустили — снова 1.05;
        /// только быстрее.
        /// </summary>
        public static void AttachScale(UIElement cell, UIElement target, float releaseTo)
        {
            var enter = TimeSpan.FromMilliseconds(120);
            cell.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => Motion.Scale(target, releaseTo == 1f ? 1.05f : releaseTo, enter)), true);
            cell.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => Motion.Scale(target, 1f, enter)), true);
            cell.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => Motion.Scale(target, 1f, enter)), true);
            cell.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Motion.Scale(target, 0.94f, TimeSpan.FromMilliseconds(60))), true);
            cell.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Motion.Scale(target, 1.05f, TimeSpan.FromMilliseconds(110))), true);
        }
    }
}
