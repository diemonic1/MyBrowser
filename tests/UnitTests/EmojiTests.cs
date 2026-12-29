namespace MyBrowser.UnitTests;

public class EmojiTests
{
    [Fact]
    public void List_is_complete_and_has_no_repeats()
    {
        var all = EmojiList.Sections.SelectMany(s => s.Items).ToList();
        Assert.True(all.Count > 1300);
        Assert.Equal(all.Count, all.Select(e => e.Text).Distinct().Count());
        Assert.All(all, e => Assert.NotEmpty(e.Words));
        Assert.All(EmojiList.Quick([], 100), e => Assert.Contains(all, x => x.Text == e));
    }

    [Theory]
    [InlineData("огонь", "🔥")]
    [InlineData("Ого", "🔥")]
    [InlineData("fire", "🔥")]
    [InlineData("jujym", "🔥")] // the Russian word for fire typed in the English layout
    [InlineData("черное сердце", "🖤")]
    [InlineData("жёлтый круг", "🟡")]
    public void Search_finds(string query, string emoji) => Assert.Contains(emoji, EmojiList.Search(query));

    [Fact]
    public void Empty_and_meaningless_query_finds_nothing()
    {
        Assert.Empty(EmojiList.Search("  "));
        Assert.Empty(EmojiList.Search("щщщщ"));
    }

    [Fact]
    public void Recently_chosen_are_to_the_left_of_the_others()
    {
        var recent = new List<string>();
        EmojiList.Use(recent, "🐱");
        EmojiList.Use(recent, "🔥");
        EmojiList.Use(recent, "🐱");
        Assert.Equal(["🐱", "🔥"], recent);
        var quick = EmojiList.Quick(recent, 6);
        Assert.Equal(6, quick.Count);
        Assert.Equal(["🐱", "🔥"], quick.Take(2));
        Assert.Equal(6, quick.Distinct().Count());
        for (var i = 0; i < 100; i++) EmojiList.Use(recent, i.ToString());
        Assert.Equal(EmojiList.MaxRecent, recent.Count);
        Assert.Equal("99", recent[0]);
    }
}
