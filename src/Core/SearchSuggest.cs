using System.Net.Http;
using System.Text.Json;

namespace MyBrowser;

/// <summary>Search engine suggestions for the address bar and tablo search. A network failure or an unintelligible answer is an exception.</summary>
public static class SearchSuggest
{
    private const int Max = 8;
    /// <summary>Without cookies: a shared one would link what is typed in a profile and in incognito.</summary>
    private static readonly HttpClient Http = new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>Suggestions for a query from the address bar's search engine. Both answer in one form: ["query", ["suggestion", …]].</summary>
    public static async Task<List<string>> FetchAsync(SearchEngine engine, string q, CancellationToken ct)
    {
        var url = (engine == SearchEngine.Yandex
            ? "https://suggest.yandex.ru/suggest-ff.cgi?uil=" + L.Web + "&part="
            : "https://suggestqueries.google.com/complete/search?client=firefox&hl=" + L.Web + "&ie=utf-8&oe=utf-8&q=")
            + Uri.EscapeDataString(q);
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var result = new List<string>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 1
            && doc.RootElement[1].ValueKind == JsonValueKind.Array)
            foreach (var s in doc.RootElement[1].EnumerateArray())
                if (s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } text && result.Count < Max)
                    result.Add(text);
        return result;
    }
}
