namespace MyBrowser.UnitTests;

/// <summary>Incognito tab in a normal window: when the session ends, where the tab can be moved and which links can be opened.</summary>
public class IncognitoRulesTests
{
    [Fact]
    public void Session_ends_with_the_last_window_or_tab_in_any_order()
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
    public void Repeated_entry_and_exit_of_the_same_one_do_not_count()
    {
        object tab = new(), other = new();
        var users = new SessionUsers();
        users.Enter(tab);
        users.Enter(tab); // the tab returned to the same window
        users.Enter(other);
        Assert.False(users.Leave(tab));
        Assert.False(users.Leave(tab));
        Assert.True(users.Leave(other));
        Assert.False(users.Leave(other)); // the session has already ended: it is not closed a second time
    }

    [Fact]
    public void Moving_a_tab_to_an_incognito_window_does_not_interrupt_the_session()
    {
        object tab = new(), window = new();
        var users = new SessionUsers();
        users.Enter(tab);
        users.Enter(window); // the window opened before the tab took it
        Assert.False(users.Leave(tab));
        users.Enter(tab); // and back: the tab enters while its window is still open
        Assert.False(users.Leave(window));
        Assert.True(users.Leave(tab));
    }

    [Fact]
    public void Download_question_is_asked_only_when_everyone_leaves()
    {
        object first = new(), second = new(), stranger = new();
        var users = new SessionUsers();
        Assert.False(users.EndsWithout([])); // there is no session
        users.Enter(first);
        users.Enter(second);
        Assert.False(users.EndsWithout([]));
        Assert.False(users.EndsWithout([first, stranger]));
        Assert.True(users.EndsWithout([second, first, stranger]));
        users.Leave(second);
        Assert.True(users.EndsWithout([first]));
    }

    [Fact]
    public void Only_an_incognito_tab_moves_to_an_incognito_window()
    {
        Assert.True(TabMoves.CanJoin(PageOwnerKind.Incognito, null, PageOwnerKind.Incognito, null));
        Assert.False(TabMoves.CanJoin(PageOwnerKind.OpenProfile, "a", PageOwnerKind.Incognito, null));
        Assert.False(TabMoves.CanJoin(PageOwnerKind.OtherProfile, "b", PageOwnerKind.Incognito, null));
    }

    [Fact]
    public void Any_tab_moves_to_a_normal_window()
    {
        Assert.True(TabMoves.CanJoin(PageOwnerKind.OpenProfile, "a", PageOwnerKind.OpenProfile, "a"));
        Assert.True(TabMoves.CanJoin(PageOwnerKind.OtherProfile, "b", PageOwnerKind.OpenProfile, "a"));
        Assert.True(TabMoves.CanJoin(PageOwnerKind.Incognito, null, PageOwnerKind.OpenProfile, "a"));
    }

    [Fact]
    public void Only_its_own_tabs_move_to_another_profiles_window()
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
    public void Sites_and_files_open_in_incognito(string? link, string? page, bool opens) => Assert.Equal(opens, LinkMenu.CanOpen(link, page));
}
