using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Diagnostics;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>Всплывающее окно с сервисом рядом с панелью у края экрана.</summary>
public partial class ServicePopup : Window
{
    public event Action? ExpandRequested;
    public event Action? CloseRequested;

    /// <summary>Выбрана раскладка окна в меню «≡».</summary>
    public event Action<PopupLayout>? LayoutRequested;

    /// <summary>Пользователь подвинул окно или изменил его размер: размер в единицах WPF, место — в пикселях экрана.</summary>
    public event Action<PopupPlace>? PlaceChanged;

    /// <summary>Окно сдвинулось или изменило размер (тень едет за ним).</summary>
    public event Action? Moved;

    /// <summary>Прозрачность окна поменялась (0–1): тень проявляется и гаснет вместе с ним.</summary>
    public event Action<double>? AlphaChanged;

    public const double FadeInMs = 140, FadeOutMs = 110;
    private double _alpha = 1;
    private double _fadeFrom, _fadeTo, _fadeMs;
    private readonly Stopwatch _fadeClock = new();
    private Action? _fadeDone;
    private bool _fading;

    /// <summary>Окно сейчас гаснет перед тем, как спрятаться.</summary>
    public bool FadingOut => _fading && _fadeTo < _fadeFrom;

    private bool _placing;

    public PinnedSite? Site { get; private set; }

    /// <summary>Открыто меню окна: щелчок по нему не считается щелчком снаружи.</summary>
    public bool MenuOpen => _menuOpen || DateTime.UtcNow - _menuClosedAt < TimeSpan.FromMilliseconds(400);

    private bool _menuOpen;
    private DateTime _menuClosedAt;

