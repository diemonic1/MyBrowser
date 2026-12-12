using System.Windows;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>
/// Контур панели-«чёлки» у края экрана: дальние углы скруглены, а у края экрана вогнутые «плечи»,
/// которыми панель перетекает в край. Строится для верхнего края и поворачивается под нужную сторону.
/// </summary>
public static class NotchGeometry
{
    /// <param name="length">Длина вдоль края экрана.</param>
    /// <param name="depth">Насколько панель выступает от края.</param>
    /// <param name="center">Центр панели вдоль края, в координатах элемента.</param>
    /// <param name="size">Размер элемента, в котором рисуем.</param>
    public static Geometry Create(EdgeSide side, double length, double depth, double center, Size size,
        double radius, bool notch) => Create(side, length, depth, center, size, radius, notch, out _);

    /// <param name="rim">Кромка без участка вдоль края экрана и без «плеч»: только видимые бока и дальний край.</param>
    public static Geometry Create(EdgeSide side, double length, double depth, double center, Size size,
        double radius, bool notch, out Geometry rim)
    {
        rim = Geometry.Empty;
        if (length < 1 || depth < 0.5) return Geometry.Empty;

        double shoulder = notch ? Math.Min(16, depth * 0.36) : 0;
        shoulder = Math.Min(shoulder, length / 4);
        double r = Math.Max(0, Math.Min(radius, Math.Min(depth - shoulder, (length - 2 * shoulder) / 2)));

        // u — вдоль края от левого конца панели, v — от края экрана внутрь.
        Point P(double u, double v)
        {
            var along = center - length / 2 + u;
            return side switch
            {
                EdgeSide.Top => new Point(along, v),
                EdgeSide.Bottom => new Point(along, size.Height - v),
                EdgeSide.Left => new Point(v, along),
                _ => new Point(size.Width - v, along),
            };
        }

        double left = shoulder, right = length - shoulder, h = depth;
        var g = new StreamGeometry();
        using (var c = g.Open())
        {
            c.BeginFigure(P(0, 0), true, true);
            c.LineTo(P(length, 0), true, false);
            if (shoulder > 0)
                c.BezierTo(P(right, 0), P(right, shoulder * 0.38), P(right, shoulder), true, false);
            c.LineTo(P(right, h - r), true, false);
            c.BezierTo(P(right, h - r * 0.448), P(right - r * 0.448, h), P(right - r, h), true, false);
            c.LineTo(P(left + r, h), true, false);
            c.BezierTo(P(left + r * 0.448, h), P(left, h - r * 0.448), P(left, h - r), true, false);
            c.LineTo(P(left, shoulder), true, false);
            if (shoulder > 0)
                c.BezierTo(P(left, shoulder * 0.38), P(left, 0), P(0, 0), true, false);
        }
        g.Freeze();

        var e = new StreamGeometry();
        using (var c = e.Open())
        {
            c.BeginFigure(P(right, shoulder + 1), false, false);
            c.LineTo(P(right, h - r), true, false);
            c.BezierTo(P(right, h - r * 0.448), P(right - r * 0.448, h), P(right - r, h), true, false);
            c.LineTo(P(left + r, h), true, false);
            c.BezierTo(P(left + r * 0.448, h), P(left, h - r * 0.448), P(left, h - r), true, false);
            c.LineTo(P(left, shoulder + 1), true, false);
        }
        e.Freeze();
        rim = e;
        return g;
    }
}

/// <summary>Рисует фон панели по контуру. Размер контура меняется анимацией, само окно при этом стоит на месте.</summary>
public sealed class NotchSurface : FrameworkElement
{
    public static readonly DependencyProperty LengthProperty = DependencyProperty.Register(
        nameof(Length), typeof(double), typeof(NotchSurface), new FrameworkPropertyMetadata(0d, Changed));

    public static readonly DependencyProperty DepthProperty = DependencyProperty.Register(
        nameof(Depth), typeof(double), typeof(NotchSurface), new FrameworkPropertyMetadata(0d, Changed));

    /// <summary>0 — закрыта, 1 — открыта: от неё зависят блик и прозрачность содержимого.</summary>
    public static readonly DependencyProperty RevealProperty = DependencyProperty.Register(
        nameof(Reveal), typeof(double), typeof(NotchSurface), new FrameworkPropertyMetadata(0d, RevealChanged));

    public double Length { get => (double)GetValue(LengthProperty); set => SetValue(LengthProperty, value); }
    public double Depth { get => (double)GetValue(DepthProperty); set => SetValue(DepthProperty, value); }
    public double Reveal { get => (double)GetValue(RevealProperty); set => SetValue(RevealProperty, value); }

