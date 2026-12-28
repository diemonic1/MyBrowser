using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace MyBrowser.Next;

// Этап 9 плана: несколько окон браузера (как MainWindow.Windows.cs WPF-версии). Основное окно создаёт App: оно держит
// приложения, трей, уведомления, загрузки, движок расширений и синхронизацию закладок; крестиком только прячется, если
// открыты другие окна. Дополнительные (Ctrl+N, chrome.windows.create) — со своими вкладками, стартовой, строкой адреса,
// закладками, закреплёнными расширениями и боковой панелью; крестик их закрывает вместе с вкладками.
// После перезапуска возвращаются все окна: где стояли и со своими вкладками (CollectWindows, RestoreWindows).
public sealed partial class MainWindow
{
    /// <summary>Все открытые окна браузера; основное — первое.</summary>
    internal static readonly List<MainWindow> All = new();

    /// <summary>Ни одного окна браузера не видно (все в трее): для всплывающей панели «когда браузер в трее».</summary>
    internal static bool AllHidden => All.All(w => w._closed || !w.AppWindow.IsVisible);
    internal static MainWindow? Primary => All.FirstOrDefault(w => w._isPrimary);

    /// <summary>Окно Windows этого окна браузера (в основном живут невидимые страницы фоновых профилей).</summary>
    internal nint WindowHandle => _hwnd;

    private readonly bool _isPrimary;
    private bool _closed;
    /// <summary>Основное окно спрятали крестиком только потому, что были открыты другие окна (а не «закрывать в трей»).</summary>
    private bool _closedAway;
    /// <summary>Дополнительное окно свернули в трей: «Открыть» из трея (и с панели) возвращает его вместе с основным.</summary>
    private bool _inTray;

    /// <summary>Последнее активное окно — любое и обычное (не инкогнито и не другого профиля).</summary>
    private static MainWindow? _lastActive, _lastRegular;
    /// <summary>Окно, с боковой панели которого открыли попап приложения (или список «⋯»).</summary>
    private static MainWindow? _sidebarWindow;

    /// <summary>Номер окна для расширений (chrome.windows): у основного — <see cref="ExtVw"/>, у дополнительных — следующие.</summary>
    private readonly int _vw;
    private static int _vwSeq = ExtVw;

    private bool Shown => !_closed && AppWindow.IsVisible && _presenter.State != OverlappedPresenterState.Minimized;

    /// <summary>
    /// Обычное окно, с которым сейчас работают: последнее активное из видимых, иначе основное. Окон инкогнито и других профилей здесь не бывает: ссылки из других
    /// программ, приложения, расширения и всё, что программа открывает сама, туда не попадает. Нужны и они — <see cref="FocusedAny"/>.
    /// </summary>
    internal static MainWindow? Focused =>
        _lastRegular is { _closed: false } w && w.AppWindow.IsVisible ? w : Primary;

    /// <summary>Окно на экране: не спрятано в трей, не свёрнуто, не закрыто.</summary>
    internal bool IsOnScreen => !_closed && AppWindow.IsVisible && _presenter.State != Microsoft.UI.Windowing.OverlappedPresenterState.Minimized;

    private static MainWindow? SidebarWindow =>
        _sidebarWindow is { _closed: false } w && w.Shown ? w : Primary;

    /// <summary>Кнопка «⋯» боковой панели: того окна, над чьей кнопкой курсор, иначе окна, где панелью пользовались последним.</summary>
    private static MoreAnchor? AnySidebarMore()
    {
        var p = Native.Cursor();
        foreach (var w in All)
            if (w != SidebarWindow && w.SidebarMoreAnchor() is { } a && a.Rect.Contains(p) && Native.BelongsTo(Native.RootWindowAt(p), w._hwnd))
            {
                _sidebarWindow = w;
                return a;
            }
        return SidebarWindow?.SidebarMoreAnchor();
    }

    // ───────────────────────────── новое окно ─────────────────────────────

    /// <summary>
    /// Открывает ещё одно окно браузера рядом с окном <paramref name="from"/> (оконное — со сдвигом, развёрнутое — развёрнутым на
    /// том же мониторе) или на мониторе под курсором. <paramref name="urls"/> — вкладки нового окна; без них — стартовая страница
    /// с курсором в строке адреса.
    /// </summary>
    /// <param name="monitor">Монитор нового окна («Новое окно на другом мониторе», перенос вкладки на монитор); null — рядом с <paramref name="from"/>.</param>
    /// <param name="adopt">Вкладка, которая переезжает в новое окно (уже убрана из прежнего).</param>
    /// <param name="at">Точка экрана, где отпустили вынесенную вкладку: окно встаёт так, чтобы вкладка оказалась под курсором.</param>
    /// <param name="maximized">Развёрнутым или оконным; null — по настройке «Как открываются новые окна».</param>
    /// <param name="incognito">Окно инкогнито: открытая сессия или новая (<see cref="IncognitoSession"/>).</param>
    /// <param name="profile">Окно этого, не открытого сейчас профиля (MainWindow.ProfileWindow.cs); с паролем — уже расшифрованного, иначе окна не будет.</param>
    /// <param name="showLast">На экране — последняя из <paramref name="urls"/>, а не первая (<see cref="OpenUrls"/>).</param>
    public static MainWindow? OpenWindow(MainWindow? from = null, IReadOnlyList<string>? urls = null, bool focused = true, Native.Monitor? monitor = null,
        BrowserTab? adopt = null, Native.POINT? at = null, bool? maximized = null, bool showLast = false, bool incognito = false,
        ProfileInfo? profile = null)
    {
        if (Primary == null || Session.Profile == null || App.IsExiting || App.IsSwitching) return null;
        MainWindow w;
        if (incognito) TraceIncognito();
        var seat = incognito || profile != null ? new object() : null;
        TabContext? owner = null;
        try
        {
            if (incognito) owner = IncognitoSession.Enter(seat!);
            else if (profile != null)
            {
                owner = OtherProfiles.Enter(profile, seat!);
                // Открыть его сейчас нельзя, или у вкладки прежний владелец (движок не удержался) — в этом окне она была бы чужой.
                if (owner == null || adopt != null && adopt.Context != owner)
                {
                    owner?.Other?.Leave(seat!);
                    return null;
                }
            }
            w = new MainWindow(Session.Ui, primary: false, owner) { _seat = seat };
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (seat == null) return null;
            owner?.Other?.Leave(seat);
            if (!incognito) return null;
            IncognitoSession.Leave(seat);
            SayIncognitoFailed(from);
            return null;
        }
        using var instantly = Motion.Instantly();
        try
        {
            w.CloakUntilDrawn();
            var max = w.PlaceNew(from, monitor, at, maximized ?? Session.Ui.NewWindowsMaximized);
            if (max) w._presenter.Maximize(); // разворачивание само показывает окно
            w.Activate();
            if (focused) Native.SetForegroundWindow(w._hwnd); // открыли из панели задач — окно должно выйти поверх
            else if (from != null) from.BringToFront();
            w.StartSecondary(urls, adopt, showLast);
        }
        catch (Exception ex) { Journal.Log(ex); }
        w.RevealWhenDrawn(front: focused);
        return w;
    }

