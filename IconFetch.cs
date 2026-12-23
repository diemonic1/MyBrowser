using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.RegularExpressions;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// Достаёт настоящий логотип приложения у самого сайта (как IconService в WPF-версии): apple-touch-icon, favicon.ico,
/// иконки из разметки главной страницы; берётся самая крупная. Сторонние сервисы иконок не используются.
/// Для приложений — по их адресу, для закладок (<see cref="BookmarkIconFetch"/>) — только по корню сайта.
/// </summary>
public static class IconFetch
{
    public sealed record Result(byte[] Png, int Width);

    private const int GoodEnough = 128;
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(6) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd(
            "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/149.0.0.0 Safari/537.36");
        return c;
    }

    public static async Task<Result?> FetchBestAsync(string siteUrl, string? overrideUrl = null, int goodEnough = GoodEnough)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var site)) return null;

        // Источник, заданный вручную (каталог), главнее: он нужен там, где автоопределение ошибается.
        if (overrideUrl != null && await TryAsync(overrideUrl) is { } forced) return forced;

        Result? best = null;
        foreach (var url in new[] { new Uri(site, "/apple-touch-icon.png").ToString(), new Uri(site, "/favicon.ico").ToString() })
        {
            var r = await TryAsync(url);
            if (r != null && (best == null || r.Width > best.Width)) best = r;
            if (best != null && best.Width >= goodEnough) break;
        }
        // Современные сайты отвечают на стандартные адреса страницей, а настоящие иконки объявляют в <link> главной страницы.
        if (best == null || best.Width < goodEnough)
        {
            foreach (var url in await DeclaredFromHtmlAsync(site))
            {
                var r = await TryAsync(url);
                if (r != null && (best == null || r.Width > best.Width)) best = r;
                if (best != null && best.Width >= goodEnough) break;
            }
        }
        return best;
    }

    private static readonly Regex LinkTag = new(@"<link\b[^>]*>", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex RelAttr = new(@"\brel\s*=\s*[""']([^""']*)[""']", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex HrefAttr = new(@"\bhref\s*=\s*[""']([^""']*)[""']", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex SizesAttr = new(@"\bsizes\s*=\s*[""'](\d+)x", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static async Task<List<string>> DeclaredFromHtmlAsync(Uri site)
    {
        var found = new List<(string Url, int Size)>();
        try
        {
            using var resp = await Http.GetAsync(site);
            if (!resp.IsSuccessStatusCode) return [];
            var html = await resp.Content.ReadAsStringAsync();
            if (html.Length > 400_000) html = html[..400_000];
            foreach (Match tag in LinkTag.Matches(html))
            {
                var rel = RelAttr.Match(tag.Value);
                var href = HrefAttr.Match(tag.Value);
                if (!rel.Success || !href.Success || !rel.Groups[1].Value.Contains("icon", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Uri.TryCreate(resp.RequestMessage?.RequestUri ?? site, System.Net.WebUtility.HtmlDecode(href.Groups[1].Value), out var abs)) continue;
                var size = SizesAttr.Match(tag.Value) is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;
                if (rel.Groups[1].Value.Contains("apple", StringComparison.OrdinalIgnoreCase)) size = Math.Max(size, 180);
                found.Add((abs.ToString(), size));
            }
        }
        catch { /* страница недоступна — обойдёмся тем, что есть */ }
        return found.OrderByDescending(f => f.Size).Select(f => f.Url).Distinct().Take(6).ToList();
    }

    /// <summary>Одна картинка по адресу («Найти на сайте» в окне закладки, иконки, объявленные страницей приложения).</summary>
    public static Task<Result?> FetchOneAsync(string url) => TryAsync(url);

    /// <summary>Картинка из файла (своя иконка закладки): самый крупный кадр, не больше 128 px, PNG.</summary>
    public static Task<Result?> FromBytesAsync(byte[] bytes) => NormalizeAsync(bytes);

    private static async Task<Result?> TryAsync(string url)
    {
        try
        {
            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0 || bytes.Length > 1_000_000) return null;
            return await NormalizeAsync(bytes);
        }
        catch { return null; }
    }

    /// <summary>Декодирует картинку (PNG/ICO/JPEG…), берёт самый крупный кадр, ужимает до 128 px и отдаёт PNG.</summary>
    private static async Task<Result?> NormalizeAsync(byte[] bytes)
    {
        try
        {
            using var input = new InMemoryRandomAccessStream();
            await input.WriteAsync(bytes.AsBuffer());
            input.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(input);
            BitmapFrame? frame = null;
            for (uint i = 0; i < decoder.FrameCount; i++)
            {
                var f = await decoder.GetFrameAsync(i);
                if (frame == null || f.PixelWidth > frame.PixelWidth) frame = f;
            }
            if (frame == null || frame.PixelWidth < 8) return null;
            var width = (int)frame.PixelWidth;
            var k = width > GoodEnough ? (double)GoodEnough / width : 1;
            var tw = (uint)Math.Max(1, Math.Round(frame.PixelWidth * k));
            var th = (uint)Math.Max(1, Math.Round(frame.PixelHeight * k));
            var pixels = await frame.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight,
                new BitmapTransform { ScaledWidth = tw, ScaledHeight = th, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, tw, th, 96, 96, pixels.DetachPixelData());
            await encoder.FlushAsync();
            var png = new byte[output.Size];
            output.Seek(0);
            await output.ReadAsync(png.AsBuffer(), (uint)png.Length, InputStreamOptions.None);
            return new Result(png, width);
        }
        catch { return null; } // не картинка (HTML вместо иконки) или неподдерживаемый формат (SVG)
    }
}
