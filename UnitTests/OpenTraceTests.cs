namespace MyBrowser.UnitTests;

/// <summary>Журнал шагов открытия: только названия шагов и числа, без адресов.</summary>
public class OpenTraceTests
{
    private static string Text()
    {
        OpenTrace.Flush();
        var file = Path.Combine(Store.Dir, OpenTrace.FileName);
        return File.Exists(file) ? File.ReadAllText(file) : "";
    }

    [Fact]
    public void Шаги_идут_по_порядку_а_повторный_пишется_один_раз()
    {
        OpenTrace.Begin("проба-1");
        OpenTrace.Step("шаг-а");
        OpenTrace.Once("шаг-б");
        OpenTrace.Once("шаг-б");
        var text = Text();
        text = text[text.IndexOf("=== проба-1")..];
        Assert.True(text.IndexOf("шаг-а") < text.IndexOf("шаг-б"));
        Assert.Equal(text.IndexOf("шаг-б"), text.LastIndexOf("шаг-б"));
    }

    [Fact]
    public void После_предела_ничего_не_пишется_до_нового_открытия()
    {
        var before = OpenTrace.Limit;
        try
        {
            OpenTrace.Limit = TimeSpan.Zero;
            OpenTrace.Begin("проба-2");
            Thread.Sleep(5);
            OpenTrace.Step("поздний шаг");
            Assert.DoesNotContain("поздний шаг", Text());
            OpenTrace.Limit = before;
            OpenTrace.Step("после предела");
            Assert.DoesNotContain("после предела", Text());
            OpenTrace.Begin("проба-3");
            OpenTrace.Step("снова пишется");
            Assert.Contains("снова пишется", Text());
        }
        finally { OpenTrace.Limit = before; }
    }

    [Fact]
    public void По_времени_файла_не_видно_когда_открывали_профиль()
    {
        OpenTrace.Begin("проба-4");
        OpenTrace.Step("шаг");
        Assert.Contains("проба-4", Text());
        var file = new FileInfo(Path.Combine(Store.Dir, OpenTrace.FileName));
        Assert.Equal(OpenTrace.Stamp, file.LastWriteTimeUtc);
        Assert.Equal(OpenTrace.Stamp, file.CreationTimeUtc);
        OpenTrace.Step("ещё шаг"); // дописали — время прежнее
        Assert.Contains("ещё шаг", Text());
        Assert.Equal(OpenTrace.Stamp, File.GetLastWriteTimeUtc(file.FullName));
    }

    [Fact]
    public void Прочитанное_заранее_открывается_без_диска_и_сохраняется_в_свой_профиль()
    {
        var (a, b) = (new FolderFiles(TestData.NewFolder()), new FolderFiles(TestData.NewFolder()));
        var history = new BrowsingHistory();
        history.Reload(b);
        history.Record("https://b.example/", "Б", null);
        history.Reload(a);
        history.Record("https://a.example/", "А", null);
        var ready = BrowsingHistory.Load(b); // «а» ещё открыт
        Assert.Equal("https://a.example/", Assert.Single(history.Items).Url);
        history.Reload(b, ready);
        Assert.Equal("https://b.example/", Assert.Single(history.Items).Url);
        history.Record("https://b2.example/", "Б2", null);
        history.Reload(null);
        Assert.Equal("https://a.example/", Assert.Single(BrowsingHistory.Load(a)).Url);
        Assert.Equal(2, BrowsingHistory.Load(b).Count);

        var changed = 0;
        var bookmarks = new BookmarkStore();
        bookmarks.Changed += () => changed++;
        b.WriteText("bookmarks.json", "[{\"Title\":\"Б\",\"Url\":\"https://b.example/\"}]");
        bookmarks.Reload(b, BookmarkStore.Load(b));
        Assert.Equal("Б", Assert.Single(bookmarks.Bar).Title);
        Assert.Equal(1, changed);
        bookmarks.Reload(null);
        Assert.Empty(bookmarks.Bar);
    }

    [Fact]
    public void Адреса_из_названий_папок_движка_в_журнал_не_попадают()
    {
        var stats = new UnsealStats();
        stats.Add("EBWebView/WV2Profile_main/IndexedDB/https_secret.example_0.indexeddb.leveldb/000003.log", 100);
        stats.Add("EBWebView/WV2Profile_main/Cookies", 100_000);
        Assert.Equal(2, stats.Files);
        Assert.Equal(1, stats.Small);
        Assert.Contains("IndexedDB 1", stats.Top());
        Assert.DoesNotContain("secret", stats.Top());
    }
}
