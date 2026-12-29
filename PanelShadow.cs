using System.Numerics;
using Microsoft.UI;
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
    public static void Attach(FrameworkElement host, double radius, Windows.UI.Color fill, float blur = 18, float opacity = 0.55f, float dy = 3)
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
        container.Children.InsertAtTop(layer);
        container.Children.InsertAtTop(shapes);
        ElementCompositionPreview.SetElementChildVisual(host, container);

        host.SizeChanged += (_, e) =>
        {
            var size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
            geometry.Size = size;
            shapes.Size = layer.Size = surface.SourceSize = size;
        };
    }
}
