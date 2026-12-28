using System.Text.Json;

namespace MyBrowser.UnitTests;

/// <summary>
/// Профилю задали пароль, а здесь его ещё не ввели (или профиль закрыт): прежние файлы этого устройства в облаке закрываются ключом профиля,
/// и при этом ничего не теряется ни здесь, ни у других, где бы отправка ни оборвалась.
/// </summary>
public class SealOwnSyncTests(VaultTests.Keys keys) : IClassFixture<VaultTests.Keys>
{
    private static readonly byte[] Key = new byte[32];

    private sealed class Device : ISyncHost
    {
        private readonly IObjectStore _store;
        private readonly string _id;
        public readonly ProfileInfo Profile = new() { Id = "p1", Name = "Работа" };
        public readonly SyncProfile Data = new() { Files = new FolderFiles(TestData.NewFolder()) };
        public readonly Dictionary<string, string> Common = new();
        public List<TabState>? Open = [];
        public bool Closed;
        public byte[]? Private;
        public SyncEngine Engine;

        public Device(IObjectStore store, string id)
        {
            (_store, _id) = (store, id);
            Engine = New();
        }

        private SyncEngine New(bool dry = false) => new(this, _store, Key, "f", _id, _id, dry);
        public void Restart() => Engine = New();
        public Task DryAsync() => New(dry: true).RunAsync(force: true);
        public async Task Sync(bool force = true)
        {
            await Task.Delay(3);
            await Engine.RunAsync(force);
        }

        /// <summary>Пароль ввели (или задали) здесь.</summary>
        public void SetPassword(ProfileCrypto crypto, byte[] privateKey)
        {
            Profile.Crypto = crypto;
            Common["pcrypto/p1"] = SyncProfile.Text(crypto);
            Private = privateKey;
        }

        public string Titles => string.Join(",", BookmarkStore.Walk(Data.Bar).Select(n => n.Title));
        public string StateDir { get; } = TestData.NewFolder();
        public Task<T> Ui<T>(Func<T> f) => Task.FromResult(f());
        public Task<Dictionary<string, string>> CaptureCommonAsync(SyncState state, Dictionary<string, Func<byte[]?>> blobs) => Task.FromResult(new Dictionary<string, string>(Common));
        public Task<ICollection<string>> ApplyCommonAsync(IReadOnlyDictionary<string, string?> changes, Func<string, Task<byte[]?>> blob)
        {
            foreach (var (k, v) in changes) if (v == null) Common.Remove(k); else Common[k] = v; // свой Profile.Crypto не меняется: пароль здесь не вводили
            return Task.FromResult<ICollection<string>>(changes.Keys.ToList());
        }
        public List<ProfileInfo> Profiles() => [Profile];
        public SyncProfile? OpenProfile(ProfileInfo p) => Closed ? null : Data;
        public void CommitProfile(ProfileInfo p, SyncProfile data, bool history) { }
        public void FilesChanged(ProfileInfo p, IReadOnlyList<string> paths) { }
        public Task FlushAsync() => Task.CompletedTask;
        public byte[]? PrivateKey(string profileId) => (byte[]?)Private?.Clone();
        public List<TabState>? Tabs(ProfileInfo p) => Closed ? null : Open;
        public void CloseTabs(ProfileInfo p, IReadOnlyList<TabRequest> tabs) { }
        public Task<bool?> ConfirmMassDeleteAsync(ProfileInfo p, int count) => Task.FromResult<bool?>(null);
        public Task<Dictionary<string, byte[]>?> ExtensionDataAsync(ProfileInfo p) => Task.FromResult<Dictionary<string, byte[]>?>(null);
    }

