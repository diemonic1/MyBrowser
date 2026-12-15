using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace MyBrowser;

/// <summary>
/// Отдельное окно приложения — раскладка попапа «Отдельным окном».
/// Обычное окно Windows: есть на панели задач, сворачивается, становится оконным и переносится между мониторами.
/// Запоминает, куда и как его поставили (PinnedSite.Window); без сохранённого — открывается на весь экран.
/// Закрытие крестиком — как крестик в попапе.
/// </summary>
public partial class AppWindow : Window
{
    public PinnedSite Site { get; }

    /// <summary>С какой панели открыто: от этого зависит, чью запомненную раскладку менять.</summary>
    public PopupSource Source { get; set; }

    public event Action<AppWindow, PopupLayout>? LayoutRequested;
    public event Action<AppWindow>? ExpandRequested;
    /// <summary>Окно закрыли крестиком (страница из окна уже убрана).</summary>
    public event Action<AppWindow>? ClosedByUser;
    /// <summary>Пользователь передвинул окно, изменил размер или развернул/сделал оконным — пора сохранить.</summary>
    public event Action? PlaceChanged;

    /// <summary>Окно закрывается программно (страница уходит в попап или в браузер) — не считать это крестиком.</summary>
    private bool _closingQuietly;

    public AppWindow(PinnedSite site)
    {
        InitializeComponent();
        PreviewKeyDown += MainWindow.ProfileHotkeyKeyDown;
        Dwm.Dark(this);
        MaximizeFix.Attach(this, RootGrid);
        Site = site;
        ShowName();
        ShowIcon();
        // Переименовали приложение или загрузилась его иконка — шапка и панель задач обновляются сразу.
        site.PropertyChanged += Site_PropertyChanged;
        StateChanged += (_, _) =>
        {
            MaxButton.Content = WindowState == WindowState.Maximized ? "" : "";
            MaxButton.ToolTip = WindowState == WindowState.Maximized ? "Сделать оконным" : "Развернуть";
            UpdateResizeBorder();
            Remember(save: true);
        };
        UpdateResizeBorder();
        LocationChanged += (_, _) => Remember(save: false);
        SizeChanged += (_, _) => Remember(save: false);
    }

    private bool _placing;

    private void ShowName()
    {
        Title = Site.Name;
        SiteName.Text = Site.Name;
    }

    private void ShowIcon()
    {
        SiteIcon.Source = Site.Icon;
        Icon = Site.Icon as System.Windows.Media.Imaging.BitmapSource ?? TrayIcon.WindowIcon();
    }

