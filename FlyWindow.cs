using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;

namespace MyBrowser;

/// <summary>
/// Анимация окна сервиса: его снимок вылетает из иконки на панели и разворачивается до окна, а при закрытии
/// сворачивается обратно в иконку. Само окно с живой страницей анимировать нельзя (страница — отдельное окно
/// браузерного движка), поэтому летит картинка, а настоящее окно появляется в самом конце.
/// </summary>
public sealed class FlyWindow : Window
{
    private const double Radius = 0;

    private readonly Canvas _canvas = new();
    private readonly Border _card = new() { CornerRadius = new CornerRadius(Radius), ClipToBounds = true };
    private readonly Image _image = new() { Stretch = Stretch.Fill };
    private readonly ScaleTransform _scale = new();
    private readonly TranslateTransform _move = new();
    private readonly DropShadowEffect _shadow = new() { ShadowDepth = 0, Color = Colors.Black, RenderingBias = RenderingBias.Performance };
    private Native.Monitor? _monitor;
    private int _run;

    public FlyWindow()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Left = Top = -10000;
        Width = Height = 10;
        Title = "MyBrowser — анимация";

        RenderOptions.SetBitmapScalingMode(_image, BitmapScalingMode.LowQuality);
        var inner = new Border { CornerRadius = new CornerRadius(Radius), Child = _image, Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x14)) };
        inner.SizeChanged += (_, _) => inner.Clip = new RectangleGeometry(new Rect(inner.RenderSize), Radius, Radius);
        _card.Child = inner;
        _card.ClipToBounds = false;
        _card.Effect = _shadow;
        _card.RenderTransform = new TransformGroup { Children = { _scale, _move } };
        _canvas.Children.Add(_card);
        Content = _canvas;
        SourceInitialized += (_, _) => Native.MakeClickThrough(this);
    }

    public void ConfigureShadow(double opacity, double size)
    {
        _shadow.Opacity = Math.Clamp(opacity, 0, 1);
        _shadow.BlurRadius = Math.Clamp(size, 0, 150);
    }

    /// <summary>Прервать анимацию (окно закрыли или открыли заново раньше, чем она кончилась).</summary>
    public void Cancel()
    {
        _run++;
        if (IsVisible) Hide();
    }

    /// <summary>
    /// Летит картинкой из <paramref name="from"/> в <paramref name="to"/> (пиксели экрана). Размер картинки — как у <paramref name="to"/>,
    /// если <paramref name="growing"/>, иначе как у <paramref name="from"/>.
    /// </summary>
    public void Fly(Native.Monitor m, ImageSource? image, Native.RECT from, Native.RECT to, bool growing, double ms, Action done)
    {
        var run = ++_run;
        _monitor = m;
        var k = m.Scale;

        // Окно на весь монитор: в нём рисуем летящую карточку.
        Width = m.Bounds.Width / k;
        Height = m.Bounds.Height / k;
        if (!IsVisible) Show();
        Native.MoveTopmost(this, m.Bounds.Left, m.Bounds.Top, m.Bounds.Width, m.Bounds.Height);

        var full = growing ? to : from;
        _image.Source = image;
        _card.Width = Math.Max(1, full.Width / k);
        _card.Height = Math.Max(1, full.Height / k);

        double X(Native.RECT r) => (r.Left - m.Bounds.Left) / k;
        double Y(Native.RECT r) => (r.Top - m.Bounds.Top) / k;
        double S(Native.RECT r) => Math.Max(0.02, Math.Min(r.Width / (double)full.Width, r.Height / (double)full.Height));

        // Маленькое состояние — по центру иконки, сохраняя пропорции окна.
        (double X, double Y, double S) State(Native.RECT r)
        {
            var s = S(r);
            var cx = X(r) + r.Width / k / 2;
            var cy = Y(r) + r.Height / k / 2;
            return (cx - _card.Width * s / 2, cy - _card.Height * s / 2, s);
        }

        var a = growing ? State(from) : (X(from), Y(from), 1d);
        var b = growing ? (X(to), Y(to), 1d) : State(to);

        var ease = new CubicEase { EasingMode = growing ? EasingMode.EaseOut : EasingMode.EaseIn };
        var time = TimeSpan.FromMilliseconds(Math.Max(1, ms));
        DoubleAnimation Anim(double f, double t) => new(f, t, time) { EasingFunction = ease };

        _scale.BeginAnimation(ScaleTransform.ScaleXProperty, Anim(a.Item3, b.Item3));
        _scale.BeginAnimation(ScaleTransform.ScaleYProperty, Anim(a.Item3, b.Item3));
        _move.BeginAnimation(TranslateTransform.XProperty, Anim(a.Item1, b.Item1));
        var y = Anim(a.Item2, b.Item2);
        y.Completed += (_, _) =>
        {
            if (run != _run) return;
            done();
        };
        _move.BeginAnimation(TranslateTransform.YProperty, y);

        // Проявляется в начале полёта, при сворачивании гаснет в конце.
        var fade = growing
            ? new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(ms * 0.45))
            : new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(ms * 0.5)) { BeginTime = TimeSpan.FromMilliseconds(ms * 0.5) };
        _card.BeginAnimation(OpacityProperty, fade);
    }

    /// <summary>Убрать окно анимации (когда настоящее окно уже показалось).</summary>
    public void Finish()
    {
        _run++;
        if (IsVisible) Hide();
        _image.Source = null;
    }
}
