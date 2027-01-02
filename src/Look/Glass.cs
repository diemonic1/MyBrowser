using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Color = Windows.UI.Color;
using WC = Windows.UI.Composition;

namespace MyBrowser.Next;

/// <summary>
/// Glass popups ("Settings → Appearance"): what is under a popup shows through it blurred. Off by default, then nothing here does anything.
/// Three ways, because no single one sees everything (docs/ARCHITECTURE.md, item "Glass"):
/// <list type="bullet">
/// <item>a card inside the window (<see cref="Attach"/>): the blur over a page is drawn by the page itself (<see cref="PageGlass"/>), over the interface by the card;</item>
/// <item>a menu in its own window (<see cref="Dress"/>): the window backdrop, <see cref="GlassBackdrop"/>;</item>
/// <item>a transparent window with a card (<see cref="WindowGlass"/>): the same backdrop cut to the shape of the card.</item>
/// </list>
/// The "Transparency effects" switch of Windows does not matter: this is not acrylic.
/// </summary>
internal static class Glass
{
    /// <summary>Windows older than 1903 cannot cut a backdrop to a shape: it has no glass. Blur loads the video card: the power saving mode has none either.</summary>
    public static bool On => Session.Ui.GlassPopups && !EcoMode.IsOn && Able;
    private static readonly bool Able = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362);

    private static double Strength => Math.Clamp(Session.Ui.GlassStrength, 0, 100) / 100;

    /// <summary>Blur in ordinary (not screen) pixels.</summary>
    public static float Blur => (float)(4 + 24 * Strength);

    /// <summary>How much of the light passes.</summary>
    private const float Light = 0.65f;

    /// <summary>The fill over the blur: the stronger the glass, the more transparent.</summary>
    public static Color Fill(Color solid) => On ? Color.FromArgb((byte)Math.Round(255 * (0.85 - 0.6 * Strength)), solid.R, solid.G, solid.B) : solid;

    /// <summary>A highlight or a field on a card: a light veil on glass, the usual opaque color otherwise.</summary>
    public static Color Veil(Color solid, byte alpha = 0x24) => On ? Color.FromArgb(alpha, 255, 255, 255) : solid;

    /// <summary>The border of a popup: glass has none. Its place must be filled by the background, or a light line of bare blur stays there.</summary>
    public static Brush Edge(Brush border) => On ? Look.Brush(Microsoft.UI.Colors.Transparent) : border;

    /// <summary>Blur, livelier colors, and light toned down so that light text stays readable over a white page.</summary>
    public static ColorMatrixEffect Effect(Windows.Graphics.Effects.IGraphicsEffectSource source, float blur)
    {
        const float k = Light;
        return new ColorMatrixEffect
        {
            ColorMatrix = new Matrix5x4 { M11 = k, M22 = k, M33 = k, M44 = 1 },
            Source = new SaturationEffect
            {
                Saturation = 1.5f,
                Source = new GaussianBlurEffect { BlurAmount = blur, BorderMode = EffectBorderMode.Hard, Source = source },
            },
        };
    }

    /// <summary>The same glass for popups that a page draws itself (the start page, the panel above selected text): value of <c>backdrop-filter</c> and the opacity of the fill.</summary>
    public static System.Text.Json.Nodes.JsonObject Css() => new()
    {
        ["filter"] = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"blur({Blur:0.#}px) saturate(1.5) brightness({Light:0.##})"),
        ["fill"] = Math.Round(Fill(Look.MenuBg).A / 255.0, 3),
    };

    // ───────────────────────────── cards inside the window ─────────────────────────────

    private static readonly List<GlassCard> Cards = [];

    /// <summary>
    /// Makes a card glass when the setting is on, and keeps it so while it moves and pages under it change.
    /// <paramref name="host"/> is the empty element under the card and of its size, the one with the shadow <paramref name="shade"/>.
    /// </summary>
    public static void Attach(FrameworkElement host, Border card, double radius, Color solid, PanelShadow.Shade shade)
    {
        var glass = new GlassCard(host, card, radius, solid, shade);
        // A card that is not in a window holds nothing: popups are created anew on every opening.
        host.Loaded += (_, _) => { if (!Cards.Contains(glass)) Cards.Add(glass); glass.Watch(); };
        host.Unloaded += (_, _) => { if (host.IsLoaded) return; Cards.Remove(glass); glass.Leave(); };
    }

    /// <summary>The setting changed: open and waiting cards take the new look.</summary>
    public static void Refresh()
    {
        PageGlass.Retry();
        foreach (var c in Cards.ToList()) c.Reset();
    }

    /// <summary>A page became ready for glass: cards already open over it take it.</summary>
    internal static void PageReady()
    {
        foreach (var c in Cards.ToList()) c.Watch();
    }

    /// <summary>A card shown earlier lies under this one: its text would be visible through the glass unblurred.</summary>
    internal static bool CoversAnother(GlassCard card) =>
        Cards.Any(c => c != card && c.Shown > 0 && c.Shown < card.Shown && c.Root == card.Root && Overlap(c.Bounds, card.Bounds));

    private static bool Overlap(Rect a, Rect b) =>
        Math.Min(a.Right, b.Right) - Math.Max(a.X, b.X) > 2 && Math.Min(a.Bottom, b.Bottom) - Math.Max(a.Y, b.Y) > 2;

    /// <summary><see cref="Motion"/> changes the opacity of an element: the blur drawn by the page does it together with its card.</summary>
    internal static void FollowOpacity(UIElement e, float to, TimeSpan time)
    {
        if (!On) return;
        foreach (var c in Cards) if (c.IsPartOf(e)) c.Opacity(e, to, time);
    }

    /// <summary>The same for a shift.</summary>
    internal static void FollowShift(UIElement e, Vector3 to, TimeSpan time)
    {
        if (!On) return;
        foreach (var c in Cards) if (c.IsPartOf(e)) c.Shift(e, to, time);
    }

    // ───────────────────────────── menus ─────────────────────────────

    /// <summary>
    /// Look of a flyout: background, border, rounding, padding. Call when its content is ready.
    /// Inside the window (<see cref="Microsoft.UI.Xaml.Controls.Primitives.FlyoutBase.ShouldConstrainToRootBounds"/>) the glass is a card under the content.
    /// </summary>
    public static void Dress(Flyout flyout, Style style, Color solid, Color border, double radius, Thickness padding)
    {
        var inside = On && flyout.ShouldConstrainToRootBounds;
        var wide = new Thickness(padding.Left + 1, padding.Top + 1, padding.Right + 1, padding.Bottom + 1); // the place of the border glass does not have
        if (inside && flyout.Content is FrameworkElement content)
        {
            var host = new Border { IsHitTestVisible = false };
            var shade = PanelShadow.Attach(host, radius, solid);
            var card = new Border { CornerRadius = new CornerRadius(radius), IsHitTestVisible = false };
            flyout.Content = null;
            var room = new Grid { Padding = wide };
            room.Children.Add(content);
            var stack = new Grid();
            stack.Children.Add(host);
            stack.Children.Add(card);
            stack.Children.Add(room);
            Attach(host, card, radius, solid, shade);
            flyout.Content = stack;
        }
        else if (On) flyout.SystemBackdrop = new GlassBackdrop();
        style.Setters.Add(new Setter(Control.BackgroundProperty, Look.Brush(inside ? Microsoft.UI.Colors.Transparent : Fill(solid))));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Look.Brush(border)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(On ? 0 : 1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(radius)));
        style.Setters.Add(new Setter(Control.PaddingProperty, inside ? new Thickness(0) : On ? wide : padding));
        flyout.FlyoutPresenterStyle = style;
    }
}

