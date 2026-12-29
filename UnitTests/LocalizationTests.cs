using System.Globalization;

namespace MyBrowser.UnitTests;

public sealed class LocalizationTests : IDisposable
{
    private readonly string _folder = TestData.NewFolder();

    private void Language(string code, string json) => File.WriteAllText(Path.Combine(_folder, code + ".json"), json);

    public void Dispose() => L.Use("ru");

    [Fact]
    public void What_a_language_lacks_is_taken_from_English_then_from_Russian()
    {
        Language("ru", """{ "@language": "Русский", "a.one": "раз", "a.two": "два", "a.three": "три" }""");
        Language("en", """{ "@language": "English", "a.one": "one", "a.two": "two" }""");
        Language("de", """{ "@language": "Deutsch", "a.one": "eins" }""");
        L.Use("de", _folder);
        Assert.Equal(["eins", "two", "три", "a.four"], new[] { "a.one", "a.two", "a.three", "a.four" }.Select(k => L.T(k)));
    }

    [Theory]
    [InlineData("ru", "ru"), InlineData("pt-BR", "pt"), InlineData("zh-Hans", "zh-CN"), InlineData("zh-Hant", "zh-TW"), InlineData("zh-TW", "zh-TW")]
    public void Language_code_for_external_services(string code, string web) => Assert.Equal(web, Languages.Web(code));

    [Fact]
    public void Substitution_by_names_in_one_pass()
    {
        Language("ru", """{ "a.text": "{who} и {what}, {unknown}; {who}" }""");
        L.Use("ru", _folder);
        Assert.Equal("{what} и 5, {unknown}; {what}", L.T("a.text", ("what", 5), ("who", "{what}")));
        Assert.Equal("{who} и {what}, {unknown}; {who}", L.T("a.text"));
    }

    [Fact]
    public void Plural_form_is_chosen_by_the_rules_of_the_text_language()
    {
        Language("ru", """{ "a.tabs": { "one": "{count} вкладка", "few": "{count} вкладки", "many": "{count} вкладок", "other": "{count} вкладки" }, "b.files": { "one": "{count} файл", "few": "{count} файла", "many": "{count} файлов", "other": "{count} файла" } }""");
        Language("en", """{ "a.tabs": { "one": "{count} tab", "other": "{count} tabs" } }""");
        L.Use("en", _folder);
        Assert.Equal(["1 tab", "2 tabs", "21 tabs"], new[] { 1, 2, 21 }.Select(n => L.T("a.tabs", ("count", n))));
        Assert.Equal("21 файл", L.T("b.files", ("count", 21))); // the text is Russian, so the rule is Russian
        L.Use("ru", _folder);
        Assert.Equal(["1 вкладка", "3 вкладки", "11 вкладок", "101 вкладка"], new[] { 1, 3, 11, 101 }.Select(n => L.T("a.tabs", ("count", n))));
    }

    [Fact]
    public void Missing_form_falls_back_to_the_general_one_and_then_to_any()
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
    public void Plural_rules(string language, long count, string category) => Assert.Equal(category, PluralRules.Category(language, count));

    [Theory]
    [InlineData("pt-BR", "pt-BR")]
    [InlineData("pt-PT", "pt")]
    [InlineData("zh-TW", "zh-Hant")]
    [InlineData("zh-Hans-CN", "zh-Hans")]
    [InlineData("zh-CN", "zh-Hans")]
    [InlineData("de-AT", "de")]
    [InlineData("es-MX", "es-419")] // there is no other Spanish
    [InlineData("nb-NO", "no")]
    [InlineData("xx", null)]
    public void System_language_finds_a_file(string system, string? file) =>
        Assert.Equal(file, Languages.Match([system], ["de", "en", "es-419", "no", "pt", "pt-BR", "ru", "zh-Hans", "zh-Hant"]));

    [Fact]
    public void Same_as_system_takes_the_first_suitable_and_English_without_it()
    {
        Language("ru", """{ "a.x": "ру" }""");
        Language("de", """{ "a.x": "де" }""");
        L.Use(L.Auto, _folder, "fr-FR", "de-CH", "ru-RU");
        Assert.Equal("de", L.Code);
        L.Use(L.Auto, _folder, "fr-FR");
        Assert.Equal("ru", L.Code); // there is no English file — Russian
        Language("en", """{ "a.x": "en" }""");
        L.Use(L.Auto, _folder, "fr-FR");
        Assert.Equal("en", L.Code);
    }