    /// <summary>Облако, где запись нужного файла обрывается; считает чтения и записи.</summary>
    private sealed class Cloud : IObjectStore
    {
        public readonly MemoryStore Inner = new();
        public string? FailOn;
        public int Gets, Puts;
        public Task<ObjectResult> GetAsync(string key, string? etag = null, CancellationToken ct = default) { Gets++; return Inner.GetAsync(key, etag, ct); }
        public Task PutAsync(string key, byte[] data, CancellationToken ct = default)
        {
            if (FailOn != null && key[(key.LastIndexOf('/') + 1)..].StartsWith(FailOn)) throw new S3Exception("обрыв");
            Puts++;
            return Inner.PutAsync(key, data, ct);
        }
        public Task DeleteAsync(string key, CancellationToken ct = default) => Inner.DeleteAsync(key, ct);
        public Task<List<string>> ListAsync(string prefix, CancellationToken ct = default) => Inner.ListAsync(prefix, ct);
    }

    private readonly Cloud _cloud = new();

    private byte[] Content(string path) => SyncCrypto.Open(Key, path, _cloud.Inner.Files[path]);

    /// <summary>Файлы устройства, где есть данные профиля, и закрыт ли каждый ключом профиля.</summary>
    private Dictionary<string, bool> Seals(string device) => _cloud.Inner.Files.Keys
        .Where(k => k.StartsWith($"f/devices/{device}/") && !k.EndsWith("/manifest") && !k.EndsWith("/c") && !k.EndsWith("/b-c"))
        .ToDictionary(k => k[(k.LastIndexOf('/') + 1)..], k => Content(k)[0] == 1);

    private void AllSealed(string device)
    {
        var seals = Seals(device);
        foreach (var name in new[] { "p-p1", "h-p1", "t-p1", "b-p1" }) Assert.Contains(name, seals.Keys);
        Assert.Contains(seals.Keys, k => k.StartsWith("k-"));
        Assert.All(seals, s => Assert.True(s.Value, s.Key));
    }

