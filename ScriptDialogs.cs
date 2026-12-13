using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Окна, которые показывает сама страница (alert, confirm, prompt, «Покинуть сайт?»), — в оформлении программы,
/// а не системные окна WebView2.
/// </summary>
public static class ScriptDialogs
{
    public static void Attach(WebView2 view)
    {
        var cw = view.CoreWebView2;
        cw.Settings.AreDefaultScriptDialogsEnabled = false;
        cw.ScriptDialogOpening += (_, e) =>
        {
            // Страница ждёт ответа, пока не завершена отсрочка; окно показываем после выхода из обработчика.
            var deferral = e.GetDeferral();
            view.Dispatcher.BeginInvoke(() =>
            {
                try { Answer(PageNursery.OwnerOf(view), e); }
                catch { /* окно не показалось — страница получит «отмену» */ }
                finally { deferral.Complete(); }
            });
        };
    }

    private static void Answer(Window? owner, CoreWebView2ScriptDialogOpeningEventArgs e)
    {
        var site = Site(e.Uri);
        switch (e.Kind)
        {
            case CoreWebView2ScriptDialogKind.Alert:
                Dialogs.Info(owner, $"Сообщение от {site}", e.Message);
                e.Accept();
                break;
            case CoreWebView2ScriptDialogKind.Confirm:
                if (Dialogs.Confirm(owner, $"Вопрос от {site}", e.Message, "ОК")) e.Accept();
                break;
            case CoreWebView2ScriptDialogKind.Prompt:
                if (Dialogs.Prompt(owner, $"Вопрос от {site}", e.Message, e.DefaultText) is { } text)
                {
                    e.ResultText = text;
                    e.Accept();
                }
                break;
            case CoreWebView2ScriptDialogKind.Beforeunload:
                if (Dialogs.Confirm(owner, "Покинуть страницу?", "Внесённые изменения могут не сохраниться.", "Покинуть")) e.Accept();
                break;
        }
    }

    private static string Site(string uri) =>
        !Uri.TryCreate(uri, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host) ? "страницы"
        : u.Scheme == "chrome-extension" ? "расширения"
        : u.Host;
}
