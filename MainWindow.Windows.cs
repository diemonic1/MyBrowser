using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;

namespace MyBrowser;

// ───────────────────────────── АРГУМЕНТЫ ЗАПУСКА MyBrowser.exe ─────────────────────────────
//
//   --monitor N            Открыть окно браузера на мониторе N. Мониторы нумеруются слева направо: 1 — самый левый
//                          (так же, как в настройках «Где открывать окно браузера»). «--monitor primary» или «0» — основной.
//                          Окно показывается сразу, даже если включено «Запускаться свёрнутым в трей».
//                          Программа уже запущена — её окно переезжает на этот монитор.
//   --window-per-monitor   По одному окну браузера на каждом мониторе: основное — на основном мониторе, на остальных —
//                          дополнительные окна. Программа уже запущена — окна добавляются только туда, где их нет.
//   --new-window           Ещё одно окно браузера (пункт «Новое окно» в меню значка на панели задач). Вместе с
//                          --monitor N — новое окно на мониторе N.
//   --exit                 Штатно закрыть запущенную программу (страницы успевают сохранить данные). См. App.xaml.cs.
//   --export путь          Сохранить все данные в архив. --import путь — загрузить их из архива. См. DataTransfer.cs.
//   --selftest             Самотест попапов и настроек, журнал — в selftest.log.
//
// Работает одна копия программы: повторный запуск с этими аргументами передаёт их уже запущенной копии
// (через именованный канал, см. App.SendToRunning) и сразу выходит.

/// <summary>Разобранные аргументы запуска (описание — в начале MainWindow.Windows.cs).</summary>
public sealed record LaunchOptions(int? Monitor, bool PerMonitor, bool NewWindow)
{
    public static LaunchOptions Parse(IReadOnlyList<string> args)
    {
        int? monitor = null;
        bool perMonitor = false, newWindow = false;
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i].Trim();
            var lower = a.ToLowerInvariant();
            if (lower == "--window-per-monitor") perMonitor = true;
            else if (lower == "--new-window") newWindow = true;
            else if (lower == "--monitor" && i + 1 < args.Count) monitor = ParseMonitor(args[++i]);
            else if (lower.StartsWith("--monitor=")) monitor = ParseMonitor(a["--monitor=".Length..]);
        }
        return new LaunchOptions(monitor, perMonitor, newWindow);
    }

    private static int? ParseMonitor(string value)
    {
        value = value.Trim().ToLowerInvariant();
        if (value is "primary" or "main" or "основной") return 0;
        return int.TryParse(value, out var n) && n >= 0 ? n : null;
    }

    /// <summary>Есть что передать уже запущенной копии (иначе ей хватает сигнала «покажись»).</summary>
    public bool HasWindowRequest => Monitor != null || PerMonitor || NewWindow;

    /// <summary>Окно нужно показать сразу, даже при «Запускаться свёрнутым в трей».</summary>
    public bool ForcesShow => Monitor != null || PerMonitor;

    /// <summary>Аргументы этого запуска.</summary>
    public static LaunchOptions Current { get; } = Parse(Environment.GetCommandLineArgs().Skip(1).ToList());
}

/// <summary>Несколько окон браузера и монитор, на котором открывается окно.</summary>
public partial class MainWindow
{
    /// <summary>Все открытые окна браузера; первое — основное.</summary>
    private static readonly List<MainWindow> AllWindows = new();
    /// <summary>Основное окно: его создаёт App, оно держит приложения, трей и всплывающую панель; крестиком только прячется.</summary>
    private static MainWindow? _primaryWindow;
    /// <summary>Окно, от боковой панели которого открыли попап приложения.</summary>
    private static MainWindow? _sidebarWindow;
    /// <summary>Где было основное окно (сохраняется в config.json).</summary>
    private static WindowPlace? _mainPlace;

    private readonly bool _isPrimary;
    /// <summary>Основное окно спрятали крестиком, потому что были открыты другие окна (а не «свернуть в трей»).</summary>
    private bool _closedAway;
    /// <summary>Вкладка, которую новое окно забирает себе при открытии (вынесли из другого окна).</summary>
    private BrowserTab? _adoptTab;
    /// <summary>Монитор, на котором окно должно появиться при первом показе (проверка — EnsureOnTargetMonitor).</summary>
    private Native.Monitor? _targetMonitor;
    private bool _placing;
    /// <summary>Каким окно должно стать при первом показе: развёрнутым или оконным (проверка — SyncShownState).</summary>
    private bool? _wantMaximized;

    private static LaunchOptions LaunchArgs => LaunchOptions.Current;

