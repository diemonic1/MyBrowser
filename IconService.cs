using System.IO;
using System.Net.Http;
using System.Text.RegularExpressions;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyBrowser;

/// <summary>
/// Достаёт настоящий логотип сайта у него самого (по схеме Nexus): иконка из разметки страницы,
/// apple-touch-icon, favicon.ico; выбирается самая крупная. Сторонние сервисы иконок не используются.
/// </summary>
public static class IconService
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

    public static async Task<Result?> FetchBestAsync(string siteUrl, IEnumerable<string>? declared = null, string? overrideUrl = null)
    {
        if (!Uri.TryCreate(siteUrl, UriKind.Absolute, out var site)) return null;

        // Источник, заданный вручную, имеет приоритет: он нужен там, где автоопределение ошибается.
        if (overrideUrl != null)
        {
            var forced = await TryAsync(overrideUrl);
            if (forced != null) return forced;
        }

        var candidates = new List<string>();
        if (declared != null) candidates.AddRange(declared);
        candidates.Add(new Uri(site, "/apple-touch-icon.png").ToString());
        candidates.Add(new Uri(site, "/favicon.ico").ToString());

        Result? best = null;
        foreach (var url in candidates.Distinct())
        {
            var r = await TryAsync(url);
            if (r != null && (best == null || r.Width > best.Width)) best = r;
            if (best != null && best.Width >= GoodEnough) break;
        }

        // Современные сайты (SPA) отвечают на стандартные адреса страницей, а настоящие иконки объявляют
        // в <link> главной страницы. Читаем их оттуда: страница не открывается в браузере, нужна только разметка.
        if (best == null || best.Width < GoodEnough)
        {
            foreach (var url in await DeclaredFromHtmlAsync(site))
            {
                var r = await TryAsync(url);
                if (r != null && (best == null || r.Width > best.Width)) best = r;
                if (best != null && best.Width >= GoodEnough) break;
            }
        }
        return best;
    }

    /// <summary>
    /// Самая крупная из иконок, которые объявила открытая страница (и apple-touch-icon сайта). Запрашиваются только сами
    /// картинки — не страницы.
    /// </summary>
    public static async Task<Result?> FetchDeclaredAsync(string pageUrl, IEnumerable<string> declared)
    {
        var candidates = declared.ToList();
        if (Uri.TryCreate(pageUrl, UriKind.Absolute, out var page)) candidates.Add(new Uri(page, "/apple-touch-icon.png").ToString());
        Result? best = null;
        foreach (var url in candidates.Distinct().Take(6))
        {
            var r = await TryAsync(url);
            if (r != null && (best == null || r.Width > best.Width)) best = r;
            if (best != null && best.Width >= 64) break;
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
            if (!resp.IsSuccessStatusCode) return new List<string>();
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

    private static async Task<Result?> TryAsync(string url)
    {
        try
        {
            using var resp = await Http.GetAsync(url);
            if (!resp.IsSuccessStatusCode) return null;
            var bytes = await resp.Content.ReadAsByteArrayAsync();
            if (bytes.Length == 0 || bytes.Length > 1_000_000) return null;
            return Normalize(bytes);
        }
        catch { return null; }
    }

    /// <summary>Декодирует картинку (PNG/ICO/JPEG…), берёт самый крупный кадр, ужимает до 128 px и отдаёт PNG.</summary>
    private static Result? Normalize(byte[] bytes)
    {
        try
        {
            using var ms = new MemoryStream(bytes);
            var decoder = BitmapDecoder.Create(ms, BitmapCreateOptions.PreservePixelFormat, BitmapCacheOption.OnLoad);
            var frame = decoder.Frames.OrderByDescending(f => f.PixelWidth).First();
            var width = frame.PixelWidth;
            if (width < 8) return null;

            BitmapSource source = frame;
            if (width > GoodEnough)
            {
                var k = (double)GoodEnough / width;
                source = new TransformedBitmap(frame, new ScaleTransform(k, k));
            }

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(source));
            using var outStream = new MemoryStream();
            encoder.Save(outStream);
            return new Result(outStream.ToArray(), width);
        }
        catch { return null; } // не картинка (например HTML вместо иконки) или неподдерживаемый формат (SVG, WebP)
    }

    /// <summary>
    /// Свои иконки для сервисов, чей favicon плохо смотрится (белый квадрат вокруг логотипа).
    /// Такая иконка главнее всего, что отдаёт сам сайт.
    /// </summary>
    public static BitmapImage? Builtin(string siteUrl)
    {
        var host = UrlUtil.HostOf(siteUrl);
        string? name = host switch
        {
            _ when host == "telegram.org" || host.EndsWith(".telegram.org") || host == "t.me" => "telegram",
            _ when host is "vk.com" or "vk.ru" || host.EndsWith(".vk.com") || host.EndsWith(".vk.ru") => "vk",
            _ when host == "feedly.com" || host.EndsWith(".feedly.com") => "feedly",
            _ when host is "mail.yandex.ru" or "mail.yandex.com" or "mail.ya.ru" => "yandexmail",
            _ => null,
        };
        if (name == null) return null;
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri($"pack://application:,,,/Assets/{name}.png");
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            image.Freeze();
            return image;
        }
        catch { return null; }
    }

    /// <summary>Картинка из data:-адреса (аватарки уведомлений); null — не картинка или пусто.</summary>
    public static BitmapImage? FromDataUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
        var comma = url.IndexOf(',');
        if (comma < 0 || !url.AsSpan(0, comma).Contains(";base64", StringComparison.OrdinalIgnoreCase)) return null;
        try { return Decode(Convert.FromBase64String(url[(comma + 1)..])); }
        catch { return null; } // SVG и прочее, что WPF не читает
    }

    public static BitmapImage Decode(byte[] bytes)
    {
        var bi = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bi.BeginInit();
        bi.CacheOption = BitmapCacheOption.OnLoad;
        bi.StreamSource = ms;
        bi.EndInit();
        bi.Freeze();
        return bi;
    }
}
