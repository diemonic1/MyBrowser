using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser.UnitTests;

/// <summary>Имя основного профиля: нетронутое показывается на языке устройства и никого не переименовывает, набранное побеждает (docs/SYNC.md, 5.1).</summary>
public class MainNameTests
{
    private const string Profile = "profile/default", Typed = "pname/default";
    private static readonly byte[] Key = new byte[32];

    /// <summary>Устройство: только список профилей. Старое не знает pname и показывает записанное имя — как версии до 2.0.181 и Android до 1.0.139.</summary>
    private sealed class Device : ISyncHost
    {
        private readonly MemoryStore _cloud;
        private readonly string _id, _language;
        private readonly bool _old;
        public List<ProfileInfo> Items;
        public SyncEngine Engine;

        public Device(MemoryStore cloud, string id, string language, string? name = null, bool old = false)
        {
            (_cloud, _id, _language, _old) = (cloud, id, language, old);
            Items = [new() { Id = "default", Name = name ?? (language == "ru" ? "Основной" : "Main"), IsDefault = true, CreatedUtc = new DateTime(2026, 1, id[0] - 'a' + 1, 0, 0, 0, DateTimeKind.Utc) }];
            Engine = new SyncEngine(this, cloud, Key, "f", id, id);
        }

        public ProfileInfo Main => Items.Single(p => p.IsDefault);
        /// <summary>Что видит пользователь этого устройства.</summary>
        public string Shown => _old ? Main.StoredName : In(_language, () => Main.Name);
        public void Rename(string name)
        {
            if (_old) Main.StoredName = name;
            else In(_language, () => { MainName.Rename(Main, name); return 0; });
        }
        public void Restart() => Engine = new SyncEngine(this, _cloud, Key, "f", _id, _id);
        public async Task Sync()
        {
            await Task.Delay(3); // у следующей правки — более позднее время
            await Engine.RunAsync(force: true);
        }

        public string StateDir { get; init; } = TestData.NewFolder();
        public string StateFile => Path.Combine(StateDir, "common.json");
        public SyncItem? InCloud(string key) =>
            JsonSerializer.Deserialize<SyncDocument>(SyncCrypto.Open(Key, $"f/devices/{_id}/c", _cloud.Files[$"f/devices/{_id}/c"]).AsSpan(1), SyncProfile.Json)!.Items.GetValueOrDefault(key);

        public Task<T> Ui<T>(Func<T> f) => Task.FromResult(f());
        public Task<Dictionary<string, string>> CaptureCommonAsync(SyncState state, Dictionary<string, Func<byte[]?>> blobs)
        {
            var map = Items.ToDictionary(p => "profile/" + p.Id, p => SyncProfile.Text(new { n = p.StoredName, b = p.NotifyInBackground, c = p.CreatedUtc }));
            if (_old) return Task.FromResult(map);
            MainName.Capture(Items, map);
            return Task.FromResult(map);
        }
        public Task<ICollection<string>> ApplyCommonAsync(IReadOnlyDictionary<string, string?> changes, Func<string, Task<byte[]?>> blob)
        {
            var done = new HashSet<string>();
            foreach (var (k, v) in changes.Where(c => c.Key.StartsWith("profile/")))
            {
                done.Add(k);
                if (v == null) continue;
                var p = Items.FirstOrDefault(p => p.Id == k[8..]);
                if (p == null) Items.Add(p = new ProfileInfo { Id = k[8..] });
                p.StoredName = JsonNode.Parse(v)!["n"]!.ToString();
                p.NotifyInBackground = JsonNode.Parse(v)!["b"]!.GetValue<bool>();
            }
            if (!_old) MainName.Apply(Items, changes, done);
            return Task.FromResult<ICollection<string>>(done);
        }
        public List<ProfileInfo> Profiles() => Items;
        public SyncProfile? OpenProfile(ProfileInfo p) => null;
        public void CommitProfile(ProfileInfo p, SyncProfile data, bool history) { }
        public void FilesChanged(ProfileInfo p, IReadOnlyList<string> paths) { }
        public Task FlushAsync() => Task.CompletedTask;
        public byte[]? PrivateKey(string profileId) => null;
        public List<TabState>? Tabs(ProfileInfo p) => null;
        public void CloseTabs(ProfileInfo p, IReadOnlyList<TabRequest> tabs) { }
        public Task<bool?> ConfirmMassDeleteAsync(ProfileInfo p, int count) => Task.FromResult<bool?>(null);
        public Task<Dictionary<string, byte[]>?> ExtensionDataAsync(ProfileInfo p) => Task.FromResult<Dictionary<string, byte[]>?>(null);
    }

