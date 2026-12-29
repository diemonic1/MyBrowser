using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace MyBrowser.Next;

/// <summary>
/// Frame around a QR code on the page while the cursor is on its menu item: the page around is dimmed and the code is outlined
/// with an accent-colored glowing frame along its corners, so a tilted code is outlined evenly. Drawn by the program over
/// the page (not the site), the mouse passes through.
/// </summary>
public sealed class QrHighlight(FrameworkElement view)
{
    private QrCode? _code;
    private Grid? _layer;

    public void Show(QrCode code)
    {
        if (_code == code) return;
        Clear();
        if (view.Parent is not Panel host || view.ActualWidth < 1 || view.ActualHeight < 1) return;
        _code = code;

        double w = view.ActualWidth, h = view.ActualHeight;
        var corners = code.Corners.Select(c => new Point(c.X * w, c.Y * h)).ToArray();
        // The frame is slightly wider than the code, along its white margin.
        double cx = corners.Average(p => p.X), cy = corners.Average(p => p.Y);
        var quad = corners.Select(p => new Point(cx + (p.X - cx) * 1.16, cy + (p.Y - cy) * 1.16)).ToArray();

        var dim = new GeometryGroup { FillRule = FillRule.EvenOdd };
        dim.Children.Add(new RectangleGeometry { Rect = new Rect(0, 0, w, h) });
        dim.Children.Add(Rounded(quad));

        double left = quad.Min(p => p.X), top = quad.Min(p => p.Y);
        var local = quad.Select(p => new Point(p.X - left, p.Y - top)).ToArray();
        var frame = new Canvas
        {
            Width = quad.Max(p => p.X) - left, Height = quad.Max(p => p.Y) - top, Margin = new Thickness(left, top, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };
        frame.Children.Add(new Path { Data = Rounded(local), Stroke = new SolidColorBrush(Look.Accent) { Opacity = 0.3 }, StrokeThickness = 12 });
        frame.Children.Add(new Path { Data = Rounded(local), Stroke = new SolidColorBrush(Look.Accent), StrokeThickness = 4 });

        var layer = new Grid
        {
            IsHitTestVisible = false, Width = w, Height = h, Margin = view.Margin,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
        };
        layer.Children.Add(new Path { Data = dim, Fill = new SolidColorBrush(Colors.Black) { Opacity = 0.45 } });
        layer.Children.Add(frame);
        Grid.SetRow(layer, Grid.GetRow(view));
        Grid.SetColumn(layer, Grid.GetColumn(view));
        Grid.SetRowSpan(layer, Grid.GetRowSpan(view));
        Grid.SetColumnSpan(layer, Grid.GetColumnSpan(view));
        Canvas.SetZIndex(layer, 999); // above the page, below the link URL label
        _layer = layer;
        host.Children.Add(layer);

        Motion.SetOpacity(layer, 0);
        Motion.Fade(layer, 1, Motion.Show);
        Motion.SetScale(frame, 1.2f);
        Motion.Scale(frame, 1f, Motion.Show);
    }

    /// <summary>Removes the frame; with <paramref name="code"/>, only if that one is shown (the cursor may have moved to a neighbor already).</summary>
    public void Clear(QrCode? code = null)
    {
        if (_layer is not { } layer || (code != null && code != _code)) return;
        _layer = null;
        _code = null;
        Motion.Fade(layer, 0, Motion.HoverOut, () => (layer.Parent as Panel)?.Children.Remove(layer));
    }

    /// <summary>Quadrilateral with rounded corners.</summary>
    private static PathGeometry Rounded(Point[] quad)
    {
        static Point Toward(Point from, Point to)
        {
            double dx = to.X - from.X, dy = to.Y - from.Y, length = Math.Max(1, Math.Sqrt(dx * dx + dy * dy));
            var r = Math.Min(14, length * 0.2) / length;
            return new Point(from.X + dx * r, from.Y + dy * r);
        }
        var figure = new PathFigure { IsClosed = true, StartPoint = Toward(quad[0], quad[1]) };
        for (var i = 1; i <= 4; i++)
        {
            Point corner = quad[i % 4], before = quad[i - 1], after = quad[(i + 1) % 4];
            figure.Segments.Add(new LineSegment { Point = Toward(corner, before) });
            figure.Segments.Add(new QuadraticBezierSegment { Point1 = corner, Point2 = Toward(corner, after) });
        }
        var geometry = new PathGeometry();
        geometry.Figures.Add(figure);
        return geometry;
    }
}
