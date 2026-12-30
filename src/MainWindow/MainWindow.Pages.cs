using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// What is hooked to every page (tab, start page, app): page dialogs (alert/confirm/prompt),
// the selected text panel, the Windows media panel. Plan stage 14.
public sealed partial class MainWindow
{
    /// <summary>Page dialogs, sound, media panel, network. Called once when the window is built (when the dialog host already exists or will).</summary>
    private void BuildPageExtras()
    {
        if (_isPrimary)
        {
            // App page dialogs are in the primary window; tab ones are in the tab's window (AttachPageExtras).
            ScriptDialogs.Host = () => _dialogs;
            ScriptDialogs.Reveal = RevealForDialog;
        }
        InitAudio();
        if (_isPrimary) WatchNetwork(); // the network and app links are one per program
    }

    /// <summary>
    /// <paramref name="tab"/> — tab (null for the start page and apps), <paramref name="site"/> — app.
    /// Called once per page right after connecting to the engine, before the first navigation.
    /// </summary>
    private void AttachPageExtras(CoreWebView2 cw, TabContext context, BrowserTab? tab, Site? site)
    {
        // A chrome://settings… (or edge://settings…) link in a page opens our settings, not the engine page (WPF: OnNavigationStarting).
        cw.NavigationStarting += (_, e) =>
        {
            if (!IsSettingsLink(e.Uri)) return;
            e.Cancel = true;
            var target = e.Uri;
            DispatcherQueue.TryEnqueue(() =>
            {
                var w = tab != null ? Host(tab) : site != null ? Focused ?? this : this;
                w.OpenSettingsLink(target);
                if (site != null) { _edge?.ClosePopup(); w.BringToFront(); } // from an app — bring up the browser
            });
        };
        if (tab != null || site == null) ScriptDialogs.Attach(cw, context, () => Host(tab)._dialogs, () => Host(tab).RevealForDialog());
        else ScriptDialogs.AttachApp(cw, context, () => site.View);
        AppLinks.Attach(cw, (url, from, byUser) =>
        {
            if (site != null)
            {
                // App page: the question is where it is on screen; a hidden one without a click launches nothing.
                var own = site.View is { } view ? ScriptDialogs.HostFor(view) : null;
                if (own == null && !byUser) return;
                var main = Focused ?? this;
                _ = AppLinks.OpenAsync(url, from, byUser, own ?? main._dialogs, own != null ? null : main.RevealForDialog);
                return;
            }
            var w = Host(tab);
            // The tab was opened only for this link (window.open("") and navigation, "Open in new tab") — it is empty and not needed.
            if (tab is { Removed: false } && (cw.Source is null or "" or "about:blank") && !cw.CanGoBack) w.CloseTab(tab);
            w.OpenAppLink(url, from, byUser, context);
        });
        AttachKeys(cw, tab, site);
        VideoWindow.Attach(cw);
        _ = SelectionPopup.AttachAsync(cw, text => Host(tab).SearchSelection(text, context, fromApp: tab == null && site != null), text => CopyText(text, context.IsIncognito));
        _ = MediaControls.AttachAsync(new MediaControls.Source(
            cw,
            () => tab?.Url is { Length: > 0 } url ? url : cw.Source ?? "",
            () => tab?.Title is { Length: > 0 } title ? title : cw.DocumentTitle ?? "",
            () => site?.Name ?? UrlUtil.HostOf(cw.Source), context.Kind == PageOwnerKind.Incognito));
    }

    /// <summary>Address of our settings: chrome://settings…, edge://settings…, browser://settings (and "Site data").</summary>
    internal static bool IsSettingsLink(string? url) => url != null && (UrlUtil.IsSettings(url)
        || url.StartsWith("chrome://settings", StringComparison.OrdinalIgnoreCase) || url.StartsWith("edge://settings", StringComparison.OrdinalIgnoreCase));

    /// <summary>Opens settings by an address from a page or extension (site data — straight to its section).</summary>
    internal void OpenSettingsLink(string url)
    {
        var lower = url.ToLowerInvariant();
        OpenSettings(UrlUtil.IsSiteData(url) || lower.Contains("sitedata") || lower.Contains("content/all") ? "site_data" : null);
    }

    /// <summary>A link to a computer program: launch or ask in this window. <paramref name="from"/> — who asks (null — the person).</summary>
    /// <param name="context">Whose page asks; null — the window itself.</param>
    private void OpenAppLink(string url, string? from, bool byUser, TabContext? context = null) =>
        _ = AppLinks.OpenAsync(url, from, byUser, _dialogs, RevealForDialog, remember: KeepsAddresses(context ?? WindowContext));

    /// <summary>Keys inside a page: with focus in WebView2 XAML accelerators do not fire, so a script catches shortcuts.</summary>
    private void AttachKeys(CoreWebView2 cw, BrowserTab? tab, Site? site)
    {
        cw.WebMessageReceived += (_, e) =>
        {
            string? message = null;
            try { message = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
            if (message != null) Host(tab).OnPageKeyMessage(message, tab, site);
        };
        _ = AddKeyScriptAsync(cw);
    }

    private static async Task AddKeyScriptAsync(CoreWebView2 cw)
    {
        try { await cw.AddScriptToExecuteOnDocumentCreatedAsync(KeyScript); }
        catch { /* the page was closed */ }
    }

    /// <summary>Magnifier over selected text: search in a new tab next to the open one.</summary>
    private void SearchSelection(string text, TabContext context, bool fromApp)
    {
        OpenTab(UrlUtil.SearchUrl(_ui.SearchEngine, text), context, activate: true, after: _active);
        if (fromApp) BringToFront(); // searched from an app (popup, window) — show the browser
    }

    /// <summary>Copies text; if the clipboard is held by another program — two more attempts 30 ms apart (as in the WPF version).</summary>
    private static async void CopyText(string text, bool incognito = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(text);
                CopyBuffer.Set(data, incognito);
                return;
            }
            catch (Exception ex)
            {
                if (attempt >= 2) { Journal.Log(ex); return; }
            }
            await Task.Delay(30);
        }
    }

    /// <summary>The main window is hidden (tray, minimized) — bring it up so the page dialog is visible.</summary>
    private void RevealForDialog()
    {
        if (!AppWindow.IsVisible || _presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized) BringToFront();
    }
}
