using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text.RegularExpressions;
using MyBrowser.Next;

namespace MyBrowser.Tests;

/// <summary>Одна проверка. Loss — что перестанет работать у пользователя, Code — где это в программе. Run возвращает, что ответил сервис.</summary>
public sealed record Check(string Group, string Name, string Loss, string Code, Func<Task<string>> Run);

/// <summary>
/// Все внешние сервисы программы. Появилась новая привязка — добавить сюда. Синхронизации здесь нет: хранилище у каждого своё.
/// </summary>
public static class Checks
{
    /// <summary>Картинка для поиска по картинке: значок Gmail, он же есть среди значков программы.</summary>
    private const string Picture = "https://www.gstatic.com/images/branding/product/2x/gmail_2020q4_48dp.png";
    /// <summary>Расширение Google Переводчик: маленькое и вряд ли пропадёт из магазина.</summary>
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
        new("Перевод страниц", "Google Переводчик", "перевод страниц", "Core/Translation/PageTranslator.cs", TranslateAsync),

        new("Подсказки в строке адреса и в поиске табло", "Подсказки Google", "подсказки при поиске через Google", "Core/SearchSuggest.cs", () => SuggestAsync(SearchEngine.Google)),
        new("Подсказки в строке адреса и в поиске табло", "Подсказки Яндекса", "подсказки при поиске через Яндекс", "Core/SearchSuggest.cs", () => SuggestAsync(SearchEngine.Yandex)),
        new("Подсказки в строке адреса и в поиске табло", "Популярные сайты от Google", "часть сайтов в подсказках («вк» → vk.ru)", "SiteSuggest.cs", () => SitesAsync(SiteSuggest.Google)),
        new("Подсказки в строке адреса и в поиске табло", "Популярные сайты от Яндекса", "часть сайтов в подсказках («вк» → vk.ru)", "SiteSuggest.cs", () => SitesAsync(SiteSuggest.Yandex)),

        new("Поиск по картинке", "Google Lens: отправка картинки", "поиск по картинке в Google", "Core/ImageSearch.cs, MainWindow.ImageSearch.cs", LensUploadAsync),
        new("Поиск по картинке", "Google Lens: поиск по адресу", "поиск в Google картинок, которые не удалось скачать", "Core/ImageSearch.cs, MainWindow.ImageSearch.cs", () => LensAsync(new(HttpMethod.Get, ImageSearch.GoogleByAddress(Picture)))),
        new("Поиск по картинке", "Яндекс Картинки: страница для вставки", "поиск в Яндексе картинки из буфера или файла", "Core/ImageSearch.cs, MainWindow.ImageSearch.cs", YandexPageAsync),
        new("Поиск по картинке", "Яндекс Картинки: поиск по адресу", "поиск в Яндексе картинки со страницы", "Core/ImageSearch.cs, MainWindow.ImageSearch.cs", YandexByAddressAsync),

        new("Погода на табло", "Open-Meteo: погода", "погода на табло", "OpenMeteo.cs", WeatherAsync),
        new("Погода на табло", "Open-Meteo: поиск города", "выбор города для погоды", "OpenMeteo.cs", CitiesAsync),

        new("Расширения", "Chrome Web Store: обновления", "обновление расширений", "Core/Extensions/ExtensionLibrary.cs", StoreVersionAsync),
        new("Расширения", "Chrome Web Store: скачивание", "установка расширений", "Core/Extensions/ExtensionLibrary.cs", StorePackageAsync),
        new("Расширения", "Chrome Web Store: страница магазина", "магазин расширений", "Core/Extensions/ExtensionLibrary.cs, MainWindow.WebStore.cs", StorePageAsync),

        new("Значки и шрифты", "Значки Яндекса: подсказки", "значки сайтов в подсказках", "SiteSuggest.cs", SiteIconAsync),
        new("Значки и шрифты", "Значки Яндекса: плитки табло", "значки плиток табло (останутся запасные от Google)", "Assets/tablo/tablo.js, favEl", () => TileIconAsync("https://favicon.yandex.net/")),
        new("Значки и шрифты", "Значки Google: плитки табло", "запасные значки плиток табло", "Assets/tablo/tablo.js, favEl", () => TileIconAsync("https://www.google.com/s2/")),
        new("Значки и шрифты", "Значки сервисов Google (gstatic)", "значки Gmail, Диска, Таблиц и других", "ServiceList.cs, Core/Catalog.cs", ServiceIconsAsync),
        new("Значки и шрифты", "Google Fonts", "часть шрифтов табло (вместо них будет системный)", "Assets/tablo/tablo.js, FONTS", FontsAsync),

