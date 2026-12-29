namespace MyBrowser.UnitTests;

/// <summary>Several devices sync with the real SyncEngine through an in-memory "cloud".</summary>
public class SyncDevicesTests
{
    private static readonly byte[] Key = SyncCrypto.DeriveKey("sync password", "b", "f");

    /// <summary>A device: data in memory and in a temporary folder.</summary>
    private sealed class Device : ISyncHost
    {
        public readonly ProfileInfo Profile = new() { Id = "p1", Name = "Main" };
        public readonly SyncProfile Data = new() { Files = new FolderFiles(TestData.NewFolder()) };
        public readonly Dictionary<string, string> Common = new();
        public List<TabState>? Open = [];
        public byte[]? Private;
        /// <summary>The answer to the question about a mass deletion.</summary>
        public bool? DeleteEverywhere;
        public int Asked;
        public readonly SyncEngine Engine;

        public Device(IObjectStore cloud, string id, byte[]? key = null, bool dry = false) =>
            Engine = new SyncEngine(this, cloud, key ?? Key, "f", id, "Device " + id, dry);

        public async Task Sync()
        {
            await Task.Delay(3); // the next edit gets a later time
            await Engine.RunAsync(force: true);
        }

        public string Titles => string.Join(",", BookmarkStore.Walk(Data.Bar).Select(n => n.Title));

        public string StateDir { get; } = TestData.NewFolder();
        public Task<T> Ui<T>(Func<T> f) => Task.FromResult(f());
        public Task<Dictionary<string, string>> CaptureCommonAsync(SyncState state, Dictionary<string, Func<byte[]?>> blobs) => Task.FromResult(new Dictionary<string, string>(Common));
        public Task<ICollection<string>> ApplyCommonAsync(IReadOnlyDictionary<string, string?> changes, Func<string, Task<byte[]?>> blob)
        {
            foreach (var (k, v) in changes) if (v == null) Common.Remove(k); else Common[k] = v;
            return Task.FromResult<ICollection<string>>(changes.Keys.ToList());
        }
        public List<ProfileInfo> Profiles() => [Profile];
        public SyncProfile? OpenProfile(ProfileInfo p) => Data;
        public void CommitProfile(ProfileInfo p, SyncProfile data, bool history) { }
        public void FilesChanged(ProfileInfo p, IReadOnlyList<string> paths) { }
        public Task FlushAsync() => Task.CompletedTask;
        public byte[]? PrivateKey(string profileId) => (byte[]?)Private?.Clone();
        public List<TabState>? Tabs(ProfileInfo p) => Open;
        public void CloseTabs(ProfileInfo p, IReadOnlyList<TabRequest> tabs) => Open!.RemoveAll(t => tabs.Any(r => r.Id == t.Id));
        public Task<bool?> ConfirmMassDeleteAsync(ProfileInfo p, int count) { Asked = count; return Task.FromResult(DeleteEverywhere); }
        public Task<Dictionary<string, byte[]>?> ExtensionDataAsync(ProfileInfo p) => Task.FromResult<Dictionary<string, byte[]>?>(null);
    }

    private readonly MemoryStore _cloud = new();
    private Device New(string id) => new(_cloud, id);
    private static BookmarkNode Link(string title) => BookmarkNode.Link(title, "https://" + title + ".ru/");

    /// <summary>Two devices with identical bookmarks.</summary>
    private async Task<(Device A, Device B)> Pair(params string[] titles)
    {
        var (a, b) = (New("a"), New("b"));
        a.Data.Bar.AddRange(titles.Select(Link));
        await a.Sync();
        await b.Sync();
        return (a, b);
    }

