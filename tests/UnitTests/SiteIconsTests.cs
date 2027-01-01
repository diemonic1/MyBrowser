using MyBrowser;
using Xunit;

public class SiteIconsTests
{
    private static readonly string[] Hosts =
        ["core.telegram.org", "web.telegram.org", "mail.google.com", "google.com", "console.cloud.google.com", "notgoogle.com", "a.b.deep.io", "long.deep.io"];

    [Theory]
    [InlineData("google.com", "google.com")]
    [InlineData("telegram.org", "web.telegram.org")]
    [InlineData("deep.io", "long.deep.io")]
    [InlineData("gle.com", null)]
    [InlineData("org.telegram", null)]
    [InlineData("", null)]
    public void Icon_is_own_or_of_the_nearest_subdomain(string domain, string? host) => Assert.Equal(host, SiteIcons.HostFor(domain, Hosts));
}
