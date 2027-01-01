using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Windows shown by the page itself (alert, confirm, prompt, "Leave site?") are drawn in the program's style,
/// not as WebView2 system windows. Shown in the question window of the main window (<see cref="DialogHost"/>).
/// The engine's own questions about the page go to the same place: sign-in (<see cref="SiteSignIn"/>), notifications (<see cref="NotifyPermission"/>),
/// location, microphone and the like (<see cref="SitePermission"/>).
/// </summary>
public static class ScriptDialogs
{
    /// <summary>Question window of the main window (null: the profile is closing).</summary>
    public static Func<DialogHost?> Host { get; set; } = () => null;

    /// <summary>The main window is hidden (tray, minimized): bring it up so the question is visible.</summary>
    public static Action Reveal { get; set; } = () => { };

    /// <param name="context">Whose page it is: its profile keeps the answer about notifications.</param>
    /// <param name="host">Question window for this page (for a tab, of the window it is open in); null: the main window's.</param>
    public static void Attach(CoreWebView2 cw, TabContext context, Func<DialogHost?>? host = null, Action? reveal = null)
    {
        SiteSignIn.Attach(cw, () => (host ?? Host)());
        NotifyPermission.Attach(cw, context, () => (host ?? Host)());
        SitePermission.Attach(cw, () => (host ?? Host)());
        cw.Settings.AreDefaultScriptDialogsEnabled = false;
        cw.ScriptDialogOpening += async (_, e) =>
        {
            // The page waits for the reply until the deferral is completed.
            var deferral = e.GetDeferral();
            try { await AnswerAsync(e, (host ?? Host)(), reveal ?? Reveal); }
            catch (Exception ex) { Journal.Log(ex); /* the window did not show: the page gets "cancel" */ }
            finally { deferral.Complete(); }
        };
    }

    /// <summary>
    /// App page: the question window is in the popup or separate window it is in now (above them, as in the WPF version), and the browser
    /// is not pulled out of the tray. A page in a hidden popup (kept in memory) uses the main window, which is brought up.
    /// </summary>
    public static void AttachApp(CoreWebView2 cw, TabContext context, Func<Microsoft.UI.Xaml.Controls.WebView2?> view)
    {
        DialogHost? Where() => (view() is { } v ? HostFor(v) : null) ?? Host();
        SiteSignIn.Attach(cw, Where);
        NotifyPermission.Attach(cw, context, Where);
        SitePermission.Attach(cw, Where);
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

    /// <summary>Question window of the popup or separate window the page is in now, if it is on screen; otherwise null.</summary>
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
