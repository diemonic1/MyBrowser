using System.Globalization;
using System.Net.Http;
using System.Text.Json.Nodes;

namespace MyBrowser.Next;

/// <summary>
/// Weather for the tablo from Open-Meteo.com: no key, non-commercial use only, data is CC BY 4.0
/// (links to the source are on the "Weather" tab of the tablo settings). Only the chosen city's coordinates and the name being searched are sent.
/// Call on the UI thread; throws no errors: null means no answer.
/// </summary>
public static class OpenMeteo
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 200_000, DefaultRequestHeaders = { { "User-Agent", "MyBrowser" } } };

    /// <summary>Weather counts as fresh this long, same as FRESH in tablo.js.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(30);

    /// <summary>Latest answers and requests in flight: tablos in several tabs and windows ask once.</summary>
    private static readonly Dictionary<string, (DateTimeOffset At, Task<JsonObject?> Answer)> Asked = new();

    /// <summary>{ celsius, code (WMO), isDay, at (ms) }.</summary>
    public static async Task<JsonObject?> WeatherAsync(double latitude, double longitude)
    {
        if (!(Math.Abs(latitude) <= 90 && Math.Abs(longitude) <= 180)) return null;
        // About a kilometer of precision is enough.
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
        catch { return null; /* no network or a wrong reply */ }
    }

    /// <summary>The weather request itself: failure is an exception (Tests use it to name the cause).</summary>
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

    /// <summary>Cities by name: [{ name, region, lat, lon }]. One letter is not searched; nothing found means an empty list.</summary>
    public static async Task<JsonArray?> CitiesAsync(string name)
    {
        try { return await FetchCitiesAsync(name); }
        catch { return null; }
    }

    /// <summary>The city search itself: failure is an exception.</summary>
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