    private static T In<T>(string language, Func<T> f)
    {
        L.Use(language);
        try { return f(); } finally { L.Use("ru"); }
    }

    private readonly MemoryStore _cloud = new();
    private Device New(string id, string language, string? name = null, bool old = false) => new(_cloud, id, language, name, old);
    private static async Task Rounds(params Device[] all) { for (var i = 0; i < 3; i++) foreach (var d in all) await d.Sync(); }

    /// <summary>Все сошлись: дальше никто ничего не пишет ни сразу, ни после перезапуска.</summary>
    private async Task Quiet(params Device[] all)
    {
        await Rounds(all);
        var before = _cloud.Files.ToDictionary();
        await Rounds(all);
        foreach (var d in all) d.Restart();
        await Rounds(all);
        Assert.Equal(before.Keys.Order(), _cloud.Files.Keys.Order());
        Assert.All(_cloud.Files, f => Assert.Same(before[f.Key], f.Value));
    }

    [Fact]
    public void Слова_те_же_что_в_переводах_и_что_записано()
    {
        foreach (var language in new[] { "ru", "en" })
            Assert.Contains(In(language, () => L.T("profiles.default_name")), MainName.Words);
        Assert.Equal(("Основной", "Main", "Main"), (MainName.First("Основной"), MainName.First("Main"), MainName.First("Ana"))); // третий язык
    }