    [Fact]
    public void Chosen_language_without_a_file_works_as_same_as_system()
    {
        Language("ru", """{ "a.x": "ру" }""");
        Language("de", """{ "a.x": "де" }""");
        L.Use("sv", _folder, "de-DE");
        Assert.Equal("de", L.Code);
    }

    [Fact]
    public void Broken_file_and_a_string_of_the_wrong_kind_do_not_interfere()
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
    public void New_file_appears_in_the_language_list_by_itself()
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
    public void Setting_is_stored_apart_from_the_synced_ones()
    {
        TestData.ClearStore();
        Assert.Equal(L.Auto, L.Setting);
        L.Setting = "de";
        Assert.Equal("de", L.Setting);
        Assert.Equal("de", File.ReadAllText(Path.Combine(Store.Dir, "language.txt")));
        TestData.ClearStore();
    }

    [Fact]
    public void Texts_for_pages_do_not_break_the_script()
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
    public void Link_placeholder_splits_the_text_into_parts()
    {
        Language("ru", """{ "a.x": "до {link} после" }""");
        L.Use("ru", _folder);
        Assert.Equal(("до ", " после"), L.Split("a.x", "link"));
    }

    [Fact]
    public void Language_file_is_looked_up_in_the_same_order()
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
    public void Flag_is_only_the_language_s_own()
    {
        Language("ru", "{}");
        Language("de", "{}");
        TestData.WriteText(_folder, "flags/ru.png", "x");
        L.Use("de", _folder);
        Assert.EndsWith("ru.png", L.Flag("ru"));
        Assert.Null(L.Flag("de"));
    }

    [Fact]
    public void Dates_follow_the_interface_language()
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
    public void Old_sync_log_entries_are_read()
    {
        var report = new SyncReport { Sent = { ["закладки"] = 2, ["bookmarks"] = 3, ["tabs"] = 1 } };
        Assert.Equal("Отправлено: вкладки — 1, закладки — 5", Assert.Single(report.Lines()));
    }

    [Fact]
    public void Extension_list_is_read_in_any_language()
    {
        const string id = "abcdefghijklmnopabcdefghijklmnop";
        ExtensionListFile.Item[] items = [new("Name", "1.0", false, id, null)];
        Assert.Contains("выключено", ExtensionListFile.Write(items, DateTime.Now));
        Language("de", """{ "a.x": "x" }""");
        L.Use("de", _folder);
        var english = ExtensionListFile.Write(items, DateTime.Now);
        L.Use("ru");
        Assert.Contains("| off |", english);
        Assert.Equal(items, ExtensionListFile.Read(english).Items);
    }

    [Fact]
    public void Big_number_with_separators_and_the_word_form()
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
    public void Clock_in_Russian_is_always_24_hour_and_otherwise_as_customary_in_the_language()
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
            // The system language is the same — what the person chose in Windows applies.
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
    public void Search_does_not_distinguish_apostrophes_and_yo(string query, string text) => Assert.True(SearchText.Matches(text, SearchText.Words(query)));

    [Theory]
    [InlineData("instagram", "Instagram")]
    [InlineData("INSTAGRAM", "instagram")]
    [InlineData("istanbul", "\u0130stanbul")]
    [InlineData("YILDIZ", "y\u0131ld\u0131z")]
    public void Search_does_not_depend_on_the_Turkish_letters_i(string query, string text)
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            Assert.True(SearchText.Matches(text, SearchText.Words(query)));
            Assert.True(SearchText.Contains("My " + text, query));
            Assert.True(SearchText.StartsWith(text + " page", query));
            Assert.Equal(text.Length, SearchText.Fold(text).Length);
        }
        finally { CultureInfo.CurrentCulture = before; }
    }

    [Fact]
    public void Search_requires_all_words() => Assert.False(SearchText.Matches("Sync doesn’t make", SearchText.Words("sync don't")));
}
