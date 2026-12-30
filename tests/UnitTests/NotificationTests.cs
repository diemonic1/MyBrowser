namespace MyBrowser.UnitTests;

/// <summary>Notification settings and how a site is named in questions about it.</summary>
public class NotificationTests
{
    [Theory]
    [InlineData("https://calendar.google.com:443", "calendar.google.com")]
    [InlineData("https://www.example.com/path?q=1", "www.example.com")]
    [InlineData("https://example.com:8443/", "example.com:8443")]
    [InlineData("http://example.com", "http://example.com")]
    [InlineData("http://192.168.0.1:8080/", "http://192.168.0.1:8080")]
    [InlineData("https://user:secret@example.com/", "example.com")]
    [InlineData("not an address", "not an address")]
    [InlineData(null, "")]
    public void Site_is_named_by_its_exact_address(string? url, string name) => Assert.Equal(name, UrlUtil.SiteName(url));

    [Theory]
    [InlineData("https://Calendar.google.com:443/", "https://calendar.google.com")]
    [InlineData("https://a.ru:8443", "https://a.ru:8443")]
    [InlineData("http://user@a.ru/x?y", "http://a.ru")]
    [InlineData("http://[::1]:80/", "http://[::1]")]
    [InlineData("https://пример.рф", "https://xn--e1afmkfd.xn--p1ai")]
    [InlineData("chrome-extension://abc", null)]
    [InlineData("a.ru", null)]
    [InlineData(null, null)]
    public void Site_address_has_one_form(string? url, string? origin) => Assert.Equal(origin, NotifySites.Origin(url));

    [Theory]
    [InlineData("ns/https://a.ru", "true", true)]
    [InlineData("ns/https://a.ru", "\"ask\"", false)]
    [InlineData("ns/https://a.ru/", "true", false)]
    [InlineData("ns/file:///c:/x", "true", false)]
    [InlineData("site/https://a.ru", "true", false)]
    public void Unsuitable_record_is_not_ours(string key, string value, bool ours) => Assert.Equal(ours, NotifySites.IsRecord(key, value));

    [Fact]
    public void Engine_is_brought_to_the_saved_answers()
    {
        var saved = new Dictionary<string, bool> { ["https://a.ru"] = true, ["https://b.ru"] = false, ["https://c.ru"] = true };
        var engine = new Dictionary<string, bool> { ["https://a.ru"] = false, ["https://b.ru"] = false, ["https://old.ru"] = true };
        var (all, forEngine) = NotifySites.Reconcile(saved, engine);
        Assert.Equal(4, all.Count);
        Assert.True(all["https://old.ru"]);
        Assert.Equal([new("https://a.ru", true), new("https://c.ru", true)], forEngine.OrderBy(s => s.Key));
        Assert.Empty(NotifySites.Reconcile(all, all).ForEngine);
    }

    [Fact]
    public void History_is_on_until_turned_off()
    {
        Assert.True(JsonSerializer.Deserialize<UiSettings>("{}")!.NotifyHistory);
        var off = JsonSerializer.Serialize(new UiSettings { NotifyHistory = false });
        Assert.False(JsonSerializer.Deserialize<UiSettings>(off)!.NotifyHistory);
        Assert.False(new UiSettings { NotifyHistory = false }.Clone().NotifyHistory);
    }
}
