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
/// Edge panel: a "notch" panel with apps at the screen edge (looks like EdgePanel in the WPF version).
/// The window stays put and is always the size of the open panel (plus room for the shadow); on open and close only
/// the contour changes, animated by composition on its own thread. The shadow is in the same window. Outside the contour the window lets the mouse through.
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
    /// The shadow is on a separate sprite, by a mask of the panel shape. Not LayerVisual: a layer with a shadow on partial redraw
    /// (where the hover animation ran) disappeared entirely, leaving light rectangles.
    /// </summary>
    private readonly SpriteVisual _layer;
    private readonly CompositionVisualSurface _shapeSurface;
    private readonly ShapeVisual _shapes;
    /// <summary>Contour: fill, content clip and light each have their own geometry (changed in <see cref="SetContour"/>).</summary>
    private CompositionPathGeometry _fillGeometry, _bodyClipGeometry, _glowClipGeometry;
    private readonly CompositionSpriteShape _fill, _glowShape;
    private readonly CompositionGeometricClip _bodyClip;
    private readonly DropShadow _shadow;
    private readonly ShapeVisual _glow;
    private readonly CompositionRadialGradientBrush _light;

    private UiSettings _s = new();
    /// <summary>The edge the layout was built for. Settings are shared: the edge in them changes before the panel is rebuilt.</summary>
    private EdgeSide _builtSide;
    /// <summary>The panel is built for another edge: it must not be shown, call <see cref="Configure"/> first.</summary>
    public bool Stale => _builtSide != _s.EdgeSide;
    private List<Site> _sites = new();
    private double _openLength, _openDepth, _pad;
    private Size _size;
    private double _k = 1, _scale = 1;
    private Native.RECT _windowRect;
    /// <summary>Top left corner of the content (panel + shadow room) on screen; the window may be cut by the monitor border.</summary>
    private Native.POINT _origin;
    private readonly PixelFit _fit;
    /// <summary>A hidden rebuild is in progress (<see cref="RelayoutHidden"/>): <see cref="Park"/> does not show the window.</summary>
    private bool _holdCloak;
    private int _relayout;

    /// <summary>The open contour in screen pixels, read by the mouse hook thread.</summary>
    private volatile Vector2[]? _hitPolygon;

    public event Action<Site>? SiteClicked;
    public event Action? OpenClicked;
    /// <summary>Current icon sizes and colors (for the "⋯" list).</summary>
    public TileLook TileStyle { get; private set; } = new();
    /// <summary>Panel scale ("panel size").</summary>
    public double Scale => _k;
    /// <summary>Corner radius of the "⋯" list: like the panel's, but not more than a quarter of a tile at the top.</summary>
    public double FlyoutRadius => Math.Min(_s.PanelRadius, Math.Clamp(_s.TileSize, 24, 96) / 2 + 4);
    public IReadOnlyList<Site> Extras => _extras;
    public bool MenuOpen => AppMenu.IsOpen;
    /// <summary>The panel was grabbed by the handle, is being moved (cursor in screen pixels), was released.</summary>
    public event Action? MoveStarted, MoveEnded;
    public event Action<Native.POINT>? MoveDragged;

    /// <summary>The panel is being dragged by the handle.</summary>
    public bool Moving { get; private set; }

    public bool IsOpen { get; private set; }
    public Native.Monitor? Monitor { get; private set; }
    public bool IsVisible => Monitor != null;

    /// <summary>Rectangle of the open panel on screen, in pixels (without shadow room).</summary>
    public Native.RECT ScreenRect { get; private set; }

    public EdgePanelWindow()
    {
        Title = L.T("edge_panel.window_title");
        SystemBackdrop = new TransparentTintBackdrop();

        _body.Children.Add(_stack);
        _scaled.Children.Add(_surfaceHost);
        _scaled.Children.Add(_body);
        // The root is a Canvas: it does not clip content to its size. Until WinUI catches up with the new window size,
        // a Grid would clip the panel to the old one (that is how the panel got "cut" when moved to another edge).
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
        // After the WinUI settings: they give the window back its frame, and with it white stripes at the edges.
        Native.MakeOverlay(_hwnd, noActivate: true);
        Native.SetClickThrough(_hwnd, true);
        // Moved to a monitor with a different scale: the window goes back to the computed place. The scale of the
        // monitor itself changed: the panel stands anew for the new scale.
        DpiGuard.Attach(_hwnd, () => IsVisible ? _windowRect : null, scale =>
        {
            if (Monitor is not { } m || Math.Abs(scale - _scale) < 0.001) return;
            UiThread.Post(() =>
            {
                if (Monitor?.Handle != m.Handle) return;
                if (Native.Monitors().FirstOrDefault(x => x.Handle == m.Handle) is { } fresh) Park(fresh);
            });
        });

        // Composition: shadow and fill by the contour (a layer with a shadow), above them the light under the cursor, clipped by the contour.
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
        // The light is a fill of the same shape as the panel: it does not go past its contour (onto the shadow).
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

        // Light under the cursor: fades in on hover and follows the mouse.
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
            Hint.Attach(grip, () => L.T("edge_panel.move_tip"), this, () => HintSideFor(_s.EdgeSide));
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

    // ───────────────────────────── setup and sizes ─────────────────────────────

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

        // App icons: the same squares as in the WPF version.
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
        // Handles at the panel ends: it is dragged by them to another edge or along the edge. One can also grab GripReach
        // further, in the margin at the panel end; across is a short dash visible on hover.
        foreach (var grip in new[] { _gripStart, _gripEnd })
        {
            var inner = grip == _gripStart; // for the start handle the icons are further along the panel
            grip.Width = vertical ? tile : GripLength + GripReach;
            grip.Height = vertical ? GripLength + GripReach : tile;
            var outward = inner ? -GripReach : 0;
            var outwardEnd = grip == _gripEnd ? -GripReach : 0;
            grip.Margin = vertical ? new Thickness(0, outward, 0, outwardEnd) : new Thickness(outward, 0, outwardEnd, 0);
            var mark = grip.Mark;
            mark.Width = vertical ? 14 : 3;
            mark.Height = vertical ? 3 : 14;
            // The dash is closer to the screen edge and pressed to the neighboring icon (not in the middle of the handle).
            mark.HorizontalAlignment = vertical
                ? (s.EdgeSide == EdgeSide.Left ? HorizontalAlignment.Left : HorizontalAlignment.Right)
                : (inner ? HorizontalAlignment.Right : HorizontalAlignment.Left);
            mark.VerticalAlignment = vertical
                ? (inner ? VerticalAlignment.Bottom : VerticalAlignment.Top)
                : (s.EdgeSide == EdgeSide.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom);
            const double toEdge = 4, toIcon = -2; // negative: reaches into the gap of the icon cell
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
            // "⋯": the extra apps are behind it; the list opens on hover.
            _more = new MoreTile(look);
            _more.SetExtras(_extras);
            _sitesPanel.Children.Add(_more.Cell);
        }
        _stack.Children.Add(_openCell);
        _stack.Children.Add(_gripEnd);

        // The "Open browser" button is in the same kind of cell, its distance is set separately.
        var openShift = Math.Clamp(s.OpenButtonGap, 0, 60) - gap;
        _openCell.Width = look.CellWidth;
        _openCell.Height = look.CellHeight;
        _openCell.Margin = vertical ? new Thickness(0, openShift, 0, 0) : new Thickness(openShift, 0, 0, 0);
        _openTile.Width = _openTile.Height = tile;
        _openGlyph.FontSize = Math.Clamp(s.OpenButtonSize, 8, 36);

        // Content is pressed to the screen edge, the margin from the edge is as at the far edge.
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

        // Size of the open panel by the number of cells.
        var count = _sites.Count + 1 + (_extras.Count > 0 ? 1 : 0);
        _openDepth = tile + 2 * pad;
        var shoulder = s.PanelNotch ? Math.Min(16, _openDepth * 0.36) : 0;
        _openLength = Math.Max(cell, count * cell + openShift) + 2 * GripLength + 2 * pad + 2 * shoulder;

        // The window is bigger than the panel by the shadow room on all sides except the screen edge.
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
        // On a light panel the light is a dark glint, on a dark one white.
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

    // ───────────────────────────── place on screen ─────────────────────────────

    /// <summary>Places the panel (still closed) at the monitor edge with the offset from settings.</summary>
    public void Park(Native.Monitor m)
    {
        Monitor = m;
        _scale = m.Scale;
        // The panel's interface unit is k × this monitor's scale, even while WinUI has not noticed the move yet.
        _fit.Set(_k, m.Scale);
        var f = _k * m.Scale;
        var vertical = _s.EdgeSide is EdgeSide.Left or EdgeSide.Right;
        int w = (int)Math.Ceiling((vertical ? _openDepth : _openLength) * f);
        int h = (int)Math.Ceiling((vertical ? _openLength : _openDepth) * f);
        int pad = (int)Math.Round(_pad * f);

        // Along the edge: within the work area (not under the taskbar), offset from the center to the corners.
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

        // Content is the panel plus shadow room (except the screen edge side).
        var full = _s.EdgeSide switch
        {
            EdgeSide.Left => new Native.RECT { Left = x, Top = y - pad, Right = x + w + pad, Bottom = y + h + pad },
            EdgeSide.Right => new Native.RECT { Left = x - pad, Top = y - pad, Right = x + w, Bottom = y + h + pad },
            EdgeSide.Top => new Native.RECT { Left = x - pad, Top = y, Right = x + w + pad, Bottom = y + h + pad },
            _ => new Native.RECT { Left = x - pad, Top = y - pad, Right = x + w + pad, Bottom = y + h },
        };
        // The window does not go past the monitor borders: at a corner the shadow and panel do not reach the neighboring monitor.
        var win = new Native.RECT
        {
            Left = Math.Max(full.Left, m.Bounds.Left), Top = Math.Max(full.Top, m.Bounds.Top),
            Right = Math.Min(full.Right, m.Bounds.Right), Bottom = Math.Min(full.Bottom, m.Bounds.Bottom),
        };
        _origin = new Native.POINT { X = full.Left, Y = full.Top };
        _fit.Offset(full.Left - win.Left, full.Top - win.Top);
        _windowRect = win;
        Native.PlaceTopmost(_hwnd, win.Left, win.Top, win.Width, win.Height);
        DpiGuard.Recheck(_hwnd, win); // on moving to another monitor Windows could have adjusted the size
        DpiGuard.RecheckSoon(_hwnd, () => IsVisible && Monitor?.Handle == m.Handle ? _windowRect : null);
        if (!_holdCloak) Native.Cloak(_hwnd, false);

        // The open contour in screen pixels, for the "cursor over the panel" check.
        var poly = NotchShape.Polygon(_s.EdgeSide, _openLength, _openDepth, Center, _size, _s.PanelRadius, _s.PanelNotch);
        _hitPolygon = poly.Select(p => new Vector2(full.Left + p.X * (float)f, full.Top + p.Y * (float)f)).ToArray();
    }

    /// <summary>
    /// Rebuilds the panel for new settings (another edge) and puts it on monitor <paramref name="m"/> invisibly, showing it
    /// once the new look is drawn. If a visible window is rebuilt, Windows gives it the new size at once while WinUI
    /// redraws the content later: for a few frames the old panel is visible, clipped by the new window.
    /// Returns false if the rebuild was cancelled (the panel was hidden or a new one started).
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
            // Two XAML frames (layout and render) and submitting a composition frame: then Windows has the new look.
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

    /// <summary>Puts the panel in place again (along the same edge): the window only moves, the look does not change.</summary>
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

    /// <summary>Length of the open panel along the edge on monitor <paramref name="m"/>, in pixels.</summary>
    public int LengthPx(Native.Monitor m) => (int)Math.Ceiling(_openLength * _k * m.Scale);

    /// <summary>The cursor (screen pixels) is over the open panel. Called from the mouse hook thread.</summary>
    public bool HitTest(Native.POINT p) =>
        IsOpen && _hitPolygon is { } poly && NotchShape.Contains(poly, new Vector2(p.X, p.Y));

    /// <summary>Makes the window mouse-transparent or not (also from the mouse hook thread).</summary>
    public void SetInteractive(bool on) => Native.SetClickThrough(_hwnd, !on);

    /// <summary>Raises the window above others (other "always on top" windows could cover it).</summary>
    public void BringToTop()
    {
        if (IsVisible) Native.RaiseTopmost(_hwnd);
    }

    /// <summary>Puts the panel right under a window of another program (<see cref="PopupGuests"/>).</summary>
    public void PlaceUnder(nint window)
    {
        if (IsVisible) Native.PlaceUnder(_hwnd, window);
    }

    /// <summary>
    /// The panel shadow does not fall on the app popup: the shadow is cut out in its rectangle (screen pixels).
    /// null: the whole shadow.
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

    // ───────────────────────────── opening and closing ─────────────────────────────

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

    /// <summary>The panel is removed completely (a game or video in full screen on the monitor).</summary>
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
    /// Sets the contour at once, without animation, with new geometry. The old one cannot be fixed mid-animation: StopAnimation("Path")
    /// freezes the intermediate contour, and a Path assigned right after does not apply: the panel stuck on screen
    /// half open, without icons (a screenshot program covered the screen while the panel was sliding in).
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

    /// <summary>A spring without overshoot (like SpringMotion in the WPF version): fast start, soft stop.</summary>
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

    /// <summary>Content fades in and slides out slightly from the edge together with the contour.</summary>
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

    /// <summary>The tooltip is on the side away from the screen edge the panel is at.</summary>
    private static HintSide HintSideFor(EdgeSide side) => side switch
    {
        EdgeSide.Left => HintSide.Right,
        EdgeSide.Right => HintSide.Left,
        EdgeSide.Top => HintSide.Below,
        _ => HintSide.Above,
    };

    // ───────────────────────────── icons under the cursor ─────────────────────────────

    /// <summary>The app whose icon the cursor (screen pixels) is over; only while the panel is open.</summary>
    public Site? SiteAt(Native.POINT p) =>
        IsOpen ? _tiles.Values.FirstOrDefault(t => t.ScreenRect(_hwnd).Contains(p))?.Site : null;

    public bool MoreAt(Native.POINT p) => IsOpen && _more != null && _more.ScreenRect(_hwnd).Contains(p);

    /// <summary>The "⋯" button on screen (for placing the list); empty if there are no extra apps.</summary>
    public Native.RECT? MoreRect => _more is { } m ? m.ScreenRect(_hwnd) : null;

    /// <summary>Highlight of the icon files are dragged over (null removes it).</summary>
    public void HighlightSite(Site? site)
    {
        foreach (var (s, t) in _tiles) t.Highlight(s == site);
    }

    public void HighlightMore(bool on) => _more?.Highlight(on);

    // ───────────────────────────── dragging by the handle ─────────────────────────────

    /// <summary>
    /// Moves the panel while the button is held. The cursor is read from the system (the panel under it moves itself, and the layout
    /// is rebuilt on an edge change, so events of the pressed handle would be lost).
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

    /// <summary>A handle: an invisible strip with a "move" cursor; the dash fades in on hover.</summary>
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

    // ───────────────────────────── the "Open browser" button ─────────────────────────────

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
        Hint.Attach(_openCell, () => L.T("edge_panel.open_browser"), this, () => HintSideFor(_s.EdgeSide));
        AppTile.AttachScale(_openCell, _openTile, releaseTo: 1f);
        _openCell.Tapped += (_, _) => OpenClicked?.Invoke();
    }

}
