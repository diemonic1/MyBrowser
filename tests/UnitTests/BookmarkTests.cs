namespace MyBrowser.UnitTests;

public class BookmarkTests
{
    private static BookmarkStore Open(string? folder = null)
    {
        var store = new BookmarkStore();
        store.Reload(new FolderFiles(folder ?? TestData.NewFolder()));
        return store;
    }

    /// <summary>The tree as one line: "a, Folder[b, c]".</summary>
    private static string Show(IEnumerable<BookmarkNode> nodes) =>
        string.Join(", ", nodes.Select(n => n.IsFolder ? $"{n.Title}[{Show(n.Children!)}]" : n.Title));

    private static BookmarkNode Link(string title) => BookmarkNode.Link(title, "https://" + title + ".ru/");

    [Fact]
    public void Saved_and_read_again()
    {
        var folder = TestData.NewFolder();
        var store = Open(folder);
        store.Replace([Link("a"), BookmarkNode.Folder("Folder", [Link("b")])]);
        var again = Open(folder);
        Assert.Equal("a, Folder[b]", Show(again.Bar));
        Assert.Equal(store.Bar[0].Id, again.Bar[0].Id);
    }

    [Fact]
    public void Broken_bookmarks_file_is_read_from_the_backup()
    {
        var folder = TestData.NewFolder();
        var store = Open(folder);
        store.Replace([Link("old")]);
        store.Replace([Link("new")]);
        File.WriteAllText(Path.Combine(folder, "bookmarks.json"), "[{cut off");
        Assert.Equal("old", Show(Open(folder).Bar));
    }

    [Fact]
    public void Search_by_address_ignores_the_anchor_and_the_slash()
    {
        var store = Open();
        store.Replace([BookmarkNode.Folder("F", [BookmarkNode.Link("a", "https://a.ru/x/")])]);
        Assert.Equal("a", store.FindByUrl("https://A.ru/x#bottom")?.Title);
        Assert.Null(store.FindByUrl("https://a.ru/y"));
        Assert.Null(store.FindByUrl(null));
        store.Bar[0].Children![0].Url = "https://b.ru/";
        Assert.Null(store.FindByUrl("https://a.ru/x"));
        store.Save();
        Assert.Equal("a", store.FindByUrl("https://b.ru")?.Title);
    }

    [Fact]
    public void Removing_a_page_takes_all_its_bookmarks_from_every_folder()
    {
        var store = Open();
        store.Replace([BookmarkNode.Link("a", "https://a.ru/x"), BookmarkNode.Folder("F", [BookmarkNode.Link("again", "https://A.ru/x/#top"), BookmarkNode.Link("c", "https://a.ru/y")])]);
        Assert.Equal(2, store.RemoveByUrl("https://a.ru/x"));
        Assert.Null(store.FindByUrl("https://a.ru/x"));
        Assert.Equal("c", Assert.Single(store.AllLinks()).Title);
        Assert.Equal(0, store.RemoveByUrl("https://a.ru/x"));
    }

    [Fact]
    public void Move_within_the_bar_and_into_a_folder()
    {
        var store = Open();
        var (a, b, c, folder) = (Link("a"), Link("b"), Link("c"), BookmarkNode.Folder("F"));
        store.Replace([a, b, c, folder]);
        store.Move(a, store.Bar, 3);
        Assert.Equal("b, c, a, F[]", Show(store.Bar));
        store.Move(c, folder.Children!, 99);
        Assert.Equal("b, a, F[c]", Show(store.Bar));
        store.Remove(c);
        Assert.Equal("b, a, F[]", Show(store.Bar));
    }

    [Fact]
    public void Folder_cannot_be_put_into_itself()
    {
        var store = Open();
        var inner = BookmarkNode.Folder("Inner");
        var outer = BookmarkNode.Folder("Outer", [inner]);
        store.Replace([outer]);
        store.Move(outer, outer.Children!, 0);
        store.Move(outer, inner.Children!, 0);
        Assert.Equal("Outer[Inner[]]", Show(store.Bar));
    }

