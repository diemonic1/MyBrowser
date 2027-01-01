using System.Net;
using System.Net.Http;

namespace MyBrowser.UnitTests;

/// <summary>The small request about a file or a cover. The server is a fake one.</summary>
public class MediaRequestTests
{
    private sealed class Server(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Asked = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken stop)
        {
            Asked.Add(request);
            return Task.FromResult(answer(request));
        }
    }

    private static MediaRequest Request(Server server) =>
        new("https://a.test/a.mp3", "https://a.test/page?id=1", url => Task.FromResult("from=" + new Uri(url).Host), new HttpMessageInvoker(server));

    [Fact]
    public async Task Cookies_and_the_page_address_of_one_site_do_not_go_to_another_after_a_redirect()
    {
        var server = new Server(r => r.RequestUri!.Host == "a.test" ? new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://b.test/file") } } : new(HttpStatusCode.OK));
        using var answer = await Request(server).OpenAsync(onlyStart: true, default);
        Assert.Equal(["from=a.test", "from=b.test"], server.Asked.Select(r => r.Headers.GetValues("Cookie").Single()));
        Assert.Equal(["https://a.test/page?id=1", "https://a.test/"], server.Asked.Select(r => r.Headers.Referrer!.AbsoluteUri));
    }

    [Fact]
    public async Task A_refusal_is_told_with_its_code_and_an_endless_redirect_stops()
    {
        Assert.Equal(HttpStatusCode.Forbidden, (await Assert.ThrowsAsync<HttpRequestException>(() => Request(new(_ => new(HttpStatusCode.Forbidden))).OpenAsync(false, default))).StatusCode);
        var loop = new Server(_ => new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://a.test/a.mp3") } });
        await Assert.ThrowsAsync<HttpRequestException>(() => Request(loop).OpenAsync(false, default));
        Assert.True(loop.Asked.Count < 20);
    }

    [Theory]
    [InlineData("https://a.test/page", "http://a.test/a.mp3", null)]
    [InlineData("https://a.test/page", "https://cdn.test/a.mp3", "https://a.test/")]
    [InlineData("about:blank", "https://cdn.test/a.mp3", null)]
    [InlineData(null, "https://cdn.test/a.mp3", null)]
    public void What_is_told_about_the_page(string? page, string url, string? told) => Assert.Equal(told, MediaRequest.RefererFor(page, url));
}
