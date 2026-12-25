namespace MyBrowser.UnitTests;

/// <summary>Отчёт об ошибке уходит в интернет: в нём не должно быть ничего о человеке.</summary>
public class ErrorTextTests
{
    [Theory]
    [InlineData("Не открылось https://bank.ru/acc?id=5 совсем", "Не открылось <адрес> совсем")]
    [InlineData("нет файла C:\\Users\\Иван Петров\\отчёт.docx", "нет файла <путь>")]
    [InlineData("нет \\\\nas\\фото\\1.jpg", "нет <путь>")]
    [InlineData("письмо ivan@mail.ru не ушло", "письмо <почта> не ушло")]
    [InlineData("сервер 192.168.0.12 молчит", "сервер <ip> молчит")]
    [InlineData("закладка «Мой врач» и \"пароль\"", "закладка <…> и <…>")]
    [InlineData("нет сайта clinic.example.com", "нет сайта <имя>")]
    [InlineData("сбой в combase.dll", "сбой в combase.dll")]
    [InlineData(null, "")]
    public void Личное_убирается(string? text, string expected) => Assert.Equal(expected, ErrorReports.Clean(text));

    [Fact]
    public void Имена_пользователя_и_компьютера_убираются()
    {
        var clean = ErrorReports.Clean($"вход {Environment.UserName} на {Environment.MachineName}");
        if (Environment.UserName.Length > 2) Assert.DoesNotContain(Environment.UserName, clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, clean, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Длинный_текст_обрезается() => Assert.EndsWith("…", ErrorReports.Clean(new string('а', 10_000)));

    [Fact]
    public void Падение_из_журнала_Windows()
    {
        string[] entry = ["MyBrowser.exe", "2.0.100.0", "0", "combase.dll", "10.0.1.2", "0", "c0000005", "0001234"];
        var crash = ErrorReports.Crash(entry, DateTime.UtcNow);
        Assert.Equal("c0000005 combase.dll 10.0.1.2 +0001234", crash!.Value.Key);
        Assert.Contains("2.0.100", crash.Value.Event.ToJsonString());
        Assert.Null(ErrorReports.Crash(["other.exe", .. entry[1..]], DateTime.UtcNow));
        Assert.Null(ErrorReports.Crash([.. entry[..6], "e0434352", entry[7]], DateTime.UtcNow)); // исключение .NET — о нём свой отчёт
        Assert.Null(ErrorReports.Crash(entry[..5], DateTime.UtcNow));
    }
}
