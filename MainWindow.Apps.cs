using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;

namespace MyBrowser.Next;

// Этап 10 плана: приложения боковой панели — «⋯», меню приложения, добавление сайта, файлы над иконками.
public sealed partial class MainWindow
{
    private MoreTile? _more;
    private TileLook? _look;
    private readonly HashSet<Site> _wired = new();
    private bool _appsWired;

    /// <summary>Перестраивает иконки боковой панели: основные приложения и «⋯» с дополнительными.</summary>
    private void RebuildSidebar()
    {
        if (!_appsWired)
        {
            _appsWired = true;
            Action changed = () => { _sites = AppsHere; RebuildSidebar(); };
            Apps.Changed += changed;
            Closed += (_, _) => Apps.Changed -= changed;
            _sidebar.RightTapped += (_, e) =>
            {
                e.Handled = true;
                if (!IsOther) ShowSidebarMenu();
            };
        }
        // Значок в трее и уведомление по счётчику — одни на программу: их ведёт основное окно.
        if (_isPrimary) foreach (var site in _sites.Where(s => _wired.Add(s))) site.Changed += () => OnSiteChanged(site);
        foreach (var t in _tiles) t.Detach();
        _tiles.Clear();
        _more?.Detach();
        _more = null;
        _sitesPanel.Children.Clear();
        var look = _look = TileLook.ForSidebar(_ui, this, _sidebar.Width);
        foreach (var site in _sites.Where(s => !s.IsExtra))
        {
            var tile = new AppTile(site, look);
            tile.Clicked += () =>
            {
                _sidebarWindow = this;
                if (_edge != null) _edge.OpenFromSidebar(site);
                else _ = OpenWhenReadyAsync(site);
            };
            tile.ContextRequested += AppMenu.Show;
            WireReorder(tile);
            _tiles.Add(tile);
            _sitesPanel.Children.Add(tile.Cell);
        }
        var extras = _sites.Where(s => s.IsExtra).ToList();
        if (extras.Count > 0)
        {
            _more = new MoreTile(look);
            _more.SetExtras(extras);
            _sitesPanel.Children.Add(_more.Cell);
        }
    }

    /// <summary>Приложение нажали в первую секунду запуска, когда попапы ещё не построены.</summary>
    private async Task OpenWhenReadyAsync(Site site)
    {
        if (await EdgeReadyAsync() is { } edge && Shown && Apps.All.Contains(site)) edge.OpenFromSidebar(site);
    }

