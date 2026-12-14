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

    /// <summary>
    /// Окно сдвинулось или изменило размер (тень едет за ним). Приходит не чаще раза за кадр; пока окно выезжает
    /// или его тащат за шапку (<see cref="Moving"/>), не приходит вовсе — один раз в конце.
    /// </summary>
    public event Action? Moved;

    /// <summary>Окно сейчас выезжает, уезжает или его тащат за шапку: тень и ручки на это время прячутся.</summary>
    public bool Moving => _sliding || _dragMoved;
    private bool _dragging, _dragMoved;
    private bool _moveQueued;

    public const double MinPopupWidth = 320, MinPopupHeight = 360;
    private const double OpenMs = 190, CloseMs = 140;

    public PinnedSite? Site { get; private set; }

    /// <summary>Раскладка, с которой открыт попап (отмечается галочкой в меню «≡»).</summary>
    public PopupLayout CurrentLayout { get; set; }

    /// <summary>Окно открыто (в том числе пока выезжает). Закрытое окно для WPF показано, но скрыто.</summary>
    public bool IsOpen { get; private set; }

    /// <summary>Окно сейчас видно на экране (открыто, выезжает или уезжает).</summary>
    public bool OnScreen => _shown && !_cloaked && !_veiled;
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

    // открытие скрытым: показываем, только когда WPF нарисовал окно в новом размере
    private int _openSeq;
    private EventHandler? _reveal;
    private UIElement? _pendingView;

    public ServicePopup()
    {
        InitializeComponent();
        PreviewKeyDown += MainWindow.ProfileHotkeyKeyDown;
        _grips = new ResizeGrips(this, () => _k);
        // Тянут за край: тень и ручки догоняют окно не чаще раза за кадр (через OnMoved).
        _grips.Resizing += r => Native.MoveOnly(this, r.Left, r.Top, r.Width, r.Height);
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

    /// <summary>
    /// Сдвиг и изменение размера приходят пачками (каждый шаг перетаскивания — по нескольку событий):
    /// ручки и тень переставляем один раз за кадр, а пока окно выезжает или его тащат — не трогаем вовсе.
    /// </summary>
    private void OnMoved()
    {
        if (_dragging && !_dragMoved)
        {
            // Окно действительно поехало за шапкой (а не просто щёлкнули по ней): прячем ручки и тень до конца.
            _dragMoved = true;
            _grips.Hide();
            Moved?.Invoke();
            return;
        }
        if (Moving || _moveQueued) return;
        _moveQueued = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Render, FlushMoved);
    }

    private void FlushMoved()
    {
        _moveQueued = false;
        if (Moving) return;
        if (IsOpen) _grips.Follow(Native.WindowRect(this));
        Moved?.Invoke();
    }

    // ───────────────────────────── страницы ─────────────────────────────

    /// <summary>
    /// Показывает в окне страницу сайта. Страница та же самая, что в браузере: вход, чаты и черновики сохраняются.
    /// Страницы, которые уже открывались в окне, остаются в нём скрытыми — так их не приходится переносить туда-обратно.
    /// </summary>
    public void Attach(PinnedSite site)
    {
        Watch(site);
        Site = site;
        SiteName.Text = site.Name;
        SiteIcon.Source = site.Icon;
        if (!Host.Children.Contains(site.View))
        {
            site.View.Visibility = Visibility.Collapsed;
            Host.Children.Add(site.View);
        }
        // Какую страницу показать — решает Open, уже поставив окну новый размер: иначе страница сначала
        // появилась бы в старом размере и тут же перестраивалась бы под новый.
        _pendingView = site.View;
    }

    /// <summary>Показывает страницу, выбранную в Attach, и прячет остальные.</summary>
    private void ShowPendingView()
    {
        if (_pendingView is not { } view) return;
        _pendingView = null;
        // Окно открыто и в нём другое приложение: новая страница встаёт на то же место, а движок рисует её не сразу —
        // на её подложку кладём снимок того, что сейчас видно (прежнюю страницу), чтобы не мелькал пустой фон.
        if (OnScreen && view is PageView next && view.Visibility != Visibility.Visible
            && Host.Children.OfType<PageView>().FirstOrDefault(c => c != view && c.Visibility == Visibility.Visible) is { } current
            && next.FreezeFrom(current))
            next.UnfreezeLater(500);
        foreach (UIElement child in Host.Children)
            child.Visibility = child == view ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Название и значок в шапке меняются вместе с приложением (переименовали, загрузилась иконка).</summary>
    private PinnedSite? _watched;

    private void Watch(PinnedSite? site)
    {
        if (_watched == site) return;
        if (_watched != null) _watched.PropertyChanged -= Site_PropertyChanged;
        _watched = site;
        if (site != null) site.PropertyChanged += Site_PropertyChanged;
    }

    private void Site_PropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (sender != Site || sender is not PinnedSite site) return;
        if (e.PropertyName is nameof(PinnedSite.Name) or null) SiteName.Text = site.Name;
        if (e.PropertyName is nameof(PinnedSite.Icon) or null) SiteIcon.Source = site.Icon;
    }

    /// <summary>Окно закрыто, страницы в нём остаются (скрытыми).</summary>
    public void Clear()
    {
        Site = null;
        Watch(null);
    }

    public bool Holds(PinnedSite site) => Host.Children.Contains(site.View);

    /// <summary>Отдаёт страницу сайта (в браузер или на выгрузку).</summary>
    public void Release(PinnedSite site)
    {
        Host.Children.Remove(site.View);
        if (_pendingView == site.View) _pendingView = null;
        if (Site == site) Clear();
    }

    // ───────────────────────────── открытие и закрытие ─────────────────────────────

    /// <summary>
    /// Ставит и открывает окно. Размер — в единицах WPF; <paramref name="place"/> получает размер в пикселях и возвращает точку.
    /// <paramref name="slide"/> — откуда выезжает (сдвиг в пикселях от итогового места); null — появляется на месте сразу
    /// (окно уже открыто и просто переставляется).
    /// </summary>
    public void Open(Native.Monitor monitor, double width, double height, Func<int, int, Native.POINT> place,
        Func<Native.POINT>? slide, Action? opened = null, Action? raised = null)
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
        else
        {
            // Сначала новый размер, потом смена страницы: новая страница сразу встаёт в своём размере.
            Width = width;
            Height = height;
        }
        if (_pendingView != null)
        {
            UpdateLayout();
            ShowPendingView();
        }

        var seq = ++_openSeq;
        // После показа (и пересчёта масштаба монитора) ставим точно.
        Dispatcher.BeginInvoke(first ? DispatcherPriority.Loaded : DispatcherPriority.Send, () =>
        {
            if (!IsOpen || seq != _openSeq) return;
            Width = width;
            Height = height;
            var p = place(w, h);
            var animate = slide != null && !wasOpen;
            var offset = animate ? slide!() : default;
            StopSlide();
            Native.MoveTopmost(this, p.X + offset.X, p.Y + offset.Y, w, h);

            if (_cloaked)
            {
                // Окно ещё скрыто: даём WPF разложить и нарисовать его в новом размере и показываем кадром позже —
                // так не видно ни белого, ни прошлого размера.
                UpdateLayout();
                RevealNextFrame(seq, Go);
            }
            else Go();

            void Go()
            {
                // Пока окно было скрыто (DWM cloak), движок считал страницу невидимой и не рисовал её; после показа ему
                // нужно несколько кадров, и всё это время на месте страницы был пустой фон — окно мигало. Поэтому
                // окно сначала показываем полностью прозрачным (для движка оно уже видно), а проявляем, когда
                // страница успела нарисоваться.
                var veil = _cloaked;
                if (veil) Veil();
                Cloak(false);
                // Сначала активируем (окно встаёт наверх), потом Finish: панель поднимается уже над ним.
                Activate();
                // Окно встало поверх панели — панель поднимаем сразу, до выезда.
                raised?.Invoke();
                Site?.View.Focus();
                if (veil) RevealNextFrame(seq, Appear, VeilFrames);
                else Appear();
            }

            void Appear()
            {
                Unveil();
                if (animate) Slide(new Native.POINT { X = p.X + offset.X, Y = p.Y + offset.Y }, p, OpenMs, slideIn: true, Finish);
                else
                {
                    Moved?.Invoke();
                    Finish();
                }
            }

            void Finish()
            {
                _grips.MinSize = ((int)(MinPopupWidth * _k), (int)(MinPopupHeight * _k));
                _grips.Follow(Native.WindowRect(this));
                opened?.Invoke();
            }
        });
    }

    /// <summary>Сколько кадров прозрачное окно ждёт, пока движок нарисует страницу (~65 мс при 60 Гц).</summary>
    private const int VeilFrames = 4;

    /// <summary>Окно на экране, но полностью прозрачное (ждёт, пока движок нарисует страницу).</summary>
    private bool _veiled;

    private void Veil()
    {
        _veiled = true;
        Native.SetAlpha(this, 0);
    }

    private void Unveil()
    {
        if (!_veiled) return;
        _veiled = false;
        Native.SetAlpha(this, 255);
    }

    /// <summary>Вызывает <paramref name="action"/> через <paramref name="wait"/> кадров (по умолчанию во втором: первый рисует окно скрытым).</summary>
    private void RevealNextFrame(int seq, Action action, int wait = 2)
    {
        CancelReveal();
        var frames = 0;
        _reveal = (_, _) =>
        {
            if (++frames < wait) return;
            CancelReveal();
            if (IsOpen && seq == _openSeq) action();
        };
        CompositionTarget.Rendering += _reveal;
    }

    private void CancelReveal()
    {
        if (_reveal == null) return;
        CompositionTarget.Rendering -= _reveal;
        _reveal = null;
    }

    /// <summary>Закрывает окно: уезжает на <paramref name="slide"/> (сдвиг в пикселях) или исчезает сразу.</summary>
    public void Dismiss(Native.POINT? slide, Action? done = null)
    {
        if (!IsOpen) return;
        IsOpen = false;
        _openSeq++;
        CancelReveal();
        _grips.Hide();

        // Клавиатуру отдаём окну, которое было активным до открытия (скрытое окно её бы забирало).
        if (Native.GetForegroundWindow() == Native.Handle(this) && _previousForeground != IntPtr.Zero)
            Native.SetForegroundWindow(_previousForeground);

        // Закрыли, пока окно ещё прозрачное (не успело проявиться): уезжать нечему — прячем сразу.
        if (_veiled) slide = null;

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
            Unveil();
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
        _grips.Hide();
        Moved?.Invoke(); // Moving: тень прячется на время выезда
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
        CancelReveal();
        Watch(null);
        _grips.Close();
        base.OnClosed(e);
    }

    // ───────────────────────────── перетаскивание ─────────────────────────────

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed) return;
        _dragging = true;
        _dragMoved = false;
        try { DragMove(); }
        finally
        {
            _dragging = false;
            if (_dragMoved)
            {
                _dragMoved = false;
                OnMoved(); // ручки и тень — на новое место
            }
        }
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
