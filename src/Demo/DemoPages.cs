using System.Net;
using System.Text;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// The demo has no network: every request of every page is answered here with an invented page (Demo/pages) or with "not found".
/// Only the built-in start page answers for itself (TabloPage).
/// </summary>
internal static class DemoPages
{
    public const string DesktopUrl = "https://desktop.example/";

    /// <summary>The start page always shows the same minute and weather, so that the pictures change only when the program does.</summary>
    private const string StartScript = """
        if (location.hostname === "bodaiot.github.io") {
          const Real = Date, shift = new Real(2027, 4, 14, 10, 9).getTime() - Real.now();
          window.Date = class extends Real {
            constructor(...a) { if (a.length) super(...a); else super(Real.now() + shift); }
            static now() { return Real.now() + shift; }
          };
          localStorage.setItem("tablo.weather", JSON.stringify({ key: "51.5,-0.12", celsius: 18, code: 1, isDay: true, at: Date.now() }));
        }
        """;

    /// <summary>Called for every page as soon as it exists, before its first address.</summary>
    public static void Attach(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(StartScript);
        cw.AddWebResourceRequestedFilter("*", CoreWebView2WebResourceContext.All);
        cw.WebResourceRequested += (_, e) =>
        {
            try
            {
                if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https")) return;
                if (url.Host == "bodaiot.github.io") return;
                var (bytes, mime) = Answer(url);
                e.Response = cw.Environment.CreateWebResourceResponse(new MemoryStream(bytes ?? [], writable: false).AsRandomAccessStream(),
                    bytes == null ? 404 : 200, bytes == null ? "Not Found" : "OK", "Content-Type: " + mime);
            }
            catch (Exception ex) { Journal.Log(ex); }
        };
    }

    private static (byte[]? Bytes, string Mime) Answer(Uri url)
    {
        const string html = "text/html; charset=utf-8";
        if (url.AbsoluteUri == DesktopUrl) return (Encoding.UTF8.GetBytes(DemoMode.PageText("desktop.html")), html);
        if (DemoMode.Find(url) is not { } place) return (null, "text/plain");
        if (url.AbsolutePath is "/icon.png" or "/favicon.ico") return (DemoMode.Icon(place.Icon), "image/png");
        if (place.Url != url.AbsoluteUri) return (null, "text/plain");
        if (place.Url == DemoMode.TelegramUrl) return (Encoding.UTF8.GetBytes(DemoMode.PageText("telegram.html")), html);
        // The unread count comes from the title, as with real sites (BadgeParser).
        var title = (place.Unread > 0 ? $"({place.Unread}) " : "") + place.Title;
        return (Encoding.UTF8.GetBytes(DemoMode.PageText("article.html").Replace("{title}", WebUtility.HtmlEncode(title)).Replace("{site}", WebUtility.HtmlEncode(place.Name))), html);
    }
}
