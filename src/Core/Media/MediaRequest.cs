using System.Net;
using System.Net.Http.Headers;

namespace MyBrowser;

/// <summary>
/// A small request for a page's media without the engine: the size of a file, a cover. The files themselves are downloaded by the engine:
/// servers like Cloudflare give them to a real browser only.
/// </summary>
/// <param name="cookies">The "Cookie" header for an address: asked again after every redirect, so that one site's cookies do not go to another.</param>
public sealed class MediaRequest(string address, string? referer, Func<string, Task<string>> cookies, HttpMessageInvoker? http = null)
{
    private static readonly HttpMessageInvoker Shared = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(10), PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

    /// <summary>Asks; the answer comes as soon as the headers arrive. Throws <see cref="HttpRequestException"/> with the code if the server refused.</summary>
    /// <param name="onlyStart">Only the first byte is needed: the headers tell the rest.</param>
    public async Task<HttpResponseMessage> OpenAsync(bool onlyStart, CancellationToken stop)
    {
        var url = new Uri(address);
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, url) { Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower };
            // Not the name of a browser: a program that calls itself Chrome but is not one is refused.
            request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0");
            request.Headers.TryAddWithoutValidation("Accept", "*/*");
            if (RefererFor(referer, url.AbsoluteUri) is { } page) request.Headers.Referrer = new Uri(page);
            if (await cookies(url.AbsoluteUri) is { Length: > 0 } found) request.Headers.TryAddWithoutValidation("Cookie", found);
            if (onlyStart) request.Headers.Range = new RangeHeaderValue(0, 0);
            var answer = await (http ?? Shared).SendAsync(request, stop);
            if (answer.IsSuccessStatusCode)
            {
                answer.RequestMessage = request; // its address is the final one, after the redirects
                return answer;
            }
            var (status, next) = (answer.StatusCode, answer.Headers.Location);
            answer.Dispose();
            if ((int)status is not (301 or 302 or 303 or 307 or 308) || next == null) throw new HttpRequestException($"The server answered {(int)status}", null, status);
            url = new Uri(url, next);
            if (hop >= 10 || url.Scheme is not ("http" or "https")) throw new HttpRequestException("Bad redirect");
        }
    }

    /// <summary>Header of an answer by name, for <see cref="MediaAnswer"/>.</summary>
    public static string? Header(HttpResponseMessage answer, string name) =>
        answer.Headers.NonValidated.TryGetValues(name, out var a) ? a.ToString() : answer.Content.Headers.NonValidated.TryGetValues(name, out var b) ? b.ToString() : null;

    /// <summary>What a browser tells about the page by default: the whole address to its own site, only the site to another, nothing over an open connection.</summary>
    public static string? RefererFor(string? page, string url)
    {
        if (!Uri.TryCreate(page, UriKind.Absolute, out var p) || p.Scheme is not ("http" or "https") || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        if (p.Scheme == "https" && u.Scheme == "http") return null;
        return p.Scheme == u.Scheme && p.Authority == u.Authority ? p.GetLeftPart(UriPartial.Query) : p.GetLeftPart(UriPartial.Authority) + "/";
    }
}
