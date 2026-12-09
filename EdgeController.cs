using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Следит за курсором и открывает панель-«чёлку» у края экрана, а по щелчку на сервисе — всплывающее окно с ним.
/// Страница сервиса не создаётся заново: её WebView2 на время переносится из браузера во всплывающее окно.
/// </summary>
public sealed class EdgeController
{
    private static readonly TimeSpan HoverDelay = TimeSpan.FromMilliseconds(90);
    private static readonly TimeSpan SharedEdgeDelay = TimeSpan.FromMilliseconds(320);
    private static readonly TimeSpan LeaveDelay = TimeSpan.FromMilliseconds(260);
    private static readonly TimeSpan PreviewTime = TimeSpan.FromSeconds(2.5);

    private readonly EdgePanel _panel;
    private readonly ServicePopup _popup;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(30) };
    private readonly Func<bool> _isInTray;
    private readonly Action<PinnedSite> _takeView;
    private readonly Action<PinnedSite> _closedByCross;
    private readonly Action<PinnedSite?> _openInBrowser;

    private UiSettings _settings = new();
    private List<Native.Monitor> _monitors = new();
    private int _ticksSinceRefresh = RefreshEvery;
    private const int RefreshEvery = 60; // список мониторов перечитываем раз в ~2 секунды
    private DateTime? _hoverSince;
    private DateTime? _leftSince;
    private DateTime _previewUntil;
    private DateTime _hideAt;
    private Native.MouseClickWatcher? _clicks;

    private const double OpenMs = 150, CloseMs = 120;
    // Окно убираем/снимаем картинку не в тот же кадр, а когда соседнее окно уже точно на экране — иначе мелькает.
    private const int SwapDelayMs = 45;
    private int _hideToken;
    private bool _hidePending;
    private readonly FlyWindow _fly = new();
    private readonly ShadowWindow _popupShadow = new(new System.Windows.Controls.Border
    {
        Background = System.Windows.Media.Brushes.Black,
        CornerRadius = new System.Windows.CornerRadius(0),
    });
    private bool _revealed; // окно сервиса уже показано (анимация открытия кончилась)

    /// <summary>Пользователь подвинул окно сервиса или изменил его размер (запомнено в сайте).</summary>
    public event Action? PopupPlaceChanged;

    /// <param name="takeView">Забрать страницу сайта из браузера в окно.</param>
    /// <param name="closedByCross">Окно сервиса закрыли крестиком.</param>
    public EdgeController(
        IEnumerable<PinnedSite> sites,
        Func<bool> isInTray,
        Action<PinnedSite> takeView,
        Action<PinnedSite> closedByCross,
        Action<PinnedSite?> openInBrowser)
    {
        _isInTray = isInTray;
        _takeView = takeView;
        _closedByCross = closedByCross;
        _openInBrowser = openInBrowser;

        _popup = new ServicePopup();
        _popup.ExpandRequested += () =>
        {
            var site = HidePopup();
            _panel!.Retract();
            _openInBrowser(site);
        };
        // Крестик: закрываем, и сайт без «держать в памяти» выгружается.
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
            if (_popup.Site == null) return;
            place.Layout = _popup.Site.Popup?.Layout ?? PopupLayout.CenterCompact;
            _popup.Site.Popup = place;
            PopupPlaceChanged?.Invoke();
        };

        _panel = new EdgePanel(sites);
        _panel.SiteClicked += OpenPopup;
        _panel.OpenClicked += () => { CloseAll(); _openInBrowser(null); };
        _panel.LayoutChanged += () =>
        {
            if (_panel.Monitor != null && _panel.IsVisible && !_popup.IsVisible) _panel.Park(_panel.Monitor);
        };

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += (_, _) => _ticksSinceRefresh = RefreshEvery;
        _timer.Tick += (_, _) => Tick();
        _timer.Start();
    }

    /// <param name="preview">Показать панель на пару секунд, чтобы было видно новые настройки.</param>
    public void Apply(UiSettings settings, bool preview = false)
    {
        var placementChanged = settings.EdgeSide != _settings.EdgeSide || settings.EdgeMonitors != _settings.EdgeMonitors
                               || settings.EdgeMode != _settings.EdgeMode;
        _settings = settings.Clone();
        if (placementChanged) CloseAll();
        _fly.ConfigureShadow(_settings.PopupShadowOpacity, _settings.PopupShadowSize);
        _popupShadow.Configure(_settings.PopupShadowOpacity, _settings.PopupShadowSize);
        UpdatePopupShadow();

        _panel.Configure(_settings);
        if (_panel.Monitor is { } m && _panel.IsVisible && Eligible(m)) _panel.Park(m);
        else _panel.HideNow();

        if (preview) ShowPreview();
    }

    private void ShowPreview()
    {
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
        _ticksSinceRefresh = 0;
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

        if (!Enabled && !previewing)
        {
            // Сначала даём панели плавно задвинуться, потом убираем окно совсем.
            if (_popup.IsVisible) CloseAll();
            if (_panel.IsOpen) { _panel.Retract(); _hideAt = now + TimeSpan.FromMilliseconds(_settings.AnimationMs + 200); }
            else if (_panel.IsVisible && now >= _hideAt) _panel.HideNow();
            _hoverSince = null;
            return;
        }

        if (_ticksSinceRefresh++ >= RefreshEvery) RefreshMonitors();

        // Пока открыто окно сервиса, панель остаётся открытой рядом с ним.
        if (_popup.IsVisible) { _hoverSince = _leftSince = null; return; }

        var p = Native.Cursor();

        if (_panel.IsOpen)
        {
            var scale = _panel.Monitor?.Scale ?? 1;
            if (previewing || _panel.ScreenRect.Inflate((int)(10 * scale)).Contains(p)) _leftSince = null;
            else if ((_leftSince ??= now) <= now - LeaveDelay) { _panel.Retract(); _leftSince = null; }
            return;
        }

        // Закрытая панель стоит у края того монитора, где курсор (если он подходит по настройкам).
        var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(p));
        if (m != null && Eligible(m) && (_panel.Monitor?.Handle != m.Handle || !_panel.IsVisible)) _panel.Park(m);
        else if (!_panel.IsVisible && _monitors.FirstOrDefault(Eligible) is { } first) _panel.Park(first);

        var host = _panel.Monitor;
        if (host == null) return;

        var fullscreen = Native.FullscreenOn(host);
        _panel.SetHandleVisible(!fullscreen);

        if (fullscreen || m?.Handle != host.Handle || Native.MouseButtonDown() || !InTriggerZone(host, p))
        {
            _hoverSince = null;
            return;
        }

        // Если за краем другой монитор, курсор пересекает край по пути туда: ждём, пока он задержится.
        var delay = AtScreenEdge(host, p) && HasNeighbour(host, p) ? SharedEdgeDelay : HoverDelay;
        if ((_hoverSince ??= now) > now - delay) return;

        _hoverSince = null;
        _panel.Expand();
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

    // ───────────────────────────── всплывающее окно ─────────────────────────────

    private void OpenPopup(PinnedSite site)
    {
        if (_panel.Monitor == null) return;

        if (_popup.Site == site && _popup.IsVisible)
        {
            _popup.Activate();
            return;
        }

        if (_popup.Site is { } previous) previous.IsInPopup = false;

        // Окно уже открыто с другим сервисом — просто меняем содержимое; иначе оно вылетает из иконки.
        var animate = !_popup.IsVisible || _hidePending;
        if (_hidePending)
        {
            // Окно ещё не успели убрать после закрытия — убираем сейчас, открываем заново с анимацией.
            _hideToken++;
            _hidePending = false;
            _fly.Cancel();
            if (_popup.IsVisible) _popup.Hide();
        }

        // Страница переходит в окно только если её ещё нет там (иначе просто показываем её).
        if (!_popup.Holds(site)) _takeView(site);
        site.IsInPopup = true;
        _popup.Attach(site);
        ShowPopup(site, animate);
        _clicks ??= new Native.MouseClickWatcher(OnGlobalClick);
    }

    /// <summary>Ставит окно сервиса: туда, куда его передвинули, или по выбранной раскладке.</summary>
    private void ShowPopup(PinnedSite site, bool animate = false)
    {
        var monitor = _panel.Monitor!;
        var saved = site.Popup ?? new PopupPlace();

        // Сохранённое место ещё на экране — открываем там же.
        var moved = false;
        if (saved is { X: { } sx, Y: { } sy }
            && _monitors.FirstOrDefault(x => x.Work.Contains(new Native.POINT { X = sx + 40, Y = sy + 20 })) is { } home)
        {
            monitor = home;
            moved = true;
        }

        var (width, height, place) = Layout(monitor, saved.Layout);
        if (saved.Width > 0) width = saved.Width;
        if (saved.Height > 0) height = saved.Height;
        width = Math.Min(width, monitor.Work.Width / monitor.Scale - 20);
        height = Math.Min(height, monitor.Work.Height / monitor.Scale - 10);

        var m = monitor;
        _popup.ShowNear(monitor, width, height, (w, h) => moved
            ? new Native.POINT { X = saved.X!.Value, Y = saved.Y!.Value }
            : place(w, h), hidden: animate, placed: _ =>
            {
                if (!animate)
                {
                    _revealed = true;
                    UpdatePopupShadow();
                    return;
                }

                // Окно стоит на месте, но пока невидимо: из иконки к нему летит его снимок, потом показываем само окно.
                var to = Native.VisibleRect(_popup);
                var from = _panel.TileRect(site) ?? Center(_panel.ScreenRect);
                _fly.Fly(m, site.Snapshot, from, to, growing: true, OpenMs, () =>
                {
                    if (_popup.Site != site || !_popup.IsVisible) return;
                    _popup.Reveal();
                    _revealed = true;
                    UpdatePopupShadow();
                    _panel.BringToTop();
                    After(SwapDelayMs, () => { if (_revealed && _popup.Site == site) _fly.Finish(); });
                });
                _panel.BringToTop(); // карточка вылетает из-под панели
            });
    }

    private void After(int ms, Action action)
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        t.Tick += (_, _) => { t.Stop(); action(); };
        t.Start();
    }

    private static Native.RECT Center(Native.RECT r) => new()
    {
        Left = r.Left + r.Width / 2 - 1, Top = r.Top + r.Height / 2 - 1,
        Right = r.Left + r.Width / 2 + 1, Bottom = r.Top + r.Height / 2 + 1,
    };

    /// <summary>Тень окна сервиса — сразу под ним; панель — поверх всего, её тень — под тенью окна.</summary>
    private void UpdatePopupShadow()
    {
        if (!_popup.IsVisible || !_revealed)
        {
            if (_popupShadow.IsVisible) _popupShadow.Hide();
            _panel.ShadowBelow(IntPtr.Zero);
            return;
        }

        var r = Native.VisibleRect(_popup);
        var scale = _monitors.FirstOrDefault(x => x.Bounds.Contains(new Native.POINT { X = r.Left + r.Width / 2, Y = r.Top + r.Height / 2 }))?.Scale
                    ?? _panel.Monitor?.Scale ?? 1;
        _popupShadow.Cover(r, scale, Native.Handle(_popup));
        _panel.BringToTop();
        _panel.ShadowBelow(_popupShadow.IsVisible ? Native.Handle(_popupShadow) : Native.Handle(_popup));
    }

    /// <summary>Размер (в единицах WPF) и место окна для раскладки.</summary>
    private (double Width, double Height, Func<int, int, Native.POINT> Place) Layout(Native.Monitor m, PopupLayout layout)
    {
        var vertical = _settings.EdgeSide is EdgeSide.Left or EdgeSide.Right;
        var k = m.Scale;
        var work = m.Work;
        var panel = _panel.ScreenRect;
        var gap = (int)Math.Round(10 * k);

        if (layout == PopupLayout.CenterCompact)
        {
            double cw = vertical ? 460 : 520;
            var ch = Math.Min(vertical ? 900 : 760, work.Height / k * (vertical ? 0.86 : 0.72));
            return (cw, ch, (pw, ph) => PlacePopup(m, pw, ph));
        }

        // Широкое окно занимает всё место от панели до противоположного края экрана.
        static int Clamp(int v, int min, int max) => max < min ? min : Math.Clamp(v, min, max);
        var start = layout == PopupLayout.WideStart;
        if (!vertical)
        {
            var depth = _settings.EdgeSide == EdgeSide.Top ? work.Bottom - panel.Bottom : panel.Top - work.Top;
            var w = work.Width / k * 0.65;
            var h = (depth - 2 * gap) / k;
            return (w, h, (pw, ph) => new Native.POINT
            {
                X = start ? work.Left + gap : Clamp(work.Left + (work.Width - pw) / 2, work.Left, work.Right - pw),
                Y = _settings.EdgeSide == EdgeSide.Top ? panel.Bottom + gap : panel.Top - gap - ph,
            });
        }
        else
        {
            var depth = _settings.EdgeSide == EdgeSide.Left ? work.Right - panel.Right : panel.Left - work.Left;
            var w = (depth - 2 * gap) / k * 0.75;
            var h = start ? (work.Height - 2 * gap) / k : work.Height / k * 0.8;
            return (w, h, (pw, ph) => new Native.POINT
            {
                X = _settings.EdgeSide == EdgeSide.Left ? panel.Right + gap : panel.Left - gap - pw,
                Y = start ? work.Top + gap : Clamp(work.Top + (work.Height - ph) / 2, work.Top, work.Bottom - ph),
            });
        }
    }

    /// <summary>Выбрали раскладку в меню окна: забываем, куда окно двигали, и ставим по ней.</summary>
    private void ApplyLayout(PopupLayout layout)
    {
        if (_popup.Site is not { } site) return;
        site.Popup = new PopupPlace { Layout = layout };
        PopupPlaceChanged?.Invoke();
        ShowPopup(site);
    }

    /// <summary>Отдаёт страницу сайта из окна (в браузер или на выгрузку); если окно сейчас её показывает — прячет его.</summary>
    public void Release(PinnedSite site)
    {
        if (!_popup.Holds(site)) return;
        if (_popup.Site == site) HidePopup();
        _popup.Release(site);
    }

    /// <summary>
    /// Щелчок где угодно на экране. За пределами окна сервиса и панели — закрываем.
    /// Переключение между приложениями (Alt+Tab) окно не закрывает; щелчок по панели задач — закрывает.
    /// </summary>
    private void OnGlobalClick(Native.POINT p)
    {
        if (!_popup.IsVisible || _popup.MenuOpen) return;
        if (Native.WindowRect(_popup).Contains(p) || _panel.ScreenRect.Contains(p)) return;

        var root = Native.RootWindowAt(p);
        if (Native.BelongsTo(root, Native.Handle(_popup))) return;  // диалоги страницы: выбор файла, печать
        // Выпадающие списки и меню страницы — отдельные окна процесса WebView2.
        if (Native.ProcessName(root).StartsWith("msedgewebview2", StringComparison.OrdinalIgnoreCase)) return;

        CloseAll();
    }

    private Native.POINT PlacePopup(Native.Monitor m, int w, int h)
    {
        var panel = _panel.ScreenRect;
        var gap = (int)Math.Round(10 * m.Scale);
        var work = m.Work;

        static int Clamp(int v, int min, int max) => max < min ? min : Math.Clamp(v, min, max);
        int CenterY() => Clamp(panel.Top + panel.Height / 2 - h / 2, work.Top + gap, work.Bottom - h - gap);
        int CenterX() => Clamp(panel.Left + panel.Width / 2 - w / 2, work.Left + gap, work.Right - w - gap);

        return _settings.EdgeSide switch
        {
            EdgeSide.Left => new Native.POINT { X = panel.Right + gap, Y = CenterY() },
            EdgeSide.Right => new Native.POINT { X = panel.Left - gap - w, Y = CenterY() },
            EdgeSide.Top => new Native.POINT { X = CenterX(), Y = panel.Bottom + gap },
            _ => new Native.POINT { X = CenterX(), Y = panel.Top - gap - h },
        };
    }

    /// <summary>
    /// Прячет окно. Страница остаётся в памяти, скрытой внутри окна.
    /// <paramref name="animate"/>: окно сворачивается обратно в свою иконку на панели.
    /// </summary>
    private PinnedSite? HidePopup(bool animate = false)
    {
        _clicks?.Dispose();
        _clicks = null;
        var flying = false;

        if (_popup.IsVisible && _popup.Site is { } current)
        {
            if (animate && _revealed)
            {
                var from = Native.VisibleRect(_popup);
                var snap = Native.CaptureScreen(from);
                if (snap != null) current.Snapshot = snap;
                var m = _monitors.FirstOrDefault(x => x.Bounds.Contains(new Native.POINT { X = from.Left + from.Width / 2, Y = from.Top + from.Height / 2 }))
                        ?? _panel.Monitor;
                if (m != null && snap != null)
                {
                    _fly.Fly(m, snap, from, _panel.TileRect(current) ?? Center(_panel.ScreenRect), growing: false, CloseMs, _fly.Finish);
                    _panel.BringToTop();
                    flying = true;
                }
                else _fly.Cancel();
            }
            else _fly.Cancel();
        }
        else _fly.Cancel();

        _revealed = false;
        if (_popupShadow.IsVisible) _popupShadow.Hide();
        _panel.ShadowBelow(IntPtr.Zero);
        if (flying)
        {
            // Картинка уже накрыла окно, но может быть ещё не на экране: само окно убираем чуть позже.
            var token = ++_hideToken;
            _hidePending = true;
            After(SwapDelayMs, () =>
            {
                if (token != _hideToken) return;
                _hidePending = false;
                if (_popup.IsVisible && !_revealed) _popup.Hide();
            });
        }
        else if (_popup.IsVisible) _popup.Hide();
        var site = _popup.Site;
        if (site != null) site.IsInPopup = false;
        _popup.Clear();
        return site;
    }

    /// <summary>Прячет всплывающее окно и задвигает панель. Страницы из памяти не выгружаются.</summary>
    public void CloseAll()
    {
        HidePopup(animate: true);
        _panel.Retract();
        _hoverSince = _leftSince = null;
        _previewUntil = default;
    }

    public void Shutdown()
    {
        _timer.Stop();
        HidePopup();
        _popup.Close();
        _popupShadow.Close();
        _fly.Close();
        _panel.Close();
    }
}