/// <summary>One card inside a window: watches where it is and lays the glass under it.</summary>
internal sealed class GlassCard(FrameworkElement host, Border card, double radius, Color solid, PanelShadow.Shade shade)
{
    private static int _order;

    private readonly Brush _border = card.BorderBrush;
    private readonly Dictionary<PageView, PageGlass.Pane> _panes = [];
    private SpriteVisual? _own;
    private (Rect Bounds, string Pages, bool Glass)? _laid;
    private bool _watching, _laying;
    private float _opacity = 1;
    private long _fadeEnd;
    private Vector3 _shift;

    /// <summary>The order of appearing on screen; 0: not visible.</summary>
    public int Shown { get; private set; }
    public Rect Bounds { get; private set; }
    public XamlRoot? Root => host.XamlRoot;

    public void Watch()
    {
        if (Glass.On != _watching)
        {
            _watching = Glass.On;
            if (_watching) host.LayoutUpdated += OnLayout; else host.LayoutUpdated -= OnLayout;
        }
        if (_watching) Lay(); else Solid();
    }

    /// <summary>The card left the window.</summary>
    public void Leave()
    {
        if (_watching) host.LayoutUpdated -= OnLayout;
        _watching = false;
        Hide();
    }

    /// <summary>The setting changed: everything anew.</summary>
    public void Reset()
    {
        Drop(); // the order of appearing stays: by it a card knows what lies under it
        _laid = null;
        _own?.Dispose();
        _own = null;
        Watch();
    }

