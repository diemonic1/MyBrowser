namespace MyBrowser.UnitTests;

/// <summary>Another profile's windows when it is made the main one: the addresses reach only itself and nothing is lost.</summary>
public class ProfileWindowsTests
{
    private static readonly ProfileInfo Main = new() { Id = "default", Name = "Main", IsDefault = true };
    private static readonly ProfileInfo Work = new() { Id = "work", Name = "Work" };
    private static readonly ProfileInfo Locked = new() { Id = "locked", Name = "Personal", Crypto = new ProfileCrypto() };
    private static readonly ProfileInfo[] All = [Main, Work, Locked];

    private static WindowState Window(params string[] urls) =>
        new() { Active = 0, Tabs = urls.Select(u => new TabState { Url = u, Title = u }).ToList() };

    [Fact]
    public void Only_their_profile_gets_the_windows_and_once()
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
    public void Window_with_only_the_start_page_does_not_come_back()
    {
        var handover = new WindowHandover();
        handover.Keep("work", [Window(), Window("https://a.ru/")]);
        Assert.Equal("https://a.ru/", Assert.Single(Assert.Single(handover.Take("work")).Tabs).Url);
    }

    [Fact]
    public void Profile_did_not_open_so_addresses_are_not_lost_and_with_a_password_go_to_no_one()
    {
        var handover = new WindowHandover();
        handover.Keep("work", [Window("https://a.ru/"), Window("https://b.ru/")]);
        handover.Keep("locked", [Window("https://secret.ru/")]);
        Assert.Empty(handover.Take("default")); // the main one opened instead: it is not given foreign ones
        Assert.Equal([(Work, "https://a.ru/"), (Work, "https://b.ru/")], handover.Drop(All));
        Assert.Empty(handover.Take("locked")); // and they did not stay in memory
        Assert.Empty(handover.Take("work"));
    }

    [Fact]
    public void Closed_in_two_steps_all_come_back()
    {
        var handover = new WindowHandover();
        handover.Keep("work", [Window("https://a.ru/")]);
        handover.Keep("work", []);
        handover.Keep("work", [Window("https://b.ru/")]);
        Assert.Equal(["https://a.ru/", "https://b.ru/"], handover.Take("work").Select(w => w.Tabs[0].Url));
    }
}
