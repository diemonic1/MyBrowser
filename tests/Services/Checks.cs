using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using MyBrowser.Next;

namespace MyBrowser.Tests;

/// <summary>One check. Loss is what stops working for the user, Code is where that is in the program. Run returns what the service answered.</summary>
public sealed record Check(string Group, string Name, string Loss, string Code, Func<Task<string>> Run);

/// <summary>
/// All external services of the program. A new dependency goes here. Sync is not here: everyone has their own storage.
/// </summary>
public static class Checks
{
    /// <summary>A picture for reverse image search: the Gmail icon, which is also among the program's icons.</summary>
    private const string Picture = "https://www.gstatic.com/images/branding/product/2x/gmail_2020q4_48dp.png";
    /// <summary>The Google Translate extension: small and unlikely to disappear from the store.</summary>
    private const string Extension = "aapbdbdomjkkjkaonfhkkikfgjllcleb";

    private static readonly HttpClient Browser = Client(redirects: true), Direct = Client(redirects: false);

    private static HttpClient Client(bool redirects)
    {
        var c = new HttpClient(new HttpClientHandler { AllowAutoRedirect = redirects, AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(12) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36");
        return c;
    }

    public static readonly Check[] All =
    [
        new("Page translation", "Google Translate", "page translation", "src/Core/Translation/PageTranslator.cs", TranslateAsync),

        new("Suggestions in the address bar and tablo search", "Google suggestions", "search suggestions with Google", "src/Core/SearchSuggest.cs", () => SuggestAsync(SearchEngine.Google)),
        new("Suggestions in the address bar and tablo search", "Yandex suggestions", "search suggestions with Yandex", "src/Core/SearchSuggest.cs", () => SuggestAsync(SearchEngine.Yandex)),
        new("Suggestions in the address bar and tablo search", "Popular sites from Google", "some of the sites in suggestions (“вк” → vk.ru)", "SiteSuggest.cs", () => SitesAsync(SiteSuggest.Google)),
        new("Suggestions in the address bar and tablo search", "Popular sites from Yandex", "some of the sites in suggestions (“вк” → vk.ru)", "SiteSuggest.cs", () => SitesAsync(SiteSuggest.Yandex)),

        new("Reverse image search", "Google Lens: picture upload", "image search in Google and “Ask Google Lens”", "src/Core/ImageSearch.cs, src/MainWindow/MainWindow.ImageSearch.cs, src/Pages/LensPanel.cs", LensUploadAsync),
        new("Reverse image search", "Google Lens: search by address", "Google search for pictures that could not be downloaded", "src/Core/ImageSearch.cs, src/MainWindow/MainWindow.ImageSearch.cs", () => LensAsync(new(HttpMethod.Get, ImageSearch.GoogleByAddress(Picture)))),
        new("Reverse image search", "Yandex Images: upload page", "Yandex search for a picture from the clipboard or a file", "src/Core/ImageSearch.cs, src/MainWindow/MainWindow.ImageSearch.cs", YandexPageAsync),
        new("Reverse image search", "Yandex Images: search by address", "Yandex search for a picture from a page", "src/Core/ImageSearch.cs, src/MainWindow/MainWindow.ImageSearch.cs", YandexByAddressAsync),

        new("Weather on the tablo", "Open-Meteo: weather", "weather on the tablo", "OpenMeteo.cs", WeatherAsync),
        new("Weather on the tablo", "Open-Meteo: city search", "choosing the city for the weather", "OpenMeteo.cs", CitiesAsync),

        new("Extensions", "Chrome Web Store: updates", "extension updates", "src/Core/Extensions/ExtensionLibrary.cs", StoreVersionAsync),
        new("Extensions", "Chrome Web Store: download", "extension installation", "src/Core/Extensions/ExtensionLibrary.cs", StorePackageAsync),
        new("Extensions", "Chrome Web Store: store page", "the extension store", "src/Core/Extensions/ExtensionLibrary.cs, src/MainWindow/MainWindow.WebStore.cs", StorePageAsync),

        new("Icons and fonts", "Yandex icons: suggestions", "site icons in suggestions", "SiteSuggest.cs", SiteIconAsync),
        new("Icons and fonts", "Yandex icons: tablo tiles", "tablo tile icons (the fallback ones from Google remain)", "src/Assets/tablo/tablo.js, favEl", () => TileIconAsync("https://favicon.yandex.net/")),
        new("Icons and fonts", "Google icons: tablo tiles", "fallback icons of tablo tiles", "src/Assets/tablo/tablo.js, favEl", () => TileIconAsync("https://www.google.com/s2/")),
        new("Icons and fonts", "Google service icons (gstatic)", "icons of Gmail, Drive, Sheets and others", "src/StartPage/ServiceList.cs, src/Core/Catalog.cs", ServiceIconsAsync),
        new("Icons and fonts", "Google Fonts", "some of the tablo fonts (the system font is used instead)", "src/Assets/tablo/tablo.js, FONTS", FontsAsync),

        // Not our services: examples showing that files and radio are still recognized by the same signs.
        new("Audio and video on pages", "Online radio: NPO Radio 1", "recognizing radio in the page menu (if other radios work, the trouble is only with this station)", "src/Core/Media/MediaAnswer.cs", () => RadioAsync("https://icecast.omroep.nl/radio1-bb-mp3")),
        new("Audio and video on pages", "Online radio: Radio Paradise", "recognizing radio in the page menu (if other radios work, the trouble is only with this station)", "src/Core/Media/MediaAnswer.cs", () => RadioAsync("https://stream.radioparadise.com/mp3-128")),
        new("Audio and video on pages", "Online radio: Energy (HLS)", "recognizing radio sent in pieces, like on radiopotok.ru", "src/Core/Media/LivePlaylist.cs", () => LiveListAsync("https://hls-01-gpm.hostingradio.ru/energyfm495/playlist.m3u8")),
        new("Audio and video on pages", "Video file: W3C", "downloading audio and video files from the page menu", "src/Core/Media/MediaRequest.cs", () => MediaFileAsync("https://media.w3.org/2010/05/sintel/trailer.mp4")),

        new("Error reports", "BugSnag", "error reports will not reach the developer", "src/Core/ErrorReports.cs", BugSnagAsync),
    ];

    // ───────────────────────────── audio and video on pages ─────────────────────────────

    private static async Task<MediaAnswer> MediaAsync(string url, string dest, bool onlyStart = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        using var answer = await new MediaRequest(url, null, _ => Task.FromResult("")).OpenAsync(onlyStart, limit.Token);
        return MediaAnswer.Read(url, (int)answer.StatusCode, name => name == "Sec-Fetch-Dest" ? dest : null, name => MediaRequest.Header(answer, name))
               ?? throw new Unexpected($"not taken for media: {answer.Content.Headers.ContentType}");
    }

    private static async Task<string> RadioAsync(string url)
    {
        // Asked both ways: some stations answer a request for one byte as if they were a file.
        var a = await MediaAsync(url, "audio", onlyStart: true) is { Kind: not MediaKind.Live } ? throw new Unexpected("a radio is taken for a file when one byte is asked") : await MediaAsync(url, "audio");
        return a.Kind == MediaKind.Live ? $"a radio: {a.Station ?? a.Type}" : throw new Unexpected("a radio is taken for a file");
    }

    private static async Task<string> LiveListAsync(string url)
    {
        var finder = new MediaFinder();
        async Task<string> ReadAsync(string address)
        {
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(12));
            using var answer = await new MediaRequest(address, null, _ => Task.FromResult("")).OpenAsync(onlyStart: false, limit.Token);
            var media = MediaAnswer.Read(address, (int)answer.StatusCode, _ => "empty", name => MediaRequest.Header(answer, name));
            if (media is not { Kind: MediaKind.Playlist }) throw new Unexpected($"not taken for a playlist: {answer.Content.Headers.ContentType}");
            var text = await answer.Content.ReadAsStringAsync(limit.Token);
            finder.AddPlaylist(media, text);
            return text;
        }
        var main = LivePlaylist.Read(url, await ReadAsync(url));
        if (main is not { Variants: [var first, ..] }) throw new Unexpected("the list of qualities is not recognized");
        await ReadAsync(first);
        return finder.Items([]) is [{ IsLive: true } radio] && radio.Url == url ? "a radio, the link is the main one" : throw new Unexpected("the radio is not recognized");
    }

    private static async Task<string> MediaFileAsync(string url)
    {
        var a = await MediaAsync(url, "video", onlyStart: true);
        return a is { Kind: MediaKind.File, Size: > 0 } ? $"a file, {a.Size} bytes" : throw new Unexpected("the file is not recognized or has no size");
    }

    // ───────────────────────────── translation and suggestions ─────────────────────────────

    private static async Task<string> TranslateAsync()
    {
        TextPart[] phrase = [new("Read ", true, false), new("the documentation", false, false), new(" first.", true, false)];
        var answer = await new GoogleTranslator().TranslateAsync([[new("Good morning", true, false)], phrase], "en", "ru", CancellationToken.None);
        var word = answer[0][0];
        if (!Russian(word)) throw new Unexpected($"got “{Cut(word)}” instead of a translation");
        if (!Russian(answer[1][1])) throw new Unexpected($"translates, but loses the link marks inside a phrase: “{Cut(string.Join("|", answer[1]))}”");
        return $"«Good morning» → «{word}»";
    }

    private static bool Russian(string s) => s.Any(c => c is >= 'а' and <= 'я' or >= 'А' and <= 'Я');

    private static async Task<string> SuggestAsync(SearchEngine engine)
    {
        var list = await SearchSuggest.FetchAsync(engine, "погода", CancellationToken.None);
        return list.Count > 0 ? $"“погода” → “{list[0]}” and {list.Count - 1} more" : throw new Unexpected("no suggestions for the word “погода”: the answer format changed or the service limited us");
    }

    private static async Task<string> SitesAsync(string source)
    {
        // A search engine may not know a site for a single word; that is not a breakage.
        foreach (var q in new[] { "авито", "вконтакте", "фигма" })
            if ((await SiteSuggest.FetchAsync(source + Uri.EscapeDataString(q))).FirstOrDefault() is { } s) return $"«{q}» → {s.Host}";
        throw new Unexpected("no more site links in the suggestions: the answer format changed or the service stopped giving them");
    }

    // ───────────────────────────── reverse image search ─────────────────────────────

    private static async Task<string> LensUploadAsync()
    {
        var form = ImageSearch.GoogleUpload(await PictureAsync(Browser, Picture), 96, 96);
        var body = new ByteArrayContent(form.Body);
        body.Headers.TryAddWithoutValidation("Content-Type", form.ContentType);
        return await LensAsync(new(HttpMethod.Post, form.Url) { Content = body });
    }

    /// <summary>Lens accepted the picture if it redirects to the results page. The page itself is built by scripts, so it is not opened.</summary>
    private static async Task<string> LensAsync(HttpRequestMessage request)
    {
        using var answer = await Direct.SendAsync(request);
        var to = answer.Headers.Location;
        if (to == null) { answer.EnsureSuccessStatusCode(); throw new Unexpected("Lens did not redirect to the results page"); }
        if (to.OriginalString.Contains("/sorry/")) throw new CannotTell("Google took the check for a robot and asks for a captcha; the search may still work in the browser itself");
        if (!to.OriginalString.Contains("vsrid=")) throw new Unexpected($"Lens redirects not to search results but here: {Cut(to.OriginalString)}");
        return "picture accepted, results are ready";
    }

    private static async Task<string> YandexPageAsync()
    {
        var page = await YandexAsync(ImageSearch.YandexPage);
        return Regex.IsMatch(page, @"<input[^>]*type=""?file") ? "the page opened and accepts pictures" : throw new Unexpected("the page opened, but it has no picture field: Yandex has redone it");
    }

    private static async Task<string> YandexByAddressAsync()
    {
        var page = await YandexAsync(ImageSearch.YandexByAddress(Picture));
        return page.Contains("cbir_id") ? "results found" : throw new Unexpected("the page opened, but it has no image search results");
    }

    private static async Task<string> YandexAsync(string url)
    {
        using var answer = await Browser.GetAsync(url);
        if (answer.RequestMessage!.RequestUri!.AbsolutePath.Contains("captcha")) throw new CannotTell("Yandex took the check for a robot and asks for a captcha; the search may still work in the browser itself");
        answer.EnsureSuccessStatusCode();
        return await answer.Content.ReadAsStringAsync();
    }

    // ───────────────────────────── weather ─────────────────────────────

    private static async Task<string> WeatherAsync()
    {
        var w = await OpenMeteo.FetchWeatherAsync("latitude=55.75&longitude=37.62", DateTimeOffset.UtcNow);
        var celsius = w["celsius"]!.GetValue<double>();
        return celsius is > -70 and < 60 ? string.Create(CultureInfo.GetCultureInfo("ru-RU"), $"Moscow, {celsius:0.#} °C") : throw new Unexpected($"implausible temperature: {celsius}");
    }

    private static async Task<string> CitiesAsync()
    {
        var list = await OpenMeteo.FetchCitiesAsync("Казань");
        return list.FirstOrDefault(c => c!["name"]!.ToString() == "Казань") is { } city ? $"Казань, {city["region"]}" : throw new Unexpected($"the city “Казань” was not found (cities in the answer: {list.Count})");
    }

    // ───────────────────────────── extensions ─────────────────────────────

    private static async Task<string> StoreVersionAsync()
    {
        var found = await ExtensionLibrary.StoreVersionsAsync([(Extension, "0.0.1")]);
        return found.FirstOrDefault(f => f.Id == Extension) is { Version: { } version } ? $"the latest version of Google Translate is {version}" : throw new Unexpected("the server did not name a new version of the extension: the answer changed or the extension was removed from the store");
    }

    private static async Task<string> StorePackageAsync()
    {
        var crx = await ExtensionLibrary.DownloadCrxAsync(Extension);
        using var zip = new ZipArchive(new MemoryStream(ExtensionPackage.ParseCrx(crx).Zip));
        return zip.GetEntry("manifest.json") != null ? $"package downloaded, {crx.Length / 1024} KB" : throw new Unexpected("the downloaded package has no manifest.json");
    }

    /// <summary>The install button cannot be checked from here: it works only inside the browser.</summary>
    private static async Task<string> StorePageAsync()
    {
        using var answer = await Browser.GetAsync(ExtensionLibrary.StoreUrl(Extension));
        answer.EnsureSuccessStatusCode();
        var at = answer.RequestMessage!.RequestUri!;
        return at.Host == "chromewebstore.google.com" && at.AbsolutePath.Contains(Extension) ? "the extension page opens (the install button is not checked)" : throw new Unexpected($"{Cut(at.ToString())} opened instead of the extension page");
    }

    // ───────────────────────────── icons and fonts ─────────────────────────────

    private static async Task<string> SiteIconAsync() => Icon(await SiteSuggest.FetchIconAsync(new("GitHub", "https://github.com/", "github.com")));

    private static readonly Lazy<string> Tablo = new(() =>
    {
        using var reader = new StreamReader(typeof(Checks).Assembly.GetManifestResourceStream("tablo.js")!);
        return reader.ReadToEnd();
    });

    private static string InTablo(string pattern) =>
        Regex.Match(Tablo.Value, pattern) is { Success: true } m ? m.Groups[1].Value : throw new Unexpected("the service address was not found in tablo.js: the code changed, update tests/Services/Checks.cs");

    /// <summary>The address comes straight from tablo.js, with a site substituted.</summary>
    private static async Task<string> TileIconAsync(string source)
    {
        var url = InTablo("`(" + Regex.Escape(source) + "[^`]*)`")
            .Replace("${encodeURIComponent(url)}", Uri.EscapeDataString("https://github.com/")).Replace("${encodeURIComponent(host)}", "github.com");
        if (url.Contains("${")) throw new Unexpected("the address in tablo.js is now built differently, update tests/Services/Checks.cs");
        return Icon(await PictureAsync(Browser, url));
    }

    private static string Icon(byte[] bytes) => bytes.Length > 100 ? $"got the github.com icon, {bytes.Length} bytes" : throw new Unexpected("an empty picture came instead of the github.com icon");

    private static async Task<byte[]> PictureAsync(HttpClient http, string url)
    {
        using var answer = await http.GetAsync(url);
        answer.EnsureSuccessStatusCode();
        var type = answer.Content.Headers.ContentType?.MediaType ?? "something unknown";
        return type.StartsWith("image/") ? await answer.Content.ReadAsByteArrayAsync() : throw new Unexpected($"got {type} instead of a picture");
    }

    private static Task<string> ServiceIconsAsync() => EachAsync("icons",
        ServiceList.Icons.Concat(Catalog.All.Where(e => e.IconUrl != null).Select(e => (Title: e.Name, Url: e.IconUrl!))).DistinctBy(i => i.Url),
        async url => await PictureAsync(Browser, url));

    private static Task<string> FontsAsync()
    {
        var address = InTablo("l\\.href = \"(https://[^\"]+)\"");
        var fonts = Regex.Matches(Tablo.Value, "\\{ name: \"([^\"]+)\"(?:, family: \"([^\"]+)\")?(?:, w: \\d+)?, g: \"([^\"]*)\" \\}")
            .Select(m => (Title: m.Groups[2].Success ? m.Groups[2].Value : m.Groups[1].Value, Style: m.Groups[3].Value))
            .Distinct().Select(f => (f.Title, address + Uri.EscapeDataString(f.Title).Replace("%20", "+") + (f.Style.Length > 0 ? ":" + f.Style : "") + "&display=swap"));
        return EachAsync("fonts", fonts, async url =>
        {
            var css = await Browser.GetStringAsync(url);
            var file = Regex.Match(css, @"url\((https://[^)]+)\)");
            if (!file.Success) throw new Unexpected("the font description has no link to a file");
            if ((await Browser.GetByteArrayAsync(file.Groups[1].Value)).Length < 500) throw new Unexpected("the font file is empty");
        });
    }

    /// <summary>Many similar addresses make one check; the reason names only the ones that failed.</summary>
    private static async Task<string> EachAsync(string what, IEnumerable<(string Title, string Url)> items, Func<string, Task> check)
    {
        var list = items.ToList();
        if (list.Count == 0) throw new Unexpected($"no addresses of {what} found in the code: it changed, update tests/Services/Checks.cs");
        using var few = new SemaphoreSlim(6);
        var failed = (await Task.WhenAll(list.Select(async i =>
        {
            await few.WaitAsync();
            try { await check(i.Url); return (i.Title, Error: (Exception?)null); }
            catch (Exception ex) { return (i.Title, Error: ex); }
            finally { few.Release(); }
        }))).Where(r => r.Error != null).ToList();
        if (failed.Count == 0) return $"{what} received: {list.Count}";
        if (failed.Count == list.Count && failed.All(f => Reason.IsNetwork(f.Error!))) throw failed[0].Error!;
        throw new Unexpected($"{failed.Count} of {list.Count} did not load: " + string.Join("; ", failed.GroupBy(f => Reason.Of(f.Error!)).Select(g => string.Join(", ", g.Select(f => f.Title)) + " — " + g.Key)));
    }

    // ───────────────────────────── error reports ─────────────────────────────

    /// <summary>Only the server's availability: no report is sent, otherwise every check would add an error to the project.</summary>
    private static async Task<string> BugSnagAsync()
    {
        using var answer = await Browser.GetAsync(ErrorReports.Endpoint);
        if (answer.StatusCode >= HttpStatusCode.InternalServerError) throw new Unexpected(Reason.Status(answer.StatusCode));
        return "the server answers (no test report is sent, the key is not checked)";
    }

    private static string Cut(string s) => s.Length > 120 ? s[..120] + "…" : s;
}
