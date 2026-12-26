namespace MyBrowser.UnitTests;

/// <summary>Цвет профиля: расчёт по id (общие с Android примеры — SyncVectorsTests) и обмен между устройствами.</summary>
public class ProfileColorTests
{
    private const string Red = "#FF0000", Blue = "#0000FF", Record = "pcolor/p1";
    private static readonly byte[] Key = new byte[32];

    /// <summary>Устройство: только список профилей. Старое не знает записей pcolor и поля Color — как версии до 2.0.151 и Android без этапа 5.</summary>
    private sealed class Device(IObjectStore cloud, string id, bool old = false) : ISyncHost
    {
        public List<ProfileInfo> Items = [new() { Id = "default", Name = "Основной", IsDefault = true }, new() { Id = "p1", Name = "Работа" }];
        /// <summary>Настройки записала версия, знающая цвета (AppConfig.KnowsProfileColors).</summary>
        public bool Knows = true;
        public SyncEngine Engine = new(null!, cloud, Key, "f", id, id);
        public ProfileInfo? P1 => Items.FirstOrDefault(p => p.Id == "p1");
        public string? Color { get => P1?.Color; set => P1!.Color = value; }
        public string StateDir { get; } = TestData.NewFolder();
        public string StateFile => Path.Combine(StateDir, "common.json");

        public Device Start()
        {
            Engine = new SyncEngine(this, cloud, Key, "f", id, "Устройство " + id);
            return this;
        }

        public async Task Sync()
        {
            await Task.Delay(3); // у следующей правки — более позднее время
            await Engine.RunAsync(force: true);
        }

        /// <summary>Что это устройство держит в облаке.</summary>
        public SyncItem? InCloud(string key = Record) =>
            JsonSerializer.Deserialize<SyncDocument>(SyncCrypto.Open(Key, $"f/devices/{id}/c", ((MemoryStore)cloud).Files[$"f/devices/{id}/c"]).AsSpan(1), SyncProfile.Json)!.Items.GetValueOrDefault(key);

        public Task<T> Ui<T>(Func<T> f) => Task.FromResult(f());
        public Task<Dictionary<string, string>> CaptureCommonAsync(SyncState state, Dictionary<string, Func<byte[]?>> blobs)
        {
            var map = Items.ToDictionary(p => "profile/" + p.Id, p => SyncProfile.Text(new { n = p.Name }));
            if (old) return Task.FromResult(map);
            if (!Knows) ProfileColor.Restore(Items, state);
            Knows = true;
            ProfileColor.Capture(Items, map);
            return Task.FromResult(map);
        }
        public Task<ICollection<string>> ApplyCommonAsync(IReadOnlyDictionary<string, string?> changes, Func<string, Task<byte[]?>> blob)
        {
            var done = new HashSet<string>();
            foreach (var (k, v) in changes.Where(c => c.Key.StartsWith("profile/")))
            {
                done.Add(k);
                if (v == null) continue; // удалённый на другом устройстве остаётся до ответа пользователя
                if (Items.All(p => p.Id != k[8..])) Items.Add(new ProfileInfo { Id = k[8..] });
                Items.First(p => p.Id == k[8..]).Name = JsonNode.Parse(v)!["n"]!.ToString();
            }
            if (!old) ProfileColor.Apply(Items, changes, done, p => Engine.CommonValue("profile/" + p) == null);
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

    private readonly MemoryStore _cloud = new();
    private Device New(string id, bool old = false) => new Device(_cloud, id, old).Start();

    [Fact]
    public void Набор_цветов_разный_и_не_похож_на_инкогнито()
    {
        Assert.Equal(12, ProfileColor.Palette.Distinct().Count());
        Assert.All(ProfileColor.Palette, c => Assert.Equal(c, ProfileColor.Normal(c)));
        Assert.All(ProfileColor.Palette, c => Assert.False(ProfileColor.NeedsDarkLetter(c)));
        // Каждый виден и на белом, и на тёмном фоне рамки (контраст не ниже 2,5).
        Assert.All(ProfileColor.Palette, c => Assert.True(Contrast(c, "#FFFFFF") >= 2.5 && Contrast(c, "#202024") >= 2.5, c));
        Assert.All(ProfileColor.Palette, c => Assert.True(Math.Abs(Hue(c) - Hue("#A93DE8")) > 45, c));
        Assert.True(ProfileColor.NeedsDarkLetter("#FFFF00"));
    }

    private static double[] Rgb(string c) => [.. Convert.FromHexString(c[1..]).Select(b => b / 255d)];
    private static double Contrast(string a, string b)
    {
        double L(string c)
        {
            var v = Rgb(c).Select(x => x <= 0.04045 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4)).ToArray();
            return 0.2126 * v[0] + 0.7152 * v[1] + 0.0722 * v[2] + 0.05;
        }
        return Math.Max(L(a), L(b)) / Math.Min(L(a), L(b));
    }
    private static double Hue(string c)
    {
        var v = Rgb(c);
        var (max, d) = (v.Max(), v.Max() - v.Min());
        return 60 * (max == v[0] ? ((v[1] - v[2]) / d + 6) % 6 : max == v[1] ? (v[2] - v[0]) / d + 2 : (v[0] - v[1]) / d + 4);
    }

