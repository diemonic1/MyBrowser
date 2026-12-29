namespace MyBrowser.UnitTests;

/// <summary>Log of opening steps: only step names and numbers, no addresses.</summary>
public class OpenTraceTests
{
    private static string Text()
    {
        OpenTrace.Flush();
        var file = Path.Combine(Store.Dir, OpenTrace.FileName);
        return File.Exists(file) ? File.ReadAllText(file) : "";
    }

    [Fact]
    public void Steps_go_in_order_and_a_repeated_one_is_written_once()
    {
        OpenTrace.Begin("trial-1");
        OpenTrace.Step("step-a");
        OpenTrace.Once("step-b");
        OpenTrace.Once("step-b");
        var text = Text();
        text = text[text.IndexOf("=== trial-1")..];
        Assert.True(text.IndexOf("step-a") < text.IndexOf("step-b"));
        Assert.Equal(text.IndexOf("step-b"), text.LastIndexOf("step-b"));
    }

    [Fact]
    public void After_the_limit_nothing_is_written_until_a_new_opening()
    {
        var before = OpenTrace.Limit;
        try
        {
            OpenTrace.Limit = TimeSpan.Zero;
            OpenTrace.Begin("trial-2");
            Thread.Sleep(5);
            OpenTrace.Step("late step");
            Assert.DoesNotContain("late step", Text());
            OpenTrace.Limit = before;
            OpenTrace.Step("after the limit");
            Assert.DoesNotContain("after the limit", Text());
            OpenTrace.Begin("trial-3");
            OpenTrace.Step("written again");
            Assert.Contains("written again", Text());
        }
        finally { OpenTrace.Limit = before; }
    }

    [Fact]
    public void File_time_does_not_show_when_the_profile_was_opened()
    {
        OpenTrace.Begin("trial-4");
        OpenTrace.Step("step");
        Assert.Contains("trial-4", Text());
        var file = new FileInfo(Path.Combine(Store.Dir, OpenTrace.FileName));
        Assert.Equal(OpenTrace.Stamp, file.LastWriteTimeUtc);
        Assert.Equal(OpenTrace.Stamp, file.CreationTimeUtc);
        OpenTrace.Step("one more step"); // appended — the time is the same
        Assert.Contains("one more step", Text());
        Assert.Equal(OpenTrace.Stamp, File.GetLastWriteTimeUtc(file.FullName));
    }

    [Fact]
    public void Read_in_advance_opens_without_the_disk_and_is_saved_to_its_own_profile()
    {
        var (a, b) = (new FolderFiles(TestData.NewFolder()), new FolderFiles(TestData.NewFolder()));
        var history = new BrowsingHistory();
        history.Reload(b);
        history.Record("https://b.example/", "B", null);
        history.Reload(a);
        history.Record("https://a.example/", "A", null);
        var ready = BrowsingHistory.Load(b); // "a" is still open
        Assert.Equal("https://a.example/", Assert.Single(history.Items).Url);
        history.Reload(b, ready);
        Assert.Equal("https://b.example/", Assert.Single(history.Items).Url);
        history.Record("https://b2.example/", "B2", null);
        history.Reload(null);
        Assert.Equal("https://a.example/", Assert.Single(BrowsingHistory.Load(a)).Url);
        Assert.Equal(2, BrowsingHistory.Load(b).Count);

        var changed = 0;
        var bookmarks = new BookmarkStore();
        bookmarks.Changed += () => changed++;
        b.WriteText("bookmarks.json", "[{\"Title\":\"B\",\"Url\":\"https://b.example/\"}]");
        bookmarks.Reload(b, BookmarkStore.Load(b));
        Assert.Equal("B", Assert.Single(bookmarks.Bar).Title);
        Assert.Equal(1, changed);
        bookmarks.Reload(null);
        Assert.Empty(bookmarks.Bar);
    }

    [Fact]
    public void Addresses_from_engine_folder_names_do_not_get_into_the_log()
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
