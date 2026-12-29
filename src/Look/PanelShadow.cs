using System.Numerics;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace MyBrowser.Next;

/// <summary>
/// Shadow under a panel inside a window (history, address bar suggestions). Same method as for the edge panel and popup:
/// a sprite with a shadow masked by the panel shape (not a layer with an effect: that one loses content on partial redraw,
/// see "What probes showed", item 3 in docs/ARCHITECTURE.md).
/// </summary>
public static class PanelShadow
{
    /// <summary>
    /// Draws a shadow under <paramref name="body"/> on an empty backing <paramref name="host"/>, which sits in the same cell, under the panel,
    /// and is stretched the same way. The shape is a rounded rectangle the size of the backing.
    /// </summary>
    public static Shade Attach(FrameworkElement host, double radius, Windows.UI.Color fill, float blur = 18, float opacity = 0.55f, float dy = 3)
    {
        var c = Motion.VisualOf(host).Compositor;
        var geometry = c.CreateRoundedRectangleGeometry();
        geometry.CornerRadius = new Vector2((float)radius);
        var sprite = c.CreateSpriteShape(geometry);
        sprite.FillBrush = c.CreateColorBrush(fill);
        var shapes = c.CreateShapeVisual();
        shapes.Shapes.Add(sprite);

        var shadow = c.CreateDropShadow();
        shadow.Color = Colors.Black;
        shadow.BlurRadius = blur;
        shadow.Opacity = opacity;
        shadow.Offset = new Vector3(0, dy, 0);
        var surface = c.CreateVisualSurface();
        surface.SourceVisual = shapes;
        shadow.Mask = c.CreateSurfaceBrush(surface);
        var layer = c.CreateSpriteVisual();
        layer.Shadow = shadow;

        var container = c.CreateContainerVisual();
        var ring = c.CreateContainerVisual(); // a clip of the sprite itself would cut the whole shadow away
        ring.Children.InsertAtTop(layer);
        container.Children.InsertAtTop(ring);
        container.Children.InsertAtTop(shapes);
        ElementCompositionPreview.SetElementChildVisual(host, container);

        var shade = new Shade(container, ring, shapes, radius);
        host.SizeChanged += (_, e) =>
        {
            var size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
            geometry.Size = size;
            shapes.Size = layer.Size = surface.SourceSize = size;
            shade.Resize(size);
        };
        return shade;
    }

    /// <summary>A drawn shadow. Under glass (<see cref="Glass"/>) only what is outside the panel is left: inside it would show through as a dark spot.</summary>
    public sealed class Shade
    {
        private const float Room = 200; // more than any shadow
        private readonly ContainerVisual _container;
        private readonly Visual _shadow, _fill;
        private readonly float _radius;
        private Vector2 _size;
        private bool _hollow;

        internal Shade(ContainerVisual container, Visual shadow, Visual fill, double radius) =>
            (_container, _shadow, _fill, _radius) = (container, shadow, fill, (float)radius);

        internal void Resize(Vector2 size)
        {
            _size = size;
            if (_hollow) Cut();
        }

        public void SetHollow(bool on)
        {
            if (_hollow == on) return;
            _hollow = on;
            _fill.IsVisible = !on;
            if (on) Cut(); else _shadow.Clip = null;
        }

        /// <summary>Puts the glass itself under the shadow.</summary>
        internal void PutUnder(Visual glass) => _container.Children.InsertAtBottom(glass);

        private void Cut()
        {
            using var around = CanvasGeometry.CreateRectangle(null, -Room, -Room, _size.X + 2 * Room, _size.Y + 2 * Room);
            using var panel = CanvasGeometry.CreateRoundedRectangle(null, 0, 0, _size.X, _size.Y, _radius, _radius);
            using var ring = around.CombineWith(panel, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
            var c = _container.Compositor;
            _shadow.Clip = c.CreateGeometricClip(c.CreatePathGeometry(new CompositionPath(ring)));
        }
    }
}