    /// <summary>
    /// Ставит новое окно; возвращает, разворачивать ли его (как PlaceNew WPF-версии). <paramref name="max"/> — по настройке
    /// «Как открываются новые окна»: развёрнутое — на мониторе окна <paramref name="from"/> (или под курсором), оконное из оконного —
    /// того же размера со сдвигом, вынесенная вкладка — окно под курсором.
    /// </summary>
    private bool PlaceNew(MainWindow? from, Native.Monitor? target, Native.POINT? at, bool max)
    {
        _placing = true;
        try
        {
            var source = from is { Shown: true } ? from : FocusedAny is { Shown: true } f ? f : null;
            var monitors = Native.Monitors();
            if (at is { } p)
            {
                var m = monitors.FirstOrDefault(x => x.Work.Contains(p)) ?? monitors.FirstOrDefault(x => x.IsPrimary);
                if (max)
                {
                    // Развёрнутым — на весь экран того монитора, где вкладку отпустили.
                    if (m != null) CenterOn(m);
                    return true;
                }
                // Оконным — окно обычного размера (как у прежнего, если оно оконное), вкладка — под курсором.
                var k = m?.Scale ?? 1;
                var size = source != null && source._presenter.State != OverlappedPresenterState.Maximized ? source.AppWindow.Size : default;
                var w = size.Width > 300 ? size.Width : (int)(1100 * k);
                var h = size.Height > 200 ? size.Height : (int)(760 * k);
                AppWindow.MoveAndResize(new RectInt32(p.X - (int)(110 * k), p.Y - (int)(16 * k), w, h));
                return false;
            }
            if (target != null)
            {
                CenterOn(target);
                return max;
            }
            Native.Monitor? monitor = null;
            if (source != null)
            {
                if (!max && source._presenter.State != OverlappedPresenterState.Maximized)
                {
                    // Оконное из оконного — того же размера, чуть правее и ниже (как в WPF-версии).
                    var (pos, size) = (source.AppWindow.Position, source.AppWindow.Size);
                    AppWindow.MoveAndResize(new RectInt32(pos.X + 32, pos.Y + 32, size.Width, size.Height));
                    return false;
                }
                monitor = Native.MonitorOf(source._hwnd);
            }
            var cursor = Native.Cursor();
            monitor ??= monitors.FirstOrDefault(m => m.Bounds.Contains(cursor)) ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            if (monitor != null) CenterOn(monitor);
            return max;
        }
        finally { _placing = false; }
    }

