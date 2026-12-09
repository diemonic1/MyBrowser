using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Окно одного уведомления у правого нижнего угла экрана. Не забирает фокус, само закрывается через заданное время
/// (пока курсор над ним — ждёт). Щелчок — открыть приложение, крестик — просто закрыть.
/// </summary>
public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _life = new();
    private bool _closing;

    public event Action? Clicked;
    /// <summary>Уведомление ушло с экрана (по времени, крестиком или щелчком).</summary>
    public event Action<ToastWindow>? Gone;

    public ToastWindow(string app, ImageSource? appIcon, string title, string body, ImageSource? avatar, TimeSpan life)
    {
        InitializeComponent();
        AppName.Text = app;
        AppIcon.Source = appIcon;
        AppIcon.Visibility = appIcon == null ? Visibility.Collapsed : Visibility.Visible;
        TitleText.Text = title;
        TitleText.Visibility = string.IsNullOrWhiteSpace(title) ? Visibility.Collapsed : Visibility.Visible;
        BodyText.Text = body;
        BodyText.Visibility = string.IsNullOrWhiteSpace(body) ? Visibility.Collapsed : Visibility.Visible;
        if (avatar != null) Avatar.ImageSource = avatar;
        else AvatarBox.Visibility = Visibility.Collapsed;

        SourceInitialized += (_, _) => Native.MakeNoActivate(this);
        _life.Interval = life;
        _life.Tick += (_, _) => { if (!IsMouseOver) Dismiss(); };
        MouseLeave += (_, _) => { _life.Stop(); _life.Interval = TimeSpan.FromSeconds(1.5); _life.Start(); };
    }

    /// <summary>Высота окна в пикселях экрана (после показа).</summary>
    public int PixelHeight { get; private set; }

    /// <summary>Показывает окно над точкой <paramref name="bottom"/> у правого края рабочей области монитора.</summary>
    public void ShowAt(Native.Monitor m, int bottom)
    {
        Show();
        UpdateLayout();
        var k = m.Scale;
        var w = (int)Math.Round(ActualWidth * k);
        PixelHeight = (int)Math.Round(ActualHeight * k);
        Native.MoveTopmost(this, m.Work.Right - w, bottom - PixelHeight, w, PixelHeight);
        Animate(1, 0, 220);
        _life.Start();
    }

    /// <summary>Переставляет окно (когда уведомление под ним ушло).</summary>
    public void MoveTo(Native.Monitor m, int bottom)
    {
        var r = Native.WindowRect(this);
        Native.MoveTopmost(this, r.Left, bottom - PixelHeight);
    }

    private void Animate(double opacity, double shift, double ms, Action? done = null)
    {
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fade = new DoubleAnimation(opacity, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease };
        if (done != null) fade.Completed += (_, _) => done();
        Root.BeginAnimation(OpacityProperty, fade);
        Shift.BeginAnimation(TranslateTransform.XProperty, new DoubleAnimation(shift, TimeSpan.FromMilliseconds(ms)) { EasingFunction = ease });
    }

    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        _life.Stop();
        Animate(0, 24, 180, () =>
        {
            Close();
            Gone?.Invoke(this);
        });
    }

    private void Card_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject d && FindButton(d)) return;
        Clicked?.Invoke();
        Dismiss();
    }

    private static bool FindButton(DependencyObject d)
    {
        for (var x = d; x != null; x = x is Visual ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is System.Windows.Controls.Button) return true;
        return false;
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Dismiss();
}
