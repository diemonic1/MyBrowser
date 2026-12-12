using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Окно одного уведомления у правого нижнего угла экрана. Не забирает фокус, само закрывается через заданное время
/// (пока курсор над ним — ждёт). Щелчок — открыть приложение, крестик — просто закрыть.
/// Шестерёнка открывает меню «не беспокоить» (те же варианты, что под колокольчиком и в настройках): пока меню открыто,
/// уведомление не уходит, а щелчок мимо уведомления и меню сразу убирает его.
/// </summary>
public partial class ToastWindow : Window
{
    private readonly DispatcherTimer _life = new();
    private bool _closing;
    private System.Windows.Controls.ContextMenu? _menu;
    private Native.MouseClickWatcher? _clicks;

    public event Action? Clicked;
    /// <summary>Уведомление ушло с экрана (по времени, крестиком или щелчком).</summary>
    public event Action<ToastWindow>? Gone;
    /// <summary>В меню шестерёнки выбрали, до какого времени не беспокоить.</summary>
    public event Action<DateTime?>? DndChosen;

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
        _life.Tick += (_, _) => { if (!IsMouseOver && _menu == null) Dismiss(); };
        MouseLeave += (_, _) => { _life.Stop(); _life.Interval = TimeSpan.FromSeconds(1.5); _life.Start(); };
    }

    /// <summary>Уведомление уже уходит (идёт затухание) или закрыто.</summary>
    public bool IsClosing => _closing;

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
        CloseMenu();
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

    private void Gear_Click(object sender, RoutedEventArgs e)
    {
        if (_menu != null) { CloseMenu(); return; }
        var menu = new System.Windows.Controls.ContextMenu
        {
            PlacementTarget = GearButton,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
        };
        menu.Items.Add(new System.Windows.Controls.MenuItem { Header = "Не беспокоить:", IsEnabled = false });
        foreach (var (text, until) in MainWindow.DndOptions())
        {
            if (until() == null) continue; // «Выкл.»: раз уведомление видно, режим и так выключен
            var item = new System.Windows.Controls.MenuItem { Header = text };
            item.Click += (_, _) =>
            {
                DndChosen?.Invoke(until());
                Dismiss();
            };
            menu.Items.Add(item);
        }
        menu.Closed += (_, _) =>
        {
            if (_menu != menu) return;
            _menu = null;
            StopWatchingClicks();
            // Меню закрыли (Esc или выбором) — уведомление снова уходит само, как после ухода курсора.
            if (!_closing) { _life.Stop(); _life.Interval = TimeSpan.FromSeconds(1.5); _life.Start(); }
        };
        _menu = menu;
        menu.IsOpen = true;
        // Щелчок за пределами уведомления и меню — уведомление сразу уходит.
        // Меню может закрыться само раньше, чем сюда дойдёт этот щелчок, — поэтому смотрим на само меню, а не на _menu.
        _clicks = new Native.MouseClickWatcher(_ =>
        {
            if (IsMouseOver || menu.IsMouseOver) return;
            Dismiss();
        });
    }

    private void CloseMenu()
    {
        StopWatchingClicks();
        if (_menu == null) return;
        var menu = _menu;
        _menu = null;
        menu.IsOpen = false;
    }

    protected override void OnClosed(EventArgs e)
    {
        // Закрыли без затухания (например, CloseAll при выходе): таймер и перехват щелчков больше не нужны.
        _closing = true;
        _life.Stop();
        StopWatchingClicks();
        base.OnClosed(e);
    }

    private void StopWatchingClicks()
    {
        _clicks?.Dispose();
        _clicks = null;
    }
}
