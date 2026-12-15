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
        _history = new HistoryPanel(this, HistoryIconAsync);
        Grid.SetRow(_history, 3);
        Grid.SetColumn(_history, 1);
        _history.OpenRequested += url => OpenTab(url, activate: true, after: _active);
        Root.Children.Add(_history);
        BuildSuggestOverlay();
        BuildDownloadsOverlay();
        BuildExtensionsOverlay();
        BuildNotifyOverlay();

        // Нажали где-то в окне, но не в истории — она закрывается (щелчок по странице ловит сама панель: она растянута на всю страницу).
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (_history is not { IsOpen: true } panel || e.OriginalSource is not DependencyObject source) return;
            if (IsInside(source, panel) || IsInside(source, _historyButton)) return;
            panel.Hide();
        }), true);

        // Приложения, открытые у боковой панели или всплывающей, тоже получают пункты «найти по картинке».
        Site.PageReady += (_, cw) =>
        {
            AttachImageMenu(cw, address => OpenUrl(address), fromApp: true);
            AttachExtensionMenu(cw, () => 0);
            WireDownloads(cw, null);
        };
    }

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (var e = element; e != null; e = VisualTreeHelper.GetParent(e))
            if (e == container) return true;
        return false;
    }

    private void ToggleHistory()
    {
        if (_history == null) return;
        if (_history.IsOpen)
        {
            _history.Hide();
            return;
        }
        HideSuggestions();
        CloseBookmarkPanels();
        Hint.HideNow();
        _history.Show();
    }

    /// <summary>
    /// Значок записи истории: приложения, в котором её открыли; сохранённый для самого сайта (значок открытой вкладки);
    /// значок приложения с этого же сайта.
    /// </summary>
    private async Task<ImageSource?> HistoryIconAsync(HistoryEntry entry)
    {
        if (entry.SiteId != null && _sites.FirstOrDefault(s => s.Id == entry.SiteId)?.Icon is { } own) return own;
        if (await Icons.ForUrlAsync(entry.Url) is { } page) return page;
        var host = entry.Host;
        return host.Length == 0 ? null
            : _sites.FirstOrDefault(s => s.Icon != null && UrlUtil.HostOf(s.StartUrl) == host)?.Icon;
    }
}