    /// <summary>Мониторы по порядку слева направо — номера те же, что в настройках и в «--monitor N».</summary>
    public static List<Native.Monitor> NumberedMonitors() =>
        Native.Monitors().OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();

    private static Native.Monitor? MonitorByNumber(int number)
    {
        if (number == 0) return Native.Primary();
        var list = NumberedMonitors();
        return number >= 1 && number <= list.Count ? list[number - 1] : null;
    }

    /// <summary>Окно, в котором сейчас вкладка или страница (вкладку можно перетащить в другое окно).</summary>
    private static MainWindow? WindowOf(PageHost host) =>
        AllWindows.FirstOrDefault(w => w._home == host || host is BrowserTab t && w._tabs.Contains(t))
        ?? AllWindows.FirstOrDefault(w => w.ContentHost.Children.Contains(host.View));

    // ───────────────────────────── монитор основного окна ─────────────────────────────

    /// <summary>
    /// Куда поставить основное окно при запуске: аргумент --monitor, иначе настройка «Где открывать окно браузера».
    /// Запуск свёрнутым в трей на это не влияет: рамка окна уже стоит на нужном мониторе, и из трея оно развернётся там же.
    /// </summary>
    private void PlaceAtStartup()
    {
        Native.Monitor? monitor = null;
        WindowPlace? place = null;
        if (LaunchArgs.Monitor is { } n) monitor = MonitorByNumber(n);
        else if (LaunchArgs.PerMonitor) monitor = Native.Primary();
        else if (_ui.WindowMonitor == WindowMonitorMode.Remember) place = _mainPlace;
        else if (_ui.WindowMonitor == WindowMonitorMode.Specific) monitor = MonitorByNumber(_ui.WindowMonitorNumber);
        if (monitor == null && place == null) return; // как раньше: развёрнуто на основном мониторе

        // Оконное место — оконным ещё до показа (см. OpenWindow: иначе Windows считает окно развёрнутым).
        if (place is { Maximized: false } && FindNormalPlace(place) != null)
        {
            SetState(WindowState.Normal);
            if (WindowState != WindowState.Minimized) _wantMaximized = false;
        }
        SourceInitialized += (_, _) => ApplyPlace(monitor, place);
    }

    private void ApplyPlace(Native.Monitor? monitor, WindowPlace? place)
    {
        var monitors = Native.Monitors();
        Native.Monitor? OnScreen(int x, int y) => monitors.FirstOrDefault(m => m.Work.Contains(new Native.POINT { X = x, Y = y }));

        _placing = true;
        try
        {
            if (place != null)
            {
                if (FindNormalPlace(place) is { } m)
                {
                    _targetMonitor = m;
                    Native.MoveOnly(this, place.Left, place.Top, place.Width, place.Height);
                    SetState(WindowState.Normal);
                    return;
                }
                monitor = OnScreen(place.MonitorX, place.MonitorY); // монитор могли отключить — тогда как обычно
                if (monitor == null) return;
            }
            if (monitor == null) return;
            _targetMonitor = monitor;
            CenterOn(monitor);
            SetState(WindowState.Maximized);
        }
        finally { _placing = false; }
    }

    /// <summary>Монитор, на котором можно восстановить оконное место окна; null — место развёрнутое или монитор отключён.</summary>
    private static Native.Monitor? FindNormalPlace(WindowPlace place) =>
        place is { Maximized: false, Width: > 200, Height: > 150 }
            ? Native.Monitors().FirstOrDefault(m => m.Work.Contains(new Native.POINT { X = place.Left + 40, Y = place.Top + 20 }))
            : null;

    /// <summary>Свёрнутое (запуск в трей) окно не разворачиваем, а запоминаем, каким его показать из трея.</summary>
    private void SetState(WindowState state)
    {
        if (WindowState == WindowState.Minimized) _lastState = state;
        else WindowState = state;
    }

    /// <summary>Ставит оконную рамку по центру монитора (развёрнутое окно разворачивается на том мониторе, где рамка).</summary>
    private void CenterOn(Native.Monitor m, double width = 1280, double height = 820)
    {
        var k = m.Scale;
        var w = Math.Min((int)(width * k), m.Work.Width - 40);
        var h = Math.Min((int)(height * k), m.Work.Height - 40);
        Native.MoveOnly(this, m.Work.Left + (m.Work.Width - w) / 2, m.Work.Top + (m.Work.Height - h) / 2, w, h);
    }

