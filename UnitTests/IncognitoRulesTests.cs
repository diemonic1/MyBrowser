namespace MyBrowser.UnitTests;

/// <summary>Вкладка инкогнито в обычном окне: когда кончается сессия, куда вкладку можно перенести и какие ссылки открывать.</summary>
public class IncognitoRulesTests
{
    [Fact]
    public void Сессия_кончается_с_последним_окном_или_вкладкой_в_любом_порядке()
    {
        object window = new(), first = new(), second = new();
        foreach (var order in new[] { new[] { window, first, second }, new[] { second, window, first }, new[] { first, second, window } })
        {
            var users = new SessionUsers();
            foreach (var u in new[] { window, first, second }) users.Enter(u);
            Assert.False(users.Leave(order[0]));
            Assert.False(users.Leave(order[1]));
            Assert.True(users.Leave(order[2]));
        }
    }

    [Fact]
    public void Повторный_вход_и_выход_одного_и_того_же_не_считаются()
    {
        object tab = new(), other = new();
        var users = new SessionUsers();
        users.Enter(tab);
        users.Enter(tab); // вкладка вернулась в то же окно
        users.Enter(other);
        Assert.False(users.Leave(tab));
        Assert.False(users.Leave(tab));
        Assert.True(users.Leave(other));
        Assert.False(users.Leave(other)); // сессия уже кончилась: второй раз её не закрывают
    }

    [Fact]
    public void Перенос_вкладки_в_окно_инкогнито_сессию_не_прерывает()
    {
        object tab = new(), window = new();
        var users = new SessionUsers();
        users.Enter(tab);
        users.Enter(window); // окно открылось раньше, чем вкладка его заняла
        Assert.False(users.Leave(tab));
        users.Enter(tab); // и обратно: вкладка входит, пока её окно ещё открыто
        Assert.False(users.Leave(window));
        Assert.True(users.Leave(tab));
    }

    [Fact]
    public void Вопрос_о_загрузке_задаётся_только_когда_уходят_все()
    {
        object first = new(), second = new(), stranger = new();
        var users = new SessionUsers();
        Assert.False(users.EndsWithout([])); // сессии нет
        users.Enter(first);
        users.Enter(second);
        Assert.False(users.EndsWithout([]));
        Assert.False(users.EndsWithout([first, stranger]));
        Assert.True(users.EndsWithout([second, first, stranger]));
        users.Leave(second);
        Assert.True(users.EndsWithout([first]));
    }

    [Fact]
    public void В_окно_инкогнито_переносится_только_вкладка_инкогнито()
    {
        Assert.True(TabMoves.CanJoin(PageOwnerKind.Incognito, null, PageOwnerKind.Incognito, null));
        Assert.False(TabMoves.CanJoin(PageOwnerKind.OpenProfile, "a", PageOwnerKind.Incognito, null));
        Assert.False(TabMoves.CanJoin(PageOwnerKind.OtherProfile, "b", PageOwnerKind.Incognito, null));
    }

    [Fact]
    public void В_обычное_окно_переносится_любая_вкладка()
    {
        Assert.True(TabMoves.CanJoin(PageOwnerKind.OpenProfile, "a", PageOwnerKind.OpenProfile, "a"));
        Assert.True(TabMoves.CanJoin(PageOwnerKind.OtherProfile, "b", PageOwnerKind.OpenProfile, "a"));
        Assert.True(TabMoves.CanJoin(PageOwnerKind.Incognito, null, PageOwnerKind.OpenProfile, "a"));
    }

    [Fact]
    public void В_окно_другого_профиля_переносятся_только_его_вкладки()
    {
        Assert.True(TabMoves.CanJoin(PageOwnerKind.OtherProfile, "b", PageOwnerKind.OtherProfile, "b"));
        Assert.False(TabMoves.CanJoin(PageOwnerKind.OtherProfile, "c", PageOwnerKind.OtherProfile, "b"));
        Assert.False(TabMoves.CanJoin(PageOwnerKind.OtherProfile, null, PageOwnerKind.OtherProfile, null));
        Assert.False(TabMoves.CanJoin(PageOwnerKind.OpenProfile, "a", PageOwnerKind.OtherProfile, "b"));
        Assert.False(TabMoves.CanJoin(PageOwnerKind.Incognito, null, PageOwnerKind.OtherProfile, "b"));
    }

    [Theory]
    [InlineData("https://example.com/a?b=1#c", "https://other.example/", true)]
    [InlineData("http://192.168.0.1:8080/", "file:///C:/page.html", true)]
    [InlineData("file:///C:/docs/b.html", "file:///C:/docs/a.html", true)]
    [InlineData("file:///C:/docs/b.html", "https://example.com/", false)]
    [InlineData("file://server/share/x", "https://example.com/", false)]
    [InlineData("file:///C:/docs/b.html", null, false)]
    [InlineData("mailto:someone@example.com", "https://example.com/", false)]
    [InlineData("javascript:void(0)", "https://example.com/", false)]
    [InlineData("tg://resolve?domain=x", "https://example.com/", false)]
    [InlineData("chrome-extension://abc/options.html", "https://example.com/", false)]
    [InlineData("data:text/html,x", "https://example.com/", false)]
    [InlineData("", "https://example.com/", false)]
    [InlineData(null, "https://example.com/", false)]
    public void В_инкогнито_открываются_сайты_и_файлы(string? link, string? page, bool opens) => Assert.Equal(opens, LinkMenu.CanOpen(link, page));
}
