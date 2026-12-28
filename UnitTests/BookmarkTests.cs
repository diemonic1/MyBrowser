namespace MyBrowser.UnitTests;

public class BookmarkTests
{
    private static BookmarkStore Open(string? folder = null)
    {
        var store = new BookmarkStore();
        store.Reload(new FolderFiles(folder ?? TestData.NewFolder()));
        return store;
    }

    /// <summary>Дерево одной строкой: «a, Папка[b, c]».</summary>
    private static string Show(IEnumerable<BookmarkNode> nodes) =>
        string.Join(", ", nodes.Select(n => n.IsFolder ? $"{n.Title}[{Show(n.Children!)}]" : n.Title));

    private static BookmarkNode Link(string title) => BookmarkNode.Link(title, "https://" + title + ".ru/");

    [Fact]
    public void Сохраняются_и_читаются_снова()
    {
        var folder = TestData.NewFolder();
        var store = Open(folder);
        store.Replace([Link("a"), BookmarkNode.Folder("Папка", [Link("b")])]);
        var again = Open(folder);
        Assert.Equal("a, Папка[b]", Show(again.Bar));
        Assert.Equal(store.Bar[0].Id, again.Bar[0].Id);
    }

    [Fact]
    public void Испорченный_файл_закладок_читается_из_резервной_копии()
    {
        var folder = TestData.NewFolder();
        var store = Open(folder);
        store.Replace([Link("старая")]);
        store.Replace([Link("новая")]);
        File.WriteAllText(Path.Combine(folder, "bookmarks.json"), "[{обрыв");
        Assert.Equal("старая", Show(Open(folder).Bar));
    }

    [Fact]
    public void Поиск_по_адресу_не_смотрит_на_якорь_и_косую_черту()
    {
        var store = Open();
        store.Replace([BookmarkNode.Folder("П", [BookmarkNode.Link("a", "https://a.ru/x/")])]);
        Assert.Equal("a", store.FindByUrl("https://A.ru/x#низ")?.Title);
        Assert.Null(store.FindByUrl("https://a.ru/y"));
        Assert.Null(store.FindByUrl(null));
        store.Bar[0].Children![0].Url = "https://b.ru/";
        Assert.Null(store.FindByUrl("https://a.ru/x"));
        store.Save();
        Assert.Equal("a", store.FindByUrl("https://b.ru")?.Title);
    }

    [Fact]
    public void Перенос_внутри_панели_и_в_папку()
    {
        var store = Open();
        var (a, b, c, folder) = (Link("a"), Link("b"), Link("c"), BookmarkNode.Folder("П"));
        store.Replace([a, b, c, folder]);
        store.Move(a, store.Bar, 3);
        Assert.Equal("b, c, a, П[]", Show(store.Bar));
        store.Move(c, folder.Children!, 99);
        Assert.Equal("b, a, П[c]", Show(store.Bar));
        store.Remove(c);
        Assert.Equal("b, a, П[]", Show(store.Bar));
    }

    [Fact]
    public void Папку_нельзя_положить_в_саму_себя()
    {
        var store = Open();
        var inner = BookmarkNode.Folder("Внутри");
        var outer = BookmarkNode.Folder("Снаружи", [inner]);
        store.Replace([outer]);
        store.Move(outer, outer.Children!, 0);
        store.Move(outer, inner.Children!, 0);
        Assert.Equal("Снаружи[Внутри[]]", Show(store.Bar));
    }

    [Fact]
    public void Повторный_импорт_заменяет_прежний_и_сохраняет_Id()
    {
        var store = Open();
        store.Replace([Link("моя")]);
        store.ImportFrom("Chrome", [Link("a"), Link("b")]);
        var id = store.Bar[0].Id;
        Assert.Equal(2, store.ImportFrom("Chrome", [Link("a"), Link("c")]));
        Assert.Equal("a, c, моя", Show(store.Bar));
        Assert.Equal(id, store.Bar[0].Id);
        store.ImportFrom("Edge", [Link("d")]);
        Assert.Equal("d, a, c, моя", Show(store.Bar));
    }

    [Fact]
    public void Свои_закладки_в_импортированной_папке_не_пропадают()
    {
        var store = Open();
        store.ImportFrom("Chrome", [BookmarkNode.Folder("П", [Link("a")])]);
        store.Bar[0].Children!.Add(Link("моя"));
        store.ImportFrom("Chrome", [Link("b")]);
        Assert.Equal("b, П[моя]", Show(store.Bar));
    }

    [Fact]
    public void Экспорт_в_HTML_читается_обратно()
    {
        var file = Path.Combine(TestData.NewFolder(), "b.html");
        BookmarkTransfer.ExportHtml([BookmarkNode.Link("A & <B> \"в\"", "https://a.ru/?x=1&y=2"), BookmarkNode.Folder("П", [Link("b"), BookmarkNode.Folder("Пусто")]), Link("c")], file);
        var back = BookmarkTransfer.ImportHtml(file);
        Assert.Equal("A & <B> \"в\", П[b, Пусто[]], c", Show(back));
        Assert.Equal("https://a.ru/?x=1&y=2", back[0].Url);
    }