    /// <summary>Первый показ: если Windows всё же развернула окно не там — переставляем на нужный монитор.</summary>
    private void EnsureOnTargetMonitor()
    {
        if (_targetMonitor is not { } target) return;
        _targetMonitor = null;
        if (_fullscreen || Native.MonitorOf(Native.Handle(this))?.Handle == target.Handle) return;
        MoveToMonitor(target);
    }

    /// <summary>
    /// Первый показ: окно должно быть таким, каким задумано (развёрнутым или оконным), и по мнению Windows тоже —
    /// иначе кнопка рядом с крестиком врёт и по щелчку только меняет размер. Заодно кнопка ставится по состоянию.
    /// </summary>
    private void SyncShownState()
    {
        var want = _wantMaximized;
        _wantMaximized = null;
        if (want is { } maximized && !_fullscreen && IsVisible && WindowState != WindowState.Minimized)
        {
            var zoomed = Native.IsMaximized(this);
            _placing = true;
            try
            {
                if (!maximized && zoomed) Native.ShowNormalAt(this, Native.WindowRect(this));
                else if (maximized && !zoomed)
                {
                    if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
                    WindowState = WindowState.Maximized;
                }
            }
            finally { _placing = false; }
        }
        OnStateChanged(this, EventArgs.Empty);
    }

    /// <summary>Переносит окно на монитор (развёрнутым, если оно было развёрнуто).</summary>
    private void MoveToMonitor(Native.Monitor m)
    {
        if (_fullscreen) return;
        var maximized = WindowState != WindowState.Normal;
        _placing = true;
        if (WindowState != WindowState.Normal) WindowState = WindowState.Normal;
        CenterOn(m, Math.Max(ActualWidth, 760), Math.Max(ActualHeight, 480));
        if (maximized) WindowState = WindowState.Maximized;
        _placing = false;
        RememberPlace(save: true);
    }

    /// <summary>Запоминает, где основное окно (для «открывать там, где закрыли»).</summary>
    private void RememberPlace(bool save)
    {
        if (!_isPrimary || _placing || _fullscreen || !IsVisible || WindowState == WindowState.Minimized) return;
        var r = Native.WindowRect(this);
        if (r.Width <= 0 || r.Height <= 0 || r.Left <= -30000) return;
        var place = _mainPlace ?? new WindowPlace();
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
        _mainPlace = place;
        if (save && _edge != null) RequestSave();
    }

    // ───────────────────────────── новые окна ─────────────────────────────

    /// <summary>
    /// Открывает ещё одно окно браузера: на мониторе <paramref name="monitor"/>, у курсора <paramref name="at"/>
    /// (вынесенная вкладка) или рядом с окном <paramref name="from"/>. В окно сразу переезжает вкладка <paramref name="tab"/>.
    /// </summary>
    private static MainWindow? OpenWindow(Native.Monitor? monitor = null, MainWindow? from = null, BrowserTab? tab = null,
        Native.POINT? at = null, bool? maximized = null)
    {
        if (_env == null) return null;
        var w = new MainWindow(primary: false) { _adoptTab = tab, _wantMaximized = maximized ?? (monitor != null || _ui.NewWindowsMaximized) };
        // Развёрнутое или оконное — задаём ДО показа. Если окно создано развёрнутым (так в разметке), а оконным его
        // делают уже после создания, Windows продолжает считать его развёрнутым: кнопка рядом с крестиком показывает
        // «Сделать оконным» и по щелчку только меняет размер. На заданный монитор (--monitor, перенос на монитор) — развёрнутым.
        // После показа SyncShownState ещё раз сверит, что Windows считает так же.
        var max = w._wantMaximized == true;
        w.WindowState = max ? WindowState.Maximized : WindowState.Normal;
        w.SourceInitialized += (_, _) => w.PlaceNew(monitor, from, at, max);
        w.Show();
        w.Activate();
        return w;
    }

