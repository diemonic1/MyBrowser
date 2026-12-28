namespace MyBrowser.UnitTests;

/// <summary>С чего начинается табло на разных языках и что при этом не меняется у тех, кто им уже пользуется.</summary>
public class TabloDefaultsTests
{
    internal static readonly JsonObject Panel = Read();

    /// <summary>Как TabloPage.Panel, но тексты остаются ключами.</summary>
    private static JsonObject Read()
    {
        var js = File.ReadAllText(Path.Combine(CodeTexts.Root, "Assets", "tablo", "panel.js"));
        return (JsonObject)JsonNode.Parse(js[js.IndexOf('{', js.IndexOf("const PANEL", StringComparison.Ordinal))..(js.LastIndexOf('}') + 1)])!;
    }

    private static List<JsonObject> Links(JsonArray items) =>
        items.OfType<JsonObject>().SelectMany(i => i["items"] is JsonArray inner ? inner.OfType<JsonObject>() : [i]).ToList();

    [Theory, InlineData("ru"), InlineData("ru-RU")]
    public void По_русски_всё_как_было(string language)
    {
        Assert.Null(TabloDefaults.Starter(Panel, language)); // файла нет, а без него набор всегда русский
        var items = TabloDefaults.Items(Panel, language);
        Assert.Equal("https://vk.com/", items[0]!["url"]!.ToString());
        Assert.Equal(4, items.Count);
        Assert.Equal("yandex", Panel["defaults"]!["weather"]!["site"]!.ToString());
    }

    [Theory, InlineData("en"), InlineData("de"), InlineData("pt-BR"), InlineData("uk"), InlineData("язык, которого ещё нет")]
    public void На_остальных_языках_сервисы_известные_везде(string language)
    {
        var starter = TabloDefaults.Starter(Panel, language)!;
        var links = Links((JsonArray)starter["items"]!);
        Assert.Contains(links, l => l["url"]!.ToString() == "https://www.wikipedia.org/");
        Assert.All(links, l => Assert.DoesNotMatch(@"yandex|ya\.ru|vk\.|\.ru(/|$)", l["url"]!.ToString()));
        Assert.All(links, l => Assert.False(l["title"]!.ToString().StartsWith('@')));
        Assert.Equal(links.Count, links.Select(l => l["id"]!.ToString()).Distinct().Count());
        Assert.Equal("weathercom", starter["weather"]!["site"]!.ToString());
        Assert.Null(starter["weather"]!["city"]); // города нет: его выбирает человек
        Assert.Null(Panel["defaults"]!["weather"]!["city"]);
    }

    [Fact]
    public void Нетронутый_набор_отличается_от_настроенного()
    {
        Assert.True(TabloDefaults.IsStarter(Encoding.UTF8.GetBytes(TabloDefaults.Starter(Panel, "en")!.ToJsonString())));
        var all = (JsonObject)Panel["defaults"]!.DeepClone();
        all["items"] = TabloDefaults.Items(Panel, "en");
        foreach (var other in new[] { all.ToJsonString(), "{", "[]", "{}", "" }) Assert.False(TabloDefaults.IsStarter(Encoding.UTF8.GetBytes(other)));
        Assert.False(TabloDefaults.IsStarter(null));
    }
}
