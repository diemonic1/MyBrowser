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
            Action changed = () => { _sites = Apps.All; RebuildSidebar(); };
            Apps.Changed += changed;
            Closed += (_, _) => Apps.Changed -= changed;
            _sidebar.RightTapped += (_, e) =>
            {
                e.Handled = true;
                ShowSidebarMenu();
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
                _edge?.OpenFromSidebar(site);
            };
            tile.ContextRequested += AppMenu.Show;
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

    /// <summary>Правая кнопка по пустому месту боковой панели: добавить приложение (до раздела настроек, этап 12).</summary>
    private void ShowSidebarMenu()
    {
        var menu = Look.Menu(
        [
            new Look.MenuItem("Добавить приложение…", false, () => _ = AddAppAsync(false)),
            new Look.MenuItem("Добавить дополнительное приложение…", false, () => _ = AddAppAsync(true)),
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
        _ui.ShowSidebar && AppWindow.IsVisible && _presenter.State != OverlappedPresenterState.Minimized && _sidebar.XamlRoot != null;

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