    [Fact]
    public void Настройки_прежней_версии_читаются_а_новые_читает_прежняя()
    {
        const string old = """{"Id":"default","Name":"Основной","IsDefault":true,"NotifyInBackground":true,"CreatedUtc":"2026-01-01T00:00:00Z","Crypto":null}""";
        var p = JsonSerializer.Deserialize<ProfileInfo>(old, ProfileStore.Json)!;
        Assert.Equal(("Основной", "Основной", "Main"), (p.StoredName, p.Name, In("en", () => p.Name)));
        // Ни показ, ни язык ничего в настройках не меняют: файл тот же до знака.
        var text = In("en", () => { _ = p.Name; return JsonSerializer.Serialize(p, ProfileStore.Json); });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(old), JsonNode.Parse(text)), text);
        MainName.Rename(p, "Main");
        var node = JsonNode.Parse(JsonSerializer.Serialize(p, ProfileStore.Json))!;
        Assert.Equal(("Main", "Main"), (node["Name"]!.ToString(), node["TypedName"]!.ToString()));
        Assert.Equal("Main", JsonSerializer.Deserialize<ProfileInfo>(node.ToJsonString(), ProfileStore.Json)!.Name);
    }

    [Fact]
    public void Другие_профили_показываются_как_названы()
    {
        var p = new ProfileInfo { Id = "p1", Name = "Main" };
        Assert.Equal("Main", p.Name);
        MainName.Rename(p, "Основной");
        Assert.Equal(("Основной", (string?)null), (In("en", () => p.Name), p.TypedName));
    }

    [Fact]
    public void Набрать_то_же_что_показано_не_правка()
    {
        var p = new ProfileInfo { Id = "default", Name = "Основной", IsDefault = true };
        In("en", () => { MainName.Rename(p, "Main"); return 0; });
        Assert.Equal(("Основной", (string?)null), (p.StoredName, p.TypedName));
    }

    public static TheoryData<string, string, bool, bool, bool> Pairs()
    {
        var data = new TheoryData<string, string, bool, bool, bool>();
        foreach (var (one, two) in new[] { ("ru", "en"), ("en", "ru"), ("ru", "ru"), ("en", "en") })
            foreach (var (oldOne, oldTwo) in new[] { (false, false), (true, false), (false, true) })
                foreach (var swap in new[] { false, true }) data.Add(one, two, oldOne, oldTwo, swap);
        return data;
    }

    /// <summary>Свежее устройство подключается к облаку: имя у каждого на своём языке, в облаке — слово первого, даже если id нового больше.</summary>
    [Theory, MemberData(nameof(Pairs))]
    public async Task Нетронутое_имя_у_каждого_на_своём_языке(string one, string two, bool oldOne, bool oldTwo, bool swap)
    {
        var a = New(swap ? "b" : "a", one, old: oldOne);
        var b = New(swap ? "a" : "b", two, old: oldTwo);
        var stored = a.Main.StoredName;
        await a.Sync();
        await b.Sync();
        await Quiet(a, b);
        string Default(string language) => language == "ru" ? "Основной" : "Main";
        Assert.Equal((oldOne ? stored : Default(one), oldTwo ? stored : Default(two)), (a.Shown, b.Shown));
        Assert.Equal((stored, stored), (a.Main.StoredName, b.Main.StoredName));
        Assert.Equal((null, null), (a.InCloud(Typed), b.InCloud(Typed)));
    }

    /// <summary>Оба уже синхронизированы прежними версиями и обновляются в любом порядке, в том числе без связи: ничего не меняется и не отправляется.</summary>
    [Theory, InlineData("Основной", false), InlineData("Основной", true), InlineData("Main", false), InlineData("Дом", false), InlineData("Дом", true)]
    public async Task Обновление_ничего_не_меняет(string name, bool reverse)
    {
        var (a, b) = (New("a", "ru", name, old: true), New("b", "ru", name, old: true));
        await Quiet(a, b);
        var before = _cloud.Files.ToDictionary();
        Device Update(Device d, string id) => new(_cloud, id, "ru", old: false) { Items = d.Items, StateDir = d.StateDir };
        if (reverse) { b = Update(b, "b"); await Rounds(a, b); a = Update(a, "a"); }
        else { a = Update(a, "a"); await Rounds(b, a); b = Update(b, "b"); }
        await Rounds(a, b);
        Assert.All(_cloud.Files, f => Assert.Same(before[f.Key], f.Value));
        Assert.Equal((name, name), (a.Main.StoredName, b.Main.StoredName));
        if (name != "Main") Assert.Equal((name, name), (a.Shown, b.Shown));
    }

    [Theory, InlineData("Дом", false), InlineData("Main", false), InlineData("Основной", false), InlineData("Дом", true)]
    public async Task Набранное_имя_доезжает_до_всех(string name, bool offline)
    {
        var (a, b, c) = (New("a", "ru"), New("b", "en"), New("c", "en"));
        await Rounds(a, b, c);
        var from = name == "Основной" ? b : a; // набрать то, что показано, — не правка
        if (offline) b.Main.NotifyInBackground = false;
        from.Rename(name);
        await from.Sync();
        await Quiet(a, b, c);
        Assert.All(new[] { a, b, c }, d => Assert.Equal(name, d.Shown));
        Assert.Equal(MainName.Words.Contains(name), a.InCloud(Typed) != null);
    }

    [Fact]
    public async Task После_набранного_слова_по_умолчанию_другое_имя_и_снова_слово()
    {
        var (a, b) = (New("a", "ru"), New("b", "en"));
        await Rounds(a, b);
        foreach (var name in new[] { "Main", "Дом", "Основной", "Main", "Работа" })
        {
            (name == "Дом" ? b : a).Rename(name);
            await Quiet(a, b);
            Assert.Equal((name, name), (a.Shown, b.Shown));
        }
    }

    [Theory, InlineData("Дом", "Работа"), InlineData("Main", "Дом"), InlineData("Дом", "Main")]
    public async Task Переименовали_на_двух_без_связи_побеждает_позднее(string first, string second)
    {
        var (a, b) = (New("a", "ru"), New("b", "ru"));
        await Rounds(a, b);
        var saved = _cloud.Files.ToDictionary();
        a.Rename(first);
        await a.Sync(); // время правки — проход, который её нашёл
        var sent = _cloud.Files.Where(f => f.Key.Contains("/a/")).ToList();
        foreach (var f in sent) _cloud.Files[f.Key] = saved[f.Key]; // второе устройство правки ещё не видит
        b.Rename(second);
        await b.Sync();
        foreach (var f in sent) _cloud.Files[f.Key] = f.Value;
        await Quiet(b, a);
        Assert.Equal((second, second), (a.Shown, b.Shown));
    }

    /// <summary>Одно устройство без связи переименовало, другое переключило уведомления: остаётся и то и другое, кто бы ни вышел на связь первым.</summary>
    [Theory, InlineData("default", true), InlineData("default", false), InlineData("p1", true), InlineData("p1", false)]
    public async Task Переименование_и_уведомления_без_связи(string id, bool renamedFirst)
    {
        var (a, b) = (New("a", "ru"), New("b", "en"));
        a.Items.Add(new ProfileInfo { Id = "p1", Name = "Работа", CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        await Quiet(a, b);
        MainName.Rename(a.Items.Single(p => p.Id == id), "Дом");
        var other = b.Items.Single(p => p.Id == id);
        other.NotifyInBackground = !other.NotifyInBackground;
        var expected = other.NotifyInBackground;
        if (renamedFirst) { await a.Sync(); await b.Sync(); } else { await b.Sync(); await a.Sync(); }
        await Quiet(a, b);
        Assert.All(new[] { a, b }, d => Assert.Equal(("Дом", expected), (d.Items.Single(p => p.Id == id).StoredName, d.Items.Single(p => p.Id == id).NotifyInBackground)));
    }

    /// <summary>Слово, которое уже набирали раньше, набрали снова, а на другом устройстве без связи — другое: отметка и имя достаются одному.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task Разные_слова_по_умолчанию_без_связи(bool restart)
    {
        var (a, b) = (New("a", "ru"), New("b", "en"));
        a.Rename("Main");
        await Rounds(a, b);
        a.Rename("Дом");
        await Quiet(a, b);
        var saved = _cloud.Files.ToDictionary();
        b.Rename("Основной");
        await b.Sync();
        var sent = _cloud.Files.Where(f => f.Key.Contains("/b/")).ToList();
        foreach (var f in sent) _cloud.Files[f.Key] = saved[f.Key];
        a.Rename("Main"); // отметка Main здесь уже есть
        if (restart) a.Restart();
        await a.Sync();
        foreach (var f in sent) _cloud.Files[f.Key] = f.Value;
        await Quiet(a, b);
        Assert.Equal(("Main", "Main"), (a.Shown, b.Shown));
    }

    /// <summary>Имя набрали до подключения, а в облаке основной профиль никто не называл — или наоборот.</summary>
    [Theory]
    [InlineData("Дом", null, "Дом")]
    [InlineData(null, "Дом", "Дом")]
    [InlineData("Работа", "Дом", "Работа")]
    [InlineData("Main", null, "Main")]
    [InlineData(null, "Main", "Main")]
    [InlineData("Main", "Дом", "Main")]
    public async Task Подключение_набранное_побеждает_нетронутое(string? inCloud, string? joining, string expected)
    {
        foreach (var (one, two) in new[] { ("a", "b"), ("b", "a") })
        {
            _cloud.Files.Clear();
            var (a, b) = (New(one, "ru"), New(two, "ru"));
            a.Main.NotifyInBackground = true;
            if (inCloud != null) a.Rename(inCloud);
            if (joining != null) b.Rename(joining);
            await a.Sync();
            await b.Sync();
            await Quiet(a, b);
            Assert.Equal((expected, expected), (a.Shown, b.Shown));
            Assert.Equal((true, true), (a.Main.NotifyInBackground, b.Main.NotifyInBackground)); // остальное — из облака
        }
    }

    /// <summary>Два устройства подключили к пустому облаку, не видя друг друга: нетронутое имя второго не переименовывает первое.</summary>
    [Fact]
    public async Task Одновременное_первое_подключение()
    {
        var (a, b) = (New("a", "ru", "Дом"), New("b", "en"));
        await a.Sync();
        var sent = _cloud.Files.ToDictionary();
        _cloud.Files.Clear();
        await b.Sync(); // позже, чем первое
        foreach (var f in sent) _cloud.Files[f.Key] = f.Value;
        await Quiet(a, b);
        Assert.Equal(("Дом", "Дом"), (a.Shown, b.Shown));
    }

    [Fact]
    public async Task Старое_устройство_передаёт_отметку_дальше_и_видит_обычное_имя()
    {
        var (a, old) = (New("a", "ru"), New("b", "ru", old: true));
        await Rounds(old, a);
        a.Rename("Main");
        await a.Sync();
        var made = a.InCloud(Typed)!;
        await Rounds(old);
        Assert.Equal("Main", old.Shown);
        old.Main.NotifyInBackground = true; // старое меняет сам профиль
        await old.Sync();
        old.Restart();
        await old.Sync();
        var passed = old.InCloud(Typed)!;
        Assert.Equal((made.V, made.S, made.D, false), (passed.V, passed.S, passed.D, passed.X));
        // Новое видит только папку старого.
        foreach (var f in _cloud.Files.Keys.Where(k => k.Contains("/a/")).ToList()) _cloud.Files.Remove(f);
        var c = New("c", "ru");
        await c.Sync();
        Assert.Equal(("Main", true), (c.Shown, c.Main.NotifyInBackground));
        // Имя, набранное на старом, доходит до новых.
        old.Rename("Дом");
        await Quiet(old, a, c);
        Assert.All(new[] { a, old, c }, d => Assert.Equal("Дом", d.Shown));
    }

    [Fact]
    public async Task Обновились_после_того_как_отметка_пришла()
    {
        var (a, old) = (New("a", "ru"), New("b", "ru", old: true));
        await Rounds(a, old);
        a.Rename("Main");
        await Rounds(a, old);
        var b = new Device(_cloud, "b", "ru") { Items = old.Items, StateDir = old.StateDir };
        await Quiet(b, a);
        Assert.Equal(("Main", "Main"), (a.Shown, b.Shown));
    }

    /// <summary>Прежнюю версию запустили на данных новой: настройки она переписала без отметки. Запись не удаляется, отметка возвращается.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public async Task Прежняя_версия_на_тех_же_данных(bool synced)
    {
        var (a, b) = (New("a", "ru"), New("b", "ru"));
        await Rounds(a, b);
        a.Rename("Main");
        await Rounds(a, b);
        a.Main.TypedName = null;
        Assert.Null(JsonNode.Parse(File.ReadAllText(a.StateFile))!["items"]![Typed]!["own"]); // его 2.0.151–2.0.181 понимают и для незнакомой записи
        if (synced)
        {
            var old = new Device(_cloud, "a", "ru", old: true) { Items = a.Items, StateDir = a.StateDir };
            await old.Sync();
            Assert.False(old.InCloud(Typed)!.X);
        }
        await b.Sync();
        Assert.Equal("Main", b.Shown);
        a.Restart();
        await Quiet(a, b);
        Assert.Equal(("Main", "Main"), (a.Shown, b.Shown));
    }

    [Fact]
    public async Task Состояние_потеряно_имя_берётся_из_облака()
    {
        var (a, b) = (New("a", "ru"), New("b", "ru"));
        a.Rename("Main");
        await Rounds(a, b);
        a.Main.StoredName = "Основной"; // настройки испорчены и созданы заново
        a.Main.TypedName = null;
        foreach (var f in Directory.GetFiles(a.StateDir)) File.Delete(f);
        a.Restart();
        await Quiet(a, b);
        Assert.Equal(("Main", "Main"), (a.Shown, b.Shown));
    }

    [Fact]
    public void Неверная_запись_ничего_не_меняет()
    {
        var p = new ProfileInfo { Id = "default", Name = "Main", IsDefault = true, TypedName = "Main" };
        foreach (var bad in new[] { "5", "{}", "null", "[]" })
        {
            var done = new HashSet<string>();
            Assert.False(MainName.Apply([p], new Dictionary<string, string?> { [Typed] = bad }, done));
            Assert.Equal(("Main", 1), (p.TypedName, done.Count));
        }
        var other = new HashSet<string>();
        Assert.False(MainName.Apply([p], new Dictionary<string, string?> { ["pname/p1"] = "\"x\"" }, other)); // неизвестная запись ждёт как есть
        Assert.Empty(other);
    }
}
