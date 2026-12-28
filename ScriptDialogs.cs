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

    /// <summary>
    /// Страница приложения: окно-вопрос — в попапе или отдельном окне, где она сейчас (как в WPF-версии, над ними), и браузер
    /// из трея не достаётся. Страница в спрятанном попапе (держится в памяти) — в главном окне, оно выводится.
    /// </summary>
    public static void AttachApp(CoreWebView2 cw, Func<Microsoft.UI.Xaml.Controls.WebView2?> view)
    {
        cw.Settings.AreDefaultScriptDialogsEnabled = false;
        cw.ScriptDialogOpening += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                var own = view() is { } v ? HostFor(v) : null;
                await AnswerAsync(e, own ?? Host(), own != null ? () => { } : Reveal);
            }
            catch (Exception ex) { Journal.Log(ex); }
            finally { deferral.Complete(); }
        };
    }

    /// <summary>Окно-вопрос попапа или отдельного окна, где сейчас страница, если оно на экране; иначе null.</summary>
    internal static DialogHost? HostFor(Microsoft.UI.Xaml.Controls.WebView2 view)
    {
        if (view.Visibility != Microsoft.UI.Xaml.Visibility.Visible) return null;
        for (Microsoft.UI.Xaml.DependencyObject? x = view; x != null; x = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetParent(x) ?? (x as Microsoft.UI.Xaml.FrameworkElement)?.Parent)
            if (x is Microsoft.UI.Xaml.Controls.Panel p && p.Children.OfType<DialogHost>().FirstOrDefault() is { } d)
                return d.XamlRoot?.IsHostVisible == true ? d : null;
        return null;
    }

    private static async Task AnswerAsync(CoreWebView2ScriptDialogOpeningEventArgs e, DialogHost? dialogs, Action reveal)
    {
        if (dialogs == null) return;
        reveal();
        var (message, question) = Titles(e.Uri);
        switch (e.Kind)
        {
            case CoreWebView2ScriptDialogKind.Alert:
                await dialogs.ForPage().Info(message, e.Message);
                e.Accept();
                break;
            case CoreWebView2ScriptDialogKind.Confirm:
                if (await dialogs.ForPage().Choose(question, e.Message, L.T("common.ok")) == 0) e.Accept();
                break;
            case CoreWebView2ScriptDialogKind.Prompt:
                if (await dialogs.ForPage().Prompt(question, e.Message, e.DefaultText) is { } text)
                {
                    e.ResultText = text;
                    e.Accept();
                }
                break;
            case CoreWebView2ScriptDialogKind.Beforeunload:
                if (await dialogs.ForPage().Choose(L.T("script_dialogs.leave_title"), L.T("script_dialogs.leave_text"), L.T("script_dialogs.leave_button")) == 0) e.Accept();
                break;
        }
    }

    private static (string Message, string Question) Titles(string uri) =>
        !Uri.TryCreate(uri, UriKind.Absolute, out var u) || string.IsNullOrEmpty(u.Host) ? (L.T("script_dialogs.message_from_page"), L.T("script_dialogs.question_from_page"))
        : u.Scheme == "chrome-extension" ? (L.T("script_dialogs.message_from_extension"), L.T("script_dialogs.question_from_extension"))
        : (L.T("script_dialogs.message_from_site", ("site", u.Host)), L.T("script_dialogs.question_from_site", ("site", u.Host)));
}
