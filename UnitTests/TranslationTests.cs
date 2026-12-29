namespace MyBrowser.UnitTests;

/// <summary>Page translation: marks around links and the language of a text (determined by Windows, without a network).</summary>
public class TranslationTests
{
    private static TextPart Bare(string s) => new(s, true, false);
    private static TextPart Link(string s) => new(s, false, false);
    private static TextPart Code(string s) => new(s, false, true);

    [Fact]
    public void Phrase_of_one_piece()
    {
        Assert.Equal("a &lt;b&gt; &amp; c<br>d", GoogleTranslator.Encode([Bare("  a <b> & c\nd ")]));
        Assert.Equal(["  Привет, «мир» "], GoogleTranslator.Decode([Bare("  Hello ")], "Привет, &laquo;мир&#187;"));
    }

    [Fact]
    public void Link_stays_on_its_words()
    {
        TextPart[] parts = [Bare("Read "), Link("the docs"), Bare(" first.")];
        Assert.Equal("<a i=0>Read </a><a i=1>the docs</a><a i=2> first.</a>", GoogleTranslator.Encode(parts));
        Assert.Equal(["Сначала прочтите ", "документацию", "."],
            GoogleTranslator.Decode(parts, "<a i=0>Сначала прочтите</a> <a i=1>документацию</a> <a i=2>.</a>"));
    }

    [Fact]
    public void Translator_swapped_words() =>
        Assert.Equal(["", "Красная машина", " Джона"],
            GoogleTranslator.Decode([Bare("John's "), Link("red car"), Bare("")], "<a i=1>Красная машина</a> <a i=0>Джона</a>"));

    [Fact]
    public void Code_is_not_translated() =>
        Assert.Equal(["Запустите ", "npm install", " сейчас"],
            GoogleTranslator.Decode([Bare("Run "), Code("npm install"), Bare(" now")], "<a i=0>Запустите</a> <a i=1>установку npm</a> <a i=2>сейчас</a>"));

    [Theory]
    [InlineData("")]
    [InlineData("без меток")]
    [InlineData("<a i=9>чужая</a>")]
    [InlineData("<a i=1>x")]
    [InlineData("</a></a><b>")]
    [InlineData("<a i=99999999999>x</a>")]
    public void Broken_marks_do_not_lose_pieces(string html) =>
        Assert.Equal(3, GoogleTranslator.Decode([Bare("a "), Link("b"), Bare(" c")], html).Length);

    [Theory]
    [InlineData("en-US", "en")]
    [InlineData("iw-IL", "he")]
    [InlineData("nb", "no")]
    [InlineData("zh_CN", "zh")]
    [InlineData(null, "")]
    public void Short_language_code(string? tag, string expected) => Assert.Equal(expected, PageLanguage.Short(tag));

    private const string English = "This is a fairly long English sentence about nothing at all, written only for this check";
    private const string Russian = "Это довольно длинное русское предложение ни о чём, написанное только для этой проверки";

    [Theory]
    [InlineData(English, "en")]
    [InlineData(Russian, "ru")]
    [InlineData("Це досить довге речення українською мовою, написане лише для цієї перевірки", "uk")]
    [InlineData("  ", null)]
    public void Windows_recognizes_the_language_of_a_text(string text, string? expected) => Assert.Equal(expected, PageLanguage.Detect(text));

    [Fact]
    public void Translation_is_offered_only_for_a_foreign_language()
    {
        Assert.Equal("en", PageLanguage.Foreign([English, English], "ru", "ru")); // the page's lang attribute is wrong
        Assert.Null(PageLanguage.Foreign([Russian, Russian], "en", "ru"));
        Assert.Null(PageLanguage.Foreign([Russian, English], null, "ru")); // a Russian site with English insertions
        Assert.Null(PageLanguage.Foreign(["OK", "Menu"], "en", "ru")); // too little text
    }
}
