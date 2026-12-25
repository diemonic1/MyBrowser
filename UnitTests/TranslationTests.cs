namespace MyBrowser.UnitTests;

/// <summary>Перевод страниц: метки вокруг ссылок и язык текста (определяет Windows, без сети).</summary>
public class TranslationTests
{
    private static TextPart Bare(string s) => new(s, true, false);
    private static TextPart Link(string s) => new(s, false, false);
    private static TextPart Code(string s) => new(s, false, true);

    [Fact]
    public void Фраза_из_одного_куска()
    {
        Assert.Equal("a &lt;b&gt; &amp; c<br>d", GoogleTranslator.Encode([Bare("  a <b> & c\nd ")]));
        Assert.Equal(["  Привет, «мир» "], GoogleTranslator.Decode([Bare("  Hello ")], "Привет, &laquo;мир&#187;"));
    }

    [Fact]
    public void Ссылка_остаётся_на_своих_словах()
    {
        TextPart[] parts = [Bare("Read "), Link("the docs"), Bare(" first.")];
        Assert.Equal("<a i=0>Read </a><a i=1>the docs</a><a i=2> first.</a>", GoogleTranslator.Encode(parts));
        Assert.Equal(["Сначала прочтите ", "документацию", "."],
            GoogleTranslator.Decode(parts, "<a i=0>Сначала прочтите</a> <a i=1>документацию</a> <a i=2>.</a>"));
    }

    [Fact]
    public void Переводчик_поменял_слова_местами() =>
        Assert.Equal(["", "Красная машина", " Джона"],
            GoogleTranslator.Decode([Bare("John's "), Link("red car"), Bare("")], "<a i=1>Красная машина</a> <a i=0>Джона</a>"));

    [Fact]
    public void Код_не_переводится() =>
        Assert.Equal(["Запустите ", "npm install", " сейчас"],
            GoogleTranslator.Decode([Bare("Run "), Code("npm install"), Bare(" now")], "<a i=0>Запустите</a> <a i=1>установку npm</a> <a i=2>сейчас</a>"));

    [Theory]
    [InlineData("")]
    [InlineData("без меток")]
    [InlineData("<a i=9>чужая</a>")]
    [InlineData("<a i=1>x")]
    [InlineData("</a></a><b>")]
    [InlineData("<a i=99999999999>x</a>")]
    public void Испорченные_метки_не_теряют_куски(string html) =>
        Assert.Equal(3, GoogleTranslator.Decode([Bare("a "), Link("b"), Bare(" c")], html).Length);

    [Theory]
    [InlineData("en-US", "en")]
    [InlineData("iw-IL", "he")]
    [InlineData("nb", "no")]
    [InlineData("zh_CN", "zh")]
    [InlineData(null, "")]
    public void Короткий_код_языка(string? tag, string expected) => Assert.Equal(expected, PageLanguage.Short(tag));

    private const string English = "This is a fairly long English sentence about nothing at all, written only for this check";
    private const string Russian = "Это довольно длинное русское предложение ни о чём, написанное только для этой проверки";

    [Theory]
    [InlineData(English, "en")]
    [InlineData(Russian, "ru")]
    [InlineData("Це досить довге речення українською мовою, написане лише для цієї перевірки", "uk")]
    [InlineData("  ", null)]
    public void Windows_узнаёт_язык_текста(string text, string? expected) => Assert.Equal(expected, PageLanguage.Detect(text));

    [Fact]
    public void Перевод_предлагается_только_для_чужого_языка()
    {
        Assert.Equal("en", PageLanguage.Foreign([English, English], "ru", "ru")); // атрибут lang у страницы неверный
        Assert.Null(PageLanguage.Foreign([Russian, Russian], "en", "ru"));
        Assert.Null(PageLanguage.Foreign([Russian, English], null, "ru")); // русский сайт с английскими вставками
        Assert.Null(PageLanguage.Foreign(["OK", "Menu"], "en", "ru")); // текста мало
    }
}
