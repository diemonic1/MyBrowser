namespace MyBrowser.Next;

/// <summary>Согласие на анонимные отчёты об ошибках (<see cref="ErrorReports"/>): вопрос при первом запуске и выключатель в настройках.</summary>
internal static class ErrorConsent
{
    public const string What = "Отправляются тип и место ошибки в программе, текст ошибки и версии MyBrowser, Windows и .NET. " +
        "Адреса сайтов, пути к файлам, имена и почта из текста убираются, а о профилях с паролем не отправляется ничего. Отчёты принимает сервис BugSnag.";

    public static string Version => typeof(ErrorConsent).Assembly.GetName().Version?.ToString(3) ?? "";

    private static UiTimer? _wait;

    /// <summary>Спрашивает, когда окно браузера на экране (при запуске в трей — когда его откроют). Закрыли без ответа — спросит при следующем запуске.</summary>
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
        while (Session.Config.ErrorReports == null) // пока вопрос ждал, могли ответить в настройках
        {
            var answer = await dialogs.Ask("Помогите сделать MyBrowser надёжнее",
                "Если в программе случится ошибка, она может сама сообщить о ней разработчикам.\n\n" + What +
                "\n\nИзменить решение можно в любой момент: Настройки → Общие.",
                600, "Согласиться отправлять анонимные отчёты об ошибках", "Отказаться");
            if (answer < 0) return;
            if (answer == 0) { Set(true); return; }
            var sure = await dialogs.Ask("Действительно отказаться?",
                "Без отчётов разработчики не узнают об ошибках, которые случаются у вас, и вряд ли смогут помочь с ними.",
                460, "Вернуться", "Всё равно отказаться");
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