        new("Отчёты об ошибках", "BugSnag", "отчёты об ошибках не дойдут до разработчика", "Core/ErrorReports.cs", BugSnagAsync),
    ];

    // ───────────────────────────── перевод и подсказки ─────────────────────────────

    private static async Task<string> TranslateAsync()
    {
        TextPart[] phrase = [new("Read ", true, false), new("the documentation", false, false), new(" first.", true, false)];
        var answer = await new GoogleTranslator().TranslateAsync([[new("Good morning", true, false)], phrase], "en", "ru", CancellationToken.None);
        var word = answer[0][0];
        if (!Russian(word)) throw new Unexpected($"вместо перевода пришло «{Cut(word)}»");
        if (!Russian(answer[1][1])) throw new Unexpected($"переводит, но теряет метки ссылок внутри фразы: «{Cut(string.Join("|", answer[1]))}»");
        return $"«Good morning» → «{word}»";
    }

    private static bool Russian(string s) => s.Any(c => c is >= 'а' and <= 'я' or >= 'А' and <= 'Я');

    private static async Task<string> SuggestAsync(SearchEngine engine)
    {
        var list = await SearchSuggest.FetchAsync(engine, "погода", CancellationToken.None);
        return list.Count > 0 ? $"«погода» → «{list[0]}» и ещё {list.Count - 1}" : throw new Unexpected("на слово «погода» не пришло ни одной подсказки: изменился формат ответа или сервис нас ограничил");
    }

    private static async Task<string> SitesAsync(string source)
    {
        // На одно слово поисковик может не знать сайта — это не поломка.
        foreach (var q in new[] { "авито", "вконтакте", "фигма" })
            if ((await SiteSuggest.FetchAsync(source + Uri.EscapeDataString(q))).FirstOrDefault() is { } s) return $"«{q}» → {s.Host}";
        throw new Unexpected("ссылок на сайты в подсказках больше нет: изменился формат ответа или сервис перестал их отдавать");
    }

    // ───────────────────────────── поиск по картинке ─────────────────────────────

    private static async Task<string> LensUploadAsync()
    {
        var form = ImageSearch.GoogleUpload(await PictureAsync(Browser, Picture), 96, 96);
        var body = new ByteArrayContent(form.Body);
        body.Headers.TryAddWithoutValidation("Content-Type", form.ContentType);
        return await LensAsync(new(HttpMethod.Post, form.Url) { Content = body });
    }

    /// <summary>Lens принял картинку — отправляет на страницу результатов. Сама она собирается скриптами, её не открываем.</summary>
    private static async Task<string> LensAsync(HttpRequestMessage request)
    {
        using var answer = await Direct.SendAsync(request);
        var to = answer.Headers.Location;
        if (to == null) { answer.EnsureSuccessStatusCode(); throw new Unexpected("Lens не отправил на страницу результатов"); }
        if (to.OriginalString.Contains("/sorry/")) throw new CannotTell("Google принял проверку за робота и просит капчу; в самом браузере поиск может работать");
        if (!to.OriginalString.Contains("vsrid=")) throw new Unexpected($"Lens отправляет не на результаты поиска, а сюда: {Cut(to.OriginalString)}");
        return "картинка принята, результаты готовы";
    }

    private static async Task<string> YandexPageAsync()
    {
        var page = await YandexAsync(ImageSearch.YandexPage);
        return Regex.IsMatch(page, @"<input[^>]*type=""?file") ? "страница открылась, картинки принимает" : throw new Unexpected("страница открылась, но поля для картинки на ней нет: Яндекс её переделал");
    }

    private static async Task<string> YandexByAddressAsync()
    {
        var page = await YandexAsync(ImageSearch.YandexByAddress(Picture));
        return page.Contains("cbir_id") ? "результаты найдены" : throw new Unexpected("страница открылась, но результатов поиска по картинке на ней нет");
    }

    private static async Task<string> YandexAsync(string url)
    {
        using var answer = await Browser.GetAsync(url);
        if (answer.RequestMessage!.RequestUri!.AbsolutePath.Contains("captcha")) throw new CannotTell("Яндекс принял проверку за робота и просит капчу; в самом браузере поиск может работать");
        answer.EnsureSuccessStatusCode();
        return await answer.Content.ReadAsStringAsync();
    }

    // ───────────────────────────── погода ─────────────────────────────

    private static async Task<string> WeatherAsync()
    {
        var w = await OpenMeteo.FetchWeatherAsync("latitude=55.75&longitude=37.62", DateTimeOffset.UtcNow);
        var celsius = w["celsius"]!.GetValue<double>();
        return celsius is > -70 and < 60 ? string.Create(CultureInfo.GetCultureInfo("ru-RU"), $"Москва, {celsius:0.#} °C") : throw new Unexpected($"неправдоподобная температура: {celsius}");
    }

    private static async Task<string> CitiesAsync()
    {
        var list = await OpenMeteo.FetchCitiesAsync("Казань");
        return list.FirstOrDefault(c => c!["name"]!.ToString() == "Казань") is { } city ? $"Казань, {city["region"]}" : throw new Unexpected($"город «Казань» не нашёлся (городов в ответе: {list.Count})");
    }

    // ───────────────────────────── расширения ─────────────────────────────

    private static async Task<string> StoreVersionAsync()
    {
        var found = await ExtensionLibrary.StoreVersionsAsync([(Extension, "0.0.1")]);
        return found.FirstOrDefault(f => f.Id == Extension) is { Version: { } version } ? $"последняя версия Google Переводчика — {version}" : throw new Unexpected("сервер не назвал новую версию расширения: изменился ответ или расширение убрали из магазина");
    }

    private static async Task<string> StorePackageAsync()
    {
        var crx = await ExtensionLibrary.DownloadCrxAsync(Extension);
        using var zip = new ZipArchive(new MemoryStream(ExtensionPackage.ParseCrx(crx).Zip));
        return zip.GetEntry("manifest.json") != null ? $"пакет скачан, {crx.Length / 1024} КБ" : throw new Unexpected("в скачанном пакете нет manifest.json");
    }

    /// <summary>Кнопку «Установить» отсюда не проверить: она работает только внутри браузера.</summary>
    private static async Task<string> StorePageAsync()
    {
        using var answer = await Browser.GetAsync(ExtensionLibrary.StoreUrl(Extension));
        answer.EnsureSuccessStatusCode();
        var at = answer.RequestMessage!.RequestUri!;
        return at.Host == "chromewebstore.google.com" && at.AbsolutePath.Contains(Extension) ? "страница расширения открывается (кнопка «Установить» не проверяется)" : throw new Unexpected($"вместо страницы расширения открылось {Cut(at.ToString())}");
    }

    // ───────────────────────────── значки и шрифты ─────────────────────────────

    private static async Task<string> SiteIconAsync() => Icon(await SiteSuggest.FetchIconAsync(new("GitHub", "https://github.com/", "github.com")));

    private static readonly Lazy<string> Tablo = new(() =>
    {
        using var reader = new StreamReader(typeof(Checks).Assembly.GetManifestResourceStream("tablo.js")!);
        return reader.ReadToEnd();
    });

    private static string InTablo(string pattern) =>
        Regex.Match(Tablo.Value, pattern) is { Success: true } m ? m.Groups[1].Value : throw new Unexpected("в tablo.js не нашёлся адрес сервиса: код поменялся, поправьте Tests/Checks.cs");

    /// <summary>Адрес — прямо из tablo.js, с подставленным сайтом.</summary>
    private static async Task<string> TileIconAsync(string source)
    {
        var url = InTablo("`(" + Regex.Escape(source) + "[^`]*)`")
            .Replace("${encodeURIComponent(url)}", Uri.EscapeDataString("https://github.com/")).Replace("${encodeURIComponent(host)}", "github.com");
        if (url.Contains("${")) throw new Unexpected("адрес в tablo.js собирается по-новому, поправьте Tests/Checks.cs");
        return Icon(await PictureAsync(Browser, url));
    }

    private static string Icon(byte[] bytes) => bytes.Length > 100 ? $"значок github.com получен, {bytes.Length} байт" : throw new Unexpected("вместо значка github.com пришла пустая картинка");

    private static async Task<byte[]> PictureAsync(HttpClient http, string url)
    {
        using var answer = await http.GetAsync(url);
        answer.EnsureSuccessStatusCode();
        var type = answer.Content.Headers.ContentType?.MediaType ?? "неизвестно что";
        return type.StartsWith("image/") ? await answer.Content.ReadAsByteArrayAsync() : throw new Unexpected($"вместо картинки пришло {type}");
    }

    private static Task<string> ServiceIconsAsync() => EachAsync("значков",
        ServiceList.Icons.Concat(Catalog.All.Where(e => e.IconUrl != null).Select(e => (Title: e.Name, Url: e.IconUrl!))).DistinctBy(i => i.Url),
        async url => await PictureAsync(Browser, url));

    private static Task<string> FontsAsync()
    {
        var address = InTablo("l\\.href = \"(https://[^\"]+)\"");
        var fonts = Regex.Matches(Tablo.Value, "\\{ name: \"([^\"]+)\"(?:, family: \"([^\"]+)\")?(?:, w: \\d+)?, g: \"([^\"]*)\" \\}")
            .Select(m => (Title: m.Groups[2].Success ? m.Groups[2].Value : m.Groups[1].Value, Style: m.Groups[3].Value))
            .Distinct().Select(f => (f.Title, address + Uri.EscapeDataString(f.Title).Replace("%20", "+") + (f.Style.Length > 0 ? ":" + f.Style : "") + "&display=swap"));
        return EachAsync("шрифтов", fonts, async url =>
        {
            var css = await Browser.GetStringAsync(url);
            var file = Regex.Match(css, @"url\((https://[^)]+)\)");
            if (!file.Success) throw new Unexpected("в описании шрифта нет ссылки на файл");
            if ((await Browser.GetByteArrayAsync(file.Groups[1].Value)).Length < 500) throw new Unexpected("файл шрифта пустой");
        });
    }

    /// <summary>Много одинаковых адресов — одна проверка; в причине названы только отвалившиеся.</summary>
    private static async Task<string> EachAsync(string what, IEnumerable<(string Title, string Url)> items, Func<string, Task> check)
    {
        var list = items.ToList();
        if (list.Count == 0) throw new Unexpected($"в коде не нашлось ни одного адреса {what}: он поменялся, поправьте Tests/Checks.cs");
        using var few = new SemaphoreSlim(6);
        var failed = (await Task.WhenAll(list.Select(async i =>
        {
            await few.WaitAsync();
            try { await check(i.Url); return (i.Title, Error: (Exception?)null); }
            catch (Exception ex) { return (i.Title, Error: ex); }
            finally { few.Release(); }
        }))).Where(r => r.Error != null).ToList();
        if (failed.Count == 0) return $"получено {what}: {list.Count}";
        if (failed.Count == list.Count && failed.All(f => Reason.IsNetwork(f.Error!))) throw failed[0].Error!;
        throw new Unexpected($"не загрузилось {failed.Count} из {list.Count}: " + string.Join("; ", failed.GroupBy(f => Reason.Of(f.Error!)).Select(g => string.Join(", ", g.Select(f => f.Title)) + " — " + g.Key)));
    }

    // ───────────────────────────── отчёты об ошибках ─────────────────────────────

    /// <summary>Только доступность сервера: отчёт не отправляется, иначе каждая проверка добавляла бы ошибку в проект.</summary>
    private static async Task<string> BugSnagAsync()
    {
        using var answer = await Browser.GetAsync(ErrorReports.Endpoint);
        if (answer.StatusCode >= HttpStatusCode.InternalServerError) throw new Unexpected(Reason.Status(answer.StatusCode));
        return "сервер отвечает (пробный отчёт не отправляется, ключ не проверяется)";
    }

    private static string Cut(string s) => s.Length > 120 ? s[..120] + "…" : s;
}