    private void OnLayout(object? sender, object e) => Lay();

    /// <summary>The card itself or what it lies in (a few levels: cards are not deep).</summary>
    public bool IsPartOf(UIElement e)
    {
        if (ReferenceEquals(e, card)) return true;
        DependencyObject? x = host;
        for (var i = 0; i < 6 && x != null; i++)
        {
            if (ReferenceEquals(x, e)) return true;
            x = (x as FrameworkElement)?.Parent ?? VisualTreeHelper.GetParent(x);
        }
        return false;
    }

    public void Opacity(UIElement e, float to, TimeSpan time)
    {
        _opacity = to;
        _fadeEnd = Environment.TickCount64 + (long)time.TotalMilliseconds;
        foreach (var p in _panes.Values) p.Fade(to, time);
        // The card alone is changing, without the element under it: the blur and the shadow of that element follow.
        if (!ReferenceEquals(e, card) || !_watching) return;
        if (time == TimeSpan.Zero) Motion.SetOpacity(host, to); else Motion.Fade(host, to, time);
    }

    public void Shift(UIElement e, Vector3 to, TimeSpan time)
    {
        _shift = to;
        foreach (var p in _panes.Values) p.Shift(to, time);
        if (!ReferenceEquals(e, card) || !_watching) return;
        if (time == TimeSpan.Zero) Motion.SetTranslation(host, to); else Motion.Translate(host, to, time);
    }

    private static bool Visible(FrameworkElement e)
    {
        if (!e.IsLoaded || e.ActualWidth < 1 || e.ActualHeight < 1) return false;
        for (DependencyObject? x = e; x != null; x = VisualTreeHelper.GetParent(x))
            if (x is UIElement { Visibility: Visibility.Collapsed }) return false;
        return true;
    }

