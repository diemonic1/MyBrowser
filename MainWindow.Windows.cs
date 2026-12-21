using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.Graphics;

namespace MyBrowser.Next;

// Этап 9 плана: несколько окон браузера (как MainWindow.Windows.cs WPF-версии). Основное окно создаёт App: оно держит
// приложения, трей, уведомления, загрузки, движок расширений и синхронизацию закладок; крестиком только прячется, если
// открыты другие окна. Дополнительные (Ctrl+N, chrome.windows.create) — со своими вкладками, стартовой, строкой адреса,
// закладками, закреплёнными расширениями и боковой панелью; крестик их закрывает вместе с вкладками.
// Вкладки всех окон сохраняются одним списком (как в WPF-версии) и после перезапуска открываются в основном окне.
public sealed partial class MainWindow
{
    /// <summary>Все открытые окна браузера; основное — первое.</summary>
    internal static readonly List<MainWindow> All = new();
    internal static MainWindow? Primary => All.FirstOrDefault(w => w._isPrimary);

    private readonly bool _isPrimary;
    private bool _closed;
    /// <summary>Основное окно спрятали крестиком только потому, что были открыты другие окна (а не «закрывать в трей»).</summary>
    private bool _closedAway;

    private static MainWindow? _lastActive;
    /// <summary>Окно, с боковой панели которого открыли попап приложения (или список «⋯»).</summary>
    private static MainWindow? _sidebarWindow;

    /// <summary>Номер окна для расширений (chrome.windows): у основного — <see cref="ExtVw"/>, у дополнительных — следующие.</summary>
    private readonly int _vw;
    private static int _vwSeq = ExtVw;

    private bool Shown => !_closed && AppWindow.IsVisible && _presenter.State != OverlappedPresenterState.Minimized;

    /// <summary>Окно, с которым сейчас работают: последнее активное из видимых, иначе основное.</summary>
    internal static MainWindow? Focused =>
        _lastActive is { _closed: false } w && w.AppWindow.IsVisible ? w : Primary;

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

    private static MainWindow? WindowByVw(int? vw) => vw == null ? null : All.FirstOrDefault(w => w._vw == vw);

    // ───────────────────────────── новое окно ─────────────────────────────

    /// <summary>
    /// Открывает ещё одно окно браузера рядом с окном <paramref name="from"/> (оконное — со сдвигом, развёрнутое — развёрнутым на
    /// том же мониторе) или на мониторе под курсором. <paramref name="urls"/> — вкладки нового окна; без них — стартовая страница
    /// с курсором в строке адреса.
    /// </summary>
    public static MainWindow? OpenWindow(MainWindow? from = null, IReadOnlyList<string>? urls = null, bool focused = true)
    {
        if (Primary == null || Session.Profile == null || App.IsExiting || App.IsSwitching) return null;
        var w = new MainWindow(Session.Ui, primary: false);
        try
        {
            var maximized = w.PlaceNew(from);
            if (maximized) w._presenter.Maximize(); // разворачивание само показывает окно
            w.Activate();
            if (!focused && from != null) from.BringToFront();
            w.StartSecondary(urls);
        }
        catch (Exception ex) { Journal.Log(ex); }
        return w;
    }

