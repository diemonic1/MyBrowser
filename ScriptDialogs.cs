using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Окна, которые показывает сама страница (alert, confirm, prompt, «Покинуть сайт?»), — в оформлении программы,
/// а не системные окна WebView2. Показываются в окне-вопросе главного окна (<see cref="DialogHost"/>).
/// </summary>
public static class ScriptDialogs
{
    /// <summary>Окно вопросов главного окна (null — профиль закрывается).</summary>
    public static Func<DialogHost?> Host { get; set; } = () => null;

    /// <summary>Главное окно спрятано (трей, свёрнуто) — вывести его, чтобы вопрос был виден.</summary>
    public static Action Reveal { get; set; } = () => { };

    /// <param name="host">Окно вопросов для этой страницы (вкладка — окна, где она открыта); null — главного окна.</param>
    public static void Attach(CoreWebView2 cw, Func<DialogHost?>? host = null, Action? reveal = null)
    {
        cw.Settings.AreDefaultScriptDialogsEnabled = false;
        cw.ScriptDialogOpening += async (_, e) =>
        {
            // Страница ждёт ответа, пока не завершена отсрочка.
            var deferral = e.GetDeferral();
            try { await AnswerAsync(e, (host ?? Host)(), reveal ?? Reveal); }
            catch (Exception ex) { Journal.Log(ex); /* окно не показалось — страница получит «отмену» */ }
            finally { deferral.Complete(); }
        };
    }

    private static async Task AnswerAsync(CoreWebView2ScriptDialogOpeningEventArgs e, DialogHost? dialogs, Action reveal)
    {
        if (dialogs == null) return;
        reveal();
        var site = Site(e.Uri);
        switch (e.Kind)
        {
            case CoreWebView2ScriptDialogKind.Alert:
                await dialogs.Info($"Сообщение от {site}", e.Message);
                e.Accept();
                break;
            case CoreWebView2ScriptDialogKind.Confirm:
                if (await dialogs.Choose($"Вопрос от {site}", e.Message, "ОК") == 0) e.Accept();
                break;
            case CoreWebView2ScriptDialogKind.Prompt:
                if (await dialogs.Prompt($"Вопрос от {site}", e.Message, e.DefaultText) is { } text)
                {
                    e.ResultText = text;
                    e.Accept();
                }
                break;
            case CoreWebView2ScriptDialogKind.Beforeunload:
                if (await dialogs.Choose("Покинуть страницу?", "Внесённые изменения могут не сохраниться.", "Покинуть") == 0) e.Accept();
                break;
        }
    }

    private static string Site(string uri) =>
        !Uri.TryCreate(uri, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host) ? "страницы"
        : u.Scheme == "chrome-extension" ? "расширения"
        : u.Host;
}
