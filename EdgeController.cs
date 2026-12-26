using System.Numerics;
using Microsoft.UI.Dispatching;

namespace MyBrowser.Next;

/// <summary>
/// Всплывающая панель и попап приложения: когда панель выезжает и прячется, что открывается по щелчку
/// и куда ставится попап (поведение — как EdgeController в WPF-версии).
/// </summary>
/// <summary>От какой панели открыт попап: откуда, на каком мониторе, прямоугольник панели на экране и её край.</summary>
public sealed record PopupAnchor(PopupSource Source, Native.Monitor Monitor, Native.RECT Rect, EdgeSide Side);

/// <summary>Кнопка «⋯» боковой панели: где она на экране, какие приложения за ней, какой у них вид и окно, где она стоит.</summary>
public sealed record MoreAnchor(Native.RECT Rect, IReadOnlyList<Site> Extras, TileLook Look, nint Hwnd);

/// <summary>Что под курсором, пока над панелью тащат файлы: приложение (задержка — открыть его) или «⋯».</summary>
public sealed record DragTarget(object Key, Action Open, Action<bool>? Highlight = null, TimeSpan? Delay = null);

public sealed class EdgeController : IDisposable
{
    private static readonly TimeSpan DragOpenDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan DragOpenAliveDelay = TimeSpan.FromMilliseconds(150);
    private static readonly TimeSpan FlyoutLeaveDelay = TimeSpan.FromMilliseconds(350);

    private static readonly TimeSpan LeaveDelay = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan SharedEdgeExtra = TimeSpan.FromMilliseconds(230);
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(2);
    /// <summary>Насколько попап выезжает при анимации (как в WPF-версии).</summary>
    private const double SlideDistance = 70;

    private readonly UiSettings _s;
    private IReadOnlyList<Site> _sites = [];
    /// <summary>
    /// Всплывающая панель: своя копия на каждом подходящем мониторе (окно не переезжает с монитора на монитор — у мониторов
    /// разный масштаб), открыта может быть только одна. <see cref="_panel"/> — «текущая»: открытая или та, что на мониторе с курсором.
    /// </summary>
    private readonly List<EdgePanelWindow> _panels = new();
    private volatile EdgePanelWindow[] _panelsView = [];
    private EdgePanelWindow _panel = null!;
    private readonly AppPopupWindow _popup = new();
    /// <summary>Окна других программ, открывшиеся поверх попапа.</summary>
    private readonly PopupGuests _guests;
    private readonly DispatcherQueueTimer _timer;
    private readonly Native.MouseWatcher _mouse;
    private readonly Action<string> _openInBrowser;
    private readonly Action _showBrowser;

    private List<Native.Monitor> _monitors = new();
    private DateTime _monitorsAt;
    private DateTime? _hoverSince, _leftSince;
    private PopupAnchor? _anchor;
    private readonly ExtraFlyout _extra = new();
    private PopupSource? _extraSource;
    private DateTime? _extraOutSince;
    private DragTarget? _dragTarget;
    private DateTime _dragSince;
    private bool _dragFired, _dragActive;
    /// <summary>Приложения в отдельных окнах (раскладка «Отдельным окном»).</summary>
    private readonly Dictionary<Site, SiteWindow> _windows = new();

    /// <summary>Боковая панель основного окна (null — окна не видно): её место для попапа и щелчков «мимо».</summary>
    public Func<PopupAnchor?>? SidebarAnchor { get; set; }
    /// <summary>«⋯» боковой панели (null — её нет или окна не видно).</summary>
    public Func<MoreAnchor?>? SidebarMore { get; set; }
    /// <summary>Что на боковой панели под курсором, пока над ней тащат файлы.</summary>
    public Func<Native.POINT, DragTarget?>? SidebarDragTarget { get; set; }

    public EdgeController(UiSettings settings, Action<string> openInBrowser, Action showBrowser)
    {
        _s = settings;
        _openInBrowser = openInBrowser;
        _showBrowser = showBrowser;

        _panel = NewPanel();
        // Панель — выше попапа, как при открытии: сначала под чужое окно встаёт попап, потом между ними панель.
        _guests = new PopupGuests(_popup.Hwnd, window =>
        {
            Native.PlaceUnder(_popup.Hwnd, window);
            _panel.PlaceUnder(window);
        }, () =>
        {
            Native.RaiseTopmost(_popup.Hwnd);
            _panel.BringToTop();
        });

        _extra.SiteClicked += site =>
        {
            var source = _extraSource;
            CloseFlyout();
            if (source != null) OpenFrom(site, source.Value);
        };
        // Добавили, убрали приложение или перенесли за «⋯»: панель перестраивается.
        // Как при смене настроек — на месте: открытая панель не пропадает (например, после «Дополнительное» из её же меню).
        Apps.Changed += () =>
        {
            CloseFlyout();
            Redraw(preview: false);
        };

        _popup.ApplySettings(settings);
        _popup.CloseClicked += () =>
        {
            if (_popup.Site is not { } site) return;
            var fromEdge = _anchor?.Source == PopupSource.Edge;
            HidePopup();
            // Закрыли крестиком — страница выгружается, если приложению не велено оставаться в памяти.
            if (!site.KeepAlive) site.Unload();
            // Всплывающая панель задвигается сразу, вместе с попапом (как в WPF-версии), а не ждёт ухода курсора.
            if (fromEdge && _panel.IsOpen && !_panel.MenuOpen)
            {
                CloseFlyout();
                _panel.Retract();
                _leftSince = null;
            }
        };
        _popup.ReloadClicked += () => _popup.Site?.View?.Reload();
        _popup.ExpandClicked += () =>
        {
            if (_popup.Site is not { } site) return;
            var url = site.View?.Source?.ToString() is { Length: > 0 } u && u != "about:blank" ? u : site.StartUrl;
            HidePopup();
            _panel.Retract();
            _openInBrowser(url);
            LeaveForBrowser(site);
        };
        _popup.LayoutChosen += layout =>
        {
            if (_popup.Site is not { } site) return;
            if (_anchor is not { } a) return;
            site.SetPlace(a.Source, new PopupPlace { Layout = layout });
            // «Отдельным окном»: попап прячется, приложение открывается в своём окне на панели задач.
            if (layout == PopupLayout.Fullscreen) OpenWindow(site, a);
            else PlacePopup(site, a);
        };
        _popup.PlaceChangedByUser += SavePlace;

        RefreshMonitors();
        // Подключили или отключили монитор, сменили разрешение, масштаб или панель задач: мониторы перечитываются сразу
        // (а не через 2 с) и ещё раз чуть позже — Windows сообщает о смене раньше, чем досчитывает рабочие области.
        _ = SystemWindow.Handle; // скрытое окно получает эти сообщения Windows — создаём его, если ещё нет
        SystemWindow.DisplayChanged += () =>
        {
            _monitorsAt = DateTime.MinValue;
            _ = Task.Delay(700).ContinueWith(_ => UiThread.Post(() => _monitorsAt = DateTime.MinValue));
        };
        _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
        _timer.Interval = TimeSpan.FromMilliseconds(30);
        _timer.Tick += (_, _) =>
        {
            _far = false;
            Tick();
            // Курсор далеко от края и ничего не открыто — опрос реже (100 мс, как в WPF-версии), у края — 30 мс.
            var every = TimeSpan.FromMilliseconds(_far ? 100 : 30);
            if (_timer.Interval != every) _timer.Interval = every;
        };
        DragTrace.Start();
        _timer.Start();

        // Окна сквозные для мыши везде, кроме самой панели и попапа: тень и прозрачные поля не мешают щёлкать по тому, что под ними.
        _mouse = new Native.MouseWatcher(p =>
        {
            foreach (var pn in _panelsView) pn.SetInteractive(pn.HitTest(p));
            _popup.SetInteractive(_popup.HitTest(p));
            _extra.SetInteractive(_extra.HitTest(p));
        }, OnGlobalClick);
    }

