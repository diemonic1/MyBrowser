namespace MyBrowser.UnitTests;

/// <summary>Parts of sync: profile data ↔ records, connection settings, request counter, log, requests to close a tab.</summary>
public class SyncPartsTests
{
    private static SyncProfile Profile(params BookmarkNode[] bar) => new() { Files = new FolderFiles(TestData.NewFolder()), Bar = [.. bar] };
    private static BookmarkNode Link(string id) => new() { Id = id, Title = id, Url = "https://" + id + ".ru/" };
    private static BookmarkNode Folder(string id, params BookmarkNode[] children) => new() { Id = id, Title = id, Children = [.. children] };
    private static Dictionary<string, string?> Changes(params (string Key, string? Value)[] all) => all.ToDictionary(x => x.Key, x => x.Value);
    private static string Show(List<BookmarkNode> list) => string.Join(",", list.Select(n => n.Id + (n.IsFolder ? "[" + Show(n.Children!) + "]" : "")));

    [Fact]
    public void Profile_data_is_carried_by_records_without_losses()
    {
        var from = Profile(Link("a"), Folder("f", Link("b"), Folder("g")), Link("c"));
        from.Sites = [new SiteConfig { Id = "2", Url = "https://2.ru/", Extra = true, Popup = new PopupPlace() }, new SiteConfig { Id = "1", Url = "https://1.ru/" }];
        from.HiddenExtensions = ["e"];
        var to = Profile();
        to.Apply(from.Capture().ToDictionary(x => x.Key, x => (string?)x.Value));
        Assert.Equal("a,f[b,g[]],c", Show(to.Bar));
        Assert.Equal(from.Capture(), to.Capture());
        Assert.Equal(["2", "1"], to.Sites.Select(s => s.Id));
        Assert.Null(to.Sites[0].Popup); // every device has its own popup place
    }

    [Fact]
    public void Bookmark_from_a_deleted_folder_goes_to_the_bar()
    {
        var p = Profile(Folder("f", Link("a")));
        p.Apply(Changes(("bm/f", null)));
        Assert.Equal("a", Show(p.Bar));
    }

    [Fact]
    public void Folders_put_into_each_other_do_not_disappear()
    {
        var p = Profile(Folder("f", Link("a")), Folder("g", Link("b")));
        p.Apply(Changes(("bm/f", """{"t":"f","p":"g"}"""), ("bm/g", """{"t":"g","p":"f"}""")));
        Assert.Equal(["a", "b", "f", "g"], BookmarkStore.Walk(p.Bar).Select(n => n.Id).Order());
    }

    [Fact]
    public void Repeated_Ids_are_fixed()
    {
        var bar = new List<BookmarkNode> { Link("a"), Folder("a", Link("a")) };
        SyncProfile.FixIds(bar);
        Assert.Equal(3, BookmarkStore.Walk(bar).Select(n => n.Id).Distinct().Count());
        Assert.Equal("a", bar[0].Id);
    }

    [Fact]
    public void Deleted_half_a_year_ago_is_forgotten()
    {
        var now = 1_766_430_000_000;
        var old = now - (long)SyncState.KeepDeleted.TotalMilliseconds - 1;
        var state = new SyncState { Items = { ["bm/old"] = new() { X = true, S = old }, ["bm/recent"] = new() { X = true, S = now } } };
        state.Merge(new Dictionary<string, SyncItem>(), now);
        Assert.Equal(["bm/recent"], state.Items.Keys);
    }

    private static SyncSettings Settings() => new() { Bucket = "b", KeyId = "key", TenantId = " tenant ", Secret = "hush-key", Password = "hush-password" };

    [Fact]
    public void What_is_missing_for_connecting()
    {
        Assert.Null(Settings().Problem());
        Assert.Equal("tenant:key", Settings().AccessKey);
        string? Without(Action<SyncSettings> spoil) { var s = Settings(); spoil(s); return s.Problem(); }
        Assert.Contains("https://", Without(s => s.Endpoint = "http://s3.ru"));
        Assert.Contains("бакета", Without(s => s.Bucket = " "));
        Assert.Contains("Key ID", Without(s => s.KeyId = ""));
        Assert.Contains("Key Secret", Without(s => s.Secret = ""));
        Assert.Contains("не короче 8", Without(s => s.Password = "1234567"));
    }