    [Fact]
    public async Task Bookmarks_apps_history_and_settings_arrive()
    {
        var (a, b) = (New("a"), New("b"));
        a.Data.Bar = [Link("x"), BookmarkNode.Folder("Folder", [Link("y")])];
        a.Data.Sites = [new SiteConfig { Id = "s", Url = "https://s.ru/", Name = "S", Preload = true }];
        a.Data.History = [new HistoryEntry { Id = "h1", Url = "https://h.ru/", Title = "H", TimeUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) }];
        a.Data.Pinned = ["e1"];
        a.Common["ui/Theme"] = "\"dark\"";
        await a.Sync();
        await b.Sync();
        Assert.Equal("x,Folder,y", b.Titles);
        Assert.Equal("y", b.Data.Bar[1].Children!.Single().Title);
        Assert.True(b.Data.Sites.Single() is { Name: "S", Preload: true });
        Assert.Equal(a.Data.History[0].TimeUtc, b.Data.History.Single().TimeUtc);
        Assert.Equal(["e1"], b.Data.Pinned);
        Assert.Equal("\"dark\"", b.Common["ui/Theme"]);
    }

    [Fact]
    public async Task Deletion_and_order_arrive()
    {
        var (a, b) = await Pair("x", "y", "z");
        b.Data.Bar.RemoveAt(1);
        b.Data.Bar.Reverse();
        await b.Sync();
        await a.Sync();
        Assert.Equal("z,x", a.Titles);
    }

    [Fact]
    public async Task Edited_on_both_the_later_one_wins_and_the_other_is_not_lost()
    {
        var (a, b) = await Pair("x", "y");
        b.Data.Bar[0].Title = "earlier";
        b.Data.Bar[1].Title = "from b";
        await b.Engine.RunAsync();
        await Task.Delay(5);
        a.Data.Bar[0].Title = "later";
        await a.Sync();
        await b.Sync();
        Assert.Equal("later,from b", a.Titles);
        Assert.Equal("later,from b", b.Titles);
    }

    [Fact]
    public async Task Same_bookmarks_on_a_new_device_are_not_doubled()
    {
        var a = New("a");
        a.Data.Bar = [Link("x"), Link("y")];
        await a.Sync();
        var b = New("b");
        b.Data.Bar = [Link("x"), Link("z-own")];
        await b.Sync();
        await a.Sync();
        Assert.Equal(["x", "y", "z-own"], b.Data.Bar.Select(n => n.Title).Order(StringComparer.Ordinal));
        Assert.Equal(b.Titles, a.Titles);
    }

    [Fact]
    public async Task Cleared_cloud_deletes_nothing_and_is_filled_again()
    {
        var (a, b) = await Pair("x", "y");
        _cloud.Files.Clear();
        await a.Sync();
        Assert.Contains("f/devices/a/manifest", _cloud.Files.Keys);
        await b.Sync();
        Assert.Equal(("x,y", "x,y"), (a.Titles, b.Titles));
    }

    [Fact]
    public async Task Half_of_the_bookmarks_is_gone_so_ask_first()
    {
        var (a, b) = await Pair(Enumerable.Range(0, 30).Select(i => "n" + i).ToArray());
        a.Data.Bar.Clear(); // a corrupted file looks like this too
        await a.Sync();
        await b.Sync();
        Assert.Equal((30, 30), (a.Asked, b.Data.Bar.Count));

        a.DeleteEverywhere = false; // "restore from the cloud"
        await a.Sync();
        Assert.Equal(30, a.Data.Bar.Count);

        a.Data.Bar.Clear();
        a.DeleteEverywhere = true;
        await a.Sync();
        await b.Sync();
        Assert.Empty(b.Data.Bar);
    }

    [Fact]
    public async Task Icons_arrive()
    {
        var (a, b) = (New("a"), New("b"));
        a.Data.Files.Write("icons/s.png", [1, 2, 3]);
        a.Data.Files.Write("other/x", [4]);
        await a.Sync();
        await b.Sync();
        Assert.Equal([1, 2, 3], b.Data.Files.Read("icons/s.png")!);
        Assert.Null(b.Data.Files.Read("other/x"));
        a.Data.Files.Delete("icons/s.png");
        await a.Sync();
        await b.Sync();
        Assert.Null(b.Data.Files.Read("icons/s.png"));
    }

    [Fact]
    public async Task Wrong_password_spoils_neither_the_data_nor_the_cloud()
    {
        var (a, _) = await Pair("x");
        var before = _cloud.Files.Keys.Order().ToList();
        var c = new Device(_cloud, "c", new byte[32]);
        c.Data.Bar.Add(Link("mine"));
        await Assert.ThrowsAsync<SyncPasswordException>(() => c.Sync());
        Assert.Equal("mine", c.Titles);
        Assert.Equal(before, _cloud.Files.Keys.Order());
        await a.Sync();
        Assert.Equal("x", a.Titles);
    }

    [Fact]
    public async Task No_plain_text_in_the_cloud()
    {
        var a = New("a");
        a.Data.Bar.Add(Link("secretname"));
        a.Open = [new TabState { Id = "t", Url = "https://secretname.ru/", Title = "secretname" }];
        await a.Sync();
        Assert.NotEmpty(_cloud.Files);
        Assert.All(_cloud.Files, f => Assert.False(TestData.Contains(f.Value, "secretname") || !TestData.Contains(f.Value[..4], "MBS1"), f.Key));
    }

    /// <summary>A cloud in which writing one file breaks off.</summary>
    private sealed class Failing(MemoryStore inner) : IObjectStore
    {
        public string? FailOn;
        public Task<ObjectResult> GetAsync(string key, string? etag = null, CancellationToken ct = default) => inner.GetAsync(key, etag, ct);
        public Task PutAsync(string key, byte[] data, CancellationToken ct = default) =>
            FailOn != null && key.EndsWith(FailOn) ? throw new S3Exception("cut off") : inner.PutAsync(key, data, ct);
        public Task DeleteAsync(string key, CancellationToken ct = default) => inner.DeleteAsync(key, ct);
        public Task<List<string>> ListAsync(string prefix, CancellationToken ct = default) => inner.ListAsync(prefix, ct);
    }

    [Fact]
    public async Task Broken_off_sending_continues_next_time()
    {
        var link = new Failing(_cloud);
        var (a, b) = (new Device(link, "a"), New("b"));
        a.Data.Bar.Add(Link("x"));
        await a.Sync();
        await b.Sync();
        a.Data.Bar.Add(Link("y"));
        link.FailOn = "/manifest";
        await Assert.ThrowsAsync<S3Exception>(() => a.Sync());
        await b.Sync();
        Assert.Equal("x", b.Titles); // half of the sending is not visible to others
        link.FailOn = null;
        await a.Sync();
        await b.Sync();
        Assert.Equal("x,y", b.Titles);
    }

    [Fact]
    public async Task After_a_restart_nothing_extra_is_sent()
    {
        var (a, _) = await Pair("x");
        // The same state and profile folders, a new engine.
        var engine = new SyncEngine(a, _cloud, Key, "f", "a", "Device a");
        await engine.RunAsync(force: true);
        var before = _cloud.Files.ToDictionary(f => f.Key, f => f.Value);
        await engine.RunAsync(force: true);
        Assert.All(_cloud.Files, f => Assert.Same(before[f.Key], f.Value));
        Assert.Equal(0, engine.Report.Sent.Count + engine.Report.Received.Count);
    }

    [Fact]
    public async Task Tabs_are_seen_and_closed_from_another_device()
    {
        var (a, b) = await Pair();
        a.Open = [new TabState { Id = "t1", Url = "https://a.ru/", Title = "A" }, new TabState { Id = "t2", Url = "https://b.ru/", Title = "B" }, new TabState { Id = "t3", Url = "mybrowser://settings" }];
        await a.Sync();
        await b.Sync();
        var seen = b.Engine.OtherTabs("p1").Single();
        Assert.Equal(("a", "Device a"), (seen.DeviceId, seen.Device));
        Assert.Equal(["t1", "t2"], seen.Tabs.Select(t => t.Id!)); // settings are not a page

        foreach (var t in seen.Tabs) TabRequests.Add(b.Data.Files, "a", t);
        a.Open[1].Url = "https://b.ru/other"; // this tab is already being used
        await b.Sync();
        await a.Sync();
        Assert.Equal(["t2", "t3"], a.Open.Select(t => t.Id!));
        await b.Sync();
        Assert.Empty(TabRequests.Read(b.Data.Files));
    }

    [Fact]
    public async Task Password_protected_profile_in_the_cloud_is_also_closed_with_its_key()
    {
        var (crypto, key) = ProfileVault.Create("profile");
        var text = SyncProfile.Text(crypto);
        var (a, b, c) = (New("a"), New("b"), New("c"));
        a.Data.Bar.Add(Link("x"));
        foreach (var d in new[] { a, b }) { d.Profile.Crypto = crypto; d.Common["pcrypto/p1"] = text; d.Private = key; }
        await a.Sync();
        var file = SyncCrypto.Open(Key, "f/devices/a/p-p1", _cloud.Files["f/devices/a/p-p1"]);
        Assert.Equal(1, file[0]);
        Assert.False(TestData.Contains(file, "https://x.ru/"));
        await b.Sync();
        Assert.Equal("x", b.Titles);
        await c.Sync(); // here the profile has no password
        Assert.Contains("Задайте этот же пароль", c.Engine.Skipped["p1"]);
        Assert.Empty(c.Titles);
    }

    [Fact]
    public async Task Size_estimate_writes_nothing_on_the_device()
    {
        var a = new Device(_cloud, "a", dry: true);
        a.Data.Bar.Add(Link("x"));
        await a.Sync();
        Assert.True(a.Engine.SentBytes > 0);
        Assert.Empty(Directory.GetFiles(a.StateDir));
        Assert.Empty(Directory.GetFiles(((FolderFiles)a.Data.Files).Root));
    }

    [Fact]
    public async Task Newer_protocol_version_stops_the_sync()
    {
        var (a, _) = await Pair("x");
        const string name = "f/devices/z/manifest";
        _cloud.Files[name] = SyncCrypto.Seal(Key, name, TestData.Bytes("""{"Format":2,"Name":"New"}"""));
        Assert.Contains("Обновите MyBrowser", (await Assert.ThrowsAsync<InvalidDataException>(() => a.Sync())).Message);
        Assert.Equal("x", a.Titles);
    }

    // ───────────────────────────── what the tablo starts with (TabloDefaults) ─────────────────────────────

    private const string Tablo = "tablo/settings.json";
    private List<string> FolderOf(string id) => _cloud.Files.Keys.Where(k => k.StartsWith($"f/devices/{id}/", StringComparison.Ordinal)).Order().ToList();

    [Fact]
    public async Task Removed_device_leaves_the_cloud_and_nothing_is_deleted_elsewhere()
    {
        var (a, b) = await Pair("x");
        await a.Sync();
        var own = FolderOf("a");
        Assert.Equal(["b"], a.Engine.OtherDevices.Select(d => d.Id));
        await a.Engine.RemoveDeviceAsync("b");
        Assert.Empty(FolderOf("b"));
        Assert.Equal(own, FolderOf("a"));
        Assert.Empty(a.Engine.OtherDevices);
        await a.Sync();
        Assert.Equal("x", a.Titles);
    }

    [Fact]
    public async Task This_and_unknown_devices_are_not_removed()
    {
        var (a, _) = await Pair("x");
        await a.Sync();
        var before = _cloud.Files.Keys.Order().ToList();
        await a.Engine.RemoveDeviceAsync("a");
        await a.Engine.RemoveDeviceAsync("");
        await a.Engine.RemoveDeviceAsync("unknown");
        Assert.Equal(before, _cloud.Files.Keys.Order());
    }

    /// <summary>The removed device is alive. In the second case it writes a manifest before it looks at the list of files.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task Removed_but_connected_device_sends_its_whole_copy_again(bool editedAtOnce)
    {
        var (a, b) = await Pair("x");
        b.Data.Files.Write("tab-icons/x.ru.png", [1, 2, 3]);
        await b.Sync();
        await a.Sync();
        var whole = FolderOf("b").Where(k => !k.Contains("/k-")).ToList();
        await a.Engine.RemoveDeviceAsync("b");
        if (editedAtOnce)
        {
            b.Data.Bar.Add(Link("y"));
            await Task.Delay(3);
            await b.Engine.RunAsync(); // not forced: the files are not listed
            Assert.Contains("f/devices/b/manifest", FolderOf("b"));
            Assert.DoesNotContain("f/devices/b/c", FolderOf("b"));
        }
        await b.Sync();
        Assert.Equal(whole, FolderOf("b").Where(k => !k.Contains("/k-")));
        Assert.Contains(FolderOf("b"), k => k.Contains("/k-"));
        await a.Sync();
        Assert.Equal(["b"], a.Engine.OtherDevices.Select(d => d.Id));
        Assert.Equal(editedAtOnce ? "x,y" : "x", a.Titles);
    }

    private static byte[] Starter() => Encoding.UTF8.GetBytes(TabloDefaults.Starter(TabloDefaultsTests.Panel, "en")!.ToJsonString());

    [Fact]
    public async Task English_device_does_not_change_an_untouched_Russian_tablo()
    {
        var a = New("a");
        a.Data.Bar = [Link("x")];
        await a.Sync();
        var b = New("b");
        b.Data.Files.Write(Tablo, Starter());
        await b.Sync();
        await a.Sync();
        Assert.Null(a.Data.Files.Read(Tablo));
        Assert.Null(b.Data.Files.Read(Tablo)); // the profile's tablo is Russian — the same here
    }

    [Theory, InlineData("a", "b"), InlineData("b", "a")]
    public async Task English_device_does_not_change_a_configured_tablo(string first, string second)
    {
        var a = New(first);
        a.Data.Files.Write(Tablo, TestData.Bytes("""{"clock":{},"items":[]}"""));
        await a.Sync();
        var b = New(second);
        b.Data.Files.Write(Tablo, Starter());
        await b.Sync();
        await a.Sync();
        Assert.Equal("""{"clock":{},"items":[]}""", Encoding.UTF8.GetString(a.Data.Files.Read(Tablo)!));
        Assert.Equal(a.Data.Files.Read(Tablo), b.Data.Files.Read(Tablo));
    }

    [Theory, InlineData("a", "b"), InlineData("b", "a")]
    public async Task Tablo_started_in_English_is_the_same_on_all_devices(string first, string second)
    {
        var a = New(first);
        var starter = Starter();
        a.Data.Files.Write(Tablo, starter);
        await a.Sync();
        var b = New(second);
        b.Data.Files.Write(Tablo, Starter()); // the same tiles but own ids
        await b.Sync();
        await a.Sync();
        Assert.Equal(starter, a.Data.Files.Read(Tablo));
        Assert.Equal(starter, b.Data.Files.Read(Tablo));
    }
}
