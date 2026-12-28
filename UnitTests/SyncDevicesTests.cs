namespace MyBrowser.UnitTests;

/// <summary>Несколько устройств синхронизируются настоящим SyncEngine через «облако» в памяти.</summary>
public class SyncDevicesTests
{
    private static readonly byte[] Key = SyncCrypto.DeriveKey("пароль синхронизации", "b", "f");

    /// <summary>Устройство: данные в памяти и во временной папке.</summary>
    private sealed class Device : ISyncHost
    {
        public readonly ProfileInfo Profile = new() { Id = "p1", Name = "Основной" };
        public readonly SyncProfile Data = new() { Files = new FolderFiles(TestData.NewFolder()) };
        public readonly Dictionary<string, string> Common = new();
        public List<TabState>? Open = [];
        public byte[]? Private;
        /// <summary>Ответ на вопрос о массовом удалении.</summary>
        public bool? DeleteEverywhere;
        public int Asked;
        public readonly SyncEngine Engine;

        public Device(IObjectStore cloud, string id, byte[]? key = null, bool dry = false) =>
            Engine = new SyncEngine(this, cloud, key ?? Key, "f", id, "Устройство " + id, dry);

        public async Task Sync()
        {
            await Task.Delay(3); // у следующей правки — более позднее время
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

    /// <summary>Два устройства с одинаковыми закладками.</summary>
    private async Task<(Device A, Device B)> Pair(params string[] titles)
    {
        var (a, b) = (New("a"), New("b"));
        a.Data.Bar.AddRange(titles.Select(Link));
        await a.Sync();
        await b.Sync();
        return (a, b);
    }

    [Fact]
    public async Task Закладки_приложения_история_и_настройки_доезжают()
    {
        var (a, b) = (New("a"), New("b"));
        a.Data.Bar = [Link("x"), BookmarkNode.Folder("Папка", [Link("y")])];
        a.Data.Sites = [new SiteConfig { Id = "s", Url = "https://s.ru/", Name = "С", Preload = true }];
        a.Data.History = [new HistoryEntry { Id = "h1", Url = "https://h.ru/", Title = "И", TimeUtc = new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc) }];
        a.Data.Pinned = ["e1"];
        a.Common["ui/Theme"] = "\"dark\"";
        await a.Sync();
        await b.Sync();
        Assert.Equal("x,Папка,y", b.Titles);
        Assert.Equal("y", b.Data.Bar[1].Children!.Single().Title);
        Assert.True(b.Data.Sites.Single() is { Name: "С", Preload: true });
        Assert.Equal(a.Data.History[0].TimeUtc, b.Data.History.Single().TimeUtc);
        Assert.Equal(["e1"], b.Data.Pinned);
        Assert.Equal("\"dark\"", b.Common["ui/Theme"]);
    }

    [Fact]
    public async Task Удаление_и_порядок_доезжают()
    {
        var (a, b) = await Pair("x", "y", "z");
        b.Data.Bar.RemoveAt(1);
        b.Data.Bar.Reverse();
        await b.Sync();
        await a.Sync();
        Assert.Equal("z,x", a.Titles);
    }

    [Fact]
    public async Task Правили_на_обоих_побеждает_более_поздняя_и_чужое_не_теряется()
    {
        var (a, b) = await Pair("x", "y");
        b.Data.Bar[0].Title = "раньше";
        b.Data.Bar[1].Title = "у b";
        await b.Engine.RunAsync();
        await Task.Delay(5);
        a.Data.Bar[0].Title = "позже";
        await a.Sync();
        await b.Sync();
        Assert.Equal("позже,у b", a.Titles);
        Assert.Equal("позже,у b", b.Titles);
    }

    [Fact]
    public async Task Такие_же_закладки_на_новом_устройстве_не_удваиваются()
    {
        var a = New("a");
        a.Data.Bar = [Link("x"), Link("y")];
        await a.Sync();
        var b = New("b");
        b.Data.Bar = [Link("x"), Link("своя")];
        await b.Sync();
        await a.Sync();
        Assert.Equal(["x", "y", "своя"], b.Data.Bar.Select(n => n.Title).Order(StringComparer.Ordinal));
        Assert.Equal(b.Titles, a.Titles);
    }