    /// <summary>Два устройства с профилем без пароля; у b — свои закладка, значок и вкладка.</summary>
    private async Task<(Device A, Device B)> Pair()
    {
        var (a, b) = (new Device(_cloud, "a"), new Device(_cloud, "b"));
        a.Data.Bar.Add(BookmarkNode.Link("общая", "https://x.ru/"));
        await a.Sync();
        await b.Sync();
        b.Data.Bar.Add(BookmarkNode.Link("своя", "https://b.ru/"));
        b.Data.History = [new HistoryEntry { Id = "h1", Url = "https://h.ru/", Title = "И", TimeUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) }];
        b.Data.Files.Write("icons/s.png", [1, 2, 3]);
        b.Open = [new TabState { Id = "t1", Url = "https://t.ru/", Title = "Т" }];
        await b.Sync();
        Assert.All(Seals("b"), s => Assert.False(s.Value, s.Key));
        return (a, b);
    }

    [Fact]
    public async Task Пароль_задали_на_другом_устройстве_прежние_файлы_закрываются_и_читаются_теми_у_кого_он_есть()
    {
        var (a, b) = await Pair();
        a.SetPassword(keys.Crypto, keys.Private); // о последних правках b здесь ещё не знают
        await a.Sync();
        await b.Sync();
        AllSealed("b");
        Assert.Contains("Задайте этот же пароль", b.Engine.Skipped["p1"]);
        Assert.Equal("общая,своя", b.Titles); // здешние данные не тронуты

        await a.Sync(); // правки b, которых a не видело, не пропали
        Assert.Equal("общая,своя", a.Titles);
        Assert.Equal("h1", a.Data.History.Single().Id);
        Assert.Equal([1, 2, 3], a.Data.Files.Read("icons/s.png")!);
        Assert.Equal("t1", a.Engine.OtherTabs("p1").Single().Tabs.Single().Id);

        var c = new Device(_cloud, "c"); // новое устройство видит картинку и без a
        c.SetPassword(keys.Crypto, keys.Private);
        foreach (var k in _cloud.Inner.Files.Keys.Where(k => k.StartsWith("f/devices/a/")).ToList()) _cloud.Inner.Files.Remove(k);
        await c.Sync();
        Assert.Equal([1, 2, 3], c.Data.Files.Read("icons/s.png")!);
    }

    [Fact]
    public async Task Потом_ничего_не_отправляется_и_не_читается_а_после_ввода_пароля_обмен_идёт_дальше()
    {
        var (a, b) = await Pair();
        a.SetPassword(keys.Crypto, keys.Private);
        await a.Sync();
        await b.Sync();
        await a.Sync();
        await b.Sync();
        b.Restart();
        await b.Sync(force: false);
        var (gets, puts) = (_cloud.Gets, _cloud.Puts);
        await b.Sync(force: false);
        Assert.Equal((gets + 1, puts), (_cloud.Gets, _cloud.Puts)); // только manifest соседа

        b.Data.Bar.Add(BookmarkNode.Link("пока без пароля", "https://c.ru/"));
        await b.Sync();
        AllSealed("b");
        b.SetPassword(keys.Crypto, keys.Private);
        await b.Sync();
        await a.Sync();
        Assert.Equal("общая,своя,пока без пароля", a.Titles);
        AllSealed("b");
    }

    [Theory]
    [InlineData("p-", false)]
    [InlineData("t-", true)]
    [InlineData("k-", true)]
    [InlineData("b-p1", false)]
    [InlineData("b-p1", true)]
    [InlineData("manifest", false)]
    [InlineData("manifest", true)]
    public async Task Оборвалось_на_любом_файле_данные_целы_и_следующий_проход_доводит_до_конца(string failOn, bool restart)
    {
        var (a, b) = await Pair();
        a.SetPassword(keys.Crypto, keys.Private);
        await a.Sync();
        _cloud.FailOn = failOn;
        await Assert.ThrowsAsync<S3Exception>(() => b.Sync());
        _cloud.FailOn = null;
        await a.Sync(); // застал половину
        if (restart) b.Restart();
        await b.Sync();
        await b.Sync(); // уборка лишних пачек — по списку файлов
        AllSealed("b");
        await a.Sync();
        Assert.Equal("общая,своя", a.Titles);
        Assert.Equal([1, 2, 3], a.Data.Files.Read("icons/s.png")!);
    }

    [Fact]
    public async Task Файлы_закрытого_профиля_и_его_вкладки_закрываются_без_открытия()
    {
        var (_, b) = await Pair();
        b.SetPassword(keys.Crypto, keys.Private);
        (b.Closed, b.Private) = (true, null);
        await b.Sync();
        AllSealed("b");
    }

    [Fact]
    public async Task Остались_открытыми_только_вкладки_закрываются_и_они()
    {
        // Так могла оставить прежняя версия: остальное закрыто, отметок в published.json нет.
        var (_, b) = await Pair();
        const string tabs = "f/devices/b/t-p1";
        var open = _cloud.Inner.Files[tabs];
        b.SetPassword(keys.Crypto, keys.Private);
        await b.Sync();
        _cloud.Inner.Files[tabs] = open;
        var file = Path.Combine(b.StateDir, "published.json");
        var json = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(file))!.AsObject();
        Assert.True(json.Remove("Sealed"));
        File.WriteAllText(file, json.ToJsonString());
        (b.Closed, b.Private) = (true, null);
        b.Restart();
        Assert.False(Seals("b")["t-p1"]);
        await b.Sync();
        AllSealed("b");
    }

    [Fact]
    public async Task Пароль_сняли_везде_файлы_снова_открыты_и_ничего_не_потеряно()
    {
        var (a, b) = await Pair();
        a.SetPassword(keys.Crypto, keys.Private);
        await a.Sync();
        await b.Sync();
        a.Profile.Crypto = null;
        a.Private = null;
        a.Common.Remove("pcrypto/p1");
        await a.Sync();
        await b.Sync();
        await b.Sync();
        Assert.All(Seals("b"), s => Assert.False(s.Value, s.Key));
        await a.Sync();
        Assert.Equal("общая,своя", a.Titles);
    }

    [Fact]
    public async Task Прикидка_размера_ничего_не_перезаписывает()
    {
        var (a, b) = await Pair();
        a.SetPassword(keys.Crypto, keys.Private);
        await a.Sync();
        var file = Path.Combine(b.StateDir, "published.json");
        var before = File.ReadAllText(file);
        await b.DryAsync();
        Assert.Equal(before, File.ReadAllText(file));
        Assert.False(Seals("b")["p-p1"]);
    }
}
