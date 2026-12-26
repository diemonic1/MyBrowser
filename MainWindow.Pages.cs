using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Что подключается к каждой странице (вкладке, стартовой, приложению): окна страницы (alert/confirm/prompt),
// панель над выделенным текстом, медиапанель Windows. Этап 14 плана.
public sealed partial class MainWindow
{
    /// <summary>Окна страниц, звук, медиапанель, сеть. Зовётся один раз при построении окна (когда окно вопросов уже есть или будет).</summary>
    private void BuildPageExtras()
    {
        if (_isPrimary)
        {
            // Окна-вопросы страниц приложений — в основном окне; у вкладок — в окне вкладки (AttachPageExtras).
            ScriptDialogs.Host = () => _dialogs;
            ScriptDialogs.Reveal = RevealForDialog;
        }
        InitAudio();
        if (_isPrimary) WatchNetwork(); // сеть и ссылки приложений — одни на программу
    }

    /// <summary>
    /// <paramref name="tab"/> — вкладка (null у стартовой страницы и приложений), <paramref name="site"/> — приложение.
    /// Вызывается один раз для страницы сразу после подключения к движку, до первого перехода.
    /// </summary>
    private void AttachPageExtras(CoreWebView2 cw, TabContext context, BrowserTab? tab, Site? site)
    {
        // Ссылка на chrome://settings… (и edge://settings…) в странице открывает наши настройки, а не страницу движка (WPF: OnNavigationStarting).
        cw.NavigationStarting += (_, e) =>
        {
            if (!IsSettingsLink(e.Uri)) return;
            e.Cancel = true;
            var target = e.Uri;
            DispatcherQueue.TryEnqueue(() =>
            {
                var w = tab != null ? Host(tab) : site != null ? Focused ?? this : this;
                w.OpenSettingsLink(target);
                if (site != null) { _edge?.ClosePopup(); w.BringToFront(); } // из приложения — показать браузер
            });
        };
        if (tab != null || site == null) ScriptDialogs.Attach(cw, () => Host(tab)._dialogs, () => Host(tab).RevealForDialog());
        else ScriptDialogs.AttachApp(cw, () => site.View);
        AppLinks.Attach(cw, (url, from, byUser) =>
        {
            if (site != null)
            {
                // Страница приложения: вопрос там, где она на экране; спрятанная без щелчка ничего не запускает.
                var own = site.View is { } view ? ScriptDialogs.HostFor(view) : null;
                if (own == null && !byUser) return;
                var main = Focused ?? this;
                _ = AppLinks.OpenAsync(url, from, byUser, own ?? main._dialogs, own != null ? null : main.RevealForDialog);
                return;
            }
            var w = Host(tab);
            // Вкладку открыли только ради этой ссылки (window.open("") и переход, «Открыть в новой вкладке») — она пустая и не нужна.
            if (tab is { Removed: false } && (cw.Source is null or "" or "about:blank") && !cw.CanGoBack) w.CloseTab(tab);
            w.OpenAppLink(url, from, byUser, context);
        });
        AttachKeys(cw, tab, site);
        VideoWindow.Attach(cw);
        _ = SelectionPopup.AttachAsync(cw, text => Host(tab).SearchSelection(text, context, fromApp: tab == null && site != null), CopyText);
        _ = MediaControls.AttachAsync(new MediaControls.Source(
            cw,
            () => tab?.Url is { Length: > 0 } url ? url : cw.Source ?? "",
            () => tab?.Title is { Length: > 0 } title ? title : cw.DocumentTitle ?? "",
            () => site?.Name ?? UrlUtil.HostOf(cw.Source), context.Kind == PageOwnerKind.Incognito));
    }

    /// <summary>Адрес наших настроек: chrome://settings…, edge://settings…, browser://settings (и «Данные сайтов»).</summary>
    internal static bool IsSettingsLink(string? url) => url != null && (UrlUtil.IsSettings(url)
        || url.StartsWith("chrome://settings", StringComparison.OrdinalIgnoreCase) || url.StartsWith("edge://settings", StringComparison.OrdinalIgnoreCase));

    /// <summary>Открывает настройки по адресу из страницы или расширения (данные сайтов — сразу на своём разделе).</summary>
    internal void OpenSettingsLink(string url)
    {
        var lower = url.ToLowerInvariant();
        OpenSettings(UrlUtil.IsSiteData(url) || lower.Contains("sitedata") || lower.Contains("content/all") ? "Данные сайтов" : null);
    }

    /// <summary>Ссылка на приложение компьютера: запустить или спросить в этом окне. <paramref name="from"/> — кто просит (null — сам человек).</summary>
    /// <param name="context">Чья страница просит; null — само окно.</param>
    private void OpenAppLink(string url, string? from, bool byUser, TabContext? context = null) =>
        _ = AppLinks.OpenAsync(url, from, byUser, _dialogs, RevealForDialog, remember: (context ?? WindowContext).Kind != PageOwnerKind.Incognito);

    /// <summary>Клавиши внутри страницы: фокус в WebView2 — XAML-акселераторы не срабатывают, поэтому сочетания ловит скрипт.</summary>
    private void AttachKeys(CoreWebView2 cw, BrowserTab? tab, Site? site)
    {
        cw.WebMessageReceived += (_, e) =>
        {
            string? message = null;
            try { message = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
            if (message != null) Host(tab).OnPageKeyMessage(message, tab, site);
        };
        _ = AddKeyScriptAsync(cw);
    }

    private static async Task AddKeyScriptAsync(CoreWebView2 cw)
    {
        try { await cw.AddScriptToExecuteOnDocumentCreatedAsync(KeyScript); }
        catch { /* страницу закрыли */ }
    }

    /// <summary>Лупа над выделенным текстом: поиск в новой вкладке рядом с открытой.</summary>
    private void SearchSelection(string text, TabContext context, bool fromApp)
    {
        OpenTab(UrlUtil.SearchUrl(_ui.SearchEngine, text), context, activate: true, after: _active);
        if (fromApp) BringToFront(); // искали из приложения (попап, окно) — показываем браузер
    }

    /// <summary>Копирует текст; буфер обмена занят другой программой — ещё две попытки через 30 мс (как в WPF-версии).</summary>
    private static async void CopyText(string text)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(text);
                Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
                Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
                return;
            }
            catch (Exception ex)
            {
                if (attempt >= 2) { Journal.Log(ex); return; }
            }
            await Task.Delay(30);
        }
    }

    /// <summary>Главное окно спрятано (трей, свёрнуто) — вывести, чтобы вопрос страницы был виден.</summary>
    private void RevealForDialog()
    {
        if (!AppWindow.IsVisible || _presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized) BringToFront();
    }
}
