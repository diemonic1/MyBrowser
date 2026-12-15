using Windows.Foundation;

namespace MyBrowser.Next;

/// <summary>
/// Контур панели-«чёлки» у верхнего края экрана (как NotchGeometry в WPF-версии): дальние углы скруглены,
/// у края экрана — вогнутые «плечи», которыми панель перетекает в край.
/// Один и тот же набор точек рисует фигуру и задаёт окну область, которая ловит мышь.
/// </summary>
public static class NotchShape
{
    private const int Steps = 14;

    /// <param name="length">Длина вдоль края экрана.</param>
    /// <param name="depth">Насколько панель выступает от края.</param>
    public static List<Point> Top(double length, double depth, double radius)
    {
        double shoulder = Math.Min(Math.Min(16, depth * 0.36), length / 4);
        double r = Math.Max(0, Math.Min(radius, Math.Min(depth - shoulder, (length - 2 * shoulder) / 2)));
        double left = shoulder, right = length - shoulder, h = depth;

        var pts = new List<Point> { new(0, 0), new(length, 0) };
        Bezier(pts, new(length, 0), new(right, 0), new(right, shoulder * 0.38), new(right, shoulder));
        pts.Add(new(right, h - r));
        Bezier(pts, new(right, h - r), new(right, h - r * 0.448), new(right - r * 0.448, h), new(right - r, h));
        pts.Add(new(left + r, h));
        Bezier(pts, new(left + r, h), new(left + r * 0.448, h), new(left, h - r * 0.448), new(left, h - r));
        pts.Add(new(left, shoulder));
        Bezier(pts, new(left, shoulder), new(left, shoulder * 0.38), new(left, 0), new(0, 0));
        return pts;
    }

    private static void Bezier(List<Point> pts, Point p0, Point p1, Point p2, Point p3)
    {
        for (int i = 1; i <= Steps; i++)
        {
            double t = (double)i / Steps, u = 1 - t;
            pts.Add(new Point(
                u * u * u * p0.X + 3 * u * u * t * p1.X + 3 * u * t * t * p2.X + t * t * t * p3.X,
                u * u * u * p0.Y + 3 * u * u * t * p1.Y + 3 * u * t * t * p2.Y + t * t * t * p3.Y));
        }
    }
}
