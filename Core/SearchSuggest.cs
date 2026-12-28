using System.Net.Http;
using System.Text.Json;

namespace MyBrowser;

/// <summary>Подсказки поисковика для строки адреса и поиска табло. Сбой сети или непонятный ответ — исключение.</summary>
public static class SearchSuggest
{
    private const int Max = 8;
    /// <summary>Без cookie: общая связала бы набранное в профиле и в инкогнито.</summary>
    private static readonly HttpClient Http = new(new HttpClientHandler { UseCookies = false }) { Timeout = TimeSpan.FromSeconds(4) };

    /// <summary>Подсказки для запроса от поисковика строки адреса. Оба отвечают в одном виде: ["запрос", ["подсказка", …]].</summary>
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