    [Fact]
    public void Цвет_по_умолчанию_не_сохраняется()
    {
        var p = new ProfileInfo { Id = "p1" };
        Assert.Equal(ProfileColor.Default("p1"), ProfileColor.Of(p));
        Assert.DoesNotContain("Color", JsonSerializer.Serialize(p, ProfileStore.Json));
        p.Color = Red;
        Assert.Equal(Red, ProfileColor.Of(JsonSerializer.Deserialize<ProfileInfo>(JsonSerializer.Serialize(p, ProfileStore.Json), ProfileStore.Json)!));
        p.Color = "красный";
        Assert.Equal(ProfileColor.Default("p1"), ProfileColor.Of(p));
    }

    [Fact]
    public async Task Пока_цвет_не_выбран_записи_нет()
    {
        var (a, b) = (New("a"), New("b"));
        foreach (var d in new[] { a, b, a, b }) await d.Sync();
        Assert.All(new[] { a, b }, d => Assert.Null(d.InCloud()));
        Assert.DoesNotContain("pcolor", File.ReadAllText(a.StateFile));
    }

    [Fact]
    public async Task Цвет_доезжает_меняется_и_сбрасывается()
    {
        var (a, b) = (New("a"), New("b"));
        a.Color = Red;
        await a.Sync();
        await b.Sync();
        Assert.Equal(Red, b.Color);
        b.Color = Blue;
        await b.Sync();
        await a.Sync();
        Assert.Equal(Blue, a.Color);
        a.Color = null; // «Вернуть цвет по умолчанию»
        await a.Sync();
        await b.Sync();
        Assert.Null(b.Color);
        Assert.True(b.InCloud()!.X);
        b.Color = Red; // и снова выбрать после сброса
        await b.Sync();
        await a.Sync();
        Assert.Equal(Red, a.Color);
    }

    [Fact]
    public async Task Повторный_проход_и_перезапуск_ничего_не_отправляют()
    {
        var (a, b) = (New("a"), New("b"));
        a.Color = Red;
        foreach (var d in new[] { a, b, a, b }) await d.Sync();
        var before = _cloud.Files.ToDictionary(f => f.Key, f => f.Value);
        foreach (var d in new[] { a, b, a.Start(), b.Start(), a, b }) await d.Sync();
        Assert.All(_cloud.Files, f => Assert.Same(before[f.Key], f.Value));
        Assert.Equal((Red, Red), (a.Color, b.Color));
    }

    [Fact]
    public async Task Новый_профиль_приходит_сразу_со_своим_цветом()
    {
        var (a, b) = (New("a"), New("b"));
        a.Items.Add(new ProfileInfo { Id = "p2", Name = "Второй", Color = Red });
        a.Items.Add(new ProfileInfo { Id = "p3", Name = "Третий" });
        await a.Sync();
        await b.Sync();
        Assert.Equal(Red, b.Items.Single(p => p.Id == "p2").Color);
        Assert.Null(b.Items.Single(p => p.Id == "p3").Color);
    }

    [Fact]
    public async Task Старое_устройство_между_двумя_новыми_цвет_не_теряет()
    {
        var (a, old, c) = (New("a"), New("old", old: true), New("c"));
        await old.Sync(); // было в облаке раньше всех
        a.Color = Red;
        await a.Sync();
        var made = a.InCloud()!;
        for (var i = 0; i < 2; i++) await old.Sync();
        old.P1!.Name = "Переименован"; // старое меняет сам профиль
        await old.Sync();
        await old.Start().Sync();
        var passed = old.InCloud()!;
        Assert.Equal((made.V, made.S, made.D, false), (passed.V, passed.S, passed.D, passed.X));

        // Новое устройство видит только папку старого.
        foreach (var f in _cloud.Files.Keys.Where(k => k.StartsWith("f/devices/a/")).ToList()) _cloud.Files.Remove(f, out _);
        await c.Sync();
        Assert.Equal((Red, "Переименован"), (c.Color, c.P1!.Name));

        // Сброс тоже проходит через старое.
        c.Color = null;
        await c.Sync();
        await old.Sync();
        Assert.True(old.InCloud()!.X);
        await a.Sync();
        Assert.Null(a.Color);
    }