    /// <summary>Приложения открытого профиля; страницы приложений прежнего профиля закрываются.</summary>
    public void SetSites(IReadOnlyList<Site> sites)
    {
        HidePopup();
        foreach (var site in _windows.Keys.ToList()) CloseWindow(site);
        foreach (var old in _sites) old.Unload();
        _sites = sites;
        // Сменилось число иконок, а с ним и размер панели: прячем — у края она встанет заново, уже с новым размером.
        ReconfigurePanels();
        _sitesSetAt = Environment.TickCount64;
    }

    private long _sitesSetAt;

    /// <summary>
    /// Страницы приложений «загружать сразу» — в спрятанном попапе, когда открытая страница уже показана. Не раньше 1,5 с после
    /// <see cref="SetSites"/>: пока окно только создаётся, добавить страницу в спрятанный попап не удаётся (0x800F1000 в журнале).
    /// </summary>
    public async Task PreloadSitesAsync()
    {
        var sites = _sites;
        var preload = sites.Where(x => x.Preload && !x.IsAlive).ToList();
        if (preload.Count == 0) return;
        if (1500 - (Environment.TickCount64 - _sitesSetAt) is > 0 and var wait) await Task.Delay((int)wait);
        if (_sites != sites || App.IsExiting) return;
        foreach (var site in preload)
            try { _popup.Preload(site); } catch (Exception ex) { Journal.Log(ex); }
        OpenTrace.Step($"приложения «загружать сразу»: {preload.Count}");
    }

    /// <summary>
    /// Перетаскивание панели за ручку. Притягивание к центру края и к углам — на столько пикселей (при масштабе 100%);
    /// край меняется, только когда другой ближе к курсору хотя бы на SideHysteresis, чтобы у угла панель не дёргалась.
    /// </summary>
    private const double SnapDistance = 24, SideHysteresis = 30;
    private bool _moving;
    /// <summary>За какое место панели её взяли: доля длины от начала (сверху или слева).</summary>
    private double _grabAt;

    /// <summary>Панель работает: «всегда» или «когда браузер в трее» и ни одного окна браузера не видно (WPF: _isInTray).</summary>
    private bool Enabled => _s.EdgeMode switch
    {
        EdgeMode.Off => false,
        EdgeMode.OnlyInTray => MainWindow.AllHidden,
        _ => true,
    };

    /// <summary>Панели стоят у краёв: работают или показаны на пару секунд после смены настроек (предпросмотр — и в режиме «в трее»).</summary>
    private bool Shown => Enabled || _s.EdgeMode != EdgeMode.Off && DateTime.UtcNow < _previewUntil;

    private DateTime _previewUntil;
    /// <summary>Когда убрать задвинутую панель после выключения.</summary>
    private DateTime _hideAt;

    private EdgePanelWindow NewPanel()
    {
        var w = new EdgePanelWindow();
        w.Configure(_s, _sites);
        w.SiteClicked += site =>
        {
            if (EdgeAnchor() is { } a) Open(site, a);
        };
        w.OpenClicked += () =>
        {
            HidePopup();
            _panel.Retract();
            _showBrowser();
        };
        w.MoveStarted += BeginMove;
        w.MoveDragged += MoveTo;
        w.MoveEnded += EndMove;
        _panels.Add(w);
        _panelsView = _panels.ToArray();
        return w;
    }

    /// <summary>Панель на этом мониторе (null — её там нет: монитор не подходит или на нём что-то во весь экран).</summary>
    private EdgePanelWindow? PanelOn(Native.Monitor m) => _panels.FirstOrDefault(x => x.Monitor?.Handle == m.Handle);

    /// <summary>Ставит у края монитора свою панель, если её там ещё нет (берёт свободную или делает новую).</summary>
    private EdgePanelWindow EnsurePanel(Native.Monitor m)
    {
        if (PanelOn(m) is { } have)
        {
            if (have.Stale && !have.IsOpen) have.Configure(_s, _sites);
            return have;
        }
        var w = _panels.FirstOrDefault(x => x.Monitor == null && x != _swapTo) ?? NewPanel();
        // Пока панель была спрятана, её могли перетащить к другому краю (MoveTo перестраивает только видимые): со старой
        // раскладкой она вышла бы обрезанной и без иконок.
        if (w.Stale) w.Configure(_s, _sites);
        w.Park(m);
        return w;
    }

    /// <summary>Приложения или настройки изменились: все панели прячутся и перенастраиваются, потом встают у краёв заново.</summary>
    private void ReconfigurePanels()
    {
        _swapTo = null;
        foreach (var w in _panels)
        {
            if (w.IsVisible) w.HideNow();
            w.Configure(_s, _sites);
        }
        if (Shown) SyncPanels();
    }

