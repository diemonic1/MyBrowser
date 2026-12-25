namespace MyBrowser.UnitTests;

public class EmojiTests
{
    [Fact]
    public void Список_полный_и_без_повторов()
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
    [InlineData("jujym", "🔥")] // «огонь» в английской раскладке
    [InlineData("черное сердце", "🖤")]
    [InlineData("жёлтый круг", "🟡")]
    public void Поиск_находит(string query, string emoji) => Assert.Contains(emoji, EmojiList.Search(query));

    [Fact]
    public void Пустой_и_бессмысленный_запрос_ничего_не_находит()
    {
        Assert.Empty(EmojiList.Search("  "));
        Assert.Empty(EmojiList.Search("щщщщ"));
    }

    [Fact]
    public void Последние_выбранные_левее_остальных()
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
