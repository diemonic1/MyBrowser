using System.Globalization;

namespace MyBrowser.UnitTests;

public sealed class LocalizationTests : IDisposable
{
    private readonly string _folder = TestData.NewFolder();

    private void Language(string code, string json) => File.WriteAllText(Path.Combine(_folder, code + ".json"), json);

    public void Dispose() => L.Use("ru");

    [Fact]
    public void Чего_нет_в_языке_берётся_из_английского_потом_из_русского()
    {
        Language("ru", """{ "@language": "Русский", "a.one": "раз", "a.two": "два", "a.three": "три" }""");
        Language("en", """{ "@language": "English", "a.one": "one", "a.two": "two" }""");
        Language("de", """{ "@language": "Deutsch", "a.one": "eins" }""");
        L.Use("de", _folder);
        Assert.Equal(["eins", "two", "три", "a.four"], new[] { "a.one", "a.two", "a.three", "a.four" }.Select(k => L.T(k)));
    }

    [Theory]
    [InlineData("ru", "ru"), InlineData("pt-BR", "pt"), InlineData("zh-Hans", "zh-CN"), InlineData("zh-Hant", "zh-TW"), InlineData("zh-TW", "zh-TW")]
    public void Код_языка_для_внешних_сервисов(string code, string web) => Assert.Equal(web, Languages.Web(code));

    [Fact]
    public void Подстановка_по_именам_за_один_проход()
    {
        Language("ru", """{ "a.text": "{who} и {what}, {unknown}; {who}" }""");
        L.Use("ru", _folder);
        Assert.Equal("{what} и 5, {unknown}; {what}", L.T("a.text", ("what", 5), ("who", "{what}")));
        Assert.Equal("{who} и {what}, {unknown}; {who}", L.T("a.text"));
    }

    [Fact]
    public void Форму_числа_выбирают_правила_языка_текста()
    {
        Language("ru", """{ "a.tabs": { "one": "{count} вкладка", "few": "{count} вкладки", "many": "{count} вкладок", "other": "{count} вкладки" }, "b.files": { "one": "{count} файл", "few": "{count} файла", "many": "{count} файлов", "other": "{count} файла" } }""");
        Language("en", """{ "a.tabs": { "one": "{count} tab", "other": "{count} tabs" } }""");
        L.Use("en", _folder);
        Assert.Equal(["1 tab", "2 tabs", "21 tabs"], new[] { 1, 2, 21 }.Select(n => L.T("a.tabs", ("count", n))));
        Assert.Equal("21 файл", L.T("b.files", ("count", 21))); // текст русский — и правило русское
        L.Use("ru", _folder);
        Assert.Equal(["1 вкладка", "3 вкладки", "11 вкладок", "101 вкладка"], new[] { 1, 3, 11, 101 }.Select(n => L.T("a.tabs", ("count", n))));
    }

    [Fact]
    public void Нет_нужной_формы_берётся_общая_а_нет_и_её_любая()
    {
        Language("ru", """{ "a.x": { "one": "один", "other": "прочие" }, "a.y": { "many": "много" } }""");
        L.Use("ru", _folder);
        Assert.Equal("прочие", L.T("a.x", ("count", 3)));
        Assert.Equal("много", L.T("a.y", ("count", 1)));
    }

    [Theory]
    [InlineData("ru", 1, "one")]
    [InlineData("ru", 22, "few")]
    [InlineData("ru", 12, "many")]
    [InlineData("ru", 0, "many")]
    [InlineData("uk", 4, "few")]
    [InlineData("pl", 21, "many")]
    [InlineData("pl", 22, "few")]
    [InlineData("en", 1, "one")]
    [InlineData("en", 0, "other")]
    [InlineData("fr", 0, "one")]
    [InlineData("pt-BR", 0, "one")]
    [InlineData("cs", 3, "few")]
    [InlineData("ar", 2, "two")]
    [InlineData("ar", 5, "few")]
    [InlineData("ja", 1, "other")]
    [InlineData("tr", 1, "one")]
    public void Правила_чисел(string language, long count, string category) => Assert.Equal(category, PluralRules.Category(language, count));

    [Theory]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt-PT", "pt")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("zh-Hans-CN", "zh-Hans")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("de-AT", "de")]
    [InlineData("es-MX", "es-419")] // другого испанского нет
    [InlineData("nb-NO", "no")]
    [InlineData("xx", null)]
    public void Язык_системы_находит_файл(string system, string? file) =>
        Assert.Equal(file, Languages.Match([system], ["de", "en", "es-419", "no", "pt", "pt-BR", "ru", "zh-Hans", "zh-Hant"]));

