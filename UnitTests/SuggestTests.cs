namespace MyBrowser.UnitTests;

/// <summary>Service suggestions in the address bar.</summary>
public class SuggestTests
{
    [Fact]
    public void Only_main_pages_of_sites_are_taken_from_the_search_engine_answer()
    {
        var found = SiteSuggest.Parse("""
            ["avi",["https://www.avito.ru/","avito","https://avito.ru/pskov","http://192.168.0.1/","ftp://a.ru/","https://u:p@b.ru/","https://avito.ru/","https://c.ru/"],
            ["Avito: real estate, transport","","","","","","Repeat"],{}]
            """);
        Assert.Equal(["Avito|https://www.avito.ru/|avito.ru", "c.ru|https://c.ru/|c.ru"], found.Select(s => s.Title + "|" + s.Url + "|" + s.Host));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""["a",[]]""")]
    [InlineData("""["a",{},[]]""")]
    public void Unfamiliar_answer_does_not_break_suggestions(string json) => Assert.Empty(SiteSuggest.Parse(json));

    [Theory]
    [InlineData("вк", true)]
    [InlineData("в", false)]
    [InlineData("example.com", false)]
    [InlineData("chrome://settings", false)]
    [InlineData("file:///C:/secret.txt", false)]
    [InlineData(@"C:\secret.txt", false)]
    public void Only_a_query_goes_to_search_engines(string q, bool expected) => Assert.Equal(expected, SiteSuggest.IsQuery(q));

    [Theory]
    [InlineData("гугл диск", "https://drive.google.com/")]
    [InlineData("ueuk lbcr", "https://drive.google.com/")]
    [InlineData("Миро", "https://miro.com/")]
    [InlineData("ашпьф", null)]
    [InlineData("гугл", "https://www.google.com/")]
    public void Own_service_list(string q, string? first) => Assert.Equal(first, ServiceList.Find(q).FirstOrDefault()?.Url);

    [Fact]
    public void Word_in_the_middle_of_a_name_is_found_too()
    {
        var urls = ServiceList.Find("диск").Select(s => s.Url).ToList();
        Assert.Contains("https://drive.google.com/", urls);
        Assert.Contains("https://disk.yandex.ru/", urls);
        Assert.Empty(ServiceList.Find("ди")); // too much would match by two letters
    }

    [Fact]
    public void Addresses_in_the_service_list_are_valid_and_not_repeated()
    {
        var urls = ServiceList.Urls.ToList();
        Assert.Equal(urls.Count, urls.Distinct().Count());
        Assert.All(urls, u => Assert.StartsWith("https://", new Uri(u).ToString()));
    }

    [Fact]
    public void Service_from_bookmarks_is_not_offered_a_second_time()
    {
        var services = new[] { new SiteSuggest.Service("A", "https://a.ru/", "a.ru"), new SiteSuggest.Service("B", "https://b.ru/", "b.ru") };
        Assert.Equal(["B"], SiteSuggest.Without(services, ["https://A.ru#x"]).Select(s => s.Title));
    }
}
