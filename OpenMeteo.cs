using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace MyBrowser.Next;

/// <summary>
/// Погода для табло с Open-Meteo.com: без ключа, только для некоммерческого использования, данные — CC BY 4.0
/// (ссылки на источник — на вкладке «Погода» в настройках табло). Уходят только координаты выбранного города и название при поиске.
/// Вызывать в потоке интерфейса; ошибок не бросает: null — не ответили.
/// </summary>
public static class OpenMeteo
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 200_000, DefaultRequestHeaders = { { "User-Agent", "MyBrowser" } } };

    /// <summary>Столько погода считается свежей — как FRESH в tablo.js.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    /// <summary>Последние ответы и запросы в пути: табло в нескольких вкладках и окнах спрашивает один раз.</summary>
    private static readonly Dictionary<string, (DateTimeOffset At, Task<JsonObject?> Answer)> Asked = new();

    /// <summary>{ celsius, code (WMO), isDay, at (мс) }.</summary>
    public static async Task<JsonObject?> WeatherAsync(double latitude, double longitude)
    {
        if (!(Math.Abs(latitude) <= 90 && Math.Abs(longitude) <= 180)) return null;
        // Точности около километра достаточно.
        var place = string.Create(CultureInfo.InvariantCulture, $"latitude={latitude:0.00}&longitude={longitude:0.00}");
        var now = DateTimeOffset.UtcNow;
        if (!Asked.TryGetValue(place, out var known) || known.At > now || now - known.At >= Fresh)
        {
            if (Asked.Count > 20) Asked.Clear();
            Asked[place] = known = (now, AskAsync(place, now));
        }
        var answer = await known.Answer;
        if (answer == null && Asked.TryGetValue(place, out var last) && last.Answer == known.Answer) Asked.Remove(place);
        return (JsonObject?)answer?.DeepClone();
    }

    private static async Task<JsonObject?> AskAsync(string place, DateTimeOffset now)
    {
        try { return await FetchWeatherAsync(place, now); }
        catch { return null; /* нет сети или ответили не тем */ }
    }

    /// <summary>Сам запрос погоды: сбой — исключение (по нему Tests называют причину).</summary>
    internal static async Task<JsonObject> FetchWeatherAsync(string place, DateTimeOffset now)
    {
        var o = JsonNode.Parse(await Http.GetStringAsync("https://api.open-meteo.com/v1/forecast?" + place + "&current=temperature_2m,weather_code,is_day"))!["current"]!;
        return new JsonObject
        {
            ["celsius"] = o["temperature_2m"]!.GetValue<double>(),
            ["code"] = o["weather_code"]!.GetValue<int>(),
            ["isDay"] = o["is_day"]?.GetValue<int>() != 0,
            ["at"] = now.ToUnixTimeMilliseconds(),
        };
    }

    /// <summary>Города по названию: [{ name, region, lat, lon }]. Одна буква не ищется; ничего не нашлось — пустой список.</summary>
    public static async Task<JsonArray?> CitiesAsync(string name)
    {
        try { return await FetchCitiesAsync(name); }
        catch { return null; }
    }

    /// <summary>Сам поиск города: сбой — исключение.</summary>
    internal static async Task<JsonArray> FetchCitiesAsync(string name)
    {
        var o = JsonNode.Parse(await Http.GetStringAsync("https://geocoding-api.open-meteo.com/v1/search?count=8&language=" + L.Web + "&name=" + Uri.EscapeDataString(name)));
        var found = new JsonArray();
        foreach (var c in o!["results"]?.AsArray() ?? [])
        {
            var title = c!["name"]!.ToString();
            found.Add(new JsonObject
            {
                ["name"] = title,
                ["region"] = string.Join(", ", new[] { c["country"]?.ToString(), c["admin1"]?.ToString() }.Where(s => !string.IsNullOrEmpty(s) && s != title)),
                ["lat"] = c["latitude"]!.GetValue<double>(),
                ["lon"] = c["longitude"]!.GetValue<double>(),
            });
        }
        return found;
    }
}
