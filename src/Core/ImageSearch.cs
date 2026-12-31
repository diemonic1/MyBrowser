using System.Text;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>Search-by-image addresses (Yandex Images, Google Lens). MainWindow.ImageSearch.cs opens them.</summary>
public static class ImageSearch
{
    public const string YandexPage = "https://yandex.ru/images/";

    public static string YandexByAddress(string image) => YandexPage + "search?rpt=imageview&url=" + Uri.EscapeDataString(image);
    public static string GoogleByAddress(string image) => "https://lens.google.com/uploadbyurl?url=" + Uri.EscapeDataString(image);

    /// <summary>
    /// A link in the Lens panel leads from the results to a found site: it opens in a tab, Lens stays. Google's own pages stay in the panel, and so does
    /// everything during a sign-in: it goes through accounts.youtube.com, and for a work account through the company's site.
    /// </summary>
    public static bool LeavesLens(string? from, string? to)
    {
        if (!Uri.TryCreate(from, UriKind.Absolute, out var a) || !Uri.TryCreate(to, UriKind.Absolute, out var b)) return false;
        if (b.Scheme is not ("http" or "https")) return false;
        if (!IsGoogle(a.Host) || a.Host.StartsWith("accounts.", StringComparison.OrdinalIgnoreCase)) return false;
        return !IsGoogle(b.Host) && !b.Host.Equals("accounts.youtube.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>google.com, google.de, google.com.tr and their subdomains.</summary>
    private static bool IsGoogle(string host) => GoogleHost.IsMatch(host);

    private static readonly Regex GoogleHost = new(@"^([a-z0-9-]+\.)*google\.([a-z]{2,3}|com?\.[a-z]{2})$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>A form with the image, as Chrome sends it for "Search with Google".</summary>
    public static (string Url, string ContentType, byte[] Body) GoogleUpload(byte[] png, int width, int height)
    {
        var boundary = "----MyBrowser" + Guid.NewGuid().ToString("N");
        var body = new MemoryStream();
        void Text(string s) => body.Write(Encoding.UTF8.GetBytes(s));
        Text($"--{boundary}\r\nContent-Disposition: form-data; name=\"encoded_image\"; filename=\"image.png\"\r\nContent-Type: image/png\r\n\r\n");
        body.Write(png);
        Text($"\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"processed_image_dimensions\"\r\n\r\n{width},{height}");
        Text($"\r\n--{boundary}--\r\n");
        return ("https://lens.google.com/v3/upload?ep=ccm&re=dcsp&s=4&hl=" + L.Web + "&st=" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            "multipart/form-data; boundary=" + boundary, body.ToArray());
    }
}