    /// <summary>Ставит новое окно; возвращает, разворачивать ли его.</summary>
    private bool PlaceNew(MainWindow? from)
    {
        _placing = true;
        try
        {
            var source = from is { Shown: true } ? from : Focused is { Shown: true } f ? f : null;
            Native.Monitor? monitor = null;
            if (source != null)
            {
                if (source._presenter.State != OverlappedPresenterState.Maximized)
                {
                    // Оконное из оконного — того же размера, чуть правее и ниже (как в WPF-версии).
                    var (pos, size) = (source.AppWindow.Position, source.AppWindow.Size);
                    AppWindow.MoveAndResize(new RectInt32(pos.X + 32, pos.Y + 32, size.Width, size.Height));
                    return false;
                }
                monitor = Native.MonitorOf(source._hwnd);
            }
            var cursor = Native.Cursor();
            var monitors = Native.Monitors();
            monitor ??= monitors.FirstOrDefault(m => m.Bounds.Contains(cursor)) ?? monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            if (monitor != null)
            {
                // Рамка — по центру монитора: развёрнутое окно разворачивается там, где стоит рамка.
                var work = monitor.Work;
                int w = Math.Min((int)(1280 * monitor.Scale), work.Width - 40), h = Math.Min((int)(820 * monitor.Scale), work.Height - 40);
                AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h));
            }
            return true;
        }
        finally { _placing = false; }
    }

    /// <summary>Запуск дополнительного окна: движок, приложения и расширения уже работают у основного.</summary>
    private void StartSecondary(IReadOnlyList<string>? urls)
    {
        if (Session.Profile is { } profile) ShowProfileBadge(profile);
        _sites = Apps.All;
        RebuildSidebar();
        UpdateBell();
        _ = StartHomeAsync();
        _ = LoadFrameCacheAsync();
        RenderExtensionsBar();
        UpdateSyncButton();
        UpdateDownloadsButton();
        var list = urls?.Where(u => !string.IsNullOrWhiteSpace(u)).ToList() ?? [];
        if (list.Count == 0)
        {
            Activate(null, focusAddress: true);
            return;
        }
        var first = OpenTab(list[0], activate: true);
        foreach (var url in list.Skip(1)) OpenTab(url, activate: false, after: first);
    }

    // ───────────────────────────── закрытие ─────────────────────────────

    /// <summary>Дополнительное окно закрыли: его страницы закрываются; было последним, а основное спрятано крестиком — выход.</summary>
    private void OnSecondaryClosed()
    {
        if (_closed) return;
        _closed = true;
        All.Remove(this);
        if (_lastActive == this) _lastActive = null;
        if (_sidebarWindow == this)
        {
            _edge?.ClosePopup();
            _sidebarWindow = null;
        }
        ReleasePages();
        if (App.IsExiting) return;
        Session.SaveSoon(); // вкладки закрытого окна больше не сохраняются
        ExtensionsHub.Runtime?.StateChanged();
        if (!App.IsSwitching && Primary is { _closedAway: true } p && !p.AppWindow.IsVisible && !_ui.CloseToTray
            && !All.Any(w => !w._isPrimary && w.AppWindow.IsVisible))
            App.ExitApp();
    }

    /// <summary>Закрывает страницы окна (вкладки и стартовую) и всё, что висит над ними.</summary>
    private void ReleasePages()
    {
        _history?.Hide();
        HideSuggestions();
        CloseBookmarkPanels();
        _downloadsPanel?.Hide();
        _notifyPanel?.Hide();
        _extPanel?.Hide();
        _extPopup?.Close();
        _extSide?.Close();
        CloseSiteDataView();
        _audioTimer?.Stop();
        ResetFrame(); // замеры стартовой для окрашивания рамки останавливаются
        foreach (var tab in _strip.Tabs.ToList())
        {
            try { RemoveTab(tab); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        var home = _home;
        _home = null;
        if (home == null) return;
        _pages.Children.Remove(home);
        try { home.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Закрывает все дополнительные окна (смена профиля, выход). Вкладки к этому моменту уже сохранены.</summary>
    public static void CloseSecondaries()
    {
        var wasShown = All.Any(w => !w._isPrimary && w.Shown);
        foreach (var w in All.Where(w => !w._isPrimary).ToList())
        {
            try { w.Close(); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        // Работали в дополнительном окне, а основное спрятано: после смены профиля браузер не должен пропасть с экрана.
        if (wasShown && !App.IsExiting && Primary is { } p && !p.Shown) p.BringToFront();
    }

    /// <summary>Выход: страницы всех окон закрываются штатно (движок дописывает данные), окна закрываются.</summary>
    public static void ShutdownAll()
    {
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
        foreach (var w in All.ToList())
            try { w.AppWindow.Hide(); } catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── вкладки всех окон ─────────────────────────────

    /// <summary>Вкладки для сохранения: сначала основного окна, потом остальных (как в WPF-версии); номер открытой — у основного.</summary>
    private static (List<TabState> Tabs, int Active) CollectAllTabs()
    {
        var states = new List<TabState>();
        var active = -1;
        foreach (var w in All.OrderBy(w => w._isPrimary ? 0 : 1))
        {
            if (w._closed) continue;
            foreach (var t in w._strip.Tabs.Where(IsSaved))
            {
                if (w._isPrimary && t == w._active) active = states.Count;
                states.Add(new TabState { Url = t.Url, Title = t.Title });
            }
        }
        return (states, active);
    }
}