    [Fact]
    public async Task Прежняя_версия_обновилась_и_взяла_ждавший_цвет()
    {
        var (a, b) = (New("a"), New("b", old: true));
        a.Color = Red;
        await a.Sync();
        await b.Sync();
        var updated = new Device(_cloud, "b") { Knows = false };
        File.Copy(b.StateFile, updated.StateFile);
        await updated.Start().Sync();
        Assert.Equal(Red, updated.Color);
        await a.Sync();
        Assert.Equal(Red, a.Color);
    }

    /// <summary>Прежнюю версию запустили на данных новой: настройки она переписала без цвета, а в состоянии синхронизации отбросила незнакомое поле.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public async Task Прежняя_версия_на_тех_же_данных_цвет_не_удаляет(bool synced)
    {
        var (a, b) = (New("a"), New("b"));
        a.Color = Red;
        await a.Sync();
        await b.Sync();

        if (synced)
        {
            var old = new Device(_cloud, "a", old: true);
            var state = JsonNode.Parse(File.ReadAllText(a.StateFile))!;
            Assert.True(state["items"]![Record]!.AsObject().Remove("own"));
            File.WriteAllText(old.StateFile, state.ToJsonString());
            await old.Start().Sync();
            Assert.False(old.InCloud()!.X);
            File.Copy(old.StateFile, a.StateFile, overwrite: true);
        }
        await b.Sync();
        Assert.Equal(Red, b.Color);

        (a.Color, a.Knows) = (null, false);
        await a.Start().Sync();
        await b.Sync();
        Assert.Equal((Red, Red), (a.Color, b.Color));
    }

    [Fact]
    public async Task Правка_перед_самым_выходом_уходит_после_перезапуска()
    {
        var (a, b) = (New("a"), New("b"));
        a.Color = Red;
        await a.Sync();
        await b.Sync();
        a.Color = null;
        await a.Start().Sync();
        await b.Sync();
        Assert.Equal((null, null), (a.Color, b.Color));
    }

    [Fact]
    public async Task Удалённый_профиль_уносит_цвет_а_оставленный_возвращается_с_ним()
    {
        var (a, b) = (New("a"), New("b"));
        a.Color = Red;
        await a.Sync();
        await b.Sync();
        a.Items.RemoveAll(p => p.Id == "p1");
        await a.Sync();
        Assert.True(a.InCloud()!.X);
        await b.Sync();
        await b.Start().Sync(); // пользователь ещё не ответил
        Assert.Equal(["profile/p1"], b.Engine.DeletedElsewhere("profile/"));
        Assert.Equal(Red, b.Color);

        foreach (var k in new[] { "profile/p1", Record }) b.Engine.Restore(k); // «Оставить»
        await b.Sync();
        await a.Sync();
        Assert.Equal((Red, Red), (a.Color, b.Color));

        a.Items.RemoveAll(p => p.Id == "p1");
        await a.Sync();
        await b.Sync();
        b.Items.RemoveAll(p => p.Id == "p1"); // «Удалить»
        await b.Sync();
        await a.Sync();
        Assert.Null(a.P1);
        Assert.True(b.InCloud()!.X);
    }

    [Fact]
    public void Чужое_и_неверное_пропускается()
    {
        var p = new ProfileInfo { Id = "p1", Color = Red };
        var done = new HashSet<string>();
        List<ProfileInfo> Apply(string key, string? value) => ProfileColor.Apply([p], new Dictionary<string, string?> { [key] = value }, done, _ => false);
        foreach (var bad in new[] { "\"red\"", "\"#12345\"", "\"#1234567\"", "\"#GG0000\"", "5", "{}", "null", "\"\"" })
        {
            done.Clear();
            Assert.Empty(Apply(Record, bad));
            Assert.Equal((Red, 1), (p.Color, done.Count));
        }
        done.Clear();
        Assert.Empty(Apply("pcolor/../p1", "\"#00FF00\""));
        Assert.Single(done); // такого профиля не будет никогда
        done.Clear();
        Assert.Empty(Apply("pcolor/p9", "\"#00FF00\""));
        Assert.Empty(done); // профиль ещё может прийти
        Assert.Same(p, Apply(Record, "\"#00ff00\"").Single());
        Assert.Equal("#00FF00", p.Color);
    }
}