    /// <summary>
    /// Перестановка приложений на боковой панели (как в WPF-версии): приложение удерживают секунду — оно увеличивается,
    /// и его можно перетащить на другое место. Сдвинули мышь раньше секунды — ни щелчка, ни перетаскивания.
    /// </summary>
    private void WireReorder(AppTile tile)
    {
        var cell = tile.Cell;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.IsRepeating = false;
        Windows.Foundation.Point from = default;
        Pointer? pointer = null;
        bool pressed = false, cancelled = false, dragging = false;
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!pressed || cancelled || pointer == null) return;
            dragging = true;
            Hint.HideNow();
            cell.CapturePointer(pointer); // курсор уходит с иконки — движения всё равно приходят ей
            tile.SetDragging(true);
        };
        cell.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed) return;
            pressed = true;
            cancelled = dragging = false;
            pointer = e.Pointer;
            from = e.GetCurrentPoint(_sitesPanel).Position;
            timer.Start();
        }), true);
        cell.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (!pressed) return;
            var p = e.GetCurrentPoint(_sitesPanel).Position;
            if (!dragging)
            {
                if (Math.Abs(p.X - from.X) > 8 || Math.Abs(p.Y - from.Y) > 8)
                {
                    cancelled = true;
                    timer.Stop();
                }
                return;
            }
            // Иконка встаёт на место той, над которой курсор; переставляются соседи — сама она остаётся в дереве (и с захватом мыши).
            var me = _sitesPanel.Children.IndexOf(cell);
            for (var i = 0; i < _tiles.Count; i++)
            {
                var other = _tiles[i].Cell;
                var at = _sitesPanel.Children.IndexOf(other);
                if (other == cell || at < 0) continue;
                var top = other.TransformToVisual(_sitesPanel).TransformPoint(default).Y;
                if (p.Y < top || p.Y >= top + other.ActualHeight) continue;
                _sitesPanel.Children.RemoveAt(at);
                _sitesPanel.Children.Insert(me, other);
                break;
            }
        }), true);
        void Finish(bool released)
        {
            if (!pressed) return;
            pressed = false;
            timer.Stop();
            if (cancelled || dragging) tile.SuppressTap();
            if (!dragging) return;
            dragging = false;
            tile.SetDragging(false);
            cell.ReleasePointerCaptures();
            var order = _sitesPanel.Children.Select(c => _tiles.FirstOrDefault(t => t.Cell == c)?.Site).OfType<Site>().ToList();
            Apps.Reorder(order);
        }
        cell.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Finish(true)), true);
        cell.AddHandler(UIElement.PointerCaptureLostEvent, new PointerEventHandler((_, _) => Finish(false)), true);
        cell.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => Finish(false)), true);
    }

    /// <summary>Правая кнопка по пустому месту боковой панели: добавить приложение (до раздела настроек, этап 12).</summary>
    private void ShowSidebarMenu()
    {
        var menu = Look.Menu(
        [
            new Look.MenuItem(L.T("add_site.menu"), false, () => _ = AddAppAsync(false)),
            new Look.MenuItem(L.T("add_site.menu_extra"), false, () => _ = AddAppAsync(true)),
        ]);
        menu.Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.Right;
        menu.ShowAt(_sidebar);
    }

    /// <summary>Окно «Добавить сайт»: адрес или сервис из каталога; приложение встаёт на панели, значок ищется у самого сайта.</summary>
    public async Task AddAppAsync(bool extra)
    {
        if (Session.Profile == null || _dialogs.IsOpen) return;
        var r = await _dialogs.AddSite(extra);
        if (r == null) return;
        Apps.Add(r.Url, r.Name, r.IconUrl, extra, png: null);
    }

    // ───────────────────────────── для всплывающих окон: где «⋯», что под файлами ─────────────────────────────

    private bool SidebarVisible =>
        SidebarHasApps && !_pageFullScreen && AppWindow.IsVisible && _presenter.State != OverlappedPresenterState.Minimized && _sidebar.XamlRoot != null;

    /// <summary>Кнопка «⋯» боковой панели на экране — под ней открывается список дополнительных приложений.</summary>
    private MoreAnchor? SidebarMoreAnchor()
    {
        if (_more == null || _look == null || !SidebarVisible) return null;
        return new MoreAnchor(_more.ScreenRect(_hwnd), Apps.All.Where(s => s.IsExtra).ToList(), _look, _hwnd);
    }

    /// <summary>Файлы тащат над боковой панелью: иконка приложения под курсором (задержка — открыть его попап) или «⋯».</summary>
    private DragTarget? SidebarDragTarget(Native.POINT p)
    {
        if (_edge == null || !SidebarVisible) return null;
        // Окно браузера может быть закрыто другими окнами: считаем, только если под курсором именно оно.
        if (!Native.BelongsTo(Native.RootWindowAt(p), _hwnd)) return null;
        if (_tiles.FirstOrDefault(t => t.ScreenRect(_hwnd).Contains(p)) is { } tile)
            return _edge.SiteTarget(tile.Site, PopupSource.Sidebar, tile.Highlight);
        if (_more != null && _more.ScreenRect(_hwnd).Contains(p))
            return new DragTarget("sidebar-more", () => _edge.OpenExtraFlyout(PopupSource.Sidebar), _more.Highlight);
        return null;
    }
}
