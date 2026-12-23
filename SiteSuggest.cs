using System.Net.Http;
using System.Text.Json;

namespace MyBrowser.Next;

/// <summary>
/// Популярные сервисы для строки адреса и поиска табло: «вк» → vk.ru, «фигма» → figma.com.
/// Ссылки на сайты присылают в подсказках сами поисковики. Спрашиваем оба, какой бы ни был выбран для поиска, —
/// каждый знает не всё (Google не отдаёт YouTube, Яндекс — Google Meet).
/// Чего не отдаёт ни один — в небольшом своём списке (<see cref="ServiceList"/>), он главнее.
/// </summary>
public static class SiteSuggest
{
    public sealed record Service(string Title, string Url, string Host, string? Icon = null);

    private const int Max = 4;
    private const string Google = "https://suggestqueries.google.com/complete/search?client=chrome&hl=ru&ie=utf-8&oe=utf-8&q=";
    private const string Yandex = "https://suggest.yandex.ru/suggest-browser?uil=ru&part=";
    private const string IconSource = "https://favicon.yandex.net/favicon/v2/";

    /// <summary>Поисковик не ответил за это время — показываем то, что прислал другой.</summary>
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(1.5) };
    private static readonly Dictionary<string, List<Service>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, byte[]?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Набран поисковый запрос, а не адрес: только такое уходит поисковикам.</summary>
    public static bool IsQuery(string q) => q.Length >= 2 && !UrlUtil.IsSettings(q) && !UrlUtil.IsFile(q) && UrlUtil.TryNormalizeSite(q) == null;

    /// <summary>Сервисы по запросу. Вызывать в потоке интерфейса; ошибок не бросает, кроме отмены.</summary>
    public static async Task<List<Service>> FindAsync(string q, CancellationToken ct = default)
    {
        if (!IsQuery(q)) return [];
        if (Cache.TryGetValue(q, out var known)) return known;
        var answers = await Task.WhenAll(AskAsync(Yandex + Uri.EscapeDataString(q), ct), AskAsync(Google + Uri.EscapeDataString(q), ct));
        ct.ThrowIfCancellationRequested();
        // Названия Яндекса — на русском, поэтому он первый; названные обоими — выше остальных.
        var asked = answers.OfType<List<Service>>().SelectMany(a => a).GroupBy(s => s.Host)
            .OrderByDescending(g => g.Count())
            .Select(g => g.FirstOrDefault(s => s.Title != s.Host) ?? g.First());
        var own = ServiceList.Find(q).ToList();
        var found = own.Concat(asked.Where(s => !own.Any(o => ServiceList.Same(o, s)))).DistinctBy(s => s.Host).Take(Max).ToList();
        if (answers.All(a => a != null)) // не ответили — в следующий раз спросим снова
        {
            if (Cache.Count > 300) Cache.Clear();
            Cache[q] = found;
        }
        return found;
    }

    private static async Task<List<Service>?> AskAsync(string url, CancellationToken ct)
    {
        try { return Parse(await Http.GetStringAsync(url, ct)); }
        catch { return null; /* нет сети, не успел, ответил не тем — обойдёмся без него */ }
    }

    /// <summary>
    /// Ответ обоих: ["запрос", ["подсказка или адрес", …], ["название", …], …]. Сервис — главная страница сайта;
    /// разделы (avito.ru/pskov) пропускаются.
    /// </summary>
    internal static List<Service> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var result = new List<Service>();
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() < 3
            || root[1].ValueKind != JsonValueKind.Array || root[2].ValueKind != JsonValueKind.Array) return result;
        for (var i = 0; i < root[1].GetArrayLength(); i++)
        {
            if (root[1][i].ValueKind != JsonValueKind.String || !Uri.TryCreate(root[1][i].GetString(), UriKind.Absolute, out var u)
                || u.Scheme is not ("https" or "http") || u.PathAndQuery != "/" || u.UserInfo.Length > 0 || UrlUtil.IsLocalNetwork(u)) continue;
            var host = UrlUtil.HostOf(u.ToString());
            if (result.Any(s => s.Host == host)) continue;
            var title = i < root[2].GetArrayLength() && root[2][i].ValueKind == JsonValueKind.String ? root[2][i].GetString()! : "";
            result.Add(new Service(ShortTitle(title) is { Length: > 0 } t ? t : host, u.ToString(), host));
        }
        return result;
    }

    /// <summary>«Авито: недвижимость, транспорт…» → «Авито».</summary>
    private static string ShortTitle(string title)
    {
        var end = new[] { " | ", ": ", " – ", " — ", " - " }.Select(s => title.IndexOf(s, StringComparison.Ordinal)).Where(i => i > 0).DefaultIfEmpty(title.Length).Min();
        return title[..end].Trim();
    }

    /// <summary>Сервисы, которых нет среди показанных закладок.</summary>
    public static IEnumerable<Service> Without(IEnumerable<Service> services, IEnumerable<string> bookmarks)
    {
        var shown = bookmarks.Select(BookmarkStore.Key).ToHashSet();
        return services.Where(s => !shown.Contains(BookmarkStore.Key(s.Url)));
    }

    /// <summary>
    /// Значок сервиса: сохранённый, если сайт уже открывали, иначе — из собрания значков Яндекса. Сам сайт не запрашивается:
    /// его только предложили, а не открыли.
    /// </summary>
    public static async Task<byte[]?> IconAsync(Service s)
    {
        // Сохранённый значок — один на сайт; у разделов (Google Таблицы, Яндекс Карты) он свой.
        var files = s.Icon == null && new Uri(s.Url).AbsolutePath == "/" ? Session.Files : null;
        if (files != null && await Task.Run(() => TabIcons.ReadBytes(files, s.Url)) is { } own) return own;
        if (IconCache.TryGetValue(s.Host, out var known)) return known;
        try
        {
            var bytes = await Http.GetByteArrayAsync(s.Icon ?? IconSource + s.Url + "?size=32");
            return IconCache[s.Host] = bytes.Length > 100 ? bytes : null; // нет значка — приходит пустая картинка 1×1
        }
        catch { return null; }
    }
}