    public ServicePopup()
    {
        InitializeComponent();
        LocationChanged += (_, _) => Moved?.Invoke();
        SizeChanged += (_, _) => Moved?.Invoke();
        SourceInitialized += (_, _) =>
        {
            Native.RoundCorners(this);
            Native.NoBorder(this);
            // WM_EXITSIZEMOVE: тянуть за край закончили — запоминаем размер.
            System.Windows.Interop.HwndSource.FromHwnd(Native.Handle(this))?.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg == 0x0232 && !_placing)
                {
                    var r = Native.WindowRect(this);
                    PlaceChanged?.Invoke(new PopupPlace { Width = ActualWidth, Height = ActualHeight, X = r.Left, Y = r.Top });
                }
                return IntPtr.Zero;
            });
        };
    }

    /// <summary>
    /// Показывает в окне страницу сайта. Страница та же самая, что в браузере: вход, чаты и черновики сохраняются.
    /// Страницы, которые уже открывались в окне, остаются в нём скрытыми — так их не приходится переносить туда-обратно.
    /// </summary>
    public void Attach(PinnedSite site)
    {
        Site = site;
        SiteName.Text = site.Name;
        SiteIcon.Source = site.Icon;
        if (!Host.Children.Contains(site.View)) Host.Children.Add(site.View);
        foreach (UIElement child in Host.Children)
            child.Visibility = child == site.View ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Окно закрыто, страницы в нём остаются (скрытыми).</summary>
    public void Clear() => Site = null;

    public bool Holds(PinnedSite site) => Host.Children.Contains(site.View);

    /// <summary>Отдаёт страницу сайта (в браузер или на выгрузку).</summary>
    public void Release(PinnedSite site)
    {
        Host.Children.Remove(site.View);
        if (Site == site) Site = null;
    }

    /// <summary>
    /// Ставит и показывает окно. Размер — в единицах WPF; <paramref name="place"/> получает размер в пикселях и возвращает точку.
    /// Если <paramref name="hidden"/>, окно остаётся невидимым (DWM), пока не вызовут <see cref="Reveal"/>:
    /// страница успевает отрисоваться, и белого кадра на экране нет.
    /// <paramref name="placed"/> получает итоговый прямоугольник окна в пикселях.
    /// </summary>
    public void ShowNear(Native.Monitor monitor, double width, double height, Func<int, int, Native.POINT> place,
        bool hidden, Action<Native.RECT>? placed = null)
    {
        _placing = true;
        Width = width;
        Height = height;

        int w = (int)(width * monitor.Scale), h = (int)(height * monitor.Scale);
        var guess = place(w, h);
        Native.Handle(this);
        if (!IsVisible) SetAlpha(0); // уже видимое окно просто переставляем; новое показываем прозрачным
        Native.MoveTopmost(this, guess.X, guess.Y, w, h);
        if (!IsVisible) Show();

        // После пересчёта DPI монитора ставим точно.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            _placing = false;
            if (!IsVisible) return;
            UpdateLayout();
            var r = Native.WindowRect(this);
            var p = place(r.Width, r.Height);
            Native.MoveTopmost(this, p.X, p.Y);
            if (!hidden) Reveal();
            placed?.Invoke(Native.WindowRect(this));
        });
    }

    /// <summary>Проявляет окно из полной прозрачности и отдаёт фокус странице.</summary>
    public void Reveal()
    {
        if (!IsVisible) return;
        Fade(1, FadeInMs, null);
        Activate();
        Site?.View.Focus();
    }

    /// <summary>Плавно гасит окно и прячет его.</summary>
    public void FadeOutAndHide(Action? done = null)
    {
        if (!IsVisible) { done?.Invoke(); return; }
        Fade(0, FadeOutMs, () =>
        {
            Hide();
            done?.Invoke();
        });
    }

    /// <summary>Сразу прячет окно (без угасания).</summary>
    public void HideNow()
    {
        StopFade();
        if (IsVisible) Hide();
        SetAlpha(1);
    }

    private void SetAlpha(double a)
    {
        _alpha = Math.Clamp(a, 0, 1);
        Native.SetAlpha(this, (byte)Math.Round(_alpha * 255));
        AlphaChanged?.Invoke(_alpha);
    }

    /// <summary>Меняет прозрачность окна по кадрам экрана — плавно и без перерисовки содержимого.</summary>
    private void Fade(double to, double ms, Action? done)
    {
        StopFade();
        _fadeFrom = _alpha;
        _fadeTo = to;
        _fadeMs = Math.Max(1, ms * Math.Abs(to - _alpha));
        _fadeDone = done;
        _fading = true;
        _fadeClock.Restart();
        CompositionTarget.Rendering += OnFadeFrame;
    }

    private void StopFade()
    {
        if (!_fading) return;
        _fading = false;
        _fadeDone = null;
        CompositionTarget.Rendering -= OnFadeFrame;
    }

    private void OnFadeFrame(object? sender, EventArgs e)
    {
        var t = Math.Min(1, _fadeClock.Elapsed.TotalMilliseconds / _fadeMs);
        // Проявление замедляется к концу, угасание — ускоряется.
        var eased = _fadeTo > _fadeFrom ? 1 - Math.Pow(1 - t, 3) : t * t;
        SetAlpha(_fadeFrom + (_fadeTo - _fadeFrom) * eased);
        if (t < 1) return;

        var done = _fadeDone;
        StopFade();
        done?.Invoke();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState == MouseButtonState.Pressed) DragMove();
    }

    private void Layout_Click(object sender, RoutedEventArgs e)
    {
        var current = Site?.Popup?.Layout ?? PopupLayout.CenterCompact;
        var menu = new ContextMenu { PlacementTarget = LayoutButton, Placement = PlacementMode.Bottom };
        void Add(PopupLayout layout, string text)
        {
            var item = new MenuItem { Header = text, IsCheckable = true, IsChecked = layout == current };
            item.Click += (_, _) => LayoutRequested?.Invoke(layout);
            menu.Items.Add(item);
        }
        Add(PopupLayout.CenterCompact, "Узкое, по центру панели");
        Add(PopupLayout.WideStart, "Широкое, от начала края");
        Add(PopupLayout.WideCenter, "Широкое, по центру");
        // Щелчок по пункту меню доходит до проверки «щелчок снаружи» уже после закрытия меню — поэтому с запасом.
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; _menuClosedAt = DateTime.UtcNow; };
        menu.IsOpen = true;
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Site?.View.CoreWebView2?.Reload();
    private void Expand_Click(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();
    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