    /// <summary>По панели на каждый подходящий монитор; лишние (монитор отключили, настройки сузили) прячутся.</summary>
    private void SyncPanels()
    {
        foreach (var w in _panels)
        {
            if (w.Monitor is not { } cur) continue;
            var fresh = _monitors.FirstOrDefault(x => x.Handle == cur.Handle);
            if (!Shown || fresh == null || !Eligible(fresh)) w.HideNow();
            else if (!w.IsOpen || fresh != cur) w.Park(fresh); // у монитора сменились размеры или масштаб — и открытая встаёт заново
        }
        if (!Shown) return;
        foreach (var m in _monitors.Where(Eligible))
            if (!Native.FullscreenOn(m)) EnsurePanel(m);
    }

    /// <summary>Панель перетащили к другому краю или месту — открытая страница настроек показывает новые значения.</summary>
    public event Action<EdgeSide, double>? PlacementChanged;

    /// <summary>
    /// Настройки панелей изменились (общий объект <c>_s</c> уже обновлён): панель и попап перенастраиваются.
    /// <paramref name="preview"/> — показать панель у края на пару секунд, чтобы было видно, что поменялось.
    /// </summary>
    public void ApplySettings(bool preview)
    {
        CloseFlyout();
        _popup.ApplySettings(_s);
        Redraw(preview);
    }

    /// <summary>Панели перерисовываются под нынешние настройки и приложения, не пропадая с экрана.</summary>
    private void Redraw(bool preview)
    {
        // Предпросмотр — до SyncPanels: в режиме «когда браузер в трее» панель видна и при открытом браузере.
        if (preview && _s.EdgeMode != EdgeMode.Off) _previewUntil = DateTime.UtcNow.AddSeconds(2.5);
        RefreshMonitors();
        if (!Shown)
        {
            // Выключили: открытая панель плавно задвигается (Tick), остальные перенастраиваются спрятанными.
            foreach (var w in _panels) if (!w.IsOpen) { if (w.IsVisible) w.HideNow(); w.Configure(_s, _sites); }
            return;
        }
        Native.Monitor Fresh(Native.Monitor x) => _monitors.FirstOrDefault(y => y.Handle == x.Handle) ?? x;

        // Какая панель будет открыта: для предпросмотра — у монитора с курсором (как в WPF-версии), иначе та, что уже открыта.
        Native.Monitor? open = null;
        if (preview)
        {
            var p = Native.Cursor();
            open = _monitors.FirstOrDefault(x => x.Bounds.Contains(p) && Eligible(x))
                   ?? (_panel.Monitor is { } cur && Eligible(cur) ? Fresh(cur) : null)
                   ?? _monitors.FirstOrDefault(m => m.IsPrimary && Eligible(m)) ?? _monitors.FirstOrDefault(Eligible);
        }
        else if (_panel.IsOpen && _panel.Monitor is { } cur) open = Fresh(cur);
        if (open != null && Native.FullscreenOn(open)) open = null;

        // Панели перерисовываются на месте, а не прячутся и выезжают заново (как в WPF-версии): открытая — через запасное окно,
        // которое сменяет её, когда уже нарисовано (как при переносе к другому краю), закрытые — невидимо на свой кадр.
        if (open != null && PanelOn(open) is { } shown && shown != _panel) _panel = shown;
        foreach (var w in _panels)
        {
            if (w == _swapTo || open != null && w == _panel && w.Monitor?.Handle == open.Handle) continue;
            if (w.Monitor is { } wm) _ = w.RelayoutHidden(_s, _sites, Fresh(wm), open: false);
            else w.Configure(_s, _sites);
        }
        if (open == null) return;
        if (_panel.Monitor?.Handle != open.Handle) _panel = EnsurePanel(open);
        SwapPanel(open);
    }

    private bool Eligible(Native.Monitor m) => _s.EdgeMonitors switch
    {
        EdgeMonitors.PrimaryOnly => m.IsPrimary,
        EdgeMonitors.AllExceptPrimary => !m.IsPrimary,
        _ => true,
    };