    /// <summary>Рамка окна — по центру монитора: развёрнутое окно разворачивается там, где стоит рамка.</summary>
    private void CenterOn(Native.Monitor monitor)
    {
        var work = monitor.Work;
        int w = Math.Min((int)(1280 * monitor.Scale), work.Width - 40), h = Math.Min((int)(820 * monitor.Scale), work.Height - 40);
        AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h));
    }

    /// <summary>Следующий по номеру монитор после того, где стоит окно (по кругу; номера — как в настройках); null — монитор один.</summary>
    private Native.Monitor? NextMonitor()
    {
        var list = NumberedMonitors();
        if (list.Count < 2) return null;
        var current = Native.MonitorOf(_hwnd)?.Handle;
        var i = list.FindIndex(m => m.Handle == current);
        return list[(i + 1) % list.Count]; // окно не нашлось ни на одном (i = -1) — первый
    }

    /// <summary>Пункт «Новое окно» у значка на панели задач, когда аргументы по каналу не дошли (запасной сигнал).</summary>
    public static void NewWindowFromLaunch() => HandleLaunch(new LaunchOptions(null, false, true));

    /// <summary>
    /// Программу запустили ещё раз с аргументами окна (описание — LaunchOptions.cs; как HandleLaunch WPF-версии).
    /// --new-window: ни одного окна на экране — достаточно показать браузер, иначе ещё одно окно (с --monitor — на том мониторе).
    /// --monitor без --new-window: браузер показывается и переезжает на тот монитор. --window-per-monitor: окна туда, где их нет.
    /// --window и --on-monitor: по окну на каждое описание (<see cref="OpenLayout"/>). Адреса без --window — вкладками в том окне, которое показали.
    /// </summary>
    public static void HandleLaunch(LaunchOptions o)
    {
        if (!_launchReady)
        {
            // Ссылку прислали, пока программа ещё запускается, — откроется, когда профиль будет готов.
            _earlyLaunches.Add(o);
            return;
        }
        if (Primary is not { } primary || App.IsExiting || App.IsSwitching) return;
        if (o.Windows.Count > 0)
        {
            OpenLayout(o, starting: false);
            return;
        }
        if (o.PerMonitor)
        {
            if (!Regular.Any(w => w.Shown)) primary.BringToFront();
            OpenWindowsOnFreeMonitors();
            (Focused ?? primary).OpenUrls(o.Urls);
            return;
        }
        var monitor = o.Monitor is { } n ? MonitorByNumber(n) : null;
        if (o.NewWindow)
        {
            if (!Regular.Any(w => w.Shown))
            {
                primary.BringToFront();
                if (monitor != null) primary.MoveToMonitor(monitor);
                primary.OpenUrls(o.Urls);
                return;
            }
            OpenWindow(Focused is { Shown: true } f ? f : Regular.FirstOrDefault(w => w.Shown), o.Urls, monitor: monitor, maximized: monitor != null ? true : null);
            return;
        }
        if (monitor == null && o.Urls.Count > 0)
        {
            // Просто адреса — в окно, с которым работают.
            var window = Focused ?? primary;
            window.BringToFront();
            window.OpenUrls(o.Urls);
            return;
        }
        primary.BringToFront();
        if (monitor != null && Native.MonitorOf(primary._hwnd)?.Handle != monitor.Handle) primary.MoveToMonitor(monitor);
        primary.OpenUrls(o.Urls);
    }

    /// <summary>Основное окно запущено и профиль открыт: раскладка «--window», адреса, «--window-per-monitor» — окна на остальных мониторах.</summary>
    public static void ApplyLaunchArgsAfterStart()
    {
        // Основное окно было закрыто крестиком, а другие вернуть не удалось — браузер не должен остаться без окон.
        if (StartsHidden && !StartsInTray && RegularHidden) Primary?.BringToFront();
        ApplyOwnLaunchArgs();
        _launchReady = true;
        foreach (var early in _earlyLaunches) HandleLaunch(early);
        _earlyLaunches.Clear();
    }

    private static bool _launchReady;
    private static readonly List<LaunchOptions> _earlyLaunches = new();

    private static void ApplyOwnLaunchArgs()
    {
        var o = LaunchOptions.Current;
        if (o.Windows.Count > 0)
        {
            OpenLayout(o, starting: true);
            return;
        }
        Primary?.OpenLaunchUrls(o.Urls);
        if (o.PerMonitor) OpenWindowsOnFreeMonitors();
    }

    /// <summary>
    /// Своя раскладка окон («--window N адрес…», описание — docs/LAUNCH.md). Окна браузера на экране уже есть — их не трогаем, все окна
    /// раскладки новые. Запуск программы или всё в трее — одно из окон раскладки (<see cref="LaunchOptions.MainWindow"/>) занимает основное.
    /// «--on-monitor N» — вкладки в окно, которое уже есть на мониторе N (<see cref="WindowOn"/>), новое — только если его там нет.
    /// </summary>
    /// <param name="starting">Программа только запустилась: основное окно уже стоит на своём мониторе, прошлых вкладок в нём нет.</param>
    private static void OpenLayout(LaunchOptions o, bool starting)
    {
        if (Primary is not { } primary || Session.Profile == null) return;
        var useMain = starting || !Regular.Any(w => w.Shown);
        var mine = useMain ? o.MainWindow : null;
        // «--on-monitor»: свёрнутые окна тоже считаются — основное не переезжает с другого монитора, пока не всё в трее.
        if (!starting && mine is { Existing: true } && !RegularHidden) mine = null;
        MainWindow? first = null;
        if (mine != null)
        {
            first = primary;
            if (!starting)
            {
                primary.BringToFront();
                if (LayoutMonitor(mine) is { } m && Native.MonitorOf(primary._hwnd)?.Handle != m.Handle) primary.MoveToMonitor(m);
            }
            if (mine.Urls.Count > 0 && starting) primary.OpenLaunchUrls(mine.Urls, showLast: mine.Existing);
            else if (mine.Urls.Count > 0) primary.OpenUrls(mine.Urls, reuse: true, showLast: mine.Existing);
            else primary.ShowStart();
        }
        foreach (var item in o.Windows)
        {
            if (ReferenceEquals(item, mine)) continue;
            var monitor = LayoutMonitor(item);
            if (item.Existing && WindowOn(monitor) is { } host)
            {
                host.BringToFront();
                host.OpenUrls(item.Urls, reuse: starting, showLast: true);
                if (first != null && first != host) first.BringToFront(); // работать дальше — в первом окне раскладки
                first ??= host;
                continue;
            }
            var opened = OpenWindow(first ?? Focused, item.Urls, focused: first == null, monitor: monitor,
                maximized: monitor != null ? true : null, showLast: item.Existing);
            first ??= opened;
        }
        if (o.PerMonitor) OpenWindowsOnFreeMonitors();
    }

    /// <summary>
    /// Окно браузера на мониторе для «--on-monitor» (null — монитор не указан, любое): то, с которым работают, иначе видимое, иначе свёрнутое.
    /// Спрятанные в трей не считаются. У свёрнутого Windows называет монитор, где оно было до сворачивания.
    /// </summary>
    private static MainWindow? WindowOn(Native.Monitor? monitor) =>
        Regular.Where(w => !w._closed && w.AppWindow.IsVisible && (monitor == null || Native.MonitorOf(w._hwnd)?.Handle == monitor.Handle))
            .OrderByDescending(w => w.Shown).ThenByDescending(w => w == Focused).FirstOrDefault();

    /// <summary>Монитор окна раскладки; указанного нет (отключён) — основной; не указан — null.</summary>
    private static Native.Monitor? LayoutMonitor(LaunchWindow w) =>
        w.Monitor is { } n ? MonitorByNumber(n) ?? MonitorByNumber(0) : null;

    /// <summary>Открывает адреса вкладками: первый — на экране, остальные — за ним по порядку в фоне.</summary>
    /// <param name="reuse">Вкладка с первым адресом уже есть (вернулась с прошлого раза) — открыть её, а не вторую такую же; остальные так же.</param>
    /// <param name="showLast">На экране — последний адрес, а не первый («--on-monitor»); порядок вкладок тот же.</param>
    private void OpenUrls(IReadOnlyList<string> urls, bool reuse = false, bool showLast = false)
    {
        BrowserTab? last = null;
        for (var i = 0; i < urls.Count; i++)
        {
            var url = urls[i];
            var show = i == (showLast ? urls.Count - 1 : 0);
            var tab = reuse ? _strip.Tabs.FirstOrDefault(t => t.Context == WindowContext && SameAddress(t.Url, url)) : null;
            if (tab != null)
            {
                if (show) Activate(tab);
            }
            else tab = show ? OpenTab(url, WindowContext, activate: true, after: last) : OpenBackgroundTab(url, null, WindowContext, last);
            last = tab;
        }
    }

    /// <summary>Стартовая страница на экране; в режиме «сколько угодно» — уже открытая стартовая вкладка, если она есть.</summary>
    private void ShowStart()
    {
        if (_ui.StartMode == StartTabMode.Multiple && _active is { IsSettings: false } a && a.Context == WindowContext && UrlUtil.IsStartPage(a.Url, _ui.StartUrl)) return;
        if (_ui.StartMode == StartTabMode.Multiple && RestoredStart() is { } tab) Activate(tab);
        else OpenStart(focusAddress: false);
    }

    private BrowserTab? RestoredStart() =>
        _strip.Tabs.FirstOrDefault(t => t != _active && !t.IsSettings && t.Context == WindowContext && UrlUtil.IsStartPage(t.Url, _ui.StartUrl));

    /// <summary>
    /// Адреса из аргументов запуска — в основном окне. Прошлые вкладки не вернулись, а стартовых может быть сколько угодно — окно открылось
    /// с одной стартовой вкладкой: рядом с тем, что просили, она лишняя.
    /// </summary>
    private void OpenLaunchUrls(IReadOnlyList<string> urls, bool showLast = false)
    {
        var start = LaunchOptions.RestoresSession || urls.Count == 0 ? null : _active;
        OpenUrls(urls, reuse: true, showLast: showLast);
        if (start == null || start == _active || urls.Any(u => SameAddress(u, start.Url))) return;
        _recent.Remove(start);
        RemoveTab(start);
    }

    private static bool SameAddress(string a, string b) =>
        Uri.TryCreate(a, UriKind.Absolute, out var x) && Uri.TryCreate(b, UriKind.Absolute, out var y)
        && x.AbsoluteUri.TrimEnd('/') == y.AbsoluteUri.TrimEnd('/');

    /// <summary>«--window-per-monitor»: развёрнутое окно на каждый монитор, где окна браузера ещё нет.</summary>
    private static void OpenWindowsOnFreeMonitors()
    {
        foreach (var m in NumberedMonitors())
        {
            var taken = Regular.Any(w => w.Shown && Native.MonitorOf(w._hwnd)?.Handle == m.Handle);
            if (!taken) OpenWindow(Focused, monitor: m, maximized: true, focused: false);
        }
    }

    /// <summary>Переносит окно на монитор, по центру; развёрнутое остаётся развёрнутым (как MoveToMonitor WPF-версии).</summary>
    private void MoveToMonitor(Native.Monitor m)
    {
        if (_pageFullScreen) return;
        if (_maximizeOnShow)
        {
            CenterOn(m); // окно ещё ни разу не показывали — развернётся там при показе
            return;
        }
        var maximized = _presenter.State == OverlappedPresenterState.Maximized;
        _placing = true;
        try
        {
            if (maximized) _presenter.Restore();
            var size = AppWindow.Size;
            var work = m.Work;
            int w = Math.Min(Math.Max(size.Width, (int)(760 * m.Scale)), work.Width - 40), h = Math.Min(Math.Max(size.Height, (int)(480 * m.Scale)), work.Height - 40);
            AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h));
            if (maximized) _presenter.Maximize();
        }
        finally { _placing = false; }
        RememberPlace();
    }

    /// <summary>Основное окно показали из трея (или с панели): свёрнутые в трей дополнительные окна возвращаются тоже.</summary>
    private static void ShowTrayWindows()
    {
        foreach (var w in All.Where(w => !w._isPrimary && w._inTray && !w._closed).ToList())
        {
            w._inTray = false;
            w._builtHidden = false;
            try
            {
                if (w._maximizeOnShow)
                {
                    w._maximizeOnShow = false;
                    w.CloakUntilDrawn();
                    w._presenter.Maximize(); // вернулось после перезапуска сразу в трей: показывается впервые
                }
                else w.AppWindow.Show(false);
            }
            catch (Exception ex) { Journal.Log(ex); }
            w.RevealWhenDrawn();
        }
    }

    /// <summary>Запуск дополнительного окна: движок, приложения и расширения уже работают у основного.</summary>
    private void StartSecondary(IReadOnlyList<string>? urls, BrowserTab? adopt = null, bool showLast = false, WindowState? restore = null)
    {
        if (Session.Profile is { } profile) ShowProfileBadge(profile);
        _sites = AppsHere;
        RebuildSidebar();
        UpdateBell();
        var home = CreateHome();
        if (adopt == null && (!IsRegular || restore != null)) StartOpening();
        OpenFrame();
        RenderBookmarks(); // закладки прочитаны до появления окна: события «изменились» для него не будет
        RenderExtensionsBar();
        UpdateSyncButton();
        UpdateDownloadsButton();
        OpenFirst();
        _ = StartHomeAsync(home); // последней: если открыта вкладка, стартовая уступает ей очередь
        return;

        void OpenFirst()
        {
            if (adopt != null)
            {
                FirstPageReady(); // её страница уже загружена
                AdoptTab(adopt);
                return;
            }
            if (restore != null)
            {
                RestoreTabs(restore.Tabs, restore.Active);
                return;
            }
            var list = urls?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList() ?? [];
            if (list.Count == 0)
            {
                OpenStart(focusAddress: false);
                return;
            }
            OpenUrls(list, showLast: showLast);
        }
    }

    // ───────────────────────────── закрытие ─────────────────────────────

    /// <summary>Дополнительное окно закрыли: его страницы закрываются; было последним, а основное спрятано крестиком — выход.</summary>
    private void OnSecondaryClosed()
    {
        if (_closed) return;
        _closed = true;
        All.Remove(this);
        if (_lastActive == this) _lastActive = null;
        if (_lastRegular == this) _lastRegular = null;
        if (_sidebarWindow == this)
        {
            _edge?.ClosePopup();
            _sidebarWindow = null;
        }
        IncognitoSession.CancelDownloadsWithout(SessionSeats);
        // Уйти от владельца окно обязано при любой ошибке: иначе профиль с паролем остался бы расшифрованным, а сессия инкогнито — открытой.
        Steps.Each(ReleasePages, () =>
        {
            if (_seat is not { } seat) return;
            if (_owner?.Other is { } other) other.Leave(seat);
            else IncognitoSession.Leave(seat);
        });
        if (App.IsExiting) return;
        Session.SaveSoon(); // вкладки закрытого окна больше не сохраняются
        ExtStateChanged();
        // Дополнительные окна в трее тоже считаются открытыми: программа остаётся, их вернёт «Открыть» из трея.
        if (!App.IsSwitching && Primary is { _closedAway: true } p && !p.AppWindow.IsVisible && !_ui.CloseToTray
            && !All.Any(w => !w._isPrimary && (w.AppWindow.IsVisible || w._inTray)))
            App.ExitApp();
    }

    /// <summary>Закрывает страницы окна (вкладки и стартовую) и всё, что висит над ними.</summary>
    private void ReleasePages()
    {
        // Ошибка в панелях не мешает закрыть страницы: каждая держит своего владельца.
        Steps.Each(
            () => _history?.Hide(),
            HideSuggestions,
            CloseBookmarkPanels,
            () => _downloadsPanel?.Hide(),
            () => _notifyPanel?.Hide(),
            () => _extPanel?.Hide(),
            () => _extPopup?.Close(),
            () => _extSide?.Close(),
            CloseSiteDataView,
            () => _audioTimer?.Stop(),
            ForgetFrame); // замеры стартовой для окрашивания рамки останавливаются
        foreach (var tab in _strip.Tabs.ToList())
        {
            try { RemoveTab(tab); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        var home = _home;
        _home = null;
        _homeEngine = 0;
        if (home == null) return;
        _pages.Children.Remove(home);
        try { home.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Закрывает все дополнительные окна профиля (смена профиля). Вкладки к этому моменту уже сохранены. Окна инкогнито и других профилей остаются.</summary>
    /// <param name="monitor">Монитор окна, из которого меняют профиль: основное окно (оно остаётся одно) переходит туда; null — не двигать.</param>
    public static void CloseSecondaries(Native.Monitor? monitor = null)
    {
        var wasShown = Regular.Any(w => !w._isPrimary && w.Shown);
        foreach (var w in Regular.Where(w => !w._isPrimary).ToList())
        {
            try { w.Close(); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        // Работали в дополнительном окне, а основное спрятано: после смены профиля браузер не должен пропасть с экрана.
        if (App.IsExiting || Primary is not { } p) return;
        if (monitor == null || Native.MonitorOf(p._hwnd)?.Handle == monitor.Handle)
        {
            if (wasShown && !p.Shown) p.BringToFront();
            return;
        }
        p.CloakUntilDrawn(); // ни спрятанное окно на прежнем мониторе, ни старый вид на новом не мелькнут
        try
        {
            p.LeavePageFullScreen();
            if (p._maximizeOnShow) p.MoveToMonitor(monitor); // ещё не показывали — развернётся сразу там
            if (!p.Shown) p.BringToFront();
            if (Native.MonitorOf(p._hwnd)?.Handle != monitor.Handle) p.MoveToMonitor(monitor);
        }
        catch (Exception ex) { Journal.Log(ex); }
        p.BringToFront();
        p.RevealWhenDrawn(front: true);
    }

    /// <summary>Монитор окна, из которого сейчас меняют профиль; null — профиль открывают не из окна (запуск, падение движка, трей).</summary>
    internal static Native.Monitor? SwitchMonitor { get; set; }

    /// <summary>Монитор окна, с которым работают; null — ни одного на экране.</summary>
    internal static Native.Monitor? FocusedMonitor() => FocusedAny is { Shown: true } w ? Native.MonitorOf(w._hwnd) : null;

    /// <summary>
    /// Вернулись в профиль, где было несколько окон: основное — туда, где стояло в нём, иначе оно встало бы на одном мониторе с дополнительным.
    /// Если на мониторе, с которого меняли профиль, ни одно из окон не появится, — основное остаётся на нём.
    /// </summary>
    private void ReturnToPlace(List<WindowState> windows)
    {
        if (SwitchMonitor is not { } from || windows.Count < 2 || windows[0].Place is not { } place || !Shown) return;
        var monitors = Native.Monitors();
        Native.Monitor? Of(WindowPlace p) => monitors.FirstOrDefault(m => m.Bounds.Contains(new Native.POINT { X = p.MonitorX, Y = p.MonitorY }));
        if (!windows.Any(w => w is { Minimized: false, InTray: false, Place: { } p } && Of(p)?.Handle == from.Handle)) return;
        if (Of(place) is not { } monitor || monitor.Handle == Native.MonitorOf(_hwnd)?.Handle) return;
        var front = Native.GetForegroundWindow() == _hwnd;
        CloakUntilDrawn(); // на другом мониторе окно появится уже с новым профилем
        try
        {
            if (place.Maximized)
            {
                MoveToMonitor(monitor);
                if (_presenter.State != OverlappedPresenterState.Maximized) _presenter.Maximize();
                return;
            }
            _placing = true;
            bool placed;
            try
            {
                if (_presenter.State == OverlappedPresenterState.Maximized) _presenter.Restore();
                placed = PlaceNormal(place);
            }
            finally { _placing = false; }
            if (!placed) MoveToMonitor(monitor);
            RememberPlace();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { RevealWhenDrawn(front); }
    }

    /// <summary>Выход: страницы всех окон закрываются штатно (движок дописывает данные), окна закрываются.</summary>
    public static void ShutdownAll()
    {
        TabGhost.Close();
        PageWindow.CloseAll();
        foreach (var w in All.Where(w => !w._isPrimary).ToList())
        {
            try { w.Close(); } // страницы закрывает OnSecondaryClosed
            catch (Exception ex) { Journal.Log(ex); }
        }
        Primary?.Shutdown();
    }

    /// <summary>Прячет все окна браузера (выход с профилем с паролем: окна уходят сразу, профиль запечатывается после).</summary>
    public static void HideAll()
    {
        PageWindow.HideAll();
        foreach (var w in All.ToList())
            try { w.AppWindow.Hide(); } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Программа закрывается, но ещё синхронизируется: спрятанные страницы не должны звучать.</summary>
    public static void MuteAll()
    {
        foreach (var w in All.ToList())
            foreach (var t in w._strip.Tabs)
                try { if (t.View.CoreWebView2 is { } core) core.IsMuted = true; } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Закрывает вкладки, о которых попросило другое устройство; вернуть их можно как обычно — Ctrl+Shift+T.</summary>
    public static void CloseAsked(IReadOnlyList<TabRequest> asked)
    {
        foreach (var w in Regular.Where(w => !w._closed).ToList())
            foreach (var t in w._strip.Tabs.Where(t => t.Context.Other == null && asked.Any(r => r.Id == t.Id && r.Url == t.Url)).ToList())
                w.CloseTab(t);
    }

    // ───────────────────────────── вкладки всех окон ─────────────────────────────

    /// <summary>Вкладки для сохранения: сначала основного окна, потом остальных (как в WPF-версии); номер открытой — у основного.</summary>
    private static (List<TabState> Tabs, int Active) CollectAllTabs()
    {
        var states = new List<TabState>();
        var active = -1;
        foreach (var w in Regular.OrderBy(w => w._isPrimary ? 0 : 1))
        {
            if (w._closed) continue;
            // Вкладка «Настройки» тоже возвращается после перезапуска (как в WPF-версии) — одна, из основного окна.
            foreach (var t in w._strip.Tabs.Where(t => IsSaved(t) || (t.IsSettings && w._isPrimary)))
            {
                if (w._isPrimary && t == w._active) active = states.Count;
                states.Add(new TabState { Id = t.Id, Url = t.Url, Title = t.Title });
            }
        }
        return (states, active);
    }

    /// <summary>Окна для сохранения: где стоят и свои вкладки по порядку; первое — основное.</summary>
    private static List<WindowState> CollectWindows()
    {
        var states = new List<WindowState>();
        foreach (var w in Regular.Where(w => !w._closed).OrderBy(w => w._isPrimary ? 0 : 1))
        {
            var state = new WindowState { InTray = w._inTray, Front = w == _lastRegular };
            try
            {
                w.RememberPlace();
                state.Minimized = w._presenter.State == OverlappedPresenterState.Minimized;
            }
            catch (Exception ex) { Journal.Log(ex); } // окно уже закрывается — остаётся последнее известное место
            state.Place = w._isPrimary ? Session.Config.MainWindow : w._place;
            foreach (var t in w._strip.Tabs.Where(t => IsSaved(t) || t.IsSettings || t.Context.Other is { } o && OtherProfileTabs.CanRemember(o.Profile) && IsSaved(t.Url)))
            {
                if (t == w._active) state.Active = state.Tabs.Count;
                state.Tabs.Add(t is { IsSettings: false, Context.Other: { } other }
                    ? OtherProfileTabs.Save(other.Profile.Id, t.Id, t.Url, t.Title, t.Reaction) // и когда его данные уже отпущены: профиль меняют на него
                    : new TabState { Id = t.Id, Url = t.Url, Title = t.Title, Reaction = t.Reaction });
            }
            states.Add(state);
        }
        Session.Config.SeveralWindows = states.Count > 1;
        Session.Config.MainWindowAway = states.Count > 1 && Primary is { _closedAway: true };
        return states;
    }

    /// <summary>
    /// Возвращает дополнительные окна открытого профиля — туда, где стояли, со своими вкладками (после перезапуска, смены профиля, падения движка).
    /// При запуске в трей они тоже ждут в трее и появятся вместе с основным.
    /// </summary>
    public static void RestoreWindows()
    {
        // Последними — окна этого профиля, что были открыты рядом с прежним: с одним из них только что работали.
        var saved = _windowsToRestore.Concat(Handover.Take(Session.Profile?.Id)).ToList();
        _windowsToRestore = new();
        DropHandover();
        MainWindow? front = null;
        foreach (var state in saved)
        {
            try
            {
                var hidden = _launchReady ? state.InTray && RegularHidden : StartsInTray;
                var w = new MainWindow(Session.Ui, primary: false);
                w.Reopen(state, hidden);
                if (state.Front && w.Shown) front = w;
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
        if (saved.Count == 0) return;
        // Поверх остальных — окно, с которым работали последним.
        front ??= Primary is { Shown: true } p ? p : null;
        if (front == null) return;
        front.Activate();
        front._frontOnReveal = true;
        Native.SetForegroundWindow(front._hwnd);
    }

    private void Reopen(WindowState state, bool hidden)
    {
        _place = state.Place;
        var max = true;
        _placing = true;
        try
        {
            if (state.Place is { } place)
            {
                max = !PlaceNormal(place);
                if (max)
                {
                    var center = new Native.POINT { X = place.MonitorX, Y = place.MonitorY };
                    var monitors = Native.Monitors();
                    // Того монитора больше нет — на основном.
                    if ((monitors.FirstOrDefault(m => m.Bounds.Contains(center)) ?? monitors.FirstOrDefault(m => m.IsPrimary)) is { } monitor) CenterOn(monitor);
                    max = place.Maximized;
                }
            }
        }
        finally { _placing = false; }
        if (hidden)
        {
            _inTray = true;
            _maximizeOnShow = max;
            ActivateHidden();
        }
        else if (state.Minimized)
        {
            Native.Cloak(_hwnd, true); // не мелькнуть на экране по пути на панель задач
            Activate();
            if (max) _presenter.Maximize();
            _presenter.Minimize();
            Native.Cloak(_hwnd, false);
        }
        else
        {
            CloakUntilDrawn();
            if (max) _presenter.Maximize();
            Activate();
        }
        StartSecondary(null, restore: state);
        RevealWhenDrawn();
    }

    // ───────────────────────────── перенос вкладок между окнами (этап 10) ─────────────────────────────

    /// <summary>Окно, где вкладка сейчас (её могли перенести из этого окна); null-вкладка (стартовая) — это окно.</summary>
    private MainWindow Host(BrowserTab? tab) => tab?.Owner is { _closed: false } o ? o : this;

    /// <summary>«Настройки» — не страница движка, их не переносят.</summary>
    private static bool CanMove(BrowserTab tab) => !tab.IsSettings && !tab.Removed;

    /// <summary>
    /// Единственную вкладку дополнительного окна некуда выносить «в новое окно»: окно и так одно с ней. Вкладку инкогнито из обычного окна —
    /// есть куда: новое окно будет окном инкогнито.
    /// </summary>
    private bool IsLoneTab(BrowserTab tab) => !_isPrimary && _strip.Tabs.Count == 1 && _strip.Tabs[0] == tab && tab.Context.IsIncognito == IsIncognito;

    /// <summary>Из дополнительного окна унесли последнюю вкладку — оно закрывается.</summary>
    private void CloseIfEmpty()
    {
        if (!_isPrimary && _strip.Tabs.Count == 0) DispatcherQueue.TryEnqueue(() => { if (!_closed && _strip.Tabs.Count == 0) Close(); });
    }

    /// <summary>Вкладка уходит из этого окна в другое: страница не закрывается, обработчики переходят к новому окну (<see cref="Host"/>).</summary>
    private void DetachTab(BrowserTab tab)
    {
        if (tab == _active) LeavePageFullScreen();
        tab.Settling = true;
        tab.SettleVersion++;
        ActivateInsteadOf(tab, leaving: true);
        _retryTabs.Remove(tab);
        if (_backgroundTail == tab) _backgroundTail = null;
        _strip.Detach(tab);
        _pages.Children.Remove(tab.View);
        tab.IsActive = false;
        UpdateAutoReloadLabel();
    }

    /// <summary>Вкладка переезжает в это окно (из другого) и открывается; <paramref name="index"/> &lt; 0 — в конец полосы.</summary>
    private void AdoptTab(BrowserTab tab, int index = -1)
    {
        tab.Owner = this;
        // В обычном окне вкладка инкогнито держит сессию сама, в окне инкогнито — окно; прежнее окно ещё держит свою.
        if (tab.Context.IsIncognito && !IsIncognito) IncognitoSession.Enter(tab);
        else IncognitoSession.Leave(tab);
        tab.IsActive = false;
        tab.NewCell();
        tab.View.Visibility = Visibility.Collapsed;
        _pages.Children.Add(tab.View);
        PageHost.MoveTo(tab.View, _hwnd); // до фокуса: иначе щелчок по странице поднимал бы прежнее окно
        _strip.Add(tab, index < 0 ? _strip.Tabs.Count : Math.Min(index, _strip.Tabs.Count));
        if (tab.AutoReloadSeconds > 0)
        {
            _autoReloadTimer ??= CreateAutoReloadTimer();
            if (!_autoReloadTimer.IsRunning) _autoReloadTimer.Start();
        }
        tab.Settling = true;
        Activate(tab);
        _ = SettleAsync(tab);
        UpdateAudio(tab);
        ExtStateChanged();
        Session.SaveSoon();
    }

    /// <summary>
    /// Показывает перенесённую страницу не сразу, а когда движок успел её спрятать. WebView2 из WinUI передаёт движку «спрячь» с задержкой
    /// 200 мс; страница, показанная в новом окне раньше, для движка не пряталась вовсе — он не рисовал её в новое место, и окно
    /// оставалось чёрным до переключения вкладок (docs/ARCHITECTURE.md, п. 49).
    /// </summary>
    private async Task SettleAsync(BrowserTab tab)
    {
        var version = ++tab.SettleVersion;
        try
        {
            await Task.Delay(260);
            for (var i = 0; i < 40 && !tab.View.IsLoaded; i++) await Task.Delay(50); // новое окно ещё открывается
            if (version != tab.SettleVersion || tab.Removed) return; // за это время перенесли ещё раз
            tab.Settling = false;
            var w = Host(tab);
            if (w._closed || w._active != tab) return;
            tab.View.Visibility = Visibility.Visible;
            w.FocusAttachedPage(tab.View);
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { if (version == tab.SettleVersion) tab.Settling = false; }
    }

    /// <summary>Переносит вкладку в окно <paramref name="to"/> и показывает его.</summary>
    private void MoveTabTo(BrowserTab tab, MainWindow to, int index = -1)
    {
        DetachTab(tab);
        to.AdoptTab(tab, index);
        to.BringToFront();
    }

    /// <summary>Можно ли этой вкладке в это окно (<see cref="TabMoves"/>).</summary>
    private bool Accepts(BrowserTab tab) => IsRegular
        || TabMoves.CanJoin(tab.Context.Kind, tab.Context.Profile?.Id, WindowContext.Kind, WindowContext.Profile?.Id) && tab.Context == WindowContext;

    /// <summary>
    /// Над полосой вкладок какого окна точка экрана (вкладку тащат туда); null — ни одного. Окна могут стоять друг над другом — берётся верхнее:
    /// оно может вкладку и не принять (<see cref="Accepts"/>).
    /// </summary>
    private MainWindow? DropTarget(Native.POINT p)
    {
        var under = new List<MainWindow>();
        foreach (var w in All)
        {
            if (w == this || !w.Shown || w._inTray || w._strip.XamlRoot == null) continue;
            var r = Native.ElementRect(w._strip, w._hwnd);
            if (p.X >= r.Left - 10 && p.X < r.Right + 10 && p.Y >= r.Top - 10 && p.Y < r.Bottom + 10) under.Add(w);
        }
        if (under.Count < 2) return under.FirstOrDefault();
        var top = Native.Highest(under.Select(w => w._hwnd).ToList());
        return under.FirstOrDefault(w => w._hwnd == top) ?? under[0];
    }

    /// <summary>Вкладку тащат за пределами полосы: за курсором — её копия с подписью, что будет, если отпустить.</summary>
    private void OnTabDraggedOutside(BrowserTab tab)
    {
        if (!CanMove(tab)) return;
        var hint = DropTarget(Native.Cursor()) is { } target
            ? target.Accepts(tab) ? L.T("tabs.drop_to_window")
                : target.IsOther ? L.T("tabs.drop_to_profile_denied", ("name", target.WindowContext.Name)) : L.T("tabs.drop_to_incognito_denied")
            : IsLoneTab(tab) ? null : tab.Context.IsIncognito && !IsIncognito ? L.T("common.open_in_incognito_window") : L.T("tabs.open_in_new_window");
        TabGhost.Show(tab, _strip.TabWidth, _strip.DragGrab, hint, Math.Clamp(_ui.TabTextSize, 9, 18),
            _strip.SpecialOwner(tab), _ui.SpecialTabs ?? SpecialTabStyle.Outline);
    }

    /// <summary>
    /// Вкладку отпустили за пределами полосы (как DropTabOutside WPF-версии): над полосой другого окна — переезжает туда
    /// (дополнительное окно, оставшееся без вкладок, закрывается), иначе — открывается новым окном там, где её отпустили. Окно инкогнито и окно
    /// другого профиля чужую вкладку не принимают — она остаётся на месте. Вынесенная вкладка инкогнито — всегда окно инкогнито, а из окна другого
    /// профиля — ещё одно его окно.
    /// </summary>
    private void OnTabDroppedOutside(BrowserTab tab)
    {
        TabGhost.Hide();
        if (!CanMove(tab) || !_strip.Tabs.Contains(tab)) return;
        var p = Native.Cursor();
        if (DropTarget(p) is { } target)
        {
            if (!target.Accepts(tab)) return;
            MoveTabTo(tab, target, target._strip.IndexAt(p, target._hwnd));
            CloseIfEmpty();
            return;
        }
        if (IsLoneTab(tab)) return;
        DetachTab(tab);
        if (OpenWindow(this, adopt: tab, at: p, incognito: tab.Context.IsIncognito, profile: SameOwner) == null) AdoptTab(tab); // окно не открылось — вкладка остаётся здесь
        else CloseIfEmpty();
    }

    /// <summary>
    /// «Перенести на другой монитор» в меню вкладки: в окно браузера, которое там уже открыто, или в новое развёрнутое.
    /// Была единственной — здесь остаётся стартовая, окно не закрывается (как в WPF-версии).
    /// </summary>
    private void MoveTabToOtherMonitor(BrowserTab tab)
    {
        if (!CanMove(tab) || !_strip.Tabs.Contains(tab) || NextMonitor() is not { } m) return;
        // Вкладке инкогнито или другого профиля лучше её собственное окно, но подойдёт и обычное.
        var there = All.Where(w => w != this && w.Accepts(tab) && w.Shown && !w._inTray && Native.MonitorOf(w._hwnd)?.Handle == m.Handle)
            .OrderByDescending(w => w.WindowContext == tab.Context).FirstOrDefault();
        if (there != null)
        {
            MoveTabTo(tab, there);
            return;
        }
        DetachTab(tab);
        if (OpenWindow(this, monitor: m, adopt: tab, maximized: true, incognito: tab.Context.IsIncognito, profile: SameOwner) == null) AdoptTab(tab);
    }
}
