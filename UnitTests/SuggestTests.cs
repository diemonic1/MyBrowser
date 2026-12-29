namespace MyBrowser.UnitTests;

/// <summary>Подсказки сервисов в строке адреса.</summary>
public class SuggestTests
{
    [Fact]
    public void Из_ответа_поисковика_берутся_только_главные_страницы_сайтов()
    {
        var found = SiteSuggest.Parse("""
            ["ави",["https://www.avito.ru/","авито","https://avito.ru/pskov","http://192.168.0.1/","ftp://a.ru/","https://u:p@b.ru/","https://avito.ru/","https://c.ru/"],
            ["Авито: недвижимость, транспорт","","","","","","Повтор"],{}]
            """);
        Assert.Equal(["Авито|https://www.avito.ru/|avito.ru", "c.ru|https://c.ru/|c.ru"], found.Select(s => s.Title + "|" + s.Url + "|" + s.Host));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""["a",[]]""")]
    [InlineData("""["a",{},[]]""")]
    public void Незнакомый_ответ_не_ломает_подсказки(string json) => Assert.Empty(SiteSuggest.Parse(json));

    [Theory]
    [InlineData("вк", true)]
    [InlineData("в", false)]
    [InlineData("example.com", false)]
    [InlineData("chrome://settings", false)]
    [InlineData("file:///C:/секрет.txt", false)]
    [InlineData(@"C:\секрет.txt", false)]
    public void Поисковикам_уходит_только_запрос(string q, bool expected) => Assert.Equal(expected, SiteSuggest.IsQuery(q));

    [Theory]
    [InlineData("гугл диск", "https://drive.google.com/")]
    [InlineData("ueuk lbcr", "https://drive.google.com/")]
    [InlineData("Миро", "https://miro.com/")]
    [InlineData("ашпьф", null)]
    [InlineData("гугл", "https://www.google.com/")]
    public void Свой_список_сервисов(string q, string? first) => Assert.Equal(first, ServiceList.Find(q).FirstOrDefault()?.Url);

    [Fact]
    public void Слово_в_середине_названия_тоже_находится()
    {
        var urls = ServiceList.Find("диск").Select(s => s.Url).ToList();
        Assert.Contains("https://drive.google.com/", urls);
        Assert.Contains("https://disk.yandex.ru/", urls);
        Assert.Empty(ServiceList.Find("ди")); // по двум буквам подошло бы слишком многое
    }

    [Fact]
    public void Адреса_в_списке_сервисов_верные_и_не_повторяются()
    {
        var urls = ServiceList.Urls.ToList();
        Assert.Equal(urls.Count, urls.Distinct().Count());
        Assert.All(urls, u => Assert.StartsWith("https://", new Uri(u).ToString()));
    }

    [Fact]
    public void Сервис_из_закладок_второй_раз_не_предлагается()
    {
        var services = new[] { new SiteSuggest.Service("A", "https://a.ru/", "a.ru"), new SiteSuggest.Service("B", "https://b.ru/", "b.ru") };
        Assert.Equal(["B"], SiteSuggest.Without(services, ["https://A.ru#x"]).Select(s => s.Title));
    }
}