    private void PlaceNew(Native.Monitor? monitor, MainWindow? from, Native.POINT? at, bool maximized)
    {
        _placing = true;
        try
        {
            var source = from is { IsVisible: true } && from.WindowState != WindowState.Minimized ? from : null;
            if (at is { } p)
            {
                var m = Native.Monitors().FirstOrDefault(x => x.Work.Contains(p)) ?? Native.Primary();
                if (maximized)
                {
                    // Вынесли вкладку, новые окна — развёрнутыми: на весь экран того монитора, где её отпустили.
                    monitor = m;
                }
                else
                {
                    // Вынесли вкладку, новые окна — оконными: окно обычного размера, вкладка — под курсором.
                    var k = m?.Scale ?? 1;
                    var size = source is { WindowState: WindowState.Normal } ? Native.WindowRect(source) : default;
                    var w = size.Width > 300 ? size.Width : (int)(1100 * k);
                    var h = size.Height > 200 ? size.Height : (int)(760 * k);
                    Native.MoveOnly(this, p.X - (int)(110 * k), p.Y - (int)(16 * k), w, h);
                    return;
                }
            }
            if (monitor == null && source != null)
            {
                // «Новое окно» из окна — на том же мониторе; оконное из оконного — со сдвигом.
                if (!maximized && source.WindowState == WindowState.Normal)
                {
                    var r = Native.WindowRect(source);
                    Native.MoveOnly(this, r.Left + 32, r.Top + 32, r.Width, r.Height);
                    return;
                }
                monitor = Native.MonitorOf(Native.Handle(source));
            }
            if (monitor == null && Native.GetCursorPos(out var cursor))
                monitor = Native.Monitors().FirstOrDefault(x => x.Bounds.Contains(cursor));
            monitor ??= Native.Primary();
            if (monitor != null) CenterOn(monitor);
            // Развёрнутое разворачивается на том мониторе, где стоит его рамка; EnsureOnTargetMonitor проверит.
            if (maximized) _targetMonitor = monitor;
        }
        finally { _placing = false; }
    }

    /// <summary>Запуск дополнительного окна: движок, приложения и настройки уже загружены основным.</summary>
    private async Task StartSecondaryAsync()
    {
        EnsureOnTargetMonitor();
        SyncShownState();
        ApplySidebarScale();
        UpdateProfileButton(); // аватарка профиля в левом верхнем углу (основное окно ставит её при открытии профиля)
        UpdateBell();
        HistoryList.ItemsSource = _notifier?.History;
        UpdateHistoryEmpty();
        UpdateMoreCell();
        if (_adoptTab is { } tab)
        {
            _adoptTab = null;
            AdoptTab(tab);
        }
        else await OpenStartAsync();
        UpdateTabStrip();
        _tintEnabled = true;
        LoadFrameCache(); // заодно включает таймер замеров рамки, если он нужен (UpdateTintTimer)
    }

    private void OnSecondaryClosed()
    {
        AllWindows.Remove(this);
        _tintEnabled = false;
        _tintTimer.Stop();
        if (_sidebarWindow == this)
        {
            _edge?.CloseSidebarPopup();
            _sidebarWindow = null;
        }
        foreach (var t in _tabs.ToList()) Detach(t);
        _tabs.Clear();
        if (_home != null) { Detach(_home); _home = null; }

        // Основное окно спрятали крестиком только потому, что были другие окна, — закрыли последнее: программа закрывается.
        if (_primaryWindow is { _closedAway: true, _exiting: false, IsVisible: false } p && !_ui.CloseToTray
            && !AllWindows.Any(w => w != p && w.IsVisible))
            p.ExitApp();
    }

    /// <summary>Вкладка переезжает в это окно (из другого окна).</summary>
    private void AdoptTab(BrowserTab tab, int index = -1)
    {
        tab.IsActive = false;
        Attach(tab);
        if (index >= 0 && index <= _tabs.Count) _tabs.Insert(index, tab);
        else _tabs.Add(tab);
        Activate(tab);
        UpdateTabStrip();
    }

    /// <summary>Показывает это окно (основное — из трея).</summary>
    private void ShowThisWindow()
    {
        if (_isPrimary) { ShowFromTray(null); return; }
        if (WindowState == WindowState.Minimized) WindowState = _lastState;
        Activate();
    }

    /// <summary>
    /// Вкладку отпустили за полосой вкладок: над полосой вкладок другого окна — переезжает туда,
    /// иначе — открывается отдельным окном там, где её отпустили.
    /// </summary>
    private void DropTabOutside()
    {
        if (_tabDrag is not { } tab || !_tabDragging || !_tabs.Contains(tab)) return;
        if (!Native.GetCursorPos(out var p)) return;

        if (Native.ElementRect(TitleBar) is { } own && own.Inflate(30).Contains(p)) return; // осталась в своей полосе — это перестановка

        foreach (var w in AllWindows)
        {
            if (w == this || !w.IsVisible || w.WindowState == WindowState.Minimized) continue;
            if (Native.ElementRect(w.TitleBar) is not { } r || !r.Inflate(10).Contains(p)) continue;
            var index = -1;
            if (Native.ElementRect(w.TabsList) is { } list && w.TabsList.ActualWidth > 0)
            {
                var width = w.TabWidth * list.Width / w.TabsList.ActualWidth;
                index = Math.Clamp((int)((p.X - list.Left) / Math.Max(1, width)), 0, w._tabs.Count);
            }
            EndTabDrag();
            RemoveTab(tab, dispose: false);
            w.AdoptTab(tab, index);
            w.ShowThisWindow();
            return;
        }

        // Единственную вкладку дополнительного окна некуда выносить: окно и так одно с ней.
        if (!_isPrimary && _tabs.Count == 1 && _home == null) return;
        EndTabDrag();
        RemoveTab(tab, dispose: false);
        OpenWindow(from: this, tab: tab, at: p);
    }