    private void RefreshMonitors()
    {
        _monitors = Native.Monitors();
        _monitorsAt = DateTime.UtcNow;
        SyncPanels();
        if (!_panel.IsVisible && _panels.FirstOrDefault(x => x.IsVisible) is { } any) _panel = any;
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        // Панель тащат за ручку: она открыта и стоит там, куда её ведут.
        if (_moving)
        {
            _hoverSince = _leftSince = null;
            return;
        }

        // Тащат файлы: над иконкой приложения — подсказка «Открыть в …», задержка открывает его попап.
        // Начатое перетаскивание идёт, пока зажата кнопка: открывшийся попап становится активным окном, и над панелью
        // курсор — обычный «бросить нельзя», по которому перетаскивание уже не узнать.
        // Картинку со страницы тащит сама программа — об этом известно точно, по курсору такой перенос не узнать.
        var dragging = Native.DragInProgress() || ((_dragActive || ImageDrag.Active) && Native.MouseButtonDown());
        _dragActive = dragging;
        if (dragging)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            DragTick(now, Native.Cursor());
            DragTrace.Tick(sw.ElapsedMilliseconds);
        }
        else if (_dragTarget != null) EndDrag();
        FlyoutTick(now, Native.Cursor(), dragging);
        if (!Shown)
        {
            // Выключили или окно браузера вышло из трея («когда браузер в трее»): попап с панели закрывается, панели убираются.
            if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) HidePopup();
            // Открытая панель сначала плавно задвигается, потом окно убирается совсем (как в WPF-версии).
            foreach (var w in _panels)
            {
                if (w.IsOpen) { w.Retract(); _hideAt = now + TimeSpan.FromMilliseconds(_s.AnimationMs + 200); }
                else if (w.IsVisible && now >= _hideAt) w.HideNow();
            }
            return;
        }
        if (now - _monitorsAt >= RefreshEvery) RefreshMonitors();

        // Пока открыт попап с этой панели, панель остаётся открытой рядом с ним.
        if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) { _hoverSince = _leftSince = null; return; }

        var p = Native.Cursor();
        if (_panel.IsOpen)
        {
            var scale = _panel.Monitor?.Scale ?? 1;
            if (_panel.ScreenRect.Inflate((int)(10 * scale)).Contains(p) || _panel.MenuOpen || (_extraSource == PopupSource.Edge && _extra.HitTest(p)) || now < _previewUntil)
                _leftSince = null;
            else if ((_leftSince ??= now) <= now - LeaveDelay)
            {
                CloseFlyout();
                _panel.Retract();
                _leftSince = null;
            }
            return;
        }

        // На каждом подходящем мониторе у края своя закрытая панель; «текущая» — на том, где курсор.
        var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(p));
        if (m == null || !Eligible(m)) return;
        var target = m;

        // Игра, видео или презентация во весь экран: панели на этом мониторе нет совсем, пока окно не уйдёт.
        if (Native.FullscreenOn(target))
        {
            if (PanelOn(target) is { } hidden) hidden.HideNow();
            _hoverSince = null;
            return;
        }
        var here = EnsurePanel(target);
        if (here != _panel)
        {
            _panel = here;
            _hoverSince = null;
        }

        var host = _panel.Monitor;
        if (host == null || m?.Handle != host.Handle || (Native.MouseButtonDown() && !dragging) || !InTriggerZone(host, p))
        {
            _hoverSince = null;
            _far = !dragging && _extraSource == null && host != null && FarFromEdge(host, p);
            return;
        }

        // Если за краем другой монитор, курсор пересекает край по пути туда: ждём, пока он задержится.
        var hover = TimeSpan.FromMilliseconds(Math.Clamp(_s.HoverDelayMs, 0, 1000));
        var delay = AtScreenEdge(host, p) && HasNeighbour(host, p) ? hover + SharedEdgeExtra : hover;
        if ((_hoverSince ??= now) > now - delay) return;
        _hoverSince = null;
        _panel.Expand();
    }

    /// <summary>Курсор на 150 px (при 100 %) дальше зоны срабатывания — можно опрашивать реже.</summary>
    private bool _far;
    private bool FarFromEdge(Native.Monitor m, Native.POINT p)
    {
        var reach = (Math.Clamp(_s.TriggerDistance, 0, 400) + 150) * m.Scale;
        return _s.EdgeSide switch
        {
            EdgeSide.Left => p.X - m.Bounds.Left > reach,
            EdgeSide.Right => m.Bounds.Right - 1 - p.X > reach,
            EdgeSide.Top => p.Y - m.Bounds.Top > reach,
            _ => m.Bounds.Bottom - 1 - p.Y > reach,
        };
    }

    private bool InTriggerZone(Native.Monitor m, Native.POINT p)
    {
        var r = _panel.ScreenRect;
        var reach = (int)Math.Round(Math.Clamp(_s.TriggerDistance, 0, 400) * m.Scale);
        return _s.EdgeSide switch
        {
            EdgeSide.Left => p.Y >= r.Top && p.Y < r.Bottom && p.X - m.Bounds.Left <= reach,
            EdgeSide.Right => p.Y >= r.Top && p.Y < r.Bottom && m.Bounds.Right - 1 - p.X <= reach,
            EdgeSide.Top => p.X >= r.Left && p.X < r.Right && p.Y - m.Bounds.Top <= reach,
            _ => p.X >= r.Left && p.X < r.Right && m.Bounds.Bottom - 1 - p.Y <= reach,
        };
    }

    private bool AtScreenEdge(Native.Monitor m, Native.POINT p) => _s.EdgeSide switch
    {
        EdgeSide.Left => p.X <= m.Bounds.Left,
        EdgeSide.Right => p.X >= m.Bounds.Right - 1,
        EdgeSide.Top => p.Y <= m.Bounds.Top,
        _ => p.Y >= m.Bounds.Bottom - 1,
    };

    private bool HasNeighbour(Native.Monitor m, Native.POINT p)
    {
        var probe = _s.EdgeSide switch
        {
            EdgeSide.Left => new Native.POINT { X = m.Bounds.Left - 1, Y = p.Y },
            EdgeSide.Right => new Native.POINT { X = m.Bounds.Right, Y = p.Y },
            EdgeSide.Top => new Native.POINT { X = p.X, Y = m.Bounds.Top - 1 },
            _ => new Native.POINT { X = p.X, Y = m.Bounds.Bottom },
        };
        return _monitors.Any(x => x.Handle != m.Handle && x.Bounds.Contains(probe));
    }

    // ───────────────────────────── попап приложения ─────────────────────────────

    private PopupAnchor? EdgeAnchor() =>
        _panel.Monitor is { } m ? new PopupAnchor(PopupSource.Edge, m, _panel.ScreenRect, _s.EdgeSide) : null;

    /// <summary>Щелчок по приложению на боковой панели основного окна.</summary>
    public void OpenFromSidebar(Site site)
    {
        if (SidebarAnchor?.Invoke() is { } a) Open(site, a);
    }

    /// <summary>
    /// Открыть приложение откуда угодно (по уведомлению): с боковой панели, если окно браузера на экране,
    /// иначе со всплывающей панели, а если она выключена — в самом браузере.
    /// </summary>
    public void OpenAnywhere(Site site, bool browserOnScreen)
    {
        if (browserOnScreen && SidebarAnchor?.Invoke() is { } side)
        {
            Open(site, side);
            return;
        }
        if (Enabled)
        {
            RefreshMonitors();
            var p = Native.Cursor();
            var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(p) && Eligible(x)) ?? _monitors.FirstOrDefault(Eligible);
            if (m != null)
            {
                _panel = EnsurePanel(m);
                _panel.Expand();
                Open(site, EdgeAnchor()!);
                return;
            }
        }
        _openInBrowser(site.StartUrl);
    }

    /// <summary>Щелчок по приложению: открыть его; если оно уже открыто с этой же панели — спрятать попап.</summary>
    private void Open(Site site, PopupAnchor anchor)
    {
        if (site.PlaceFor(anchor.Source)?.Layout == PopupLayout.Fullscreen)
        {
            OpenWindow(site, anchor);
            return;
        }
        if (_popup.Site == site && _anchor?.Source == anchor.Source)
        {
            HidePopup();
            return;
        }
        // Открыли с другой панели — всплывающая панель прячется.
        if (anchor.Source == PopupSource.Sidebar && _panel.IsOpen) _panel.Retract();
        _anchor = anchor;
        // Приложение было открыто отдельным окном — страница возвращается в попап.
        CloseWindow(site);
        // У каждого приложения своё место: при переключении попап переезжает на место нового приложения.
        PlacePopup(site, anchor);
        _popup.Animated = _s.PopupAnimation;
        if (!_popup.IsOpen) _guests.Start();
        _popup.Show(site, SlideVector(anchor, +1, site));
        FileDropHint.Raise();
        if (anchor.Source == PopupSource.Edge)
        {
            _panel.BringToTop();
            _panel.ExcludeShadow(_popup.PopupRect, AppPopupWindow.Radius);
        }
    }

    // ───────────────────────────── список «⋯» ─────────────────────────────

    /// <summary>Кнопка «⋯» той панели, с которой открыт список, на экране (null — её уже нет).</summary>
    private Native.RECT? FlyoutAnchor() => _extraSource == PopupSource.Edge
        ? (_panel.IsOpen ? _panel.MoreRect : null)
        : SidebarMore?.Invoke()?.Rect;

    /// <summary>Список открывается, когда курсор над кнопкой «⋯», и закрывается, когда ушёл и с кнопки, и со списка.</summary>
    private void FlyoutTick(DateTime now, Native.POINT p, bool dragging)
    {
        if (_extra.IsOpen)
        {
            if (FlyoutAnchor() is not { } anchor) { CloseFlyout(); return; }
            var scale = _panel.Monitor?.Scale ?? 1;
            var over = AppMenu.IsOpen || anchor.Inflate(2).Contains(p) || _extra.CardRect.Inflate((int)(4 * scale)).Contains(p);
            if (over) _extraOutSince = null;
            else if ((_extraOutSince ??= now) < now - FlyoutLeaveDelay) CloseFlyout();
            return;
        }
        if (dragging) return; // при перетаскивании файлов список открывает DragTick (по задержке)
        if (_panel.MoreAt(p)) OpenFlyout(PopupSource.Edge);
        else if (SidebarMore?.Invoke() is { } sm && sm.Rect.Contains(p) && Native.BelongsTo(Native.RootWindowAt(p), sm.Hwnd))
            OpenFlyout(PopupSource.Sidebar);
    }

    /// <summary>Открыть список «⋯» (файлы тащат над кнопкой боковой панели и задержались).</summary>
    public void OpenExtraFlyout(PopupSource source) => OpenFlyout(source);

    private void OpenFlyout(PopupSource source)
    {
        if (_extra.IsOpen && _extraSource == source) return;
        if (source == PopupSource.Edge)
        {
            if (_panel.Monitor is not { } m || _panel.Extras.Count == 0 || _panel.MoreRect is not { } r) return;
            _extra.Open(_panel.Extras, _panel.TileStyle, _panel.Scale, m, r, _s.EdgeSide, _panel.FlyoutRadius);
        }
        else
        {
            if (SidebarMore?.Invoke() is not { } sm || Native.MonitorOf(sm.Hwnd) is not { } m || sm.Extras.Count == 0) return;
            _extra.Open(sm.Extras, sm.Look, 1, m, sm.Rect, EdgeSide.Left, Math.Min(_s.PanelRadius, sm.Look.Tile / 2 + 4));
        }
        _extraSource = source;
        _extraOutSince = null;
    }

    private void CloseFlyout()
    {
        if (!_extra.IsOpen) return;
        _extra.Dismiss();
        _extraSource = null;
    }

    // ───────────────────────────── файлы над панелями ─────────────────────────────

    private void DragTick(DateTime now, Native.POINT p)
    {
        DragTarget? target = null;
        if (_panel.SiteAt(p) is { } site)
            target = SiteTarget(site, PopupSource.Edge, on => _panel.HighlightSite(on ? site : null));
        else if (_panel.MoreAt(p))
            target = new DragTarget("edge-more", () => OpenFlyout(PopupSource.Edge), on => _panel.HighlightMore(on));
        if (target == null && _extra.TileAt(p) is { } tile && _extraSource is { } source)
            target = SiteTarget(tile.Site, source, tile.Highlight);
        target ??= SidebarDragTarget?.Invoke(p);

        if (target?.Key is Site hinted) FileDropHint.Show(hinted.Name);
        else FileDropHint.Hide();

        if (!Equals(target?.Key, _dragTarget?.Key))
        {
            _dragTarget?.Highlight?.Invoke(false);
            _dragTarget = target;
            _dragSince = now;
            _dragFired = false;
            target?.Highlight?.Invoke(true);
            return;
        }
        if (target != null && !_dragFired && now - _dragSince >= (target.Delay ?? DragOpenDelay))
        {
            _dragFired = true;
            target.Open();
        }
    }

    /// <summary>Иконка приложения под тащимыми файлами: задержка — открыть его (страница сама примет файлы).</summary>
    public DragTarget SiteTarget(Site site, PopupSource source, Action<bool> highlight) =>
        new(site, () => OpenFrom(site, source, fromDrag: true), highlight, site.IsAlive ? DragOpenAliveDelay : DragOpenDelay);

    private void EndDrag()
    {
        _dragTarget?.Highlight?.Invoke(false);
        _dragTarget = null;
        _dragFired = false;
        FileDropHint.Hide();
    }

    /// <summary>Открыть приложение с панели <paramref name="source"/> (если открыто с неё же — при перетаскивании ничего не делаем).</summary>
    private void OpenFrom(Site site, PopupSource source, bool fromDrag = false)
    {
        var anchor = source == PopupSource.Edge ? EdgeAnchor() : SidebarAnchor?.Invoke();
        if (anchor == null) return;
        if (fromDrag)
        {
            CloseFlyout();
            // Картинку тащат из этого же приложения: на себя оно её не примет, а переставлять его страницу посреди переноса нельзя.
            if (site.View != null && ReferenceEquals(site.View, PageView.DragSource)) return;
            if ((_popup.Site == site && _anchor?.Source == source) || _windows.ContainsKey(site)) return;
        }
        Open(site, anchor);
    }

    /// <summary>С какой панели открыт попап приложения; null — приложение не в попапе.</summary>
    /// <remarks>Отдельное окно — с той панели, с которой его открыли (ссылки из него идут по её настройке).</remarks>
    public PopupSource? SourceOf(Site site) =>
        _windows.TryGetValue(site, out var w) ? w.Source : _popup.IsOpen && _popup.Site == site ? _anchor?.Source : null;

    /// <summary>Окно открытого попапа (0 — закрыт).</summary>
    public nint OpenPopup => _popup.IsOpen ? _popup.Hwnd : 0;

    /// <summary>Попап приложения закрывается (например, ссылка открылась во внешнем браузере — попап не должен его заслонять).</summary>
    public void ClosePopup() => HidePopup();

    /// <summary>Закрывает попап и список «⋯», если они открыты с этой панели (окно браузера свернули — с боковой).</summary>
    public void ClosePopupFrom(PopupSource source)
    {
        if (_popup.IsOpen && _anchor?.Source == source) HidePopup();
        if (_extraSource == source) CloseFlyout();
    }

    /// <summary>Приложение удаляют или выгружают из памяти: попап и окно, где оно открыто, закрываются.</summary>
    public void Release(Site site)
    {
        CloseWindow(site);
        if (_popup.Site == site) HidePopup();
    }

    /// <summary>Загрузить страницу приложения в память заранее, не показывая её.</summary>
    public void Preload(Site site)
    {
        if (!site.IsAlive) _popup.Preload(site);
    }

    // ───────────────────────────── перетаскивание панели за ручку ─────────────────────────────

    private void BeginMove()
    {
        if (_panel.Monitor == null) return;
        if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) HidePopup();
        _moving = true;
        var r = _panel.ScreenRect;
        var p = Native.Cursor();
        var vertical = _s.EdgeSide is EdgeSide.Left or EdgeSide.Right;
        var length = vertical ? r.Height : r.Width;
        var along = vertical ? p.Y - r.Top : p.X - r.Left;
        _grabAt = length > 0 ? Math.Clamp(along / (double)length, 0, 1) : 0.5;
    }

    /// <summary>
    /// Панель идёт за курсором по своему монитору: прижимается к ближайшему к курсору краю, а вдоль края место, за
    /// которое её взяли, остаётся под курсором. Рядом с центром края и с углами — притягивается к ним.
    /// </summary>
    private void MoveTo(Native.POINT cursor)
    {
        if (!_moving || _panel.Monitor is not { } m) return;
        var b = m.Bounds;
        var p = new Native.POINT
        {
            X = Math.Clamp(cursor.X, b.Left, b.Right - 1),
            Y = Math.Clamp(cursor.Y, b.Top, b.Bottom - 1),
        };

        double Distance(EdgeSide side) => side switch
        {
            EdgeSide.Left => p.X - b.Left,
            EdgeSide.Right => b.Right - 1 - p.X,
            EdgeSide.Top => p.Y - b.Top,
            _ => b.Bottom - 1 - p.Y,
        };
        var current = _s.EdgeSide;
        var nearest = new[] { EdgeSide.Top, EdgeSide.Bottom, EdgeSide.Left, EdgeSide.Right }.MinBy(Distance);
        var side = Distance(nearest) + SideHysteresis * m.Scale < Distance(current) ? nearest : current;

        var vertical = side is EdgeSide.Left or EdgeSide.Right;
        var length = _panel.LengthPx(m);
        var (start, room) = vertical ? (m.Work.Top, m.Work.Height - length) : (m.Work.Left, m.Work.Width - length);
        room = Math.Max(0, room);
        var at = (vertical ? p.Y : p.X) - _grabAt * length - start;

        var snap = SnapDistance * m.Scale;
        if (Math.Abs(at - room / 2.0) <= snap) at = room / 2.0;
        else if (at <= snap) at = 0;
        else if (room - at <= snap) at = room;
        at = Math.Clamp(at, 0, room);
        var offset = room > 0 ? Math.Round(at / room * 2 - 1, 3) : 0;

        if (side == _s.EdgeSide && Math.Abs(offset - _s.EdgeOffset) < 0.0005) return;
        var sideChanged = side != _s.EdgeSide;
        _s.EdgeSide = side;
        _s.EdgeOffset = offset;
        Native.Monitor Fresh(Native.Monitor x) => _monitors.FirstOrDefault(y => y.Handle == x.Handle) ?? x;

        if (sideChanged)
        {
            // Другой край — другая раскладка и другой размер окна. Видимое окно не перестраивается: новый вид готовится
            // в запасном окне невидимо, и оно сменяет прежнее, когда уже нарисовано.
            SwapPanel(m);
            // Закрытые панели других мониторов (язычки) перестраиваются так же невидимо — на долю секунды пропадают.
            foreach (var w in _panels)
                if (w != _panel && w != _swapTo && w.Monitor is { } wm && !w.IsOpen)
                    _ = w.RelayoutHidden(_s, _sites, Fresh(wm), open: false);
            return;
        }
        // Тот же край: окна только передвигаются. Если новый край ещё готовится — двигается он.
        if (_swapTo is { } pending) pending.MoveAlong(m);
        else _panel.MoveAlong(m);
        foreach (var w in _panels)
            if (w != _panel && w != _swapTo && w.Monitor is { } wm && !w.IsOpen) w.MoveAlong(Fresh(wm));
    }

    /// <summary>Запасное окно, в котором готовится панель у нового края (пока не показано).</summary>
    private EdgePanelWindow? _swapTo;

    private async void SwapPanel(Native.Monitor m)
    {
        var old = _panel;
        var next = _swapTo ??= _panels.FirstOrDefault(x => x.Monitor == null && x != old) ?? NewPanel();
        try
        {
            if (!await next.RelayoutHidden(_s, _sites, m, open: true) || _swapTo != next) return;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return;
        }
        // Новое окно уже на экране — прежнее прячется (сначала показ, потом скрытие: без пустого кадра).
        _swapTo = null;
        if (_panel == old) _panel = next;
        old.HideNow();
    }

    private void EndMove()
    {
        if (!_moving) return;
        _moving = false;
        _leftSince = _hoverSince = null;
        PlacementChanged?.Invoke(_s.EdgeSide, _s.EdgeOffset);
        Session.SaveSoon(); // край и сдвиг — в настройках интерфейса (config.json)
    }

    // ───────────────────────────── отдельное окно приложения ─────────────────────────────

    private void OpenWindow(Site site, PopupAnchor anchor)
    {
        if (_popup.Site == site) HidePopup();
        // Окно уже закрыто (о закрытии почему-то не сообщили) — забываем его, откроется новое.
        if (_windows.TryGetValue(site, out var stale) && stale.IsClosed) _windows.Remove(site);
        if (!_windows.TryGetValue(site, out var w))
        {
            w = new SiteWindow(site);
            w.LayoutRequested += OnWindowLayout;
            w.ExpandRequested += window =>
            {
                var url = window.Site.View?.Source?.ToString() is { Length: > 0 } u && u != "about:blank" ? u : window.Site.StartUrl;
                var site = window.Site;
                CloseWindow(site);
                _openInBrowser(url);
                LeaveForBrowser(site);
            };
            w.ClosedByUser += window =>
            {
                // Крестик: страница выгружается, если приложению не велено оставаться в памяти.
                var closed = window.Site;
                if (_windows.TryGetValue(closed, out var cur) && cur == window) _windows.Remove(closed);
                else return; // это окно уже заменено другим
                closed.IsInPopup = false;
                if (closed.KeepAlive) _popup.Keep(closed);
                else closed.Unload();
            };
            _windows[site] = w;
        }
        w.Source = anchor.Source;
        site.IsInPopup = true;
        if (_panel.IsOpen) _panel.Retract();
        w.ShowOn(anchor.Monitor);
        // Страница — в окно, когда оно уже показано: в ещё не загруженное окно WebView2 не добавляется (0x800F1000),
        // и первое нажатие раньше ничего не открывало.
        w.Adopt();
    }

    /// <summary>
    /// Приложение открыли в браузере: страница продолжается во вкладке, а своя копия выгружается — иначе две живые страницы
    /// (двойные звуки и уведомления). Остаётся только у приложения «держать в памяти постоянно» (ради его уведомлений).
    /// </summary>
    private void LeaveForBrowser(Site site)
    {
        if (site.KeepAlive) { _popup.Keep(site); return; }
        // После того как попап уехал (его анимация — доли секунды): иначе страница пропадёт из него на глазах.
        _ = Task.Delay(400).ContinueWith(_ => UiThread.Post(() =>
        {
            if (_popup.Site == site || _windows.ContainsKey(site)) return; // успели открыть снова
            _popup.Release(site);
            site.Unload();
        }));
    }

    /// <summary>Закрывает отдельное окно приложения, забрав из него страницу (она возвращается в попап или уходит в браузер).</summary>
    private void CloseWindow(Site site)
    {
        if (!_windows.Remove(site, out var w)) return;
        w.ReleaseAndClose();
        site.IsInPopup = false;
    }

    /// <summary>В окне выбрали другую раскладку: окно закрывается, приложение открывается попапом с панели, откуда оно было.</summary>
    private void OnWindowLayout(SiteWindow window, PopupLayout layout)
    {
        if (layout == PopupLayout.Fullscreen) return;
        var site = window.Site;
        var source = window.Source;
        site.SetPlace(source, new PopupPlace { Layout = layout });
        var monitor = Native.MonitorOf(window.Hwnd);
        CloseWindow(site);

        var anchor = source == PopupSource.Sidebar ? SidebarAnchor?.Invoke() : null;
        if (anchor == null && Enabled)
        {
            if (_panel.Monitor == null || !_panel.IsVisible)
            {
                RefreshMonitors();
                var target = (monitor != null ? _monitors.FirstOrDefault(x => x.Handle == monitor.Handle && Eligible(x)) : null)
                             ?? _monitors.FirstOrDefault(Eligible);
                if (target != null) _panel = EnsurePanel(target);
            }
            anchor = EdgeAnchor();
            // Открываем со всплывающей панели — с той же раскладкой, что выбрали.
            if (anchor != null && anchor.Source != source && site.PlaceFor(anchor.Source)?.Layout is null or PopupLayout.Fullscreen)
                site.SetPlace(anchor.Source, new PopupPlace { Layout = layout });
            if (anchor != null && !_panel.IsOpen) _panel.Expand();
        }
        if (anchor == null) { _openInBrowser(site.StartUrl); return; }
        Open(site, anchor);
    }

    private void HidePopup()
    {
        if (!_popup.IsOpen) return;
        _popup.Animated = _s.PopupAnimation;
        if (_guests.Stop()) _panel.BringToTop();
        _popup.HidePopup(_anchor is { } a ? SlideVector(a, +1) * 0.5f : Vector3.Zero);
        _panel.ExcludeShadow(null, 0);
    }

    /// <summary>Откуда попап выезжает и куда уезжает — со стороны панели.</summary>
    private Vector3 SlideVector(PopupAnchor anchor, int sign, Site? site = null)
    {
        var d = (float)(SlideDistance * sign);
        return _s.PopupSlide switch
        {
            PopupSlide.FromLeft => new Vector3(-d, 0, 0),
            PopupSlide.FromRight => new Vector3(d, 0, 0),
            PopupSlide.FromTop => new Vector3(0, -d, 0),
            PopupSlide.FromBottom => new Vector3(0, d, 0),
            // «Авто»: со стороны панели, с которой открыли (при любой раскладке).
            _ => anchor.Side switch
            {
                EdgeSide.Left => new Vector3(-d, 0, 0),
                EdgeSide.Right => new Vector3(d, 0, 0),
                EdgeSide.Top => new Vector3(0, -d, 0),
                _ => new Vector3(0, d, 0),
            },
        };
    }

    /// <summary>Ставит попап: на запомненное (для этой панели) место или по раскладке, относительно панели.</summary>
    private void PlacePopup(Site site, PopupAnchor anchor)
    {
        var m = anchor.Monitor;
        var saved = site.PlaceFor(anchor.Source);
        var layout = saved?.Layout ?? PopupLayout.CenterCompact;
        if (layout == PopupLayout.Fullscreen) layout = PopupLayout.CenterCompact; // отдельное окно — этап 9 плана
        _popup.CurrentLayout = layout;
        var work = m.Work;

        Native.RECT rect;
        if (saved is { RelX: { } rx, RelY: { } ry, RelW: { } rw, RelH: { } rh } && rw > 0 && rh > 0)
        {
            int w = Math.Max((int)(AppPopupWindow.MinW * m.Scale), (int)Math.Round(rw * work.Width));
            int h = Math.Max((int)(AppPopupWindow.MinH * m.Scale), (int)Math.Round(rh * work.Height));
            int x = work.Left + (int)Math.Round(rx * work.Width), y = work.Top + (int)Math.Round(ry * work.Height);
            rect = new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        }
        else rect = LayoutRect(m, layout, anchor.Rect, anchor.Side);
        _popup.Place(ClampTo(work, rect), m.Scale);
        if (_popup.IsOpen && anchor.Source == PopupSource.Edge) _panel.ExcludeShadow(_popup.PopupRect, AppPopupWindow.Radius);
    }

    /// <summary>
    /// Попап целиком в рабочей области монитора: место, запомненное на другом мониторе или утащенное частично
    /// за край, при открытии возвращается на экран (как в WPF-версии).
    /// </summary>
    private static Native.RECT ClampTo(Native.RECT work, Native.RECT r)
    {
        int w = Math.Min(r.Width, work.Width), h = Math.Min(r.Height, work.Height);
        int x = Math.Clamp(r.Left, work.Left, work.Right - w), y = Math.Clamp(r.Top, work.Top, work.Bottom - h);
        return new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
    }

    /// <summary>Размер и место попапа для раскладки — как в WPF-версии.</summary>
    private static Native.RECT LayoutRect(Native.Monitor m, PopupLayout layout, Native.RECT panel, EdgeSide side)
    {
        var vertical = side is EdgeSide.Left or EdgeSide.Right;
        var k = m.Scale;
        var work = m.Work;
        var gap = (int)Math.Round(10 * k);
        static int Clamp(int v, int min, int max) => max < min ? min : Math.Clamp(v, min, max);
        Native.RECT R(int x, int y, int w, int h) => new() { Left = x, Top = y, Right = x + w, Bottom = y + h };

        if (layout == PopupLayout.CenterCompact)
        {
            int w = (int)Math.Round((vertical ? 460 : 520) * k);
            int h = (int)Math.Round(Math.Min((vertical ? 900 : 760) * k, work.Height * (vertical ? 0.86 : 0.72)));
            int cy = Clamp(panel.Top + panel.Height / 2 - h / 2, work.Top + gap, work.Bottom - h - gap);
            int cx = Clamp(panel.Left + panel.Width / 2 - w / 2, work.Left + gap, work.Right - w - gap);
            return side switch
            {
                EdgeSide.Left => R(panel.Right + gap, cy, w, h),
                EdgeSide.Right => R(panel.Left - gap - w, cy, w, h),
                EdgeSide.Top => R(cx, panel.Bottom + gap, w, h),
                _ => R(cx, panel.Top - gap - h, w, h),
            };
        }

        if (layout is PopupLayout.WideCenter or PopupLayout.TallCenter)
        {
            double sw = work.Width, sh = work.Height, cw, ch;
            if (layout == PopupLayout.WideCenter)
            {
                ch = sh * 0.8;
                cw = Math.Min(sw * 0.7, Math.Max(ch * 1.45, sw * 0.5));
            }
            else
            {
                ch = sh * 0.9;
                cw = Math.Min(ch * 0.62, sw * 0.45);
            }
            int w = (int)cw, h = (int)ch;
            return R(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h);
        }

        // Широкий «от начала края» — всё место от панели до противоположного края экрана.
        if (!vertical)
        {
            var depth = side == EdgeSide.Top ? work.Bottom - panel.Bottom : panel.Top - work.Top;
            int w = (int)(work.Width * 0.65), h = depth - 2 * gap;
            return R(work.Left + gap, side == EdgeSide.Top ? panel.Bottom + gap : panel.Top - gap - h, w, h);
        }
        else
        {
            var depth = side == EdgeSide.Left ? work.Right - panel.Right : panel.Left - work.Left;
            int w = (int)((depth - 2 * gap) * 0.75), h = work.Height - 2 * gap;
            return R(side == EdgeSide.Left ? panel.Right + gap : panel.Left - gap - w, work.Top + gap, w, h);
        }
    }

    /// <summary>Попап передвинули или изменили размер: место запоминается долями рабочей области монитора.</summary>
    private void SavePlace()
    {
        if (_popup.Site is not { } site || _anchor is not { } anchor) return;
        var r = _popup.PopupRect;
        var center = new Native.POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 };
        var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(center)) ?? anchor.Monitor;
        if (m == null || m.Work.Width <= 0 || m.Work.Height <= 0) return;
        site.SetPlace(anchor.Source, new PopupPlace
        {
            Layout = _popup.CurrentLayout,
            Width = r.Width / m.Scale,
            Height = r.Height / m.Scale,
            X = r.Left,
            Y = r.Top,
            RelX = (r.Left - m.Work.Left) / (double)m.Work.Width,
            RelY = (r.Top - m.Work.Top) / (double)m.Work.Height,
            RelW = r.Width / (double)m.Work.Width,
            RelH = r.Height / (double)m.Work.Height,
        });
        if (anchor.Source == PopupSource.Edge) _panel.ExcludeShadow(_popup.PopupRect, AppPopupWindow.Radius);
    }

    /// <summary>Щелчок где угодно на экране: за пределами попапа и панели — попап прячется.</summary>
    private void OnGlobalClick(Native.POINT p)
    {
        // Меню приложения (правой кнопкой по иконке на любой панели) — его пункт не закрывает открытый попап.
        if (!_popup.IsOpen || _popup.MenuOpen || AppMenu.IsOpen || PageMenu.IsOpen) return;
        // Из попапа открыт системный диалог («Сохранить как»): он ждёт ответа, попап остаётся под ним.
        if (!Native.IsWindowEnabled(_popup.Hwnd)) return;
        if (_popup.HitTest(p)) return;
        if (_panel.IsVisible && _panel.ScreenRect.Contains(p)) return;
        if (_extra.HitTest(p)) return;
        // Щелчок по боковой панели браузера — тоже не «мимо»: там переключают приложения.
        if (SidebarAnchor?.Invoke() is { } side && side.Rect.Contains(p)) return;
        var root = Native.RootWindowAt(p);
        // Окна самого попапа (меню, подсказки, диалоги страницы) и окна движка страниц — не «снаружи».
        if (Native.BelongsTo(root, _popup.Hwnd)) return;
        if (Native.ProcessName(root) == "msedgewebview2") return;
        if (_guests.Contains(root)) return;
        // Попап и всплывающая панель закрываются одновременно: панель не ждёт, пока доиграет анимация попапа.
        var fromEdge = _anchor?.Source == PopupSource.Edge;
        HidePopup();
        if (fromEdge && _panel.IsOpen && !_panel.MenuOpen)
        {
            CloseFlyout();
            _panel.Retract();
            _leftSince = null;
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        _mouse.Dispose();
        _guests.Dispose();
        FileDropHint.Close();
        try { _extra.Shutdown(); } catch (Exception ex) { Journal.Log(ex); }
        foreach (var w in _windows.Values.ToList())
            try { w.Shutdown(); } catch (Exception ex) { Journal.Log(ex); }
        _windows.Clear();
        try { _popup.Shutdown(); } catch (Exception ex) { Journal.Log(ex); }
        foreach (var w in _panels)
            try { w.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }
}
