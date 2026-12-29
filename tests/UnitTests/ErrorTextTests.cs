namespace MyBrowser.UnitTests;

/// <summary>An error report goes to the internet: it must contain nothing about the person.</summary>
public class ErrorTextTests
{
    [Theory]
    [InlineData("Did not open https://bank.ru/acc?id=5 at all", "Did not open <address> at all")]
    [InlineData("no file C:\\Users\\Jürgen Müller\\résumé.docx", "no file <path>")]
    [InlineData("no \\\\nas\\fötos\\1.jpg", "no <path>")]
    [InlineData("mail to ivan@mail.ru was not sent", "mail to <email> was not sent")]
    [InlineData("server 192.168.0.12 is silent", "server <ip> is silent")]
    [InlineData("bookmark «My doctor» and \"password\"", "bookmark <…> and <…>")]
    [InlineData("no site clinic.example.com", "no site <name>")]
    [InlineData("failure in combase.dll", "failure in combase.dll")]
    [InlineData(null, "")]
    public void Personal_data_is_removed(string? text, string expected) => Assert.Equal(expected, ErrorReports.Clean(text));

    [Fact]
    public void User_and_computer_names_are_removed()
    {
        var clean = ErrorReports.Clean($"login {Environment.UserName} on {Environment.MachineName}");
        if (Environment.UserName.Length > 2) Assert.DoesNotContain(Environment.UserName, clean, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, clean, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Long_text_is_cut() => Assert.EndsWith("…", ErrorReports.Clean(new string('a', 10_000)));

    [Fact]
    public void Crash_from_the_Windows_log()
    {
        string[] entry = ["MyBrowser.exe", "2.0.100.0", "0", "combase.dll", "10.0.1.2", "0", "c0000005", "0001234"];
        var crash = ErrorReports.Crash(entry, DateTime.UtcNow);
        Assert.Equal("c0000005 combase.dll 10.0.1.2 +0001234", crash!.Value.Key);
        Assert.Contains("2.0.100", crash.Value.Event.ToJsonString());
        Assert.Null(ErrorReports.Crash(["other.exe", .. entry[1..]], DateTime.UtcNow));
        Assert.Null(ErrorReports.Crash([.. entry[..6], "e0434352", entry[7]], DateTime.UtcNow)); // a .NET exception — it has its own report
        Assert.Null(ErrorReports.Crash(entry[..5], DateTime.UtcNow));
    }
}