    private TabGhost? _tabGhost;
    private double _tabGrabX;

    /// <summary>Двигает копию перетаскиваемой вкладки за курсором и подписывает, что будет, если отпустить.</summary>
    private void MoveTabGhost(bool outside)
    {
        if (_tabDrag is not { } tab || !Native.GetCursorPos(out var p)) return;
        if (_tabGhost == null)
        {
            var width = TabWidth;
            _tabGhost = new TabGhost(tab, width, Math.Clamp(_ui.BookmarkIconPx, 12, 28), Math.Clamp(_ui.TabTextSize, 9, 18));
        }
        string? hint = null;
        if (outside)
        {
            var target = AllWindows.FirstOrDefault(w => w != this && w.IsVisible && w.WindowState != WindowState.Minimized
                && Native.ElementRect(w.TitleBar) is { } r && r.Inflate(10).Contains(p));
            hint = target != null ? "Перенести в это окно"
                : !_isPrimary && _tabs.Count == 1 && _home == null ? null : "Открыть в новом окне";
        }
        _tabGhost.SetHint(hint);
        _tabGhost.MoveTo(p, _tabGrabX);
    }

    // ───────────────────────────── скруглённый угол страницы ─────────────────────────────

    private const double ContentCornerRadius = 10;

    /// <summary>
    /// Страница — отдельное окно Windows поверх интерфейса, WPF её не обрезает. Поэтому даём её окну форму:
    /// скруглённый прямоугольник, выходящий далеко вправо и вниз, — скруглённым остаётся только левый верхний угол.
    /// Саму форму ставит и держит страница (<see cref="PageView.SetCorner"/>): её окно форму иногда теряет.
    /// </summary>
    private void ApplyContentCorner(Microsoft.Web.WebView2.Wpf.WebView2 view, bool round = true)
    {
        if (view is not PageView page) return;
        var d = 0; // 0 — без скругления
        if (round && !_fullscreen)
        {
            var k = System.Windows.Media.VisualTreeHelper.GetDpi(this).DpiScaleX;
            d = (int)Math.Round(ContentCornerRadius * 2 * k);
        }
        page.SetCorner(d);
    }

    // ───────────────────────────── меню шапки окна ─────────────────────────────

    private const int WM_SYSCOMMAND = 0x0112, WM_NCRBUTTONDOWN = 0x00A4, WM_NCRBUTTONUP = 0x00A5;
    private const int HTCAPTION = 2, SC_KEYMENU = 0xF100;

    /// <summary>
    /// Правый щелчок по пустому месту в шапке (и Alt+Пробел) вместо меню окна Windows открывает своё меню —
    /// в оформлении браузера, с пунктом «Новое окно». Хук ставится после WindowChrome (на Loaded), поэтому срабатывает раньше его.
    /// В меню значка на панели задач «Новое окно» добавляет App (список переходов).
    /// </summary>
    private void HookWindowMenu()
    {
        HwndSource.FromHwnd(Native.Handle(this))?.AddHook((IntPtr _, int msg, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if ((msg == WM_NCRBUTTONDOWN || msg == WM_NCRBUTTONUP) && (int)wParam == HTCAPTION)
            {
                handled = true;
                if (msg == WM_NCRBUTTONUP) Dispatcher.BeginInvoke(() => ShowWindowMenu(atCursor: true));
            }
            else if (msg == WM_SYSCOMMAND && ((int)wParam & 0xFFF0) == SC_KEYMENU && (int)lParam == ' ')
            {
                handled = true;
                Dispatcher.BeginInvoke(() => ShowWindowMenu(atCursor: false));
            }
            return IntPtr.Zero;
        });
    }