    /// <summary>Насколько виден свет под курсором: 1 — курсор над панелью, 0 — ушёл.</summary>
    public static readonly DependencyProperty GlowProperty = DependencyProperty.Register(
        nameof(Glow), typeof(double), typeof(NotchSurface),
        new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Glow { get => (double)GetValue(GlowProperty); set => SetValue(GlowProperty, value); }

    /// <summary>Яркость света под курсором из настроек, 0–1.</summary>
    public double GlowIntensity { get; set; } = 0.35;

    private Point _light;
    private readonly RadialGradientBrush _lightBrush = new()
    {
        MappingMode = BrushMappingMode.Absolute,
        RadiusX = 120,
        RadiusY = 120,
    };

    /// <summary>Свет следует за курсором (координаты внутри элемента).</summary>
    public void SetLight(Point p)
    {
        if ((p - _light).Length < 0.5) return;
        _light = p;
        InvalidateVisual();
    }

    public EdgeSide Side { get; set; } = EdgeSide.Left;
    public double Radius { get; set; } = 22;
    public bool Notch { get; set; } = true;
    public bool Glass { get; set; } = true;

    private Brush _fill = Brushes.Black;
    private Color _lightColor = Colors.White;

    public Geometry Contour { get; private set; } = Geometry.Empty;
    private Geometry _rim = Geometry.Empty;

    /// <summary>Контур изменился: по нему обрезается содержимое.</summary>
    public event Action? ContourChanged;

    private static readonly Pen Edge = MakeEdge();

    private static Pen MakeEdge()
    {
        var brush = new LinearGradientBrush(new GradientStopCollection
        {
            new(Color.FromArgb(70, 255, 255, 255), 0),
            new(Color.FromArgb(10, 255, 255, 255), 0.45),
            new(Color.FromArgb(36, 255, 255, 255), 1),
        }, new Point(0, 0), new Point(1, 1));
        brush.Freeze();
        var pen = new Pen(brush, 0.8);
        pen.Freeze();
        return pen;
    }

    public void SetColor(Color color, double opacity)
    {
        color.A = (byte)Math.Round(255 * Math.Clamp(opacity, 0.05, 1));
        var fill = new SolidColorBrush(color);
        fill.Freeze();
        _fill = fill;
        // На светлой панели свет — тёплый тёмный отблеск, на тёмной — белый.
        _lightColor = color.R * 0.3 + color.G * 0.59 + color.B * 0.11 > 150 ? Color.FromRgb(60, 70, 90) : Colors.White;
        Refresh();
    }

    private static void Changed(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((NotchSurface)d).Invalidate(geometry: true);

    /// <summary>Reveal на контур не влияет: контур не перестраиваем, только сообщаем содержимому (прозрачность, сдвиг).</summary>
    private static void RevealChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) => ((NotchSurface)d).Invalidate(geometry: false);

    /// <summary>Длина и глубина сразу, с одной перестройкой контура (вместо двух — по свойству).</summary>
    public void SetShape(double length, double depth)
    {
        BeginBatch();
        try
        {
            Length = length;
            Depth = depth;
        }
        finally { EndBatch(); }
    }

    // Пока идёт пакет (кадр анимации SpringMotion, SetShape), изменения копятся, и в конце каждый контур перестраивается один раз.
    private static int _batch;
    private static readonly List<NotchSurface> _pending = new();
    private bool _geometryDirty, _queued;

    internal static void BeginBatch() => _batch++;

    internal static void EndBatch()
    {
        if (_batch > 1) { _batch--; return; }
        try
        {
            // Пока пакет открыт, изменения из обработчиков (тень панели меняется вслед за панелью) тоже попадают в очередь.
            while (_pending.Count > 0)
            {
                var list = _pending.ToArray();
                _pending.Clear();
                foreach (var s in list) s.Flush();
            }
        }
        finally { _batch--; }
    }

    private void Invalidate(bool geometry)
    {
        _geometryDirty |= geometry;
        if (_batch == 0) { Flush(); return; }
        if (_queued) return;
        _queued = true;
        _pending.Add(this);
    }

    private void Flush()
    {
        _queued = false;
        if (_geometryDirty) Refresh();
        else ContourChanged?.Invoke();
    }

    protected override void OnRenderSizeChanged(SizeChangedInfo info)
    {
        base.OnRenderSizeChanged(info);
        Refresh();
    }

    public void Refresh()
    {
        _geometryDirty = false;
        var size = new Size(ActualWidth, ActualHeight);
        var center = Side is EdgeSide.Left or EdgeSide.Right ? size.Height / 2 : size.Width / 2;
        Contour = NotchGeometry.Create(Side, Length, Depth, center, size, Radius, Notch, out _rim);
        ContourChanged?.Invoke();
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        if (Contour.IsEmpty()) return;
        dc.DrawGeometry(_fill, null, Contour);
        if (!Glass) return;

        // Лёгкое стекло: ровная заливка и едва заметный свет там, где курсор. Кромку не рисуем — на тёмном фоне она читается как белая рамка.
        var glow = Math.Clamp(Glow, 0, 1) * Math.Clamp(GlowIntensity, 0, 1);
        if (glow > 0.01)
        {
            var a = (byte)Math.Round(60 * glow);
            // Точки градиента одни и те же, меняется только цвет — без новой коллекции на каждый кадр.
            if (_lightBrush.GradientStops.Count != 3)
                _lightBrush.GradientStops = new GradientStopCollection { new(Colors.Transparent, 0), new(Colors.Transparent, 0.45), new(Colors.Transparent, 1) };
            var stops = _lightBrush.GradientStops;
            stops[0].Color = Color.FromArgb(a, _lightColor.R, _lightColor.G, _lightColor.B);
            stops[1].Color = Color.FromArgb((byte)(a / 3), _lightColor.R, _lightColor.G, _lightColor.B);
            stops[2].Color = Color.FromArgb(0, _lightColor.R, _lightColor.G, _lightColor.B);
            _lightBrush.Center = _lightBrush.GradientOrigin = _light;
            dc.PushClip(Contour);
            dc.DrawRectangle(_lightBrush, null, new Rect(0, 0, ActualWidth, ActualHeight));
            dc.Pop();
        }


    }

    protected override HitTestResult? HitTestCore(PointHitTestParameters p) =>
        Contour.FillContains(p.HitPoint) ? new PointHitTestResult(this, p.HitPoint) : null;
}

/// <summary>
/// Пружина с критическим затуханием: значение плавно догоняет цель без перелёта.
/// Если цель меняется на полпути (курсор ушёл и вернулся), скорость сохраняется и движение не дёргается.
/// </summary>
public sealed class SpringMotion
{
    private sealed class Channel
    {
        public required DependencyObject Target;
        public required DependencyProperty Property;
        public double Value, Velocity, Destination;
    }

