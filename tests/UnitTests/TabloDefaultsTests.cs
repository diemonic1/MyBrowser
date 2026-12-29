namespace MyBrowser.UnitTests;

/// <summary>What the tablo starts with in different languages, and what does not change for those who already use it.</summary>
public class TabloDefaultsTests
{
    internal static readonly JsonObject Panel = Read();

    /// <summary>Like TabloPage.Panel, but the texts stay keys.</summary>
    private static JsonObject Read()
    {
        var js = File.ReadAllText(Path.Combine(CodeTexts.Root, "src", "Assets", "tablo", "panel.js"));
        return (JsonObject)JsonNode.Parse(js[js.IndexOf('{', js.IndexOf("const PANEL", StringComparison.Ordinal))..(js.LastIndexOf('}') + 1)])!;
    }

    private static List<JsonObject> Links(JsonArray items) =>
        items.OfType<JsonObject>().SelectMany(i => i["items"] is JsonArray inner ? inner.OfType<JsonObject>() : [i]).ToList();

    [Theory, InlineData("ru"), InlineData("ru-RU")]
    public void In_Russian_everything_is_as_before(string language)
    {
        Assert.Null(TabloDefaults.Starter(Panel, language)); // there is no file, and without it the set is always Russian
        var items = TabloDefaults.Items(Panel, language);
        Assert.Equal("https://vk.com/", items[0]!["url"]!.ToString());
        Assert.Equal(4, items.Count);
        Assert.Equal("yandex", Panel["defaults"]!["weather"]!["site"]!.ToString());
    }

    [Theory, InlineData("en"), InlineData("de"), InlineData("pt-BR"), InlineData("uk"), InlineData("a language that does not exist yet")]
    public void In_other_languages_the_services_are_the_ones_known_everywhere(string language)
    {
        var starter = TabloDefaults.Starter(Panel, language)!;
        var links = Links((JsonArray)starter["items"]!);
        Assert.Contains(links, l => l["url"]!.ToString() == "https://www.wikipedia.org/");
        Assert.All(links, l => Assert.DoesNotMatch(@"yandex|ya\.ru|vk\.|\.ru(/|$)", l["url"]!.ToString()));
        Assert.All(links, l => Assert.False(l["title"]!.ToString().StartsWith('@')));
        Assert.Equal(links.Count, links.Select(l => l["id"]!.ToString()).Distinct().Count());
        Assert.Equal("weathercom", starter["weather"]!["site"]!.ToString());
        Assert.Null(starter["weather"]!["city"]); // there is no city: the person chooses it
        Assert.Null(Panel["defaults"]!["weather"]!["city"]);
    }

    [Fact]
    public void Untouched_set_differs_from_a_configured_one()
    {
        Assert.True(TabloDefaults.IsStarter(Encoding.UTF8.GetBytes(TabloDefaults.Starter(Panel, "en")!.ToJsonString())));
        var all = (JsonObject)Panel["defaults"]!.DeepClone();
        all["items"] = TabloDefaults.Items(Panel, "en");
        foreach (var other in new[] { all.ToJsonString(), "{", "[]", "{}", "" }) Assert.False(TabloDefaults.IsStarter(Encoding.UTF8.GetBytes(other)));
        Assert.False(TabloDefaults.IsStarter(null));
    }
}