    private void ShowWindowMenu(bool atCursor)
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            Style = (Style)FindResource("BookmarkMenu"),
            PlacementTarget = this,
            Placement = atCursor ? System.Windows.Controls.Primitives.PlacementMode.MousePoint
                                 : System.Windows.Controls.Primitives.PlacementMode.Relative,
            HorizontalOffset = atCursor ? 0 : 8,
            VerticalOffset = atCursor ? 0 : 8,
        };

        void Add(string glyph, string text, string? keys, Action action) => AddMenuItem(menu, glyph, text, keys, action);

        Add("", "Новое окно", "Ctrl+N", () => OpenWindow(from: this));

        if (NextMonitor() is { } next)

            AddMenuItem(menu, "", "Новое окно на другом мониторе", null,

                () => OpenWindow(NextMonitor() ?? next, maximized: _ui.NewWindowsMaximized));
        Add("", "Новая вкладка", "Ctrl+T", () => _ = OpenStartAsync());
        menu.Items.Add(new System.Windows.Controls.Separator());
        Add("", "Свернуть", null, () => WindowState = WindowState.Minimized);
        if (WindowState == WindowState.Maximized) Add("", "Сделать оконным", null, () => WindowState = WindowState.Normal);
        else Add("", "Развернуть", null, () => WindowState = WindowState.Maximized);
        if (_isPrimary) AddMenuItem(menu, "", "Свернуть в трей", null, MinimizeToTray).Icon = TrayGlyph();
        menu.Items.Add(new System.Windows.Controls.Separator());
        Add("", "Настройки", null, OpenSettings);
        Add("", "Закрыть окно", "Alt+F4", Close);
        if (_isPrimary || AllWindows.Count > 1) Add("", "Выйти из программы", null, ExitApp);
        menu.IsOpen = true;
    }

    /// <summary>Следующий по номеру монитор после того, где стоит окно (по кругу; номера — как в настройках); null — монитор один.</summary>
    private Native.Monitor? NextMonitor()
    {
        var list = NumberedMonitors();
        if (list.Count < 2) return null;
        var current = Native.MonitorOf(Native.Handle(this))?.Handle;
        var i = list.FindIndex(m => m.Handle == current);
        return list[(i + 1) % list.Count]; // окно не нашлось ни на одном (i = -1) — первый
    }

    /// <summary>Значок «Свернуть в трей» — как на кнопке в правом верхнем углу: скруглённый квадрат со стрелкой вниз.</summary>
    private System.Windows.Controls.Canvas TrayGlyph()
    {
        var brush = (System.Windows.Media.Brush)FindResource("MutedBrush");
        var canvas = new System.Windows.Controls.Canvas
        {
            Width = 11, Height = 11, SnapsToDevicePixels = true,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
        };
        canvas.Children.Add(new System.Windows.Shapes.Rectangle
        {
            Width = 11, Height = 11, RadiusX = 2.4, RadiusY = 2.4, StrokeThickness = 1, Stroke = brush,
        });
        canvas.Children.Add(new System.Windows.Shapes.Path
        {
            StrokeThickness = 1, Stroke = brush, StrokeLineJoin = System.Windows.Media.PenLineJoin.Round,
            StrokeStartLineCap = System.Windows.Media.PenLineCap.Round, StrokeEndLineCap = System.Windows.Media.PenLineCap.Round,
            Data = System.Windows.Media.Geometry.Parse("M2.75,4.4 L5.5,7.15 L8.25,4.4"),
        });
        return canvas;
    }

    /// <summary>Пункт меню в оформлении программы: значок, текст и (если есть) сочетание клавиш справа.</summary>
    private System.Windows.Controls.MenuItem AddMenuItem(System.Windows.Controls.ContextMenu menu, string glyph, string text, string? keys, Action action)
    {
        var header = new System.Windows.Controls.DockPanel { LastChildFill = true };
        if (keys != null)
        {
            var k = new System.Windows.Controls.TextBlock
            {
                Text = keys, Margin = new Thickness(24, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"), FontSize = 12,
            };
            System.Windows.Controls.DockPanel.SetDock(k, System.Windows.Controls.Dock.Right);
            header.Children.Add(k);
        }
        header.Children.Add(new System.Windows.Controls.TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center });
        var item = new System.Windows.Controls.MenuItem
        {
            Style = (Style)FindResource("BookmarkMenuItem"),
            Header = header,
            Cursor = Cursors.Hand,
            Icon = new System.Windows.Controls.TextBlock
            {
                Text = glyph, FontFamily = new System.Windows.Media.FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 13, VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
                Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"),
            },
        };
        item.Click += (_, _) => action();
        menu.Items.Add(item);
        return item;
    }

    // ───────────────────────────── меню вкладки ─────────────────────────────

    /// <summary>Правый щелчок по вкладке: закрыть все / все, кроме этой, дублировать, перенести на другой монитор.</summary>
    private void ShowTabMenu(BrowserTab tab)
    {
        var menu = new System.Windows.Controls.ContextMenu
        {
            Style = (Style)FindResource("BookmarkMenu"),
            PlacementTarget = this,
            Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint,
        };
        if (!tab.IsSettings && tab.View.CoreWebView2 != null)
        {
            // То же, что щелчок по динамику на вкладке
            if (tab.IsMuted) AddMenuItem(menu, "\uE767", "Включить звук", null, () => ToggleTabMute(tab));
            else AddMenuItem(menu, "\uE74F", "Выключить звук", null, () => ToggleTabMute(tab));
        }
        if (!tab.IsSettings) AddAutoReloadMenu(menu, tab);
        if (menu.Items.Count > 0) menu.Items.Add(new System.Windows.Controls.Separator());
        if (!tab.IsSettings) AddMenuItem(menu, "\uE8C8", "Дублировать вкладку", null, () => DuplicateTab(tab));
        if (OtherMonitor() != null) AddMenuItem(menu, "\uE7F4", "Перенести на другой монитор", null, () => MoveTabToOtherMonitor(tab));
        if (menu.Items.Count > 0) menu.Items.Add(new System.Windows.Controls.Separator());
        if (_tabs.Count > 1) AddMenuItem(menu, "\uE8BB", "Закрыть все вкладки, кроме этой", null, () => CloseOtherTabs(tab));
        AddMenuItem(menu, "\uE711", "Закрыть все вкладки", null, CloseAllTabs);
        menu.IsOpen = true;
    }

    /// <summary>Копия вкладки (тот же адрес) рядом с ней.</summary>
    private void DuplicateTab(BrowserTab tab)
    {
        if (!_tabs.Contains(tab)) return;
        var url = tab.View.CoreWebView2?.Source is { Length: > 0 } src ? src : tab.Url;
        var copy = CreateTab(isNew: tab.IsNewTab, insertAfter: tab);
        Activate(copy, focusView: !tab.IsNewTab);
        _ = InitAsync(copy, tab.IsNewTab || string.IsNullOrEmpty(url) ? StartUrl : url);
    }

    private void CloseOtherTabs(BrowserTab keep)
    {
        if (!_tabs.Contains(keep)) return;
        Activate(keep);
        foreach (var t in _tabs.Where(t => t != keep).ToList()) CloseTab(t);
        UpdateTabStrip();
    }

    /// <summary>Закрывает все вкладки окна; остаётся одна новая (стартовая).</summary>
    private void CloseAllTabs()
    {
        var active = _active as BrowserTab;
        // Сначала фоновые, открытую — последней: тогда после неё откроется ровно одна стартовая.
        foreach (var t in _tabs.Where(t => t != active).ToList()) CloseTab(t);
        if (active != null && _tabs.Contains(active)) CloseTab(active);
        UpdateTabStrip();
    }

    /// <summary>Монитор, на который переносить вкладку: первый по номеру в Windows, кроме того, где стоит это окно.</summary>
    private Native.Monitor? OtherMonitor()
    {
        var current = Native.MonitorOf(Native.Handle(this))?.Handle;
        return Native.Monitors().Where(m => m.Handle != current)
            .OrderBy(Native.SystemNumber).ThenBy(m => m.Bounds.Left).FirstOrDefault();
    }

    /// <summary>
    /// Вкладка переезжает на другой монитор: в окно браузера, которое там уже открыто, или в новое окно.
    /// Была единственной — в этом окне остаётся новая вкладка, окно не закрывается.
    /// </summary>
    private void MoveTabToOtherMonitor(BrowserTab tab)
    {
        if (!_tabs.Contains(tab) || OtherMonitor() is not { } target) return;
        var there = AllWindows.FirstOrDefault(w => w != this && w.IsVisible && !w._inTray
            && w.WindowState != WindowState.Minimized && Native.MonitorOf(Native.Handle(w))?.Handle == target.Handle);
        RemoveTab(tab, dispose: false, keepWindow: true);
        if (there != null)
        {
            there.AdoptTab(tab);
            there.ShowThisWindow();
        }
        else OpenWindow(target, tab: tab);
        UpdateTabStrip();
    }

    // ───────────────────────────── команды от повторного запуска ─────────────────────────────

    /// <summary>Программу запустили ещё раз с аргументами окна (см. начало файла) — выполняем их здесь.</summary>
    public void HandleLaunch(LaunchOptions o)
    {
        if (!_isPrimary) { _primaryWindow?.HandleLaunch(o); return; }
        if (_env == null) return;

        if (o.PerMonitor)
        {
            if (!IsVisible || _inTray || WindowState == WindowState.Minimized) ShowFromTray(null);
            OpenWindowsOnFreeMonitors();
            return;
        }

        var monitor = o.Monitor is { } n ? MonitorByNumber(n) : null;
        if (o.NewWindow)
        {
            // Ни одного окна на экране — достаточно показать основное.
            var anyShown = AllWindows.Any(w => w.IsVisible && w.WindowState != WindowState.Minimized && !w._inTray);
            if (!anyShown && monitor == null) { ShowFromTray(null); return; }
            if (!anyShown) { ShowFromTray(null); MoveToMonitor(monitor!); return; }
            OpenWindow(monitor);
            return;
        }

        ShowFromTray(null);
        if (monitor != null && Native.MonitorOf(Native.Handle(this))?.Handle != monitor.Handle) MoveToMonitor(monitor);
    }

    /// <summary>«--window-per-monitor»: окно на каждый монитор, где его ещё нет.</summary>
    private void OpenWindowsOnFreeMonitors()
    {
        foreach (var m in NumberedMonitors())
        {
            var taken = AllWindows.Any(w => w.IsVisible && w.WindowState != WindowState.Minimized
                                           && Native.MonitorOf(Native.Handle(w))?.Handle == m.Handle);
            if (!taken) OpenWindow(m);
        }
    }

    /// <summary>Основное окно загрузилось: выполняем то, что просили аргументы запуска.</summary>
    private void ApplyLaunchArgsAfterStart()
    {
        if (IsVisible && WindowState != WindowState.Minimized)
        {
            EnsureOnTargetMonitor();
            SyncShownState();
        }
        if (LaunchArgs.PerMonitor) OpenWindowsOnFreeMonitors();
    }
}

