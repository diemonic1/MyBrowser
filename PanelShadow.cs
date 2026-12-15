using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;

namespace MyBrowser.Next;

/// <summary>
/// Тень под панелью внутри окна (история, подсказки строки адреса). Тот же способ, что у всплывающей панели и попапа:
/// спрайт с тенью, у которого маска — форма панели (не слой с эффектом: тот при частичной перерисовке теряет содержимое,
/// см. «Что выяснили пробами», п. 3 в docs/WINUI3_PROGRESS.md).
/// </summary>
public static class PanelShadow
{
    /// <summary>
    /// Рисует тень под <paramref name="body"/> на пустой подложке <paramref name="host"/> — она стоит в той же ячейке, под панелью,
    /// и растянута так же. Форма — скруглённый прямоугольник размером с подложку.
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
