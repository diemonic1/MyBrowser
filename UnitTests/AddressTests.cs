using System.Net;

namespace MyBrowser.UnitTests;

/// <summary>Строка адреса: что считается адресом, что — поиском, что — локальной сетью.</summary>
public class AddressTests
{
    [Theory]
    [InlineData("example.com", "https://example.com/")]
    [InlineData("  example.com/a?b=1#c ", "https://example.com/a?b=1#c")]
    [InlineData("http://example.com", "http://example.com/")]
    [InlineData("localhost:8080", "http://localhost:8080/")]
    [InlineData("LOCALHOST", "http://localhost/")]
    [InlineData("192.168.1.1", "https://192.168.1.1/")]
    [InlineData("", null)]
    [InlineData("погода", null)]
    [InlineData("что такое example.com", null)]
    [InlineData("example.com/ что это", null)]
    [InlineData("ftp://example.com", null)]
    [InlineData("javascript://example.com", null)]
    public void Адрес_сайта(string typed, string? expected) => Assert.Equal(expected, UrlUtil.TryNormalizeSite(typed));

    [Theory]
    [InlineData("example.com", "https://example.com/")]
    [InlineData("кот & пёс", "https://www.google.com/search?q=%D0%BA%D0%BE%D1%82%20%26%20%D0%BF%D1%91%D1%81")]
    [InlineData("chrome://settings/", "mybrowser://settings")]
    [InlineData("edge://settings/content/cookies", "mybrowser://settings/siteData")]
    [InlineData(" file:///C:/a.html ", "file:///C:/a.html")]
    [InlineData("S:/My Dir/dev materials/a-b.html", "file:///S:/My%20Dir/dev%20materials/a-b.html")]
    [InlineData(@" ""C:\a b\c#1.html"" ", "file:///C:/a%20b/c%231.html")]
    [InlineData("\u202AC:\\a.html", "file:///C:/a.html")]
    [InlineData(@"\\server\share\a.html", "file://server/share/a.html")]
    [InlineData("c: что это", "https://www.google.com/search?q=c%3A%20%D1%87%D1%82%D0%BE%20%D1%8D%D1%82%D0%BE")]
    [InlineData("chrome-extension://abc/page.html", "chrome-extension://abc/page.html")]
    public void Введённое_в_строку_адреса(string typed, string expected) => Assert.Equal(expected, UrlUtil.NormalizeAddress(typed));

    [Theory]
    [InlineData("S:/a b.html", "file:///S:/a%20b.html")]
    [InlineData(@"""C:\a.html""", "file:///C:/a.html")]
    [InlineData("file:///C:/a.html", "file:///C:/a.html")]
    [InlineData(@"\\server\share\a.html", null)]
    [InlineData("file://server/share/a.html", null)]
    [InlineData("https://example.com/", null)]
    [InlineData("погода", null)]
    [InlineData(null, null)]
    public void Табло_открывает_файлы_только_с_диска(string? typed, string? expected) => Assert.Equal(expected, UrlUtil.DiskFileUrl(typed));

    [Fact]
    public void Поиск_идёт_в_выбранную_систему() =>
        Assert.Equal("https://yandex.ru/search/?text=a%20b", UrlUtil.NormalizeAddress(" a b ", SearchEngine.Yandex));

    [Theory]
    [InlineData("https://www.example.com/a", "example.com")]
    [InlineData("https://mail.example.com:8080/", "mail.example.com")]
    [InlineData("не адрес", "")]
    [InlineData(null, "")]
    public void Имя_сайта(string? url, string expected) => Assert.Equal(expected, UrlUtil.HostOf(url));

    [Theory]
    [InlineData("http://localhost/", true)]
    [InlineData("http://127.0.0.1/", true)]
    [InlineData("http://192.168.0.5/", true)]
    [InlineData("http://10.1.2.3/", true)]
    [InlineData("http://172.16.0.1/", true)]
    [InlineData("http://172.32.0.1/", false)]
    [InlineData("http://169.254.1.1/", true)]
    [InlineData("http://100.64.0.1/", true)]
    [InlineData("http://[::1]/", true)]
    [InlineData("http://[fe80::1]/", true)]
    [InlineData("http://router/", true)]
    [InlineData("http://nas.LAN/", true)]
    [InlineData("http://nas.local./", true)]
    [InlineData("https://example.com/", false)]
    [InlineData("https://8.8.8.8/", false)]
    [InlineData("https://notlocal.com/", false)]
    public void Локальная_сеть(string url, bool expected) => Assert.Equal(expected, UrlUtil.IsLocalNetwork(new Uri(url)));