    private void Site_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PinnedSite.Name) or null) ShowName();
        if (e.PropertyName is nameof(PinnedSite.Icon) or null) ShowIcon();
    }

    /// <summary>
    /// Страница — отдельное окно поверх нашего и перекрывает рамку, за которую тянут: в оконном режиме
    /// отодвигаем её от левого, правого и нижнего краёв (верхний край — шапка, она и так наша).
    /// </summary>
    private void UpdateResizeBorder() =>
        Host.Margin = WindowState == WindowState.Normal ? new Thickness(6, 0, 6, 6) : new Thickness(0);

    /// <summary>Записывает текущее положение окна в PinnedSite.Window (свёрнутое не считается).</summary>
    private void Remember(bool save)
    {
        if (_placing || !IsVisible || WindowState == WindowState.Minimized) return;
        var r = Native.WindowRect(this);
        if (r.Width <= 0 || r.Height <= 0 || r.Left <= -30000) return;
        var place = Site.Window ?? new WindowPlace();
        place.Maximized = WindowState == WindowState.Maximized;
        place.MonitorX = r.Left + r.Width / 2;
        place.MonitorY = r.Top + r.Height / 2;
        if (!place.Maximized)
        {
            place.Left = r.Left;
            place.Top = r.Top;
            place.Width = r.Width;
            place.Height = r.Height;
        }
        Site.Window = place;
        if (save) PlaceChanged?.Invoke();
    }

    public bool Holds(PinnedSite site) => Host.Children.Contains(site.View);

    public void Attach()
    {
        if (!Host.Children.Contains(Site.View))
        {
            Site.View.Visibility = Visibility.Visible;
            Host.Children.Add(Site.View);
        }
    }

    /// <summary>
    /// Показывает окно там, куда его поставил пользователь; если положения нет (или тот монитор отключён) —
    /// разворачивает на весь экран на мониторе <paramref name="monitor"/>.
    /// </summary>
    public void ShowOn(Native.Monitor? monitor)
    {
        if (IsVisible)
        {
            if (WindowState == WindowState.Minimized) WindowState = Site.Window is { Maximized: false } ? WindowState.Normal : WindowState.Maximized;
            Activate();
            Site.View.Focus();
            return;
        }

        var monitors = Native.Monitors();
        var saved = Site.Window;
        Native.Monitor? OnScreen(int x, int y) => monitors.FirstOrDefault(m => m.Work.Contains(new Native.POINT { X = x, Y = y }));

        // Вызвали на другом мониторе: окно встаёт на то же место того монитора и занимает ту же долю экрана
        // (место пересчитывается под его разрешение); развёрнутое — разворачивается на нём.
        if (saved != null && monitor != null && OnScreen(saved.MonitorX, saved.MonitorY) is { } from && from.Handle != monitor.Handle)
        {
            var copy = new WindowPlace { Maximized = saved.Maximized };
            var fw = from.Work;
            var tw = monitor.Work;
            int MapX(int x) => tw.Left + (int)Math.Round((x - fw.Left) * (double)tw.Width / fw.Width);
            int MapY(int y) => tw.Top + (int)Math.Round((y - fw.Top) * (double)tw.Height / fw.Height);
            copy.MonitorX = tw.Left + tw.Width / 2;
            copy.MonitorY = tw.Top + tw.Height / 2;
            if (saved is { Width: > 100, Height: > 100 })
            {
                copy.Width = Math.Min(tw.Width, (int)Math.Round(saved.Width * (double)tw.Width / fw.Width));
                copy.Height = Math.Min(tw.Height, (int)Math.Round(saved.Height * (double)tw.Height / fw.Height));
                copy.Left = Math.Clamp(MapX(saved.Left), tw.Left, tw.Right - copy.Width);
                copy.Top = Math.Clamp(MapY(saved.Top), tw.Top, tw.Bottom - copy.Height);
            }
            saved = copy;
        }

        var normalOk = saved is { Width: > 100, Height: > 100 } && OnScreen(saved.Left + 40, saved.Top + 20) != null;
        var maxMonitor = saved is { Maximized: true } ? OnScreen(saved.MonitorX, saved.MonitorY) : null;
        if (saved != null && !saved.Maximized && !normalOk) saved = null;   // окно было на отключённом мониторе

        _placing = true;
        WindowStartupLocation = WindowStartupLocation.Manual;
        // Окно ставится и разворачивается ещё до показа и скрытым (DWM cloak): не видно ни прыжка с края экрана,
        // ни анимации разворачивания, ни белого первого кадра. Показываем, когда WPF его нарисовал.
        Native.Handle(this);
        Native.Cloak(this, true);
        var placed = false;
        if (saved is { Maximized: false })
        {
            Native.MoveOnly(this, saved.Left, saved.Top, saved.Width, saved.Height);
            placed = true;
        }
        else
        {
            // Развёрнутое: ставим рамку на нужный монитор, а потом разворачиваем — так оно развернётся именно там.
            var target = maxMonitor ?? monitor ?? Native.Primary();
            if (normalOk && OnScreen(saved!.Left + 40, saved.Top + 20)?.Handle == target?.Handle)
            {
                Native.MoveOnly(this, saved.Left, saved.Top, saved.Width, saved.Height);
                placed = true;
            }
            else if (target != null)
            {
                var k = target.Scale;
                var w = Math.Min((int)(Width * k), target.Work.Width);
                var h = Math.Min((int)(Height * k), target.Work.Height);
                Native.MoveOnly(this, target.Work.Left + (target.Work.Width - w) / 2, target.Work.Top + (target.Work.Height - h) / 2, w, h);
                placed = true;
            }
            WindowState = WindowState.Maximized;
        }
        if (!placed)
        {
            Left = -32000;
            Top = -32000;
        }
        ContentRendered += Uncloak;
        // На случай, если кадр так и не придёт (окно на отключённом мониторе и т. п.), — показать всё равно.
        var fallback = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        fallback.Tick += (_, _) => { fallback.Stop(); Uncloak(this, EventArgs.Empty); };
        fallback.Start();
        Show();
        _placing = false;
        Activate();
        Site.View.Focus();
    }

    private bool _uncloaked, _closed;

    private void Uncloak(object? sender, EventArgs e)
    {
        ContentRendered -= Uncloak;
        if (_uncloaked) return;
        _uncloaked = true;
        // Кадром позже: первый кадр уже у DWM.
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, () =>
        {
            if (!_closed) Native.Cloak(this, false);
        });
    }

    /// <summary>Забирает страницу из окна и закрывает его, не считая это закрытием крестиком.</summary>
    public void ReleaseAndClose()
    {
        Remember(save: true);
        Host.Children.Remove(Site.View);
        _closingQuietly = true;
        Close();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Страница не должна погибнуть вместе с окном: забираем её до закрытия.
        // Закрытие из программы (ReleaseAndClose) уже запомнило место — второй раз не сохраняем.
        if (!_closingQuietly) Remember(save: true);
        Host.Children.Remove(Site.View);
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _closed = true;
        Site.PropertyChanged -= Site_PropertyChanged;
        base.OnClosed(e);
        if (!_closingQuietly) ClosedByUser?.Invoke(this);
    }

    private void Layout_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = LayoutButton, Placement = PlacementMode.Bottom };
        void Add(PopupLayout layout, string text)
        {
            var item = new MenuItem { Header = text, IsCheckable = true, IsChecked = layout == PopupLayout.Fullscreen };
            item.Click += (_, _) => LayoutRequested?.Invoke(this, layout);
            menu.Items.Add(item);
        }
        foreach (var (layout, text) in PopupLayouts.Menu) Add(layout, text);
        menu.IsOpen = true;
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Site.View.CoreWebView2?.Reload();
    private void Expand_Click(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke(this);
    private void Minimize_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void Maximize_Click(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}
