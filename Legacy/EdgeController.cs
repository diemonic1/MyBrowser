using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Панель, от которой открыт попап приложения: монитор, прямоугольник панели в пикселях и край, к которому она прижата.
/// Для всплывающей панели — край экрана, для боковой панели браузера — левый край окна.
/// </summary>
public sealed record PopupAnchor(PopupSource Source, Native.Monitor Monitor, Native.RECT Rect, EdgeSide Side);

/// <summary>
/// Следит за курсором и открывает всплывающую панель у края экрана; по щелчку на приложении (на всплывающей
/// или на боковой панели) открывает попап приложения, а в раскладке «Отдельным окном» — окно приложения (AppWindow).
/// Страница приложения не создаётся заново: её WebView2 переносится между браузером, попапом и окном.
/// Размер, место и раскладка попапа запоминаются отдельно для каждой панели (PinnedSite.Popup / SidebarPopup).
/// </summary>
public sealed class EdgeController
{
    /// <summary>
    /// Куда можно «занести» перетаскиваемые файлы: иконка приложения или «⋯» на панели. Задержались над ней — Open
    /// (открыть приложение или список); Highlight — подсветить, пока над ней.
    /// </summary>
    public sealed record DragTarget(object Key, Action Open, Action<bool>? Highlight = null, TimeSpan? Delay = null);

    /// <summary>Сколько держать файлы над иконкой, чтобы открылось приложение.</summary>
    private static readonly TimeSpan DragOpenDelay = TimeSpan.FromSeconds(1);

    /// <summary>То же для приложения на всплывающей панели, которое уже загружено в память: оно откроется сразу.</summary>
    private static readonly TimeSpan DragOpenAliveDelay = TimeSpan.FromMilliseconds(150);

    /// <summary>Край экрана общий с соседним монитором: курсор часто просто проходит мимо — ждём дольше.</summary>
    private static readonly TimeSpan SharedEdgeExtra = TimeSpan.FromMilliseconds(230);
    private static readonly TimeSpan LeaveDelay = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan PreviewTime = TimeSpan.FromSeconds(2.5);