    [Fact]
    public void HTML_закладок_из_других_браузеров()
    {
        var file = TestData.NewFile("b.html", """
            <!DOCTYPE NETSCAPE-Bookmark-file-1>
            <DL><p>
                <DT><H3 ADD_DATE="1" PERSONAL_TOOLBAR_FOLDER="true">Bookmarks bar</H3>
                <DL><p>
                    <DT><A HREF="https://a.ru/" ADD_DATE="1" ICON="data:image/png;base64,AA==">a</A>
                    <DT><H3>П</H3>
                    <DL><p>
                        <DT><A HREF="https://b.ru/">b</A>
                    </DL><p>
                </DL><p>
                <DT><A HREF="https://c.ru/">c</A>
            </DL><p>
            """);
        Assert.Equal("a, П[b], Другие закладки[c]", Show(BookmarkTransfer.ImportHtml(file)));
        Assert.Empty(BookmarkTransfer.ImportHtml(TestData.NewFile("page.html", "<html><body><a href=\"https://a.ru/\">не закладки</a></body></html>")));
    }

    [Fact]
    public void Закладки_Chrome_вместе_с_другими()
    {
        var file = TestData.NewFile("Bookmarks", """
            {"roots":{"bookmark_bar":{"children":[{"type":"url","name":"a","url":"https://a.ru/"},{"type":"folder","name":"П","children":[{"type":"url","name":"b","url":"https://b.ru/"}]},{"type":"url","name":"без адреса"}]},
            "other":{"children":[{"type":"url","name":"c","url":"https://c.ru/"}]}}}
            """);
        Assert.Equal("a, П[b], Другие закладки[c]", Show(BookmarkTransfer.ReadChromium(file)));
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
    public void Та_же_страница_подряд_не_дублируется()
    {
        var h = Open();
        h.Record("https://a.ru/", "А", null);
        h.Record("https://b.ru/", "Б", "site");
        h.Record("https://a.ru/", "", null);
        Assert.Equal(["https://a.ru/", "https://b.ru/"], h.Items.Select(x => x.Url));
        Assert.Equal("А", h.Items[0].Title); // пустой заголовок прежний не затирает
        Assert.Equal("site", h.Items[1].SiteId);
    }

    [Fact]
    public void Служебные_страницы_в_историю_не_попадают()
    {
        var h = Open();
        foreach (var url in new[] { "about:blank", "mybrowser://settings", "file:///C:/a.html", "data:text/html,x", "ерунда" }) h.Record(url, "x", null);
        Assert.Empty(h.Items);
    }

    [Fact]
    public void Хранится_не_больше_пяти_тысяч()
    {
        var h = Open();
        for (var i = 0; i < 5003; i++) h.Record("https://a.ru/" + i, "", null);
        Assert.Equal(5000, h.Items.Count);
        Assert.Equal("https://a.ru/5002", h.Items[0].Url);
    }

    [Fact]
    public void Записывается_читается_и_очищается()
    {
        var folder = TestData.NewFolder();
        var h = Open(folder);
        h.Record("https://a.ru/", "", null);
        h.UpdateTitle("https://a.ru/", "Заголовок");
        h.Flush();
        var again = Open(folder);
        Assert.Equal("Заголовок", again.Items.Single().Title);
        Assert.Equal(h.Items[0].Id, again.Items[0].Id);
        again.Clear();
        Assert.Empty(Open(folder).Items);
    }

    [Fact]
    public void Старые_записи_получают_постоянные_Id()
    {
        var folder = TestData.NewFolder();
        TestData.WriteText(folder, "history.json", """[{"Url":"https://example.com/","TimeUtc":"2026-01-02T03:04:05Z"},{"Url":"https://example.com/","TimeUtc":"2026-01-02T03:04:05Z"}]""");
        var items = Open(folder).Items;
        Assert.Equal(HistoryEntry.LegacyId("https://example.com/", items[0].TimeUtc), items[0].Id);
        Assert.NotEqual(items[0].Id, items[1].Id);
    }

    [Fact]
    public void Заголовок_дня()
    {
        Assert.Equal("Сегодня", BrowsingHistory.DayText(DateTime.UtcNow));
        Assert.Equal("Вчера", BrowsingHistory.DayText(DateTime.Today.AddDays(-1).AddHours(12).ToUniversalTime()));
        Assert.Equal("5 декабря 2020", BrowsingHistory.DayText(new DateTime(2020, 12, 5, 12, 0, 0, DateTimeKind.Local).ToUniversalTime()));
    }
}