    [Fact]
    public void Как_в_системе_берётся_первый_подходящий_а_без_него_английский()
    {
        Language("ru", """{ "a.x": "ру" }""");
        Language("de", """{ "a.x": "де" }""");
        L.Use(L.Auto, _folder, "fr-FR", "de-CH", "ru-RU");
        Assert.Equal("de", L.Code);
        L.Use(L.Auto, _folder, "fr-FR");
        Assert.Equal("ru", L.Code); // английского файла нет — русский
        Language("en", """{ "a.x": "en" }""");
        L.Use(L.Auto, _folder, "fr-FR");
        Assert.Equal("en", L.Code);
    }

    [Fact]
    public void Выбранный_язык_без_файла_работает_как_в_системе()
    {
        Language("ru", """{ "a.x": "ру" }""");
        Language("de", """{ "a.x": "де" }""");
        L.Use("sv", _folder, "de-DE");
        Assert.Equal("de", L.Code);
    }

    [Fact]
    public void Испорченный_файл_и_строка_не_того_вида_не_мешают()
    {
        Language("ru", """{ "a.x": "ру", "a.y": "у" }""");
        Language("de", "{ \"a.x\": ");
        L.Use("de", _folder);
        Assert.Equal("ру", L.T("a.x"));
        Assert.DoesNotContain(L.All(), l => l.Code == "de");
        Language("de", """{ "@language": "Deutsch", "a.x": 5, "a.y": "ü" }""");
        L.Use("de", _folder);
        Assert.Equal(["ру", "ü"], [L.T("a.x"), L.T("a.y")]);
    }

    [Fact]
    public void Новый_файл_сам_появляется_в_списке_языков()
    {
        Language("ru", """{ "@language": "Русский" }""");
        File.WriteAllText(Path.Combine(_folder, "notes.json"), """{ "a.x": "note" }""");
        Directory.CreateDirectory(Path.Combine(_folder, "emoji"));
        L.Use("ru", _folder);
        Assert.Equal([("ru", "Русский")], L.All());
        Language("pt-BR", """{ "@language": "Português (Brasil)" }""");
        Assert.Equal([("pt-BR", "Português (Brasil)"), ("ru", "Русский")], L.All());
    }

    [Fact]
    public void Настройка_хранится_отдельно_от_синхронизируемых()
    {
        TestData.ClearStore();
        Assert.Equal(L.Auto, L.Setting);
        L.Setting = "de";
        Assert.Equal("de", L.Setting);
        Assert.Equal("de", File.ReadAllText(Path.Combine(Store.Dir, "language.txt")));
        TestData.ClearStore();
    }

    [Fact]
    public void Тексты_для_страниц_не_ломают_скрипт()
    {
        Language("ru", """{ "p.a": "</script>\"'\\ \u2028 & {x}", "p.b": { "one": "1", "few": "2", "many": "5", "other": "2" }, "q.c": "нет" }""");
        L.Use("ru", _folder);
        var json = L.Page("p.");
        Assert.DoesNotContain("<", json);
        Assert.DoesNotContain("\u2028", json);
        var all = JsonNode.Parse(json)!.AsObject();
        Assert.Equal(2, all.Count);
        Assert.Equal(L.T("p.a"), all["p.a"]!.ToString());
        Assert.Equal("ru", all["p.b"]!["@"]!.ToString());
        Assert.DoesNotContain("<", L.Quote("</script>"));
        Assert.Equal("&lt;/script&gt;&quot;", L.InHtml("@{p.a}")[..("&lt;/script&gt;&quot;".Length)]);
        Assert.Equal(L.T("p.a"), JsonNode.Parse(L.InScript("[\"@p.a\"]"))![0]!.ToString());
    }

    [Fact]
    public void Место_для_ссылки_делит_текст_на_части()
    {
        Language("ru", """{ "a.x": "до {link} после" }""");
        L.Use("ru", _folder);
        Assert.Equal(("до ", " после"), L.Split("a.x", "link"));
    }

    [Fact]
    public void Файл_языка_ищется_по_той_же_очереди()
    {
        Language("ru", "{}");
        Language("de", """{ "a.x": "x" }""");
        TestData.WriteText(_folder, "emoji/ru.txt", "ru");
        L.Use("de", _folder);
        Assert.EndsWith("ru.txt", L.FileFor("emoji", ".txt"));
        TestData.WriteText(_folder, "emoji/de.txt", "de");
        Assert.EndsWith("de.txt", L.FileFor("emoji", ".txt"));
    }

