namespace MyBrowser.Next;

/// <summary>Consent to anonymous error reports (<see cref="ErrorReports"/>): the question at first run and the switch in settings.</summary>
internal static class ErrorConsent
{
    public static readonly string What = L.T("error_reports.what");

    public static string Version => typeof(ErrorConsent).Assembly.GetName().Version?.ToString(3) ?? "";

    private static UiTimer? _wait;

    /// <summary>Asks when a browser window is on screen (on start to tray, when it is opened). Closed without an answer: asks at the next start.</summary>
    public static void AskWhenVisible()
    {
        _wait = new UiTimer { Interval = TimeSpan.FromSeconds(1) };
        _wait.Tick += async (_, _) =>
        {
            if ((MainWindow.Focused ?? MainWindow.Primary) is not { IsOnScreen: true } window || window.Dialogs.IsOpen) return;
            _wait.Stop();
            try { await AskAsync(window.Dialogs); }
            catch (Exception ex) { Journal.Log(ex); }
        };
        _wait.Start();
    }

    private static async Task AskAsync(DialogHost dialogs)
    {
        while (Session.Config.ErrorReports == null) // while the question was waiting, it could have been answered in settings
        {
            var answer = await dialogs.Ask(L.T("error_reports.ask_title"),
                L.T("error_reports.ask_text", ("what", What)),
                600, L.T("error_reports.agree_button"), L.T("error_reports.decline_button"));
            if (answer < 0) return;
            if (answer == 0) { Set(true); return; }
            var sure = await dialogs.Ask(L.T("error_reports.sure_title"),
                L.T("error_reports.sure_text"),
                460, L.T("error_reports.back_button"), L.T("error_reports.sure_decline_button"));
            if (sure == 1) { Set(false); return; }
        }
    }

    public static void Set(bool send)
    {
        Session.Config.ErrorReports = send;
        Session.SaveSoon();
        if (send) ErrorReports.Allow(Version);
        else ErrorReports.Forbid();
    }
}