    [Fact]
    public void Repeated_import_replaces_the_previous_one_and_keeps_Id()
    {
        var store = Open();
        store.Replace([Link("mine")]);
        store.ImportFrom("Chrome", [Link("a"), Link("b")]);
        var id = store.Bar[0].Id;
        Assert.Equal(2, store.ImportFrom("Chrome", [Link("a"), Link("c")]));
        Assert.Equal("a, c, mine", Show(store.Bar));
        Assert.Equal(id, store.Bar[0].Id);
        store.ImportFrom("Edge", [Link("d")]);
        Assert.Equal("d, a, c, mine", Show(store.Bar));
    }

    [Fact]
    public void Own_bookmarks_in_an_imported_folder_are_not_lost()
    {
        var store = Open();
        store.ImportFrom("Chrome", [BookmarkNode.Folder("F", [Link("a")])]);
        store.Bar[0].Children!.Add(Link("mine"));
        store.ImportFrom("Chrome", [Link("b")]);
        Assert.Equal("b, F[mine]", Show(store.Bar));
    }

    [Fact]
    public void HTML_export_is_read_back()
    {
        var file = Path.Combine(TestData.NewFolder(), "b.html");
        BookmarkTransfer.ExportHtml([BookmarkNode.Link("A & <B> \"é\"", "https://a.ru/?x=1&y=2"), BookmarkNode.Folder("F", [Link("b"), BookmarkNode.Folder("Empty")]), Link("c")], file);
        var back = BookmarkTransfer.ImportHtml(file);
        Assert.Equal("A & <B> \"é\", F[b, Empty[]], c", Show(back));
        Assert.Equal("https://a.ru/?x=1&y=2", back[0].Url);
    }

    [Fact]
    public void Bookmarks_HTML_from_other_browsers()
    {
        var file = TestData.NewFile("b.html", """
            <!DOCTYPE NETSCAPE-Bookmark-file-1>
            <DL><p>
                <DT><H3 ADD_DATE="1" PERSONAL_TOOLBAR_FOLDER="true">Bookmarks bar</H3>
                <DL><p>
                    <DT><A HREF="https://a.ru/" ADD_DATE="1" ICON="data:image/png;base64,AA==">a</A>
                    <DT><H3>F</H3>
                    <DL><p>
                        <DT><A HREF="https://b.ru/">b</A>
                    </DL><p>
                </DL><p>
                <DT><A HREF="https://c.ru/">c</A>
            </DL><p>
            """);
        Assert.Equal("a, F[b], Другие закладки[c]", Show(BookmarkTransfer.ImportHtml(file)));
        Assert.Empty(BookmarkTransfer.ImportHtml(TestData.NewFile("page.html", "<html><body><a href=\"https://a.ru/\">not bookmarks</a></body></html>")));
    }

    [Fact]
    public void Chrome_bookmarks_together_with_the_other_ones()
    {
        var file = TestData.NewFile("Bookmarks", """
            {"roots":{"bookmark_bar":{"children":[{"type":"url","name":"a","url":"https://a.ru/"},{"type":"folder","name":"F","children":[{"type":"url","name":"b","url":"https://b.ru/"}]},{"type":"url","name":"no address"}]},
            "other":{"children":[{"type":"url","name":"c","url":"https://c.ru/"}]}}}
            """);
        Assert.Equal("a, F[b], Другие закладки[c]", Show(BookmarkTransfer.ReadChromium(file)));
        Assert.ThrowsAny<Exception>(() => BookmarkTransfer.ReadChromium(TestData.NewFile("Bookmarks", "{}")));
    }
}

public class HistoryTests
{
    private static BrowsingHistory Open(string? folder = null)
    {
        var history = new BrowsingHistory();
        history.Reload(new FolderFiles(folder ?? TestData.NewFolder()));
        return history;
    }

