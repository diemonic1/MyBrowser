using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Попап приложения — окно с приложением рядом с панелью, с которой его открыли (всплывающей или боковой).
/// Окно показывается один раз и дальше никогда не прячется по-настоящему: закрытое окно скрыто средствами Windows
/// (DWM cloak). Так при открытии нет белого первого кадра, а страница внутри сохраняет свою картинку.
/// Открывается и закрывается выездом.
/// </summary>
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

    public const double MinPopupWidth = 320, MinPopupHeight = 360;
    private const double OpenMs = 190, CloseMs = 140;

    public PinnedSite? Site { get; private set; }

    /// <summary>Раскладка, с которой открыт попап (отмечается галочкой в меню «≡»).</summary>
    public PopupLayout CurrentLayout { get; set; }

    /// <summary>Окно открыто (в том числе пока выезжает). Закрытое окно для WPF показано, но скрыто.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Окно сейчас видно на экране (открыто, выезжает или уезжает).</summary>
    public bool OnScreen => _shown && !_cloaked;
    private bool _cloaked;

    private void Cloak(bool cloak)
    {
        _cloaked = cloak;
        Native.Cloak(this, cloak);
    }

    /// <summary>Открыто меню окна: щелчок по нему не считается щелчком снаружи.</summary>
    public bool MenuOpen => _menuOpen || DateTime.UtcNow - _menuClosedAt < TimeSpan.FromMilliseconds(400);

    private bool _menuOpen;
    private DateTime _menuClosedAt;
    private bool _shown;
    private double _k = 1;
    private readonly ResizeGrips _grips;
    private IntPtr _previousForeground;

    // выезд
    private readonly Stopwatch _clock = new();
    private Native.POINT _slideFrom, _slideTo;
    private double _slideMs;
    private bool _slideIn;
    private Action? _slideDone;
    private bool _sliding;

    public ServicePopup()
    {
        InitializeComponent();
        PreviewKeyDown += MainWindow.ProfileHotkeyKeyDown;
        _grips = new ResizeGrips(this, () => _k);
        _grips.Resizing += r =>
        {
            Native.MoveOnly(this, r.Left, r.Top, r.Width, r.Height);
            Moved?.Invoke();
        };
        _grips.Resized += RaisePlace;

        LocationChanged += (_, _) => OnMoved();
        SizeChanged += (_, _) => OnMoved();
        DpiChanged += (_, e) => _k = e.NewDpi.DpiScaleX;
        SourceInitialized += (_, _) =>
        {
            Native.RoundCorners(this);
            Native.NoBorder(this);
        };
    }

    private void OnMoved()
    {
        if (IsOpen && !_sliding) _grips.Follow(Native.WindowRect(this));
        Moved?.Invoke();
    }

    // ───────────────────────────── страницы ─────────────────────────────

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

    // ───────────────────────────── открытие и закрытие ─────────────────────────────

    /// <summary>
    /// Ставит и открывает окно. Размер — в единицах WPF; <paramref name="place"/> получает размер в пикселях и возвращает точку.
    /// <paramref name="slide"/> — откуда выезжает (сдвиг в пикселях от итогового места); null — появляется на месте сразу
    /// (окно уже открыто и просто переставляется).
    /// </summary>
    public void Open(Native.Monitor monitor, double width, double height, Func<int, int, Native.POINT> place,
        Func<Native.POINT>? slide, Action? opened = null)
    {
        _k = monitor.Scale;
        var wasOpen = IsOpen;
        IsOpen = true;
        if (!wasOpen) _previousForeground = Native.GetForegroundWindow();

        int w = (int)Math.Round(width * _k), h = (int)Math.Round(height * _k);
        var first = !_shown;
        if (first)
        {
            // Первое появление — скрытым: пока WPF не нарисовал окно, оно было бы белым.
            Cloak(true);
            Width = width;
            Height = height;
            var g = place(w, h);
            Native.MoveTopmost(this, g.X, g.Y, w, h);
            Show();
            _shown = true;
        }

        // После показа (и пересчёта масштаба монитора) ставим точно.
        Dispatcher.BeginInvoke(first ? DispatcherPriority.Loaded : DispatcherPriority.Send, () =>
        {
            if (!IsOpen) return;
            Width = width;
            Height = height;
            var p = place(w, h);
            var animate = slide != null && !wasOpen;
            var offset = animate ? slide!() : default;
            StopSlide();
            Native.MoveTopmost(this, p.X + offset.X, p.Y + offset.Y, w, h);
            Cloak(false);
            Moved?.Invoke();

            if (animate) Slide(new Native.POINT { X = p.X + offset.X, Y = p.Y + offset.Y }, p, OpenMs, slideIn: true, Finish);
            else Finish();

            void Finish()
            {
                _grips.MinSize = ((int)(MinPopupWidth * _k), (int)(MinPopupHeight * _k));
                _grips.Follow(Native.WindowRect(this));
                opened?.Invoke();
            }

            Activate();
            Site?.View.Focus();
        });
    }

    /// <summary>Закрывает окно: уезжает на <paramref name="slide"/> (сдвиг в пикселях) или исчезает сразу.</summary>
    public void Dismiss(Native.POINT? slide, Action? done = null)
    {
        if (!IsOpen) return;
        IsOpen = false;
        _grips.Hide();

        // Клавиатуру отдаём окну, которое было активным до открытия (скрытое окно её бы забирало).
        if (Native.GetForegroundWindow() == Native.Handle(this) && _previousForeground != IntPtr.Zero)
            Native.SetForegroundWindow(_previousForeground);

        if (slide is { } s)
        {
            var r = Native.WindowRect(this);
            var at = new Native.POINT { X = r.Left, Y = r.Top };
            Slide(at, new Native.POINT { X = at.X + s.X, Y = at.Y + s.Y }, CloseMs, slideIn: false, () =>
            {
                Cloak(true);
                Native.MoveOnly(this, at.X, at.Y); // на место (скрытым): открытие считает от него
                done?.Invoke();
            });
        }
        else
        {
            StopSlide();
            Cloak(true);
            done?.Invoke();
        }
    }

    /// <summary>Выезд: окно двигается по кадрам экрана. Двигать окно дёшево — страница не перерисовывается.</summary>
    private void Slide(Native.POINT from, Native.POINT to, double ms, bool slideIn, Action done)
    {
        StopSlide();
        _slideFrom = from;
        _slideTo = to;
        _slideMs = ms;
        _slideIn = slideIn;
        _slideDone = done;
        _sliding = true;
        _clock.Restart();
        CompositionTarget.Rendering += OnSlideFrame;
    }

    private void StopSlide()
    {
        if (!_sliding) return;
        _sliding = false;
        _slideDone = null;
        CompositionTarget.Rendering -= OnSlideFrame;
    }

    private void OnSlideFrame(object? sender, EventArgs e)
    {
        var t = Math.Min(1, _clock.Elapsed.TotalMilliseconds / _slideMs);
        // Выезд замедляется к концу, уезд — ускоряется.
        var k = _slideIn ? 1 - Math.Pow(1 - t, 3) : t * t * t;
        Native.MoveOnly(this,
            (int)Math.Round(_slideFrom.X + (_slideTo.X - _slideFrom.X) * k),
            (int)Math.Round(_slideFrom.Y + (_slideTo.Y - _slideFrom.Y) * k));
        if (t < 1) return;

        var done = _slideDone;
        StopSlide();
        done?.Invoke();
    }

    protected override void OnClosed(EventArgs e)
    {
        StopSlide();
        _grips.Close();
        base.OnClosed(e);
    }

    // ───────────────────────────── перетаскивание ─────────────────────────────

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        DragMove();
        RaisePlace();
    }

    private void RaisePlace()
    {
        var r = Native.WindowRect(this);
        var place = new PopupPlace { Width = r.Width / _k, Height = r.Height / _k, X = r.Left, Y = r.Top };
        if (Native.MonitorOf(Native.Handle(this)) is { Work: { Width: > 0, Height: > 0 } work })
        {
            place.RelX = (r.Left - work.Left) / (double)work.Width;
            place.RelY = (r.Top - work.Top) / (double)work.Height;
            place.RelW = r.Width / (double)work.Width;
            place.RelH = r.Height / (double)work.Height;
        }
        PlaceChanged?.Invoke(place);
    }

    // ───────────────────────────── кнопки ─────────────────────────────

    private void Layout_Click(object sender, RoutedEventArgs e)
    {
        var current = CurrentLayout;
        var menu = new ContextMenu { PlacementTarget = LayoutButton, Placement = PlacementMode.Bottom };
        void Add(PopupLayout layout, string text)
        {
            var item = new MenuItem { Header = text, IsCheckable = true, IsChecked = layout == current };
            item.Click += (_, _) => LayoutRequested?.Invoke(layout);
            menu.Items.Add(item);
        }
        foreach (var (layout, text) in PopupLayouts.Menu) Add(layout, text);
        // Щелчок по пункту меню доходит до проверки «щелчок снаружи» уже после закрытия меню — поэтому с запасом.
        menu.Opened += (_, _) => _menuOpen = true;
        menu.Closed += (_, _) => { _menuOpen = false; _menuClosedAt = DateTime.UtcNow; };
        menu.IsOpen = true;
    }

    private void Reload_Click(object sender, RoutedEventArgs e) => Site?.View.CoreWebView2?.Reload();
    private void Expand_Click(object sender, RoutedEventArgs e) => ExpandRequested?.Invoke();
    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
