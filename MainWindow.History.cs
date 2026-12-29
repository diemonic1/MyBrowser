using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

// Plan stage 5: profile browsing history. Visits are recorded in LoadTabAsync (tabs) and Site.LoadAsync (apps),
// the panel is HistoryPanel (over the page, right of the sidebar).
public sealed partial class MainWindow
{
    private HistoryPanel? _history;
    private IReadOnlyList<Site> _sites = [];

    /// <summary>What is drawn over the page: history and address bar suggestions (at the very end — above everything else).</summary>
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

        // Switched to another program (Alt+Tab, click on another window) — history and downloads close, as in the WPF version.
        Activated += (_, e) =>
        {
            if (e.WindowActivationState != WindowActivationState.Deactivated || _dialogs is { IsOpen: true }) return;
            _history?.Hide();
            _downloadsPanel?.Hide();
        };

        // Pressed somewhere in the window but not in the open panel — it closes. A click on the page is caught by the panel itself (its layer covers
        // the whole page), here is everything else: address bar, sidebar, tabs, buttons of other panels.
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.OriginalSource is not DependencyObject source || _dialogs is { IsOpen: true }) return; // a dialog over the panel does not close it
            // Buttons, bookmark folders and empty spots take no focus, the address bar keeps it — suggestions are closed on the press itself.
            if (_suggestShown && !IsInside(source, _suggestHost) && !IsInside(source, _addressFrame)) HideSuggestions();
            if (_history is { IsOpen: true } panel && !IsInside(source, panel) && !IsInside(source, _historyButton)) panel.Hide();
            if (_notifyPanel is { IsOpen: true } n && !IsInside(source, n) && !IsInside(source, _bellButton)) n.Hide();
            if (_downloadsPanel is { IsOpen: true } d && !IsInside(source, d) && !IsInside(source, _downloadsButton)) d.Hide();
            if (_extPanel is { IsOpen: true } x && !IsInside(source, x) && !IsInside(source, _extManagerButton)) x.Hide();
            // The extension popup closes on a click anywhere in the window outside it (address bar, tabs, sidebar).
            // Extension icons and the manager button are left alone: their click closes or toggles the popup itself.
            if (_extPopup is { } pop && !IsInside(source, pop) && !IsInside(source, _pinnedPanel) && !IsInside(source, _extManagerButton)) pop.Close();
        }), true);

        // Apps opened at the sidebar or edge panel also get the "find by image" items.
        if (_isPrimary) Site.PageReady += (site, cw) =>
        {
            // The link address under the cursor is shown by the program's own plate in a popup or separate window (wherever the page is now), not by the engine's line.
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

    /// <summary>Closes everything hanging over the page: address suggestions, bookmark folders, history, downloads, notifications, extension manager and popup, sync window.</summary>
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
        if (IsIncognito) return; // history belongs to the profile; incognito has none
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
    /// Icon of a history entry: of the app it was opened in; saved for the site itself (the icon of an open tab);
    /// icon of an app from the same site.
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
