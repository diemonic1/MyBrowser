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
        ScriptDialogs.Host = () => _dialogs;
        ScriptDialogs.Reveal = RevealForDialog;
        InitAudio();
        WatchNetwork();
    }

    /// <summary>
    /// <paramref name="tab"/> — вкладка (null у стартовой страницы и приложений), <paramref name="site"/> — приложение.
    /// Вызывается один раз для страницы сразу после подключения к движку, до первого перехода.
    /// </summary>
    private void AttachPageExtras(CoreWebView2 cw, BrowserTab? tab, Site? site)
    {
        ScriptDialogs.Attach(cw);
        _ = SelectionPopup.AttachAsync(cw, text => SearchSelection(text, fromApp: tab == null && site != null), CopyText);
        _ = MediaControls.AttachAsync(new MediaControls.Source(
            cw,
            () => tab?.Url is { Length: > 0 } url ? url : cw.Source ?? "",
            () => tab?.Title is { Length: > 0 } title ? title : cw.DocumentTitle ?? "",
            () => site?.Name ?? UrlUtil.HostOf(cw.Source)));
    }

    /// <summary>Лупа над выделенным текстом: поиск в новой вкладке рядом с открытой.</summary>
    private void SearchSelection(string text, bool fromApp)
    {
        OpenTab(UrlUtil.SearchUrl(_ui.SearchEngine, text), activate: true, after: _active);
        if (fromApp) BringToFront(); // искали из приложения (попап, окно) — показываем браузер
    }

    private static void CopyText(string text)
    {
        try
        {
            var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
            data.SetText(text);
            Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data);
            Windows.ApplicationModel.DataTransfer.Clipboard.Flush();
        }
        catch (Exception ex) { Journal.Log(ex); } // буфер обмена занят другой программой
    }

    /// <summary>Главное окно спрятано (трей, свёрнуто) — вывести, чтобы вопрос страницы был виден.</summary>
    private void RevealForDialog()
    {
        if (!AppWindow.IsVisible || _presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized) BringToFront();
    }
}
