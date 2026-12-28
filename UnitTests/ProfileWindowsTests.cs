namespace MyBrowser.UnitTests;

/// <summary>Окна другого профиля, когда его делают основным: адреса доходят только до него самого и ничего не теряется.</summary>
public class ProfileWindowsTests
{
    private static readonly ProfileInfo Main = new() { Id = "default", Name = "Основной", IsDefault = true };
    private static readonly ProfileInfo Work = new() { Id = "work", Name = "Работа" };
    private static readonly ProfileInfo Locked = new() { Id = "locked", Name = "Личный", Crypto = new ProfileCrypto() };
    private static readonly ProfileInfo[] All = [Main, Work, Locked];

    private static WindowState Window(params string[] urls) =>
        new() { Active = 0, Tabs = urls.Select(u => new TabState { Url = u, Title = u }).ToList() };

    [Fact]
    public void Окна_получает_только_их_профиль_и_один_раз()
    {
        var handover = new WindowHandover();
        handover.Keep("locked", [Window("https://a.ru/", "https://b.ru/"), Window("https://c.ru/")]);
        Assert.Empty(handover.Take("work"));
        Assert.Empty(handover.Take(null));
        Assert.Equal([2, 1], handover.Take("locked").Select(w => w.Tabs.Count));
        Assert.Empty(handover.Take("locked"));
        Assert.Empty(handover.Drop(All));
    }

    [Fact]
    public void Окно_с_одной_стартовой_не_возвращается()
    {
        var handover = new WindowHandover();
        handover.Keep("work", [Window(), Window("https://a.ru/")]);
        Assert.Equal("https://a.ru/", Assert.Single(Assert.Single(handover.Take("work")).Tabs).Url);
    }

    [Fact]
    public void Профиль_не_открылся_адреса_не_пропадают_а_с_паролем_никому_не_достаются()
    {
        var handover = new WindowHandover();
        handover.Keep("work", [Window("https://a.ru/"), Window("https://b.ru/")]);
        handover.Keep("locked", [Window("https://secret.ru/")]);
        Assert.Empty(handover.Take("default")); // вместо него открылся основной: чужого ему не отдают
        Assert.Equal([(Work, "https://a.ru/"), (Work, "https://b.ru/")], handover.Drop(All));
        Assert.Empty(handover.Take("locked")); // и в памяти не остались
        Assert.Empty(handover.Take("work"));
    }

    [Fact]
    public void Закрывали_в_два_приёма_возвращаются_все()
    {
        var handover = new WindowHandover();
        handover.Keep("work", [Window("https://a.ru/")]);
        handover.Keep("work", []);
        handover.Keep("work", [Window("https://b.ru/")]);
        Assert.Equal(["https://a.ru/", "https://b.ru/"], handover.Take("work").Select(w => w.Tabs[0].Url));
    }
}