    [Fact]
    public void Same_page_in_a_row_is_not_duplicated()
    {
        var h = Open();
        h.Record("https://a.ru/", "A", null);
        h.Record("https://b.ru/", "B", "site");
        h.Record("https://a.ru/", "", null);
        Assert.Equal(["https://a.ru/", "https://b.ru/"], h.Items.Select(x => x.Url));
        Assert.Equal("A", h.Items[0].Title); // an empty title does not overwrite the previous one
        Assert.Equal("site", h.Items[1].SiteId);
    }

    [Fact]
    public void Internal_pages_do_not_get_into_history()
    {
        var h = Open();
        foreach (var url in new[] { "about:blank", "mybrowser://settings", "file:///C:/a.html", "data:text/html,x", "nonsense" }) h.Record(url, "x", null);
        Assert.Empty(h.Items);
    }

    [Fact]
    public void No_more_than_five_thousand_are_kept()
    {
        var h = Open();
        for (var i = 0; i < 5003; i++) h.Record("https://a.ru/" + i, "", null);
        Assert.Equal(5000, h.Items.Count);
        Assert.Equal("https://a.ru/5002", h.Items[0].Url);
    }

    [Fact]
    public void Recorded_read_and_cleared()
    {
        var folder = TestData.NewFolder();
        var h = Open(folder);
        h.Record("https://a.ru/", "", null);
        h.UpdateTitle("https://a.ru/", "Title");
        h.Flush();
        var again = Open(folder);
        Assert.Equal("Title", again.Items.Single().Title);
        Assert.Equal(h.Items[0].Id, again.Items[0].Id);
        again.Clear();
        Assert.Empty(Open(folder).Items);
    }

    [Theory]
    [InlineData(HistoryPeriod.Hour, "week day old")]
    [InlineData(HistoryPeriod.Day, "week old")]
    [InlineData(HistoryPeriod.Week, "old")]
    [InlineData(HistoryPeriod.All, "")]
    public void Cleared_for_a_period(HistoryPeriod period, string left)
    {
        var folder = TestData.NewFolder();
        var h = Open(folder);
        var now = new DateTime(2026, 12, 29, 12, 0, 0, DateTimeKind.Utc);
        HistoryEntry At(string id, TimeSpan ago) => new() { Id = id, Url = "https://a.ru/" + id, TimeUtc = now - ago };
        h.Replace([At("new", TimeSpan.FromMinutes(-1)), At("hour", TimeSpan.FromMinutes(59)), At("week", TimeSpan.FromDays(6)), At("day", TimeSpan.FromHours(2)), At("old", TimeSpan.FromDays(8))]);
        var kept = left.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5 - kept.Length, h.Count(period, now));
        h.Clear(period, now);
        Assert.Equal(kept, h.Items.Select(x => x.Id));
        Assert.Equal(kept, Open(folder).Items.Select(x => x.Id));
        Assert.Equal(0, h.Count(period, now));
    }

    [Fact]
    public void Old_entries_get_permanent_Ids()
    {
        var folder = TestData.NewFolder();
        TestData.WriteText(folder, "history.json", """[{"Url":"https://example.com/","TimeUtc":"2026-01-02T03:04:05Z"},{"Url":"https://example.com/","TimeUtc":"2026-01-02T03:04:05Z"}]""");
        var items = Open(folder).Items;
        Assert.Equal(HistoryEntry.LegacyId("https://example.com/", items[0].TimeUtc), items[0].Id);
        Assert.NotEqual(items[0].Id, items[1].Id);
    }

    [Fact]
    public void Day_heading()
    {
        Assert.Equal("Сегодня", BrowsingHistory.DayText(DateTime.UtcNow));
        Assert.Equal("Вчера", BrowsingHistory.DayText(DateTime.Today.AddDays(-1).AddHours(12).ToUniversalTime()));
        Assert.Equal("5 декабря 2020", BrowsingHistory.DayText(new DateTime(2020, 12, 5, 12, 0, 0, DateTimeKind.Local).ToUniversalTime()));
    }
}