    [Fact]
    public void Даты_по_языку_интерфейса()
    {
        var day = new DateTime(2026, 9, 3, 14, 5, 6);
        Assert.Equal("3 сентября, четверг", L.Date(day, "d MMMM, dddd"));
        Assert.Equal("14:05", L.Date(day, "HH:mm"));
        Language("de", """{ "a.x": "x" }""");
        L.Use("de", _folder);
        Assert.Equal(CultureInfo.GetCultureInfo("de-DE").DateTimeFormat.GetMonthName(9), L.Culture.DateTimeFormat.GetMonthName(9));
        Assert.Contains("September", L.Date(day, "d MMMM yyyy"));
    }

    [Fact]
    public void Старые_записи_журнала_синхронизации_читаются()
    {
        var report = new SyncReport { Sent = { ["закладки"] = 2, ["bookmarks"] = 3, ["tabs"] = 1 } };
        Assert.Equal("Отправлено: вкладки — 1, закладки — 5", Assert.Single(report.Lines()));
    }

    [Fact]
    public void Список_расширений_читается_на_любом_языке()
    {
        const string id = "abcdefghijklmnopabcdefghijklmnop";
        ExtensionListFile.Item[] items = [new("Имя", "1.0", false, id, null)];
        Assert.Contains("выключено", ExtensionListFile.Write(items, DateTime.Now));
        Language("de", """{ "a.x": "x" }""");
        L.Use("de", _folder);
        var english = ExtensionListFile.Write(items, DateTime.Now);
        L.Use("ru");
        Assert.Contains("| off |", english);
        Assert.Equal(items, ExtensionListFile.Read(english).Items);
    }

    [Fact]
    public void Большое_число_с_разделителями_и_формой_слова()
    {
        Language("en", """{ "a.hint": { "one": "{count} request", "other": "{count} requests" }, "a.text": "All: {count}." }""");
        L.Use("en", _folder);
        Assert.Equal(["1 request", "2 requests", "12,345 requests"], new[] { 1L, 2, 12345 }.Select(n => L.T("a.hint", ("count", L.Grouping(n)))));
        Assert.Equal("All: 12,345.", L.T("a.text", ("count", L.Grouping(12345))));
        Language("ru", """{ "a.hint": { "one": "{count} запрос", "few": "{count} запроса", "many": "{count} запросов", "other": "{count} запроса" } }""");
        L.Use("ru", _folder);
        Assert.Equal(1021L.ToString("#,0", L.Culture) + " запрос", L.T("a.hint", ("count", L.Grouping(1021))));
        Assert.Equal("5 запросов", L.T("a.hint", ("count", L.Grouping(5))));
    }

    [Fact]
    public void Часы_по_русски_всегда_24_часовые_а_иначе_как_принято_в_языке()
    {
        foreach (var code in new[] { "ru", "en", "de" }) Language(code, """{ "a.x": "x" }""");
        var before = CultureInfo.CurrentCulture;
        try
        {
            var twelve = (CultureInfo)CultureInfo.GetCultureInfo("ru-RU").Clone();
            twelve.DateTimeFormat.ShortTimePattern = "h:mm tt";
            CultureInfo.CurrentCulture = twelve;
            L.Use("ru", _folder);
            Assert.True(L.Is24Hour);
            L.Use("en", _folder);
            Assert.False(L.Is24Hour);
            L.Use("de", _folder);
            Assert.True(L.Is24Hour);
            // Язык системы тот же — действует то, что человек выбрал в Windows.
            var own = (CultureInfo)CultureInfo.GetCultureInfo("en-US").Clone();
            own.DateTimeFormat.ShortTimePattern = "HH:mm";
            CultureInfo.CurrentCulture = own;
            L.Use("en", _folder);
            Assert.True(L.Is24Hour);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Theory]
    [InlineData("doesn't", "Sync doesn’t make these requests."), InlineData("doesn’t", "It doesn't"), InlineData("ещЕ", "Еще раз"), InlineData("make  SYNC", "Sync doesn’t make these requests.")]
    public void Поиск_не_различает_апострофы_и_ё(string query, string text) => Assert.True(SearchText.Matches(text, SearchText.Words(query)));

    [Fact]
    public void Поиск_требует_все_слова() => Assert.False(SearchText.Matches("Sync doesn’t make", SearchText.Words("sync don't")));
}