    [Fact]
    public async Task Очищенное_облако_ничего_не_удаляет_и_наполняется_снова()
    {
        var (a, b) = await Pair("x", "y");
        _cloud.Files.Clear();
        await a.Sync();
        Assert.Contains("f/devices/a/manifest", _cloud.Files.Keys);
        await b.Sync();
        Assert.Equal(("x,y", "x,y"), (a.Titles, b.Titles));
    }

    [Fact]
    public async Task Пропала_половина_закладок_сначала_вопрос()
    {
        var (a, b) = await Pair(Enumerable.Range(0, 30).Select(i => "n" + i).ToArray());
        a.Data.Bar.Clear(); // так выглядит и испорченный файл
        await a.Sync();
        await b.Sync();
        Assert.Equal((30, 30), (a.Asked, b.Data.Bar.Count));

        a.DeleteEverywhere = false; // «вернуть из облака»
        await a.Sync();
        Assert.Equal(30, a.Data.Bar.Count);

        a.Data.Bar.Clear();
        a.DeleteEverywhere = true;
        await a.Sync();
        await b.Sync();
        Assert.Empty(b.Data.Bar);
    }

    [Fact]
    public async Task Значки_доезжают()
    {
        var (a, b) = (New("a"), New("b"));
        a.Data.Files.Write("icons/s.png", [1, 2, 3]);
        a.Data.Files.Write("прочее/x", [4]);
        await a.Sync();
        await b.Sync();
        Assert.Equal([1, 2, 3], b.Data.Files.Read("icons/s.png")!);
        Assert.Null(b.Data.Files.Read("прочее/x"));
        a.Data.Files.Delete("icons/s.png");
        await a.Sync();
        await b.Sync();
        Assert.Null(b.Data.Files.Read("icons/s.png"));
    }

    [Fact]
    public async Task Неверный_пароль_не_портит_ни_данные_ни_облако()
    {
        var (a, _) = await Pair("x");
        var before = _cloud.Files.Keys.Order().ToList();
        var c = new Device(_cloud, "c", new byte[32]);
        c.Data.Bar.Add(Link("моя"));
        await Assert.ThrowsAsync<SyncPasswordException>(() => c.Sync());
        Assert.Equal("моя", c.Titles);
        Assert.Equal(before, _cloud.Files.Keys.Order());
        await a.Sync();
        Assert.Equal("x", a.Titles);
    }

    [Fact]
    public async Task В_облаке_нет_открытого_текста()
    {
        var a = New("a");
        a.Data.Bar.Add(Link("secretname"));
        a.Open = [new TabState { Id = "t", Url = "https://secretname.ru/", Title = "secretname" }];
        await a.Sync();
        Assert.NotEmpty(_cloud.Files);
        Assert.All(_cloud.Files, f => Assert.False(TestData.Contains(f.Value, "secretname") || !TestData.Contains(f.Value[..4], "MBS1"), f.Key));
    }

    /// <summary>Облако, в котором запись одного файла обрывается.</summary>
    private sealed class Failing(MemoryStore inner) : IObjectStore
    {
        public string? FailOn;
        public Task<ObjectResult> GetAsync(string key, string? etag = null, CancellationToken ct = default) => inner.GetAsync(key, etag, ct);
        public Task PutAsync(string key, byte[] data, CancellationToken ct = default) =>
            FailOn != null && key.EndsWith(FailOn) ? throw new S3Exception("обрыв") : inner.PutAsync(key, data, ct);
        public Task DeleteAsync(string key, CancellationToken ct = default) => inner.DeleteAsync(key, ct);
        public Task<List<string>> ListAsync(string prefix, CancellationToken ct = default) => inner.ListAsync(prefix, ct);
    }

    [Fact]
    public async Task Оборванная_отправка_продолжается_в_следующий_раз()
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
        Assert.Equal("x", b.Titles); // половина отправки другим не видна
        link.FailOn = null;
        await a.Sync();
        await b.Sync();
        Assert.Equal("x,y", b.Titles);
    }

    [Fact]
    public async Task После_перезапуска_ничего_лишнего_не_отправляется()
    {
        var (a, _) = await Pair("x");
        // Те же папки состояния и профиля, новый движок.
        var engine = new SyncEngine(a, _cloud, Key, "f", "a", "Устройство a");
        await engine.RunAsync(force: true);
        var before = _cloud.Files.ToDictionary(f => f.Key, f => f.Value);
        await engine.RunAsync(force: true);
        Assert.All(_cloud.Files, f => Assert.Same(before[f.Key], f.Value));
        Assert.Equal(0, engine.Report.Sent.Count + engine.Report.Received.Count);
    }

