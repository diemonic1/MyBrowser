using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI.Composition;
using Windows.Foundation;

namespace MyBrowser.Next;

/// <summary>
/// Контур панели-«чёлки» у края экрана (как NotchGeometry в WPF-версии): дальние углы скруглены, а у края экрана —
/// вогнутые «плечи», которыми панель перетекает в край. Строится для верхнего края и поворачивается под нужную сторону.
///
/// Контур всегда одного строения (те же отрезки и кривые, даже нулевой длины): тогда композиция плавно анимирует
/// его из закрытого в открытый сама, в своём потоке, без перерисовки на каждый кадр.
/// </summary>
public static class NotchShape
{
    private abstract record Seg;
    private sealed record Line(Vector2 To) : Seg;
    private sealed record Cubic(Vector2 C1, Vector2 C2, Vector2 To) : Seg;

    /// <param name="length">Длина вдоль края экрана.</param>
    /// <param name="depth">Насколько панель выступает от края.</param>
    /// <param name="center">Центр панели вдоль края, в координатах окна.</param>
    /// <param name="size">Размер окна.</param>
    private static (Vector2 Start, List<Seg> Segs) Build(EdgeSide side, double length, double depth, double center, Size size,
        double radius, bool notch)
    {
        length = Math.Max(0, length);
        depth = Math.Max(0, depth);
        double shoulder = notch ? Math.Min(16, depth * 0.36) : 0;
        shoulder = Math.Min(shoulder, length / 4);
        double r = Math.Max(0, Math.Min(radius, Math.Min(depth - shoulder, (length - 2 * shoulder) / 2)));

        // u — вдоль края от левого конца панели, v — от края экрана внутрь.
        Vector2 P(double u, double v)
        {
            var along = center - length / 2 + u;
            return side switch
            {
                EdgeSide.Top => new((float)along, (float)v),
                EdgeSide.Bottom => new((float)along, (float)(size.Height - v)),
                EdgeSide.Left => new((float)v, (float)along),
                _ => new((float)(size.Width - v), (float)along),
            };
        }

        double left = shoulder, right = length - shoulder, h = depth;
        var segs = new List<Seg>
        {
            new Line(P(length, 0)),
            new Cubic(P(right, 0), P(right, shoulder * 0.38), P(right, shoulder)),
            new Line(P(right, h - r)),
            new Cubic(P(right, h - r * 0.448), P(right - r * 0.448, h), P(right - r, h)),
            new Line(P(left + r, h)),
            new Cubic(P(left + r * 0.448, h), P(left, h - r * 0.448), P(left, h - r)),
            new Line(P(left, shoulder)),
            new Cubic(P(left, shoulder * 0.38), P(left, 0), P(0, 0)),
        };
        return (P(0, 0), segs);
    }

    public static CanvasGeometry Geometry(EdgeSide side, double length, double depth, double center, Size size,
        double radius, bool notch)
    {
        var (start, segs) = Build(side, length, depth, center, size, radius, notch);
        using var b = new CanvasPathBuilder(CanvasDevice.GetSharedDevice());
        b.BeginFigure(start);
        foreach (var s in segs)
        {
            if (s is Line l) b.AddLine(l.To);
            else if (s is Cubic c) b.AddCubicBezier(c.C1, c.C2, c.To);
        }
        b.EndFigure(CanvasFigureLoop.Closed);
        return CanvasGeometry.CreatePath(b);
    }

    public static CompositionPath Path(EdgeSide side, double length, double depth, double center, Size size,
        double radius, bool notch) => new(Geometry(side, length, depth, center, size, radius, notch));

    /// <summary>Тот же контур ломаной — чтобы быстро проверять, внутри ли панели курсор.</summary>
    public static List<Vector2> Polygon(EdgeSide side, double length, double depth, double center, Size size,
        double radius, bool notch)
    {
        var (start, segs) = Build(side, length, depth, center, size, radius, notch);
        var pts = new List<Vector2> { start };
        var at = start;
        foreach (var s in segs)
        {
            if (s is Line l) pts.Add(at = l.To);
            else if (s is Cubic c)
            {
                for (int i = 1; i <= 10; i++)
                {
                    float t = i / 10f, u = 1 - t;
                    pts.Add(u * u * u * at + 3 * u * u * t * c.C1 + 3 * u * t * t * c.C2 + t * t * t * c.To);
                }
                at = c.To;
            }
        }
        return pts;
    }

    public static bool Contains(IReadOnlyList<Vector2> poly, Vector2 p)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var a = poly[i];
            var b = poly[j];
            if ((a.Y > p.Y) != (b.Y > p.Y) && p.X < (b.X - a.X) * (p.Y - a.Y) / (b.Y - a.Y) + a.X) inside = !inside;
        }
        return inside;
    }
}
