using System.Net.Http;
using System.Text.Json;

namespace MyBrowser.Next;

/// <summary>
/// Popular services for the address bar and tablo search: "vk" (typed in Russian) → vk.ru, "figma" (in Russian) → figma.com.
/// The search engines themselves send site links in suggestions. We ask both, whichever is chosen for search:
/// each knows not everything (Google does not return YouTube, Yandex not Google Meet).
/// What neither returns is in a small own list (<see cref="ServiceList"/>), which takes priority.
/// </summary>
public static partial class SiteSuggest
{
    public sealed record Service(string Title, string Url, string Host, string? Icon = null);

    private const int Max = 4;
    internal static readonly string Google = "https://suggestqueries.google.com/complete/search?client=chrome&hl=" + L.Web + "&ie=utf-8&oe=utf-8&q=";
    internal static readonly string Yandex = "https://suggest.yandex.ru/suggest-browser?uil=" + L.Web + "&part=";
    private const string IconSource = "https://favicon.yandex.net/favicon/v2/";

    /// <summary>A search engine did not answer in this time: show what the other sent.</summary>
    private static readonly HttpClient Http = new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(1.5) }; // a shared cookie would link what was typed in a profile and in incognito
    private static readonly Dictionary<string, List<Service>> Cache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, byte[]?> IconCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>A search query was typed, not an address: only that goes to the search engines.</summary>
    public static bool IsQuery(string q) => q.Length >= 2 && !UrlUtil.IsSettings(q) && !UrlUtil.IsFlags(q) && !UrlUtil.IsFile(q) && UrlUtil.FilePathUrl(q) == null && UrlUtil.TryNormalizeSite(q) == null;

    /// <summary>Services for a query. Call on the UI thread; throws no errors except cancellation.</summary>
    public static async Task<List<Service>> FindAsync(string q, CancellationToken ct = default)
    {
        if (!IsQuery(q)) return [];
        if (Cache.TryGetValue(q, out var known)) return known;
        var answers = await Task.WhenAll(AskAsync(Yandex + Uri.EscapeDataString(q), ct), AskAsync(Google + Uri.EscapeDataString(q), ct));
        ct.ThrowIfCancellationRequested();
        // Yandex names are in Russian, so it goes first; those named by both rank above the rest.
        var asked = answers.OfType<List<Service>>().SelectMany(a => a).GroupBy(s => s.Host)
            .OrderByDescending(g => g.Count())
            .Select(g => g.FirstOrDefault(s => s.Title != s.Host) ?? g.First());
        var own = ServiceList.Find(q).ToList();
        var found = own.Concat(asked.Where(s => !own.Any(o => ServiceList.Same(o, s)))).DistinctBy(s => s.Host).Take(Max).ToList();
        if (answers.All(a => a != null)) // no answer: ask again next time
        {
            if (Cache.Count > 300) Cache.Clear();
            Cache[q] = found;
        }
        return found;
    }

    private static async Task<List<Service>?> AskAsync(string url, CancellationToken ct)
    {
        try { return await FetchAsync(url, ct); }
        catch { return null; /* no network, too slow, wrong reply: do without it */ }
    }

    /// <summary>The request to <see cref="Google"/> or <see cref="Yandex"/> itself: failure is an exception (Tests use it to name the cause).</summary>
    internal static async Task<List<Service>> FetchAsync(string url, CancellationToken ct = default) => Parse(await Http.GetStringAsync(url, ct));

    /// <summary>
    /// Both reply: ["query", ["suggestion or address", …], ["name", …], …]. A service is a site's home page;
    /// sections (avito.ru/pskov) are skipped.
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

    /// <summary>"Avito: real estate, transport…" → "Avito" (Russian titles).</summary>
    private static string ShortTitle(string title)
    {
        var end = new[] { " | ", ": ", " – ", " — ", " - " }.Select(s => title.IndexOf(s, StringComparison.Ordinal)).Where(i => i > 0).DefaultIfEmpty(title.Length).Min();
        return title[..end].Trim();
    }

    /// <summary>Services that are not among the shown bookmarks.</summary>
    public static IEnumerable<Service> Without(IEnumerable<Service> services, IEnumerable<string> bookmarks)
    {
        var shown = bookmarks.Select(BookmarkStore.Key).ToHashSet();
        return services.Where(s => !shown.Contains(BookmarkStore.Key(s.Url)));
    }

    /// <summary>Icon from the Yandex collection (or the service's own URL); if there is none, an empty 1×1 picture comes. Failure is an exception.</summary>
    internal static Task<byte[]> FetchIconAsync(Service s) => Http.GetByteArrayAsync(s.Icon ?? IconSource + s.Url + "?size=32");
}