/// <summary>
/// Копия перетаскиваемой вкладки, которая едет за курсором — и над окном, и за его пределами. Сквозная для мыши,
/// фокус не забирает. Подпись под ней говорит, что будет, если отпустить: новое окно или переезд в другое окно.
/// </summary>
internal sealed class TabGhost : Window
{
    private readonly System.Windows.Controls.TextBlock _hint;
    private readonly System.Windows.Controls.Border _hintBox;

    public TabGhost(BrowserTab tab, double width, double iconSize = 15, double textSize = 12.5)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = System.Windows.Media.Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        IsHitTestVisible = false;
        Left = -32000;
        Top = -32000;

        var icon = new System.Windows.Controls.Image { Source = tab.Icon, Width = iconSize, Height = iconSize, Margin = new Thickness(0, 0, 8, 0) };
        System.Windows.Media.RenderOptions.SetBitmapScalingMode(icon, System.Windows.Media.BitmapScalingMode.HighQuality);
        var title = new System.Windows.Controls.TextBlock
        {
            Text = tab.DisplayTitle, FontSize = textSize, Foreground = System.Windows.Media.Brushes.White,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var row = new System.Windows.Controls.DockPanel();
        System.Windows.Controls.DockPanel.SetDock(icon, System.Windows.Controls.Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(title);

        var pill = new System.Windows.Controls.Border
        {
            Width = Math.Max(120, width - 6), Height = 30, CornerRadius = new CornerRadius(8),
            Padding = new Thickness(10, 0, 10, 0), Child = row,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xF2, 0x3A, 0x3C, 0x46)),
            BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
            BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.5 },
        };
        _hint = new System.Windows.Controls.TextBlock { FontSize = 11.5, Foreground = System.Windows.Media.Brushes.White };
        _hintBox = new System.Windows.Controls.Border
        {
            Child = _hint, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 4),
            Margin = new Thickness(0, 6, 0, 0), HorizontalAlignment = HorizontalAlignment.Left,
            Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(0xE6, 0x24, 0x26, 0x30)),
            Visibility = Visibility.Collapsed,
        };
        var stack = new System.Windows.Controls.StackPanel { Margin = new Thickness(8), Opacity = 0.92 };
        stack.Children.Add(pill);
        stack.Children.Add(_hintBox);
        Content = stack;
        SourceInitialized += (_, _) => Native.MakeClickThrough(this);
    }

    public void SetHint(string? text)
    {
        _hint.Text = text ?? "";
        _hintBox.Visibility = text == null ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Ставит копию так, чтобы курсор держал её за то же место, за которое взяли вкладку.</summary>
    public void MoveTo(Native.POINT cursor, double grabX)
    {
        var k = Native.Monitors().FirstOrDefault(m => m.Bounds.Contains(cursor))?.Scale ?? 1;
        if (!IsVisible) Show();
        Native.MoveOnly(this, cursor.X - (int)((grabX + 8) * k), cursor.Y - (int)((15 + 8) * k));
    }
}
