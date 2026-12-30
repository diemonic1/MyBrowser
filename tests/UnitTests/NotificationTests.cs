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

    [Fact]
    public void History_is_on_until_turned_off()
    {
        Assert.True(JsonSerializer.Deserialize<UiSettings>("{}")!.NotifyHistory);
        var off = JsonSerializer.Serialize(new UiSettings { NotifyHistory = false });
        Assert.False(JsonSerializer.Deserialize<UiSettings>(off)!.NotifyHistory);
        Assert.False(new UiSettings { NotifyHistory = false }.Clone().NotifyHistory);
    }
}