    private static Rect BoundsOf(FrameworkElement e) => e.TransformToVisual(null).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));

    private void Lay()
    {
        if (_laying) return;
        _laying = true;
        try
        {
            if (!Visible(host)) { Hide(); return; }
            if (Shown == 0) Shown = ++_order;
            Bounds = BoundsOf(host);
            var pages = new List<(PageView View, Rect Bounds)>();
            foreach (var view in PageGlass.Pages)
            {
                if (view.XamlRoot != host.XamlRoot || !Visible(view)) continue;
                var at = BoundsOf(view);
                at.Intersect(Bounds);
                if (!at.IsEmpty && at is { Width: > 0, Height: > 0 }) pages.Add((view, BoundsOf(view)));
            }
            var glass = !Glass.CoversAnother(this) && pages.All(p => PageGlass.IsReady(p.View));
            var key = string.Join(';', pages.Select(p => $"{RuntimeHelpers.GetHashCode(p.View)}:{p.Bounds}"));
            if (_laid is { } was && was.Bounds == Bounds && was.Pages == key && was.Glass == glass && _panes.Values.All(p => p.Alive)) return;
            _laid = (Bounds, key, glass);
            if (!glass) { Drop(); Solid(); return; }

            foreach (var gone in _panes.Keys.Where(v => !_panes[v].Alive || pages.All(p => p.View != v)).ToList()) { _panes[gone].Remove(); _panes.Remove(gone); }
            foreach (var (view, at) in pages)
            {
                if (!_panes.TryGetValue(view, out var pane))
                {
                    _panes[view] = pane = PageGlass.Add(view);
                    var left = _fadeEnd - Environment.TickCount64; // the card began to appear before its place was known
                    pane.Fade(left > 0 ? 0 : _opacity, TimeSpan.Zero);
                    if (left > 0) pane.Fade(_opacity, TimeSpan.FromMilliseconds(left));
                    pane.Shift(_shift, TimeSpan.Zero);
                }
                pane.Place(new Rect(Bounds.X - at.X, Bounds.Y - at.Y, Bounds.Width, Bounds.Height), radius);
            }
            LayOwn(pages.Select(p => p.Bounds).ToList());
            card.Background = Look.Brush(Glass.Fill(solid));
            Unframe();
            shade.SetHollow(true);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            Drop();
            Solid();
        }
        finally { _laying = false; }
    }

    /// <summary>The blur of the interface: only where there is no page, over a page it would be black.</summary>
    private void LayOwn(List<Rect> pages)
    {
        var (w, h) = ((float)Bounds.Width, (float)Bounds.Height);
        var shape = CanvasGeometry.CreateRoundedRectangle(null, 0, 0, w, h, (float)radius, (float)radius);
        foreach (var p in pages)
        {
            using var hole = CanvasGeometry.CreateRectangle(null, new Rect(p.X - Bounds.X, p.Y - Bounds.Y, p.Width, p.Height));
            var rest = shape.CombineWith(hole, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
            shape.Dispose();
            shape = rest;
        }
        using (shape)
        {
            if (shape.ComputeArea() < 1)
            {
                if (_own != null) _own.IsVisible = false;
                return;
            }
            var c = Motion.VisualOf(host).Compositor;
            if (_own == null)
            {
                var brush = c.CreateEffectFactory(Glass.Effect(new CompositionEffectSourceParameter("under"), Glass.Blur)).CreateBrush();
                brush.SetSourceParameter("under", c.CreateBackdropBrush());
                _own = c.CreateSpriteVisual();
                _own.Brush = brush;
                shade.PutUnder(_own);
            }
            _own.IsVisible = true;
            _own.Size = new Vector2(w, h);
            _own.Clip = c.CreateGeometricClip(c.CreatePathGeometry(new CompositionPath(shape)));
        }
    }

    private void Solid()
    {
        card.Background = Look.Brush(solid);
        Unframe();
        shade.SetHollow(false);
    }

    /// <summary>No border while the setting is on, also for a card that is solid because it lies over another one.</summary>
    private void Unframe()
    {
        card.BorderBrush = Glass.Edge(_border);
        card.BackgroundSizing = Glass.On ? BackgroundSizing.OuterBorderEdge : BackgroundSizing.InnerBorderEdge;
    }

    /// <summary>Removes the blur, the look of the card stays: it may still be fading out.</summary>
    private void Drop()
    {
        foreach (var p in _panes.Values) p.Remove();
        _panes.Clear();
        if (_own != null) _own.IsVisible = false;
    }

    private void Hide()
    {
        Drop();
        Shown = 0;
        _laid = null;
    }
}

/// <summary>Backdrop of a menu in its own window: everything under the window, blurred. WinUI cuts it to the rounding of the menu itself.</summary>
internal sealed partial class GlassBackdrop : WinUIEx.CompositionBrushBackdrop
{
    protected override WC.CompositionBrush CreateBrush(WC.Compositor c)
    {
        var brush = c.CreateEffectFactory(Glass.Effect(new WC.CompositionEffectSourceParameter("under"), Glass.Blur)).CreateBrush();
        brush.SetSourceParameter("under", c.CreateBackdropBrush());
        return brush;
    }
}