    [Theory]
    [InlineData("198.18.0.1", false)] // выдают программы-прокси вместо настоящих адресов
    [InlineData("::ffff:192.168.0.1", true)]
    [InlineData("fd00::1", true)]
    public void Локальный_ip(string ip, bool expected) => Assert.Equal(expected, UrlUtil.IsLocalAddress(IPAddress.Parse(ip)));

    [Fact]
    public void Страница_Notion_узнаётся_по_любому_адресу()
    {
        const string id = "0123456789abcdef0123456789abcdef";
        Assert.Equal(id, UrlUtil.NotionPageId("https://www.notion.so/team/Name-" + id));
        Assert.Equal(id, UrlUtil.NotionPageId("https://app.notion.com/p/team/Other-" + id.ToUpperInvariant() + "?v=1"));
        Assert.Null(UrlUtil.NotionPageId("https://www.notion.so/team/Name-" + id + "?p=1"));
        Assert.Null(UrlUtil.NotionPageId("https://evilnotion.so/Name-" + id));
        Assert.Null(UrlUtil.NotionPageId("https://www.notion.so/login"));
    }

    [Fact]
    public void Стартовая_страница()
    {
        Assert.True(UrlUtil.IsStartPage("about:blank", "https://a.ru/"));
        Assert.True(UrlUtil.IsStartPage("https://www.google.com/?hl=ru", "https://google.ru"));
        Assert.True(UrlUtil.IsStartPage("https://www.a.ru/x/?q=1", "https://a.ru/x"));
        Assert.False(UrlUtil.IsStartPage("https://a.ru/y", "https://a.ru/x"));
        Assert.False(UrlUtil.IsStartPage("https://www.google.com/search?q=1", "https://google.ru"));
    }

    [Theory]
    [InlineData("(3) Telegram", 3)]
    [InlineData("[12+] Chat", 12)]
    [InlineData("Входящие (5) - почта", 5)]
    [InlineData("(1) Чат (7)", 1)]
    [InlineData("Фильм (1999)", 0)]
    [InlineData("Почта", 0)]
    [InlineData(null, 0)]
    public void Число_непрочитанных_в_заголовке(string? title, int expected) => Assert.Equal(expected, BadgeParser.Parse(title));

    [Theory]
    [InlineData("ghbdtn", "привет")]
    [InlineData("GHBDTN", "привет")]
    [InlineData("[jhjij", "хорошо")]
    [InlineData("123", "123")]
    public void Русское_слово_в_английской_раскладке(string typed, string expected) => Assert.Equal(expected, KeyboardLayout.ToRussian(typed));

    [Theory]
    [InlineData("куьфлу", "remake")]
    [InlineData("пшергии", "githubb")]
    public void Английское_слово_в_русской_раскладке(string typed, string expected) => Assert.Equal(expected, KeyboardLayout.ToEnglish(typed));

    [Fact]
    public void Кнопка_поиска_подставляет_запрос()
    {
        Assert.Equal("https://a.ru/?q=x%26y&z=1", new SearchButton { Url = "https://a.ru/?q={q}&z=1" }.UrlFor("x&y"));
        Assert.Equal("https://a.ru/x%20y", new SearchButton { Url = "https://a.ru/" }.UrlFor("x y"));
    }

    [Theory]
    [InlineData(" https://a.ru/x ", "https://a.ru/x")]
    [InlineData("www.a.ru", "https://www.a.ru")]
    [InlineData("WIFI:S:дом;P:123;;", null)]
    [InlineData("смотри https://a.ru", null)]
    [InlineData("javascript:alert(1)", null)]
    public void Ссылка_в_QR_коде(string text, string? expected) => Assert.Equal(expected, QrCode.LinkOf(text));

    [Fact]
    public void Поиск_по_картинке()
    {
        Assert.EndsWith("url=https%3A%2F%2Fa.ru%2F1.png%3Fx%3D1%262", ImageSearch.YandexByAddress("https://a.ru/1.png?x=1&2"));
        var (url, type, body) = ImageSearch.GoogleUpload([1, 2, 3], 40, 30);
        Assert.StartsWith("https://lens.google.com/", url);
        var boundary = type["multipart/form-data; boundary=".Length..];
        var text = Encoding.Latin1.GetString(body);
        Assert.StartsWith("--" + boundary + "\r\n", text);
        Assert.EndsWith("--" + boundary + "--\r\n", text);
        Assert.Contains("\r\n\r\n\u0001\u0002\u0003\r\n--", text);
        Assert.Contains("40,30", text);
    }
}