    [Fact]
    public void Connection_keys_on_disk_are_encrypted_and_bound_to_the_computer()
    {
        var file = Path.Combine(SyncSettings.Dir, "settings.json");
        if (Directory.Exists(SyncSettings.Dir)) Directory.Delete(SyncSettings.Dir, true);
        var s = SyncSettings.Load();
        (s.Enabled, s.Secret, s.Password) = (true, "hush-key", "hush-password");
        s.Save();
        var raw = File.ReadAllText(file);
        Assert.DoesNotContain("hush-", raw);
        var again = SyncSettings.Load();
        Assert.Equal((true, "hush-key", "hush-password", s.DeviceId), (again.Enabled, again.Secret, again.Password, again.DeviceId));

        // The file came from another computer: own device, keys anew.
        again.MachineCheck = Convert.ToBase64String(new byte[100]);
        again.Save();
        var moved = SyncSettings.Load();
        Assert.Equal((false, "", ""), (moved.Enabled, moved.Secret, moved.Password));
        Assert.NotEqual(s.DeviceId, moved.DeviceId);
    }

    [Fact]
    public void Request_counter()
    {
        var dir = TestData.NewFolder();
        var stats = new RequestStats(dir);
        stats.Count("GET");
        stats.Count("GET");
        stats.Count("HEAD");
        var month = RequestStats.MonthOf(DateTime.Now);
        stats.Received("t", "Phone", new RequestCounts { Month = month, Counts = { ["PUT"] = 5 } });
        stats.Received("o", "Old", new RequestCounts { Month = "2020-01", Counts = { ["PUT"] = 99 } });
        stats.Save();
        var devices = new RequestStats(dir).Devices("PC");
        Assert.Equal(["PC", "Phone"], devices.Select(d => d.Name));
        Assert.Equal([("GET", 2L), ("PUT", 5L), ("POST", 0L), ("DELETE", 0L), (RequestStats.Other, 1L)], RequestStats.ByKind(devices));
    }

    [Fact]
    public void Last_month_does_not_count()
    {
        var dir = TestData.NewFolder();
        TestData.WriteText(dir, "requests.json", """{"Month":"2020-01","Counts":{"GET":7},"Devices":{"t":{"Name":"T","Month":"2020-01","Counts":{"GET":7}}}}""");
        Assert.Empty(new RequestStats(dir).Devices("PC").Single().Counts);
    }

    [Fact]
    public void Log_keeps_the_last_fifty_passes()
    {
        var dir = TestData.NewFolder();
        var journal = new SyncJournal(dir);
        journal.Add(new SyncReport()); // an empty pass is not written
        for (var i = 1; i <= 60; i++) journal.Add(new SyncReport { Sent = { ["закладки"] = i } });
        var items = new SyncJournal(dir).Items;
        Assert.Equal((50, 60), (items.Count, items[0].Sent["закладки"]));
        Assert.Equal(["Отправлено: закладки — 60"], items[0].Lines());
    }

    [Theory]
    [InlineData("bm/1", "bookmarks")]
    [InlineData("h/1", "history")]
    [InlineData("ns/https://a.ru", "settings")]
    [InlineData("pins", "extensions")]
    [InlineData("bmo/", "order")]
    [InlineData("f/tablo/settings.json", "start_page")]
    [InlineData("f/icons/1.png", "icons")]
    public void Kind_of_a_log_entry(string key, string kind) => Assert.Equal(kind, SyncReport.KindOf(key));

    [Fact]
    public void Request_to_close_a_tab_is_removed_when_fulfilled()
    {
        var files = new FolderFiles(TestData.NewFolder());
        var tab = new TabState { Id = "t1", Url = "https://a.ru/" };
        TabRequests.Add(files, "d", tab);
        TabRequests.Add(files, "d", tab);
        TabRequests.Add(files, "d", new TabState { Id = "bad id", Url = "https://a.ru/" });
        Assert.Single(TabRequests.Read(files)["d"]);
        Assert.Single(TabRequests.Prune(files, _ => true, _ => null)); // the device's tabs are not known yet
        Assert.Single(TabRequests.Prune(files, _ => true, _ => [tab]));
        Assert.Empty(TabRequests.Prune(files, _ => true, _ => []));
        Assert.Empty(TabRequests.Read(files));
    }
}