/// <summary>
/// Backdrop of a transparent window that has a card with room for a shadow around it: blur only within the card (<see cref="Place"/>),
/// the rest of the window stays transparent. The card is moved and faded together with <see cref="Fade"/> and <see cref="Shift"/>.
/// </summary>
#pragma warning disable CA1416 // Glass.On checks the version of Windows
internal sealed partial class WindowGlass : WinUIEx.TransparentTintBackdrop
{
    private WC.CompositionRoundedRectangleGeometry? _shape;
    private WC.ShapeVisual? _mask;
    private WC.ContainerVisual? _stage;
    private WC.CompositionVisualSurface? _surface;
    private Rect _card;
    private double _radius;

    protected override WC.CompositionBrush CreateBrush(WC.Compositor c)
    {
        var effect = new AlphaMaskEffect
        {
            Source = Glass.Effect(new WC.CompositionEffectSourceParameter("under"), Glass.Blur),
            AlphaMask = new WC.CompositionEffectSourceParameter("mask"),
        };
        var brush = c.CreateEffectFactory(effect).CreateBrush();
        brush.SetSourceParameter("under", c.CreateBackdropBrush());
        _shape = c.CreateRoundedRectangleGeometry();
        var sprite = c.CreateSpriteShape(_shape);
        sprite.FillBrush = c.CreateColorBrush(Microsoft.UI.Colors.White);
        _mask = c.CreateShapeVisual();
        _mask.Shapes.Add(sprite);
        _mask.Opacity = 0;
        _stage = c.CreateContainerVisual(); // the opacity of the source of a surface itself is not taken into account, only of what is in it
        _stage.Children.InsertAtTop(_mask);
        _surface = c.CreateVisualSurface();
        _surface.SourceVisual = _stage;
        var mask = c.CreateSurfaceBrush(_surface);
        (mask.Stretch, mask.HorizontalAlignmentRatio, mask.VerticalAlignmentRatio) = (WC.CompositionStretch.None, 0, 0);
        brush.SetSourceParameter("mask", mask);
        Place(_card, _radius);
        return brush;
    }

    /// <summary>Where the card is, in screen pixels from the corner of the window.</summary>
    public void Place(Rect card, double radius)
    {
        (_card, _radius) = (card, radius);
        if (_shape == null || _mask == null || _stage == null || _surface == null) return;
        _shape.Offset = new Vector2((float)card.X, (float)card.Y);
        _shape.Size = new Vector2((float)card.Width, (float)card.Height);
        _shape.CornerRadius = new Vector2((float)radius);
        _mask.Size = _stage.Size = _surface.SourceSize = new Vector2((float)(card.Right + card.X + 64), (float)(card.Bottom + card.Y + 64));
    }

    public void Fade(float to, TimeSpan time) { if (_mask != null) GlassMotion.Fade(_mask, to, time); }

    /// <summary>Shifts the card at once and moves it to <paramref name="to"/>, in screen pixels.</summary>
    public void Shift(Vector3 from, Vector3 to, TimeSpan time)
    {
        if (_mask == null) return;
        _mask.StopAnimation("Offset");
        _mask.Offset = from;
        GlassMotion.Shift(_mask, to, time);
    }
}

#pragma warning restore CA1416

/// <summary>The animations of <see cref="Motion"/> for visuals of Windows itself (the glass under pages and in windows), so that they go in step.</summary>
internal static class GlassMotion
{
    private static WC.CompositionEasingFunction Ease(WC.Compositor c) => c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 0.84f), new Vector2(0.3f, 1f));

    public static void Fade(WC.Visual v, float to, TimeSpan time)
    {
        if (time <= TimeSpan.Zero || Motion.IsInstant) { v.StopAnimation("Opacity"); v.Opacity = to; return; }
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1, to, Ease(v.Compositor));
        a.Duration = time;
        v.StartAnimation("Opacity", a);
    }

    public static void Shift(WC.Visual v, Vector3 to, TimeSpan time)
    {
        if (time <= TimeSpan.Zero || Motion.IsInstant) { v.StopAnimation("Offset"); v.Offset = to; return; }
        var a = v.Compositor.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(1, to, Ease(v.Compositor));
        a.Duration = time;
        v.StartAnimation("Offset", a);
    }
}