    [Fact]
    public async Task Вкладки_видны_и_закрываются_с_другого_устройства()
    {
        var (a, b) = await Pair();
        a.Open = [new TabState { Id = "t1", Url = "https://a.ru/", Title = "А" }, new TabState { Id = "t2", Url = "https://b.ru/", Title = "Б" }, new TabState { Id = "t3", Url = "mybrowser://settings" }];
        await a.Sync();
        await b.Sync();
        var seen = b.Engine.OtherTabs("p1").Single();
        Assert.Equal(("a", "Устройство a"), (seen.DeviceId, seen.Device));
        Assert.Equal(["t1", "t2"], seen.Tabs.Select(t => t.Id!)); // настройки — не страница

        foreach (var t in seen.Tabs) TabRequests.Add(b.Data.Files, "a", t);
        a.Open[1].Url = "https://b.ru/другая"; // этой вкладкой уже пользуются
        await b.Sync();
        await a.Sync();
        Assert.Equal(["t2", "t3"], a.Open.Select(t => t.Id!));
        await b.Sync();
        Assert.Empty(TabRequests.Read(b.Data.Files));
    }

    [Fact]
    public async Task Профиль_с_паролем_в_облаке_закрыт_ещё_и_его_ключом()
    {
        var (crypto, key) = ProfileVault.Create("профиль");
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
        await c.Sync(); // здесь профиль без пароля
        Assert.Contains("Задайте этот же пароль", c.Engine.Skipped["p1"]);
        Assert.Empty(c.Titles);
    }

    [Fact]
    public async Task Прикидка_размера_ничего_не_записывает_на_устройстве()
    {
        var a = new Device(_cloud, "a", dry: true);
        a.Data.Bar.Add(Link("x"));
        await a.Sync();
        Assert.True(a.Engine.SentBytes > 0);
        Assert.Empty(Directory.GetFiles(a.StateDir));
        Assert.Empty(Directory.GetFiles(((FolderFiles)a.Data.Files).Root));
    }

    [Fact]
    public async Task Более_новая_версия_протокола_останавливает_синхронизацию()
    {
        var (a, _) = await Pair("x");
        const string name = "f/devices/z/manifest";
        _cloud.Files[name] = SyncCrypto.Seal(Key, name, TestData.Bytes("""{"Format":2,"Name":"Новое"}"""));
        Assert.Contains("Обновите MyBrowser", (await Assert.ThrowsAsync<InvalidDataException>(() => a.Sync())).Message);
        Assert.Equal("x", a.Titles);
    }

    // ───────────────────────────── с чего начинается табло (TabloDefaults) ─────────────────────────────

    private const string Tablo = "tablo/settings.json";
    private static byte[] Starter() => Encoding.UTF8.GetBytes(TabloDefaults.Starter(TabloDefaultsTests.Panel, "en")!.ToJsonString());

    [Fact]
    public async Task Английское_устройство_не_меняет_русское_табло_которое_не_трогали()
    {
        var a = New("a");
        a.Data.Bar = [Link("x")];
        await a.Sync();
        var b = New("b");
        b.Data.Files.Write(Tablo, Starter());
        await b.Sync();
        await a.Sync();
        Assert.Null(a.Data.Files.Read(Tablo));
        Assert.Null(b.Data.Files.Read(Tablo)); // у профиля табло русское — и здесь такое же
    }

    [Theory, InlineData("a", "b"), InlineData("b", "a")]
    public async Task Английское_устройство_не_меняет_табло_которое_настроено(string first, string second)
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
    public async Task Табло_начатое_по_английски_одинаково_на_всех_устройствах(string first, string second)
    {
        var a = New(first);
        var starter = Starter();
        a.Data.Files.Write(Tablo, starter);
        await a.Sync();
        var b = New(second);
        b.Data.Files.Write(Tablo, Starter()); // те же плитки, но свои id
        await b.Sync();
        await a.Sync();
        Assert.Equal(starter, a.Data.Files.Read(Tablo));
        Assert.Equal(starter, b.Data.Files.Read(Tablo));
    }
}