    private readonly EdgePanel _panel;
    private readonly ServicePopup _popup;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Normal) { Interval = FastTick };

    /// <summary>
    /// Опрос курсора: часто — когда панель открыта, курсор у края или что-то тащат; редко — когда всплывающая панель
    /// выключена или курсор далеко от места, где она выезжает (программа не будит процессор зря).
    /// </summary>
    private static readonly TimeSpan FastTick = TimeSpan.FromMilliseconds(30), SlowTick = TimeSpan.FromMilliseconds(100);

    /// <summary>На каком расстоянии от зоны у края (в единицах WPF) опрос снова становится частым.</summary>
    private const double NearDistance = 200;
    private readonly Func<bool> _isInTray;
    private readonly Action<PinnedSite> _takeView;
    private readonly Action<PinnedSite> _closedByCross;
    private readonly Action<PinnedSite?> _openInBrowser;
    private readonly Func<PopupAnchor?> _sidebarAnchor;
    private readonly Func<Native.POINT, bool> _sidebarContains;
    private readonly Func<Native.POINT, DragTarget?> _sidebarDragTarget;
    private DragTarget? _dragTarget;
    private DateTime _dragSince;
    private bool _dragActive;
    private bool _dragFired;

    /// <summary>Панель, от которой открыт попап сейчас.</summary>
    private PopupAnchor? _anchor;

    /// <summary>Приложения, открытые в окне на весь экран.</summary>
    private readonly Dictionary<PinnedSite, AppWindow> _windows = new();

    private UiSettings _settings = new();
    private List<Native.Monitor> _monitors = new();
    private DateTime _monitorsAt = DateTime.MinValue;
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromSeconds(2); // список мониторов перечитываем раз в ~2 секунды

    /// <summary>Панель убрана, потому что на её мониторе окно во весь экран (игра, видео); вернётся, когда оно уйдёт.</summary>
    private bool _hiddenForFullscreen;
    private DateTime? _hoverSince;
    private DateTime? _leftSince;
    private DateTime _previewUntil;
    private DateTime _hideAt;
    private Native.MouseClickWatcher? _clicks;

    private readonly ShadowWindow _popupShadow = new(new System.Windows.Controls.Border
    {
        Background = System.Windows.Media.Brushes.Black,
        CornerRadius = new System.Windows.CornerRadius(8),
    });
    private bool _revealed; // попап уже показан

    /// <summary>Пользователь подвинул попап, изменил его размер или раскладку (запомнено в приложении).</summary>
    public event Action? PopupPlaceChanged;

    /// <summary>Всплывающую панель перетащили за ручку: новый край экрана и сдвиг от центра (их нужно сохранить в настройках).</summary>
    public event Action<EdgeSide, double>? PlacementChanged;

    /// <summary>
    /// Перетаскивание панели за ручку. Притягивание к центру края и к углам — на столько пикселей (при масштабе 100%);
    /// край меняется, только когда другой ближе к курсору хотя бы на SideHysteresis, чтобы у угла панель не дёргалась.
    /// </summary>
    private const double SnapDistance = 24, SideHysteresis = 30;
    private bool _moving;

    /// <summary>За какое место панели её взяли: доля длины от начала (сверху или слева).</summary>
    private double _grabAt;

    /// <param name="takeView">Забрать страницу приложения из браузера (загрузив, если надо).</param>
    /// <param name="closedByCross">Попап или окно приложения закрыли крестиком.</param>
    /// <param name="sidebarAnchor">Где сейчас боковая панель браузера (null — окно браузера не на экране).</param>
    /// <param name="sidebarContains">Точка экрана на боковой панели или в её списке дополнительных приложений.</param>
    public EdgeController(
        IEnumerable<PinnedSite> sites,
        ExtraApps extra,
        Func<bool> isInTray,
        Action<PinnedSite> takeView,
        Action<PinnedSite> closedByCross,
        Action<PinnedSite?> openInBrowser,
        Func<PopupAnchor?> sidebarAnchor,
        Func<Native.POINT, bool> sidebarContains,
        Func<Native.POINT, DragTarget?> sidebarDragTarget)
    {
        _sidebarDragTarget = sidebarDragTarget;
        _isInTray = isInTray;
        _takeView = takeView;
        _closedByCross = closedByCross;
        _openInBrowser = openInBrowser;
        _sidebarAnchor = sidebarAnchor;
        _sidebarContains = sidebarContains;

        _popup = new ServicePopup();
        _popup.ExpandRequested += () =>
        {
            var site = HidePopup();
            _panel!.Retract();
            _openInBrowser(site);
        };
        // Крестик: закрываем, и приложение без «держать в памяти» выгружается.
        _popup.CloseRequested += () =>
        {
            var site = HidePopup(animate: true);
            _panel!.Retract();
            if (site != null) _closedByCross(site);
        };
        _popup.LayoutRequested += ApplyLayout;
        _popup.Moved += UpdatePopupShadow;
        _popup.PlaceChanged += place =>
        {
            if (_popup.Site == null || _anchor == null) return;
            place.Layout = _popup.CurrentLayout;
            _popup.Site.SetPlace(_anchor.Source, place);
            PopupPlaceChanged?.Invoke();
        };

        _panel = new EdgePanel(sites, extra);
        _panel.SiteClicked += OpenFromEdge;
        _panel.OpenClicked += () => { CloseAll(); _openInBrowser(null); };
        _panel.MoveStarted += BeginMove;
        _panel.MoveDragged += MoveTo;
        _panel.MoveEnded += EndMove;
        _panel.LayoutChanged += () =>
        {
            // Ставим заново и открытую панель: иначе она выросла бы только в одну сторону от прежнего места.
            if (_panel.Monitor != null && _panel.IsVisible) _panel.Park(_panel.Monitor);
        };

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => _monitorsAt = DateTime.MinValue;
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    /// <param name="preview">Показать всплывающую панель на пару секунд, чтобы было видно новые настройки.</param>
    public void Apply(UiSettings settings, bool preview = false)
    {
        var placementChanged = settings.EdgeSide != _settings.EdgeSide || settings.EdgeMonitors != _settings.EdgeMonitors
                               || settings.EdgeMode != _settings.EdgeMode;
        _settings = settings.Clone();
        if (placementChanged) CloseAll();
        _popupShadow.Configure(_settings.PopupShadowOpacity, _settings.PopupShadowSize, inset: 4);
        UpdatePopupShadow();

        _panel.Configure(_settings);
        if (_panel.Monitor is { } m && _panel.IsVisible && Eligible(m)) _panel.Park(m);
        else _panel.HideNow();

        if (preview) ShowPreview();
    }

    private void ShowPreview()
    {
        if (_settings.EdgeMode == EdgeMode.Off) return;
        RefreshMonitors();
        var p = Native.Cursor();
        var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(p) && Eligible(x))
                ?? _monitors.FirstOrDefault(Eligible);
        if (m == null) return;
        if (_panel.Monitor?.Handle != m.Handle || !_panel.IsVisible) _panel.Park(m);
        _panel.Expand();
        _previewUntil = DateTime.UtcNow + PreviewTime;
    }

    private bool Enabled => _settings.EdgeMode switch
    {
        EdgeMode.Off => false,
        EdgeMode.Always => true,
        _ => _isInTray(),
    };

    private bool Eligible(Native.Monitor m) => _settings.EdgeMonitors switch
    {
        EdgeMonitors.PrimaryOnly => m.IsPrimary,
        EdgeMonitors.AllExceptPrimary => !m.IsPrimary,
        _ => true,
    };

    private void RefreshMonitors()
    {
        _monitors = Native.Monitors();
        _monitorsAt = DateTime.UtcNow;
        // Монитор могли отключить или поменять ему масштаб.
        if (_panel.Monitor is { } current && _panel.IsVisible)
        {
            var fresh = _monitors.FirstOrDefault(x => x.Handle == current.Handle);
            if (fresh == null || !Eligible(fresh)) _panel.HideNow();
            else if (fresh != current && !_panel.IsOpen) _panel.Park(fresh);
        }
    }

    private void Tick()
    {
        var now = DateTime.UtcNow;
        var previewing = now < _previewUntil;

        // Панель тащат за ручку: она открыта и стоит там, куда её ведут; зажатая кнопка — не перетаскивание файлов.
        if (_moving)
        {
            _hoverSince = _leftSince = null;
            SetRate(true);
            return;
        }

        // Тащат файлы (из проводника и т. п.): панель выезжает и при зажатой кнопке, а задержка над иконкой открывает приложение.
        // Начатое перетаскивание идёт, пока зажата кнопка: открывшийся попап становится активным окном, и над панелью
        // курсор — обычный «бросить нельзя», по которому перетаскивание уже не узнать; без этого второе приложение
        // при перетаскивании не открывалось.
        var dragging = Native.DragInProgress() || (_dragActive && Native.MouseButtonDown());
        _dragActive = dragging;
        if (dragging) DragTick(now, Native.Cursor());
        else if (_dragTarget != null) EndDrag();

        // Пока нет ничего срочного, опрашиваем реже; ниже, где нужно, опрос снова частый.
        var fast = dragging || previewing || _popup.IsOpen || _panel.IsOpen;

        if (!Enabled && !previewing)
        {
            // Сначала даём панели плавно задвинуться, потом убираем окно совсем.
            if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) CloseAll();
            if (_panel.IsOpen) { _panel.Retract(); _hideAt = now + TimeSpan.FromMilliseconds(_settings.AnimationMs + 200); }
            else if (_panel.IsVisible && now >= _hideAt) _panel.HideNow();
            _hoverSince = null;
            _hiddenForFullscreen = false;
            // Панель выключена: опрос нужен только для перетаскивания файлов на боковую панель браузера — хватит и редкого.
            SetRate(dragging || _panel.IsVisible);
            return;
        }

        if (now - _monitorsAt >= RefreshEvery) RefreshMonitors();

        // Пока открыт попап с этой панели, панель остаётся открытой рядом с ним.
        if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) { _hoverSince = _leftSince = null; SetRate(true); return; }

        var p = Native.Cursor();

        if (_panel.IsOpen)
        {
            SetRate(true);
            if (_panel.MenuOpen) { _leftSince = null; return; }
            var scale = _panel.Monitor?.Scale ?? 1;
            if (previewing || _panel.ScreenRect.Inflate((int)(10 * scale)).Contains(p) || _panel.FlyoutContains(p)) _leftSince = null;
            else if ((_leftSince ??= now) <= now - LeaveDelay) { _panel.Retract(); _leftSince = null; }
            return;
        }

        // Закрытая панель стоит у края того монитора, где курсор (если он подходит по настройкам).
        var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(p));
        var target = m != null && Eligible(m) ? m
            : _panel.IsVisible ? _panel.Monitor
            : _monitors.FirstOrDefault(Eligible);
        if (target == null) { SetRate(fast); return; }

        // На этом мониторе окно во весь экран (игра, видео, презентация): панель и её тень убираем совсем,
        // а когда окно уйдёт — ставим обратно.
        if (IsFullscreen(target))
        {
            if (_panel.IsVisible) _panel.HideNow();
            _hiddenForFullscreen = true;
            _hoverSince = null;
            SetRate(fast);
            return;
        }
        if (_hiddenForFullscreen || _panel.Monitor?.Handle != target.Handle || !_panel.IsVisible)
        {
            _hiddenForFullscreen = false;
            _panel.Park(target);
        }

        var host = _panel.Monitor;
        if (host == null) { SetRate(fast); return; }

        SetRate(fast || (m?.Handle == host.Handle && NearTriggerZone(host, p)));

        if (m?.Handle != host.Handle || (Native.MouseButtonDown() && !dragging) || !InTriggerZone(host, p))
        {
            _hoverSince = null;
            return;
        }

        // Если за краем другой монитор, курсор пересекает край по пути туда: ждём, пока он задержится.
        var hover = TimeSpan.FromMilliseconds(Math.Clamp(_settings.HoverDelayMs, 0, 1000));
        var delay = AtScreenEdge(host, p) && HasNeighbour(host, p) ? hover + SharedEdgeExtra : hover;
        if ((_hoverSince ??= now) > now - delay) return;

        _hoverSince = null;
        _panel.Expand();
    }

    /// <summary>
    /// Перетаскивание над панелями: курсор задержался над иконкой приложения — оно открывается (попап с ним остаётся
    /// открытым, файлы кладут прямо в страницу); над «⋯» — открывается список дополнительных приложений.
    /// </summary>
    private void DragTick(DateTime now, Native.POINT p)
    {
        DragTarget? target = null;
        if (_panel.IsVisible && _panel.IsOpen)
        {
            if (_panel.DragSiteAt(p) is { } site)
                target = new DragTarget(site, () =>
                {
                    if (_popup.IsOpen && _popup.Site == site && _anchor?.Source == PopupSource.Edge) return;
                    OpenFromEdge(site);
                }, on => _panel.DragHighlight(on ? site : null), site.IsAlive ? DragOpenAliveDelay : DragOpenDelay);
            else if (_panel.MoreAt(p))
                target = new DragTarget("edge-more", _panel.OpenFlyout);
        }
        target ??= _sidebarDragTarget(p);

        // Файлы над иконкой приложения: рядом с курсором подсказка «Открыть в …» (сами иконки файлы не принимают).
        if (target?.Key is PinnedSite hinted) FileDropHint.Show(hinted.Name);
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

    // ───────────────────────────── перетаскивание панели за ручку ─────────────────────────────

    private void BeginMove()
    {
        if (_panel.Monitor == null) return;
        if (_popup.IsOpen && _anchor?.Source == PopupSource.Edge) HidePopup(animate: true);
        _moving = true;
        _previewUntil = default;
        var r = _panel.ScreenRect;
        var p = Native.Cursor();
        var vertical = _settings.EdgeSide is EdgeSide.Left or EdgeSide.Right;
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
        var current = _settings.EdgeSide;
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

        if (side == _settings.EdgeSide && Math.Abs(offset - _settings.EdgeOffset) < 0.0005) return;
        var sideChanged = side != _settings.EdgeSide;
        _settings.EdgeSide = side;
        _settings.EdgeOffset = offset;
        if (sideChanged) _panel.Configure(_settings); // раскладка панели (вдоль или поперёк) меняется вместе с краем
        _panel.Park(m);
    }

    private void EndMove()
    {
        if (!_moving) return;
        _moving = false;
        _leftSince = _hoverSince = null;
        PlacementChanged?.Invoke(_settings.EdgeSide, _settings.EdgeOffset);
    }

    private void SetRate(bool fast)
    {
        var interval = fast ? FastTick : SlowTick;
        if (_timer.Interval != interval) _timer.Interval = interval;
    }

    /// <summary>
    /// Окно во весь экран на мониторе. Native.FullscreenOn смотрит только на размер окна, а развёрнутое обычное окно
    /// на мониторе без панели задач тоже накрывает его целиком (с запасом на рамку) — такое окно с заголовком
    /// во весь экран не считаем.
    /// </summary>
    private static bool IsFullscreen(Native.Monitor m)
    {
        if (!Native.FullscreenOn(m)) return false;
        var fg = Native.GetForegroundWindow();
        if (fg == IntPtr.Zero) return false;
        const long WsCaption = 0x00C00000;
        var style = (long)GetWindowLongPtr(fg, -16 /* GWL_STYLE */);
        return !(IsZoomed(fg) && (style & WsCaption) == WsCaption);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    /// <summary>Курсор недалеко от зоны у края, где выезжает панель: опрос нужен частый, чтобы панель выехала без задержки.</summary>
    private bool NearTriggerZone(Native.Monitor m, Native.POINT p)
    {
        var r = _panel.ScreenRect;
        var near = (int)Math.Round(NearDistance * m.Scale);
        var reach = (int)Math.Round(Math.Clamp(_settings.TriggerDistance, 0, 400) * m.Scale) + near;
        return _settings.EdgeSide switch
        {
            EdgeSide.Left => p.Y >= r.Top - near && p.Y < r.Bottom + near && p.X - m.Bounds.Left <= reach,
            EdgeSide.Right => p.Y >= r.Top - near && p.Y < r.Bottom + near && m.Bounds.Right - 1 - p.X <= reach,
            EdgeSide.Top => p.X >= r.Left - near && p.X < r.Right + near && p.Y - m.Bounds.Top <= reach,
            _ => p.X >= r.Left - near && p.X < r.Right + near && m.Bounds.Bottom - 1 - p.Y <= reach,
        };
    }

    private void EndDrag()
    {
        FileDropHint.Hide();
        _dragTarget?.Highlight?.Invoke(false);
        _dragTarget = null;
    }

    /// <summary>Курсор у края напротив панели: не дальше заданного расстояния и в пределах её длины.</summary>
    private bool InTriggerZone(Native.Monitor m, Native.POINT p)
    {
        var r = _panel.ScreenRect;
        var reach = (int)Math.Round(Math.Clamp(_settings.TriggerDistance, 0, 400) * m.Scale);
        return _settings.EdgeSide switch
        {
            EdgeSide.Left => p.Y >= r.Top && p.Y < r.Bottom && p.X - m.Bounds.Left <= reach,
            EdgeSide.Right => p.Y >= r.Top && p.Y < r.Bottom && m.Bounds.Right - 1 - p.X <= reach,
            EdgeSide.Top => p.X >= r.Left && p.X < r.Right && p.Y - m.Bounds.Top <= reach,
            _ => p.X >= r.Left && p.X < r.Right && m.Bounds.Bottom - 1 - p.Y <= reach,
        };
    }

    private bool AtScreenEdge(Native.Monitor m, Native.POINT p) => _settings.EdgeSide switch
    {
        EdgeSide.Left => p.X <= m.Bounds.Left,
        EdgeSide.Right => p.X >= m.Bounds.Right - 1,
        EdgeSide.Top => p.Y <= m.Bounds.Top,
        _ => p.Y >= m.Bounds.Bottom - 1,
    };

    private bool HasNeighbour(Native.Monitor m, Native.POINT p)
    {
        var probe = _settings.EdgeSide switch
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
        _panel.Monitor is { } m ? new PopupAnchor(PopupSource.Edge, m, _panel.ScreenRect, _settings.EdgeSide) : null;

    /// <summary>Щелчок по приложению на всплывающей панели.</summary>
    private void OpenFromEdge(PinnedSite site)
    {
        if (EdgeAnchor() is { } anchor) Open(site, anchor);
    }

    /// <summary>Щелчок по приложению на боковой панели браузера; повторный щелчок по открытому — закрывает попап.</summary>
    public void OpenFromSidebar(PinnedSite site)
    {
        if (_sidebarAnchor() is not { } anchor) return;
        if (_popup.IsOpen && _popup.Site == site && _anchor?.Source == PopupSource.Sidebar)
        {
            CloseAll();
            return;
        }
        Open(site, anchor);
    }

    /// <summary>
    /// Открывает приложение откуда удобнее (например, по щелчку на уведомлении): с боковой панели, если браузер на экране,
    /// иначе со всплывающей панели, а если она выключена — в самом браузере.
    /// </summary>
    public void OpenAnywhere(PinnedSite site, bool browserOnScreen)
    {
        if (browserOnScreen && _sidebarAnchor() is { } side)
        {
            Open(site, side);
            return;
        }
        if (_settings.EdgeMode != EdgeMode.Off)
        {
            RefreshMonitors();
            var p = Native.Cursor();
            var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(p) && Eligible(x)) ?? _monitors.FirstOrDefault(Eligible);
            if (m != null)
            {
                if (_panel.Monitor?.Handle != m.Handle || !_panel.IsVisible) _panel.Park(m);
                _panel.Expand();
                Open(site, EdgeAnchor()!);
                return;
            }
        }
        _openInBrowser(site);
    }

    /// <summary>Приложение сейчас видно в попапе или в окне на весь экран.</summary>
    public bool IsShowing(PinnedSite site) => (_popup.IsOpen && _popup.Site == site) || _windows.ContainsKey(site);

    /// <summary>С какой панели открыто приложение, которое сейчас в попапе или в отдельном окне (null — нигде из них).</summary>
    public PopupSource? SourceOf(PinnedSite site)
    {
        if (_popup.IsOpen && _popup.Site == site) return _anchor?.Source;
        return _windows.TryGetValue(site, out var w) ? w.Source : null;
    }

    private void Open(PinnedSite site, PopupAnchor anchor)
    {
        if (site.PlaceFor(anchor.Source)?.Layout == PopupLayout.Fullscreen)
        {
            OpenWindow(site, anchor);
            return;
        }

        if (_popup.Site == site && _popup.IsOpen && _anchor?.Source == anchor.Source)
        {
            _popup.Activate();
            return;
        }

        if (_popup.Site is { } previous && previous != site) previous.IsInPopup = false;

        // Попап уже открыт с другим приложением — просто меняем содержимое; иначе он выезжает.
        var animate = !_popup.IsOpen;

        // Приложение было открыто на весь экран — забираем страницу из того окна.
        CloseWindow(site);

        // Страница переходит в попап только если её ещё нет там (иначе просто показываем её).
        if (!_popup.Holds(site)) _takeView(site);
        site.IsInPopup = true;
        _anchor = anchor;
        _popup.Attach(site);
        ShowPopup(site, animate);
        _clicks ??= new Native.MouseClickWatcher(OnGlobalClick);
    }

    /// <summary>Ставит попап: туда, куда его передвинули, или по выбранной раскладке.</summary>
    private void ShowPopup(PinnedSite site, bool animate = false)
    {
        var anchor = _anchor!;
        if (_monitors.Count == 0) _monitors = Native.Monitors();
        var monitor = anchor.Monitor;
        var saved = site.PlaceFor(anchor.Source) ?? new PopupPlace();

        // Попап передвигали: ставим его на то же место, но на мониторе, откуда его вызвали (anchor.Monitor), —
        // место и размер хранятся долями экрана и пересчитываются под разрешение этого монитора.
        var (width, height, place) = Layout(monitor, saved.Layout, anchor);
        var moved = false;
        var movedAt = new Native.POINT();
        if (RelativePlace(saved) is { } rel)
        {
            var work = monitor.Work;
            var pw = Math.Max(200, (int)Math.Round(rel.W * work.Width));
            var ph = Math.Max(150, (int)Math.Round(rel.H * work.Height));
            pw = Math.Min(pw, work.Width);
            ph = Math.Min(ph, work.Height);
            movedAt = new Native.POINT
            {
                X = Math.Clamp(work.Left + (int)Math.Round(rel.X * work.Width), work.Left, work.Right - pw),
                Y = Math.Clamp(work.Top + (int)Math.Round(rel.Y * work.Height), work.Top, work.Bottom - ph),
            };
            width = pw / monitor.Scale;
            height = ph / monitor.Scale;
            moved = true;
        }
        else
        {
            if (saved.Width > 0) width = saved.Width;
            if (saved.Height > 0) height = saved.Height;
        }
        width = Math.Min(width, monitor.Work.Width / monitor.Scale - (moved ? 0 : 20));
        height = Math.Min(height, monitor.Work.Height / monitor.Scale - (moved ? 0 : 10));

        var layout = saved.Layout;
        _popup.CurrentLayout = layout;
        _revealed = true;
        _popup.Open(monitor, width, height, (w, h) => moved ? movedAt : place(w, h), animate && _settings.PopupAnimation ? () => SlideOffset(layout, anchor, monitor) : null, () =>
            {
                UpdatePopupShadow();
                _panel.BringToTop();
                FileDropHint.Raise();
            }, () =>
            {
                _panel.BringToTop();
                FileDropHint.Raise();
            });
        _panel.BringToTop();
        // Приложение открыли, пока тащат файлы: подсказка «Открыть в …» остаётся над его попапом.
        FileDropHint.Raise();
    }

    /// <summary>
    /// Место передвинутого попапа долями рабочей области монитора. Старые сохранения (только пиксели экрана)
    /// пересчитываются через монитор, на котором попап тогда стоял.
    /// </summary>
    private (double X, double Y, double W, double H)? RelativePlace(PopupPlace saved)
    {
        if (saved is { RelX: { } rx, RelY: { } ry, RelW: { } rw, RelH: { } rh } && rw > 0 && rh > 0)
            return (rx, ry, rw, rh);
        if (saved is not { X: { } sx, Y: { } sy }) return null;
        var home = _monitors.FirstOrDefault(x => x.Work.Contains(new Native.POINT { X = sx + 40, Y = sy + 20 }));
        if (home == null || home.Work.Width <= 0 || home.Work.Height <= 0) return null;
        var w = saved.Width > 0 ? saved.Width * home.Scale : home.Work.Width * 0.4;
        var h = saved.Height > 0 ? saved.Height * home.Scale : home.Work.Height * 0.6;
        return ((sx - home.Work.Left) / (double)home.Work.Width, (sy - home.Work.Top) / (double)home.Work.Height,
            w / home.Work.Width, h / home.Work.Height);
    }

    // ───────────────────────────── окно приложения на весь экран ─────────────────────────────

    private void OpenWindow(PinnedSite site, PopupAnchor anchor)
    {
        if (_popup.Site == site) HidePopup();
        if (_popup.Holds(site)) _popup.Release(site);

        if (!_windows.TryGetValue(site, out var w))
        {
            _takeView(site);
            w = new AppWindow(site);
            w.LayoutRequested += OnWindowLayout;
            w.PlaceChanged += () => PopupPlaceChanged?.Invoke();
            w.ExpandRequested += window =>
            {
                CloseWindow(window.Site);
                _openInBrowser(window.Site);
            };
            w.ClosedByUser += window =>
            {
                _windows.Remove(window.Site);
                window.Site.IsInPopup = false;
                _closedByCross(window.Site);
            };
            _windows[site] = w;
            w.Attach();
        }
        w.Source = anchor.Source;
        site.IsInPopup = true;
        _panel.Retract();
        w.ShowOn(anchor.Monitor);
        FileDropHint.Raise();
    }

    /// <summary>В окне на весь экран выбрали другую раскладку: окно закрывается, приложение открывается попапом.</summary>
    private void OnWindowLayout(AppWindow window, PopupLayout layout)
    {
        if (layout == PopupLayout.Fullscreen) return;
        var site = window.Site;
        var source = window.Source;
        site.SetPlace(source, new PopupPlace { Layout = layout });
        PopupPlaceChanged?.Invoke();

        var monitor = Native.MonitorOf(Native.Handle(window));
        CloseWindow(site);

        var anchor = source == PopupSource.Sidebar ? _sidebarAnchor() : null;
        if (anchor == null)
        {
            if (_panel.Monitor == null || !_panel.IsVisible)
            {
                RefreshMonitors();
                var target = (monitor != null ? _monitors.FirstOrDefault(x => x.Handle == monitor.Handle) : null)
                             ?? _monitors.FirstOrDefault(Eligible);
                if (target != null) _panel.Park(target);
            }
            anchor = EdgeAnchor();
            // Открываем со всплывающей панели — с той же раскладкой, что выбрали.
            if (anchor != null && anchor.Source != source && site.PlaceFor(anchor.Source)?.Layout is null or PopupLayout.Fullscreen)
                site.SetPlace(anchor.Source, new PopupPlace { Layout = layout });
        }
        if (anchor == null) { _openInBrowser(site); return; }
        Open(site, anchor);
    }

    /// <summary>Закрывает окно приложения на весь экран, забрав из него страницу.</summary>
    private void CloseWindow(PinnedSite site)
    {
        if (!_windows.Remove(site, out var w)) return;
        w.ReleaseAndClose();
        site.IsInPopup = false;
    }

    /// <summary>
    /// Откуда попап выезжает (и куда уезжает): со стороны панели; широкий «от начала края» — слева (или сверху у вертикальной панели).
    /// </summary>
    private Native.POINT SlideOffset(PopupLayout layout, PopupAnchor anchor, Native.Monitor m)
    {
        var d = (int)Math.Round(SlideDistance * m.Scale);
        switch (_settings.PopupSlide)
        {
            case PopupSlide.FromLeft: return new Native.POINT { X = -d };
            case PopupSlide.FromRight: return new Native.POINT { X = d };
            case PopupSlide.FromTop: return new Native.POINT { Y = -d };
            case PopupSlide.FromBottom: return new Native.POINT { Y = d };
        }
        if (layout == PopupLayout.WideStart)
            return anchor.Side is EdgeSide.Top or EdgeSide.Bottom
                ? new Native.POINT { X = -d }
                : new Native.POINT { Y = -d };
        return anchor.Side switch
        {
            EdgeSide.Top => new Native.POINT { Y = -d },
            EdgeSide.Bottom => new Native.POINT { Y = d },
            EdgeSide.Left => new Native.POINT { X = -d },
            _ => new Native.POINT { X = d },
        };
    }

    private const double SlideDistance = 70;

    /// <summary>
    /// Тень попапа — сразу под ним; её тень панели — под тенью попапа. Поверх всего панель поднимается только при открытии
    /// попапа (ShowPopup), а не на каждый его сдвиг. Пока попап выезжает или его тащат, тени нет: она вернётся в конце.
    /// </summary>
    private void UpdatePopupShadow()
    {
        if (!_popup.OnScreen || !_revealed)
        {
            _popupShadow.Conceal();
            _panel.ShadowBelow(IntPtr.Zero);
            return;
        }
        if (_popup.Moving)
        {
            _popupShadow.Conceal();
            _panel.ShadowBelow(Native.Handle(_popup));
            return;
        }

        var r = Native.VisibleRect(_popup);
        var scale = _monitors.FirstOrDefault(x => x.Bounds.Contains(new Native.POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 }))?.Scale
                    ?? _anchor?.Monitor.Scale ?? 1;
        _popupShadow.Cover(r, scale, Native.Handle(_popup));
        _panel.ShadowBelow(_popupShadow.Showing ? Native.Handle(_popupShadow) : Native.Handle(_popup));
    }

    /// <summary>Размер (в единицах WPF) и место попапа для раскладки — относительно панели, с которой его открыли.</summary>
    private static (double Width, double Height, Func<int, int, Native.POINT> Place) Layout(Native.Monitor m, PopupLayout layout, PopupAnchor anchor)
    {
        var side = anchor.Side;
        var vertical = side is EdgeSide.Left or EdgeSide.Right;
        var k = m.Scale;
        var work = m.Work;
        var panel = anchor.Rect;
        var gap = (int)Math.Round(10 * k);

        if (layout is PopupLayout.CenterCompact or PopupLayout.Fullscreen)
        {
            double cw = vertical ? 460 : 520;
            var ch = Math.Min(vertical ? 900 : 760, work.Height / k * (vertical ? 0.86 : 0.72));
            return (cw, ch, (pw, ph) => PlacePopup(m, pw, ph, anchor));
        }

        // По центру экрана — независимо от того, где панель: широкий (горизонтальный) или высокий (вертикальный) прямоугольник.
        if (layout is PopupLayout.WideCenter or PopupLayout.TallCenter)
        {
            var wide = layout == PopupLayout.WideCenter;
            var sw = work.Width / k;
            var sh = work.Height / k;
            double cw, ch;
            if (wide)
            {
                ch = sh * 0.8;
                cw = Math.Min(sw * 0.7, Math.Max(ch * 1.45, sw * 0.5));
            }
            else
            {
                ch = sh * 0.9;
                cw = Math.Min(ch * 0.62, sw * 0.45);
            }
            return (cw, ch, (pw, ph) => new Native.POINT
            {
                X = work.Left + (work.Width - pw) / 2,
                Y = work.Top + (work.Height - ph) / 2,
            });
        }

        // Широкий попап «от начала края» занимает всё место от панели до противоположного края экрана.
        static int Clamp(int v, int min, int max) => max < min ? min : Math.Clamp(v, min, max);
        var start = layout == PopupLayout.WideStart;
        if (!vertical)
        {
            var depth = side == EdgeSide.Top ? work.Bottom - panel.Bottom : panel.Top - work.Top;
            var w = work.Width / k * 0.65;
            var h = (depth - 2 * gap) / k;
            return (w, h, (pw, ph) => new Native.POINT
            {
                X = start ? work.Left + gap : Clamp(work.Left + (work.Width - pw) / 2, work.Left, work.Right - pw),
                Y = side == EdgeSide.Top ? panel.Bottom + gap : panel.Top - gap - ph,
            });
        }
        else
        {
            var depth = side == EdgeSide.Left ? work.Right - panel.Right : panel.Left - work.Left;
            var w = (depth - 2 * gap) / k * 0.75;
            var h = start ? (work.Height - 2 * gap) / k : work.Height / k * 0.8;
            return (w, h, (pw, ph) => new Native.POINT
            {
                X = side == EdgeSide.Left ? panel.Right + gap : panel.Left - gap - pw,
                Y = start ? work.Top + gap : Clamp(work.Top + (work.Height - ph) / 2, work.Top, work.Bottom - ph),
            });
        }
    }

    /// <summary>Выбрали раскладку в меню попапа: забываем, куда его двигали, и ставим по ней (или открываем на весь экран).</summary>
    private void ApplyLayout(PopupLayout layout)
    {
        if (_popup.Site is not { } site || _anchor is not { } anchor) return;
        site.SetPlace(anchor.Source, new PopupPlace { Layout = layout });
        PopupPlaceChanged?.Invoke();
        if (layout == PopupLayout.Fullscreen) OpenWindow(site, anchor);
        else ShowPopup(site);
    }

    /// <summary>Отдаёт страницу приложения из попапа или окна (в браузер или на выгрузку); если попап её показывает — прячет его.</summary>
    public void Release(PinnedSite site)
    {
        CloseWindow(site);
        if (!_popup.Holds(site)) return;
        if (_popup.Site == site) HidePopup();
        _popup.Release(site);
    }

    /// <summary>
    /// Щелчок где угодно на экране. За пределами попапа и панелей — закрываем.
    /// Переключение между приложениями (Alt+Tab) попап не закрывает; щелчок по панели задач — закрывает.
    /// </summary>
    private void OnGlobalClick(Native.POINT p)
    {
        if (!_popup.IsOpen || _popup.MenuOpen || _panel.MenuOpen) return;
        // Попап вместе с невидимыми полосками по краям, за которые его тянут: щелчок по ним — не «снаружи».
        var r = Native.WindowRect(_popup);
        var grip = (int)Math.Ceiling(10 * (_anchor?.Monitor.Scale ?? 1));
        var around = new Native.RECT { Left = r.Left - grip, Top = r.Top - grip, Right = r.Right + grip, Bottom = r.Bottom + grip };
        if (around.Contains(p)) return;
        if (_panel.IsVisible && (_panel.ScreenRect.Contains(p) || _panel.FlyoutContains(p))) return;
        if (_sidebarContains(p)) return; // щелчок по боковой панели сам переключает или закрывает попап

        var root = Native.RootWindowAt(p);
        if (Native.BelongsTo(root, Native.Handle(_popup))) return;  // диалоги страницы: выбор файла, печать
        // Выпадающие списки и меню страницы — отдельные окна процесса WebView2.
        if (Native.ProcessName(root).StartsWith("msedgewebview2", StringComparison.OrdinalIgnoreCase)) return;

        CloseAll();
    }

    private static Native.POINT PlacePopup(Native.Monitor m, int w, int h, PopupAnchor anchor)
    {
        var panel = anchor.Rect;
        var gap = (int)Math.Round(10 * m.Scale);
        var work = m.Work;

        static int Clamp(int v, int min, int max) => max < min ? min : Math.Clamp(v, min, max);
        int CenterY() => Clamp(panel.Top + panel.Height / 2 - h / 2, work.Top + gap, work.Bottom - h - gap);
        int CenterX() => Clamp(panel.Left + panel.Width / 2 - w / 2, work.Left + gap, work.Right - w - gap);

        return anchor.Side switch
        {
            EdgeSide.Left => new Native.POINT { X = panel.Right + gap, Y = CenterY() },
            EdgeSide.Right => new Native.POINT { X = panel.Left - gap - w, Y = CenterY() },
            EdgeSide.Top => new Native.POINT { X = CenterX(), Y = panel.Bottom + gap },
            _ => new Native.POINT { X = CenterX(), Y = panel.Top - gap - h },
        };
    }

    /// <summary>
    /// Прячет попап. Страница остаётся в памяти, скрытой внутри попапа.
    /// <paramref name="animate"/>: попап уезжает обратно к своей панели.
    /// </summary>
    private PinnedSite? HidePopup(bool animate = false)
    {
        // Кто закрыл попап — только в самопроверке (--selftest): стек в обычной работе не собираем.
        if (_selfTestLog != null && _popup.IsOpen)
        {
            var who = string.Join(" ← ", new System.Diagnostics.StackTrace().GetFrames().Skip(1).Take(4)
                .Select(f => f.GetMethod()?.Name ?? "?"));
            System.IO.File.AppendAllText(_selfTestLog, $"{DateTime.Now:HH:mm:ss.fff}  закрывает: {who}" + Environment.NewLine);
        }
        _clicks?.Dispose();
        _clicks = null;

        _panel.ShadowBelow(IntPtr.Zero);
        var slide = animate && _settings.PopupAnimation && _popup.Site != null && _anchor is { } a
            ? SlideOffset(_popup.CurrentLayout, a, a.Monitor)
            : (Native.POINT?)null;
        _popup.Dismiss(slide, () =>
        {
            if (_popup.OnScreen) return;
            _revealed = false;
            _popupShadow.Conceal();
        });
        var site = _popup.Site;
        if (site != null) site.IsInPopup = false;
        _popup.Clear();
        return site;
    }

    /// <summary>Прячет попап и задвигает всплывающую панель. Страницы из памяти не выгружаются.</summary>
    public void CloseAll()
    {
        HidePopup(animate: true);
        _panel.Retract();
        _hoverSince = _leftSince = null;
        _previewUntil = default;
    }

    /// <summary>Окно браузера свернули или спрятали: попап, открытый с боковой панели, закрываем.</summary>
    public void CloseSidebarPopup()
    {
        if (_popup.IsOpen && _anchor?.Source == PopupSource.Sidebar) HidePopup();
    }

    /// <summary>
    /// Самопроверка без мыши (ключ запуска --selftest): открывает попап, закрывает и пишет итог в selftest.log.
    /// </summary>
    private string? _selfTestLog;

    public async void SelfTest(PinnedSite site)
    {
        var log = System.IO.Path.Combine(Store.Dir, "selftest.log");
        _selfTestLog = log;
        void Write(string line) => System.IO.File.AppendAllText(log, $"{DateTime.Now:HH:mm:ss.fff}  {line}" + Environment.NewLine);
        try
        {
            var m = Native.Monitors().First(x => x.IsPrimary);
            _panel.Park(m);
            _panel.Expand();
            OpenFromEdge(site);
            await Task.Delay(1500);
            var r = Native.WindowRect(_popup);
            Write($"открыто: {site.Name} open={_popup.IsOpen} onScreen={_popup.OnScreen} rect={r.Left},{r.Top} {r.Width}x{r.Height} shadow={_popupShadow.Showing}");
            CloseAll();
            await Task.Delay(800);
            Write($"закрыто: open={_popup.IsOpen} onScreen={_popup.OnScreen} shadow={_popupShadow.Showing}");
            OpenFromSidebar(site);
            await Task.Delay(1000);
            Write($"с боковой панели: open={_popup.IsOpen} onScreen={_popup.OnScreen}");
            CloseAll();
            await Task.Delay(800);
            Write($"снова закрыто: open={_popup.IsOpen} onScreen={_popup.OnScreen}");
        }
        catch (Exception ex) { Write("ОШИБКА: " + ex); }
    }

    public void Shutdown()
    {
        _timer.Stop();
        HidePopup();
        foreach (var w in _windows.Values.ToList()) w.ReleaseAndClose();
        _windows.Clear();
        _popup.Close();
        _popupShadow.Close();
        _panel.Close();
    }
}
