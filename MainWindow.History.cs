using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

// Этап 5 плана: история просмотров профиля. Запись посещений — в LoadTabAsync (вкладки) и Site.LoadAsync (приложения),
// панель — HistoryPanel (поверх страницы, справа от боковой панели).
public sealed partial class MainWindow
{
    private HistoryPanel? _history;
    private IReadOnlyList<Site> _sites = [];

    /// <summary>То, что рисуется поверх страницы: история и подсказки строки адреса (в самом конце — над всем остальным).</summary>
    private void BuildOverlays()
    {
        _history = new HistoryPanel(this, () => _owner?.Other?.History ?? Session.History, HistoryIconAsync);
        Grid.SetRow(_history, 3);
        Grid.SetColumn(_history, 1);
        _history.OpenRequested += url => OpenTab(url, WindowContext, activate: true, after: _active);
        _history.ConfirmClear = async () => await _dialogs.Choose(L.T("history.clear_title"),
            L.T("history.clear_text", ("profile", IsOther ? WindowContext.Name : Session.Profile?.Name)), L.T("history.clear_button"), L.T("common.cancel")) == 0;
        Root.Children.Add(_history);
        BuildSuggestOverlay();
        BuildDownloadsOverlay();
        BuildExtensionsOverlay();
        BuildNotifyOverlay();

        // Ушли в другую программу (Alt+Tab, щелчок по другому окну) — история и загрузки закрываются, как в WPF-версии.
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated || _dialogs is { IsOpen: true }) return;
            _history?.Hide();
            _downloadsPanel?.Hide();
        };

        // Нажали где-то в окне, но не в открытой панели — она закрывается. Щелчок по странице ловит сама панель (её слой растянут
        // на всю страницу), здесь — всё остальное: строка адреса, боковая панель, вкладки, кнопки других панелей.
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source || _dialogs is { IsOpen: true }) return; // окно-вопрос поверх панели её не закрывает
            // Кнопки, папки закладок и пустые места фокус не берут, строка адреса его не теряет — подсказки закрываем по самому нажатию.
            if (_suggestShown && !IsInside(source, _suggestHost) && !IsInside(source, _addressFrame)) HideSuggestions();
            if (_history is { IsOpen: true } panel && !IsInside(source, panel) && !IsInside(source, _historyButton)) panel.Hide();
            if (_notifyPanel is { IsOpen: true } n && !IsInside(source, n) && !IsInside(source, _bellButton)) n.Hide();
            if (_downloadsPanel is { IsOpen: true } d && !IsInside(source, d) && !IsInside(source, _downloadsButton)) d.Hide();
            if (_extPanel is { IsOpen: true } x && !IsInside(source, x) && !IsInside(source, _extManagerButton)) x.Hide();
            // Попап расширения закрывается щелчком в любом месте окна вне него (строка адреса, вкладки, боковая панель).
            // Значки расширений и кнопку менеджера не трогаем: их щелчок сам закрывает или переключает попап.
            if (_extPopup is { } pop && !IsInside(source, pop) && !IsInside(source, _pinnedPanel) && !IsInside(source, _extManagerButton)) pop.Close();
        }), true);

        // Приложения, открытые у боковой панели или всплывающей, тоже получают пункты «найти по картинке».
        if (_isPrimary) Site.PageReady += (site, cw) =>
        {
            // Адрес ссылки под курсором — плашкой программы в попапе или отдельном окне (где сейчас страница), а не строкой движка.
            cw.Settings.IsStatusBarEnabled = false;
            cw.StatusBarTextChanged += (_, _) =>
            {
                if (site.View?.Parent is Panel host) LinkStatus.For(host).Set(ExtensionMenus.Safe(() => cw.StatusBarText));
            };
            PageMenu.Attach(cw);
            AttachImageMenu(cw, site.Context, () => site.View, address => (Focused ?? this).OpenUrl(address, site.Context), () => Focused ?? this, fromApp: true);
            AttachExtensionMenu(cw, site.Context, () => ExtAppWindow(site));
            _ = RegisterExtAppAsync(site, cw);
            cw.NotificationReceived += (_, e) => OnAppEngineNotification(site, e);
            WireDownloads(cw, site.Context, null, () => site is { IsInPopup: true, View: { } page } ? PageHost.WindowOf(page) : 0);
        };
    }

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (var e = element; e != null; e = VisualTreeHelper.GetParent(e))
            if (e == container) return true;
        return false;
    }

    /// <summary>Закрывает всё, что висит над страницей: подсказки адреса, папки закладок, историю, загрузки, уведомления, менеджер и попап расширений, окно синхронизации.</summary>
    private void CloseOverlays()
    {
        HideSuggestions();
        CloseBookmarkPanels();
        _history?.Hide();
        _downloadsPanel?.Hide();
        _notifyPanel?.Hide();
        _extPanel?.Hide();
        _extPopup?.Close();
        _syncFlyout?.Hide();
        Hint.HideNow();
        _strip.Preview?.HideNow();
    }

    private void ToggleHistory()
    {
        if (IsIncognito) return; // история — профиля; у инкогнито её нет
        if (_history == null) return;
        if (_history.IsOpen)
        {
            _history.Hide();
            return;
        }
        if (_owner?.Other is { LiveHistory: null })
        {
            _ = ShowHistoryWhenReadAsync();
            return;
        }
        CloseOverlays();
        _history.AtRight = !_ui.ShowSidebarPanel;
        _history.Show();
    }

    /// <summary>
    /// Значок записи истории: приложения, в котором её открыли; сохранённый для самого сайта (значок открытой вкладки);
    /// значок приложения с этого же сайта.
    /// </summary>
    private async Task<ImageSource?> HistoryIconAsync(HistoryEntry entry)
    {
        if (entry.SiteId != null && _sites.FirstOrDefault(s => s.Id == entry.SiteId)?.Icon is { } own) return own;
        if (IsOther) return await WindowContext.IconForAsync(entry.Url);
        if (await Icons.ForUrlAsync(entry.Url) is { } page) return page;
        var host = entry.Host;
        return host.Length == 0 ? null
            : _sites.FirstOrDefault(s => s.Icon != null && UrlUtil.HostOf(s.StartUrl) == host)?.Icon;
    }
}