    private readonly List<Channel> _channels = new();
    private TimeSpan? _last;
    private bool _running;
    private double _omega = 16;
    private Action? _completed;

    public bool Active => _running;

    public void Go(DependencyObject target, DependencyProperty property, double destination, double milliseconds)
    {
        var c = _channels.Find(x => x.Target == target && x.Property == property);
        if (c == null)
        {
            c = new Channel { Target = target, Property = property, Value = (double)target.GetValue(property) };
            _channels.Add(c);
        }
        c.Destination = destination;
        _omega = 7 / Math.Max(0.06, milliseconds / 1000);

        if (milliseconds <= 1)
        {
            c.Value = destination;
            c.Velocity = 0;
            target.SetValue(property, destination);
            return;
        }

        if (_running) return;
        _last = null;
        CompositionTarget.Rendering += OnRendering;
        _running = true;
    }

    /// <summary>Действие, когда все значения дошли до цели (заменяет предыдущее).</summary>
    public void OnComplete(Action action)
    {
        if (_running) _completed = action;
        else action();
    }

    public void Snap(DependencyObject target, DependencyProperty property, double value)
    {
        _channels.RemoveAll(c => c.Target == target && c.Property == property);
        target.SetValue(property, value);
    }

    private void OnRendering(object? sender, EventArgs e)
    {
        var time = ((RenderingEventArgs)e).RenderingTime;
        if (_last == time) return; // одно и то же время кадра приходит несколько раз
        var dt = _last.HasValue ? Math.Clamp((time - _last.Value).TotalSeconds, 0, 0.05) : 1 / 60d;
        _last = time;
        if (dt <= 0) return;

        var finished = true;
        NotchSurface.BeginBatch(); // длина, глубина и Reveal одного кадра — одна перестройка контура
        try
        {
            foreach (var c in _channels)
            {
                var delta = c.Value - c.Destination;
                var temp = (c.Velocity + _omega * delta) * dt;
                var decay = Math.Exp(-_omega * dt);
                c.Value = c.Destination + (delta + temp) * decay;
                c.Velocity = (c.Velocity - _omega * temp) * decay;
                if (Math.Abs(c.Value - c.Destination) < 0.05 && Math.Abs(c.Velocity) < 0.5)
                {
                    c.Value = c.Destination;
                    c.Velocity = 0;
                }
                else finished = false;
                c.Target.SetValue(c.Property, c.Value);
            }
        }
        finally { NotchSurface.EndBatch(); }

        if (!finished) return;
        Stop();
        var done = _completed;
        _completed = null;
        done?.Invoke();
    }

    public void Stop()
    {
        if (_running) CompositionTarget.Rendering -= OnRendering;
        _running = false;
        _last = null;
    }
}
