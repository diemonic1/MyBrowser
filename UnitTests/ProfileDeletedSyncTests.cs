using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser.UnitTests;

/// <summary>
/// Профиль удалили на другом устройстве: до ответа пользователя здесь остаётся всё, что ему принадлежит, «Оставить» возвращает всё,
/// а файлы профиля с паролем ни при каком порядке событий не уходят без его ключа.
/// </summary>
public class ProfileDeletedSyncTests(VaultTests.Keys keys) : IClassFixture<VaultTests.Keys>
{
    private const string Red = "#FF0000";
    private static readonly byte[] Key = new byte[32];
    private static readonly string[] Records = ["profile/p1", "pcrypto/p1", "pcolor/p1", "avatar/p1"];

    private sealed class Device : ISyncHost
    {
        private readonly MemoryStore _cloud;
        private readonly string _id;
        private readonly byte[] _private;
        public readonly List<ProfileInfo> Items = [new() { Id = "default", Name = "Основной", IsDefault = true }];
        private readonly SyncProfile _data = new() { Files = new FolderFiles(TestData.NewFolder()), Bar = [BookmarkNode.Link("x", "https://x.ru/")] };
        private readonly string _avatars = TestData.NewFolder();
        public SyncEngine Engine;

        public Device(MemoryStore cloud, string id, byte[] privateKey)
        {
            (_cloud, _id, _private) = (cloud, id, privateKey);
            Engine = new SyncEngine(this, cloud, Key, "f", id, id);
        }

        public void Restart() => Engine = new SyncEngine(this, _cloud, Key, "f", _id, _id);
        public ProfileInfo? P1 => Items.FirstOrDefault(p => p.Id == "p1");
        private string AvatarPath => Path.Combine(_avatars, "p1.png");
        public string? Avatar
        {
            get => File.Exists(AvatarPath) ? File.ReadAllText(AvatarPath) : null;
            set { if (value == null) File.Delete(AvatarPath); else File.WriteAllText(AvatarPath, value); }
        }
        public void Delete() { Items.RemoveAll(p => p.Id == "p1"); Avatar = null; }
        public bool Asks => Engine.DeletedElsewhere("profile/").Contains("profile/p1");

        public async Task Sync()
        {
            await Task.Delay(3);
            await Engine.RunAsync(force: true);
        }

        /// <summary>Первый байт файла профиля в облаке: 1 — закрыт его ключом, 0 — нет; null — файла нет.</summary>
        public int? Seal => _cloud.Files.TryGetValue($"f/devices/{_id}/p-p1", out var d) ? SyncCrypto.Open(Key, $"f/devices/{_id}/p-p1", d)[0] : null;
        public SyncItem? InCloud(string key) =>
            JsonSerializer.Deserialize<SyncDocument>(SyncCrypto.Open(Key, $"f/devices/{_id}/c", _cloud.Files[$"f/devices/{_id}/c"]).AsSpan(1), SyncProfile.Json)!.Items.GetValueOrDefault(key);

        public string StateDir { get; } = TestData.NewFolder();
        public Task<T> Ui<T>(Func<T> f) => Task.FromResult(f());
        public Task<Dictionary<string, string>> CaptureCommonAsync(SyncState state, Dictionary<string, Func<byte[]?>> blobs)
        {
            var map = Items.ToDictionary(p => "profile/" + p.Id, p => SyncProfile.Text(new { n = p.Name }));
            foreach (var p in Items.Where(p => p.Crypto != null)) map["pcrypto/" + p.Id] = SyncProfile.Text(p.Crypto!);
            ProfileColor.Capture(Items, map);
            if (P1 != null && Avatar is { } avatar)
            {
                var png = Encoding.UTF8.GetBytes(avatar);
                map["avatar/p1"] = SyncProfile.Text("b:" + SyncCrypto.Hash(png));
                blobs[SyncCrypto.Hash(png)] = () => png;
            }
            return Task.FromResult(map);
        }

        /// <summary>Как SyncHost.ApplyCommonAsync.</summary>
        public async Task<ICollection<string>> ApplyCommonAsync(IReadOnlyDictionary<string, string?> changes, Func<string, Task<byte[]?>> blob)
        {
            var done = new HashSet<string>();
            foreach (var (k, v) in changes.Where(c => c.Key.StartsWith("profile/")))
            {
                done.Add(k);
                if (v == null) continue;
                if (P1 == null) Items.Add(new ProfileInfo { Id = k[8..], Crypto = changes.GetValueOrDefault("pcrypto/" + k[8..]) is { } c ? JsonSerializer.Deserialize<ProfileCrypto>(c, SyncProfile.Json) : null });
                Items.First(p => p.Id == k[8..]).StoredName = JsonNode.Parse(v)!["n"]!.ToString();
            }
            foreach (var k in changes.Keys.Where(k => k.StartsWith("pcrypto/"))) done.Add(k);
            foreach (var (k, v) in changes.Where(c => c.Key.StartsWith("avatar/")))
                if (P1 == null || await ProfileRecords.ApplyAvatarAsync(AvatarPath, v, Engine.IsProfileDeleted("p1"), blob)) done.Add(k);
            ProfileColor.Apply(Items, changes, done, Engine.IsProfileDeleted);
            return done;
        }
        public List<ProfileInfo> Profiles() => Items;
        public SyncProfile? OpenProfile(ProfileInfo p) => p.IsDefault ? null : _data;
        public void CommitProfile(ProfileInfo p, SyncProfile data, bool history) { }
        public void FilesChanged(ProfileInfo p, IReadOnlyList<string> paths) { }
        public Task FlushAsync() => Task.CompletedTask;
        public byte[]? PrivateKey(string profileId) => P1?.Crypto == null ? null : (byte[])_private.Clone();
        public List<TabState>? Tabs(ProfileInfo p) => null;
        public void CloseTabs(ProfileInfo p, IReadOnlyList<TabRequest> tabs) { }
        public Task<bool?> ConfirmMassDeleteAsync(ProfileInfo p, int count) => Task.FromResult<bool?>(null);
        public Task<Dictionary<string, byte[]>?> ExtensionDataAsync(ProfileInfo p) => Task.FromResult<Dictionary<string, byte[]>?>(null);
    }

    private readonly MemoryStore _cloud = new();
    private Device New(string id) => new(_cloud, id, keys.Private);

    /// <summary>Профиль с паролем, цветом и аватаркой есть на обоих устройствах.</summary>
    private async Task<(Device A, Device B)> Pair()
    {
        var (a, b) = (New("a"), New("b"));
        a.Items.Add(new ProfileInfo { Id = "p1", Name = "Работа", Crypto = keys.Crypto, Color = Red });
        a.Avatar = "лицо";
        foreach (var d in new[] { a, b, a, b }) await d.Sync();
        AssertWhole(b, "Работа");
        Assert.Equal((1, 1), (a.Seal, b.Seal));
        return (a, b);
    }

    private void AssertWhole(Device d, string name) =>
        Assert.Equal((name, keys.Crypto.PublicKey, Red, "лицо"), (d.P1?.Name, d.P1?.Crypto?.PublicKey, d.P1?.Color, d.Avatar));

    [Fact]
    public async Task До_ответа_всё_на_месте_и_без_ключа_ничего_не_уходит()
    {
        var (a, b) = await Pair();
        a.Delete();
        await a.Sync();
        foreach (var k in Records) Assert.True(a.InCloud(k)!.X, k);
        await b.Sync();
        b.Restart();
        await b.Sync();
        await b.Sync();
        Assert.True(b.Asks);
        AssertWhole(b, "Работа");
        Assert.NotEqual(0, b.Seal);
        Assert.Contains("удалён на другом устройстве", b.Engine.Skipped["p1"]);
        Assert.Empty(b.Engine.LostKeys()); // об этом спросит вопрос о самом профиле
    }

    [Fact]
    public async Task Оставить_возвращает_все_записи_на_все_устройства()
    {
        var (a, b) = await Pair();
        a.Delete();
        await a.Sync();
        await b.Sync();
        b.Restart();
        await b.Sync();
        b.Engine.RestoreProfile("p1");
        await b.Sync();
        foreach (var k in Records) Assert.False(b.InCloud(k)!.X, k);
        Assert.Equal(1, b.Seal);
        Assert.False(b.Engine.Skipped.ContainsKey("p1"));
        var c = New("c");
        await a.Sync();
        await c.Sync();
        foreach (var d in new[] { a, b, c }) AssertWhole(d, "Работа");
        Assert.False(b.Asks);
    }

    [Fact]
    public async Task Удалить_здесь_тоже_уносит_всё()
    {
        var (a, b) = await Pair();
        a.Delete();
        await a.Sync();
        await b.Sync();
        b.Delete();
        foreach (var d in new[] { b, a, b }) await d.Sync();
        Assert.Equal((null, null, null, null), (a.P1, b.P1, a.Avatar, b.Avatar));
        foreach (var k in Records) Assert.True(b.InCloud(k)!.X, k);
    }

    [Fact]
    public async Task Переименован_до_ответа_возвращается_целиком()
    {
        var (a, b) = await Pair();
        a.Delete();
        await a.Sync();
        await b.Sync();
        b.P1!.StoredName = "Другое";
        await b.Sync();
        Assert.Equal((false, 1), (b.Asks, b.Seal));
        await a.Sync();
        AssertWhole(a, "Другое");
        AssertWhole(b, "Другое");
    }

    [Fact]
    public async Task Переименован_позже_удаления_но_до_его_прихода_возвращается_целиком()
    {
        var (a, b) = await Pair();
        a.Delete();
        await a.Sync();
        b.P1!.StoredName = "Другое"; // об удалении здесь ещё не знают
        await b.Sync();
        Assert.Equal((false, 1), (b.Asks, b.Seal));
        await a.Sync();
        AssertWhole(a, "Другое");
        AssertWhole(b, "Другое");
    }

    [Fact]
    public async Task Пароль_сняли_там_здесь_без_ключа_не_уходит_пока_не_решат()
    {
        var (a, b) = await Pair();
        a.P1!.Crypto = null;
        await a.Sync();
        Assert.Equal(0, a.Seal); // сняли сознательно
        await b.Sync();
        await b.Sync();
        Assert.Equal(["p1"], b.Engine.LostKeys());
        Assert.Contains("только на этом устройстве", b.Engine.Skipped["p1"]);
        Assert.NotEqual(0, b.Seal);
        Assert.False(b.InCloud("profile/p1")!.X);

        b.P1!.Crypto = null; // сняли и здесь
        await b.Sync();
        Assert.Empty(b.Engine.LostKeys());
        Assert.False(b.Engine.Skipped.ContainsKey("p1"));
        Assert.Equal(0, b.Seal);
    }

    [Fact]
    public async Task Закрытому_профилю_задали_пароль_открытых_файлов_в_облаке_не_остаётся()
    {
        var a = New("a");
        a.Items.Add(new ProfileInfo { Id = "p1", Name = "Работа" });
        await a.Sync();
        await a.Sync();
        Assert.Equal(0, a.Seal);
        a.P1!.Crypto = keys.Crypto;
        await a.Sync();
        Assert.Equal(1, a.Seal);
    }

    [Fact]
    public async Task Вернувшийся_раньше_без_ключей_получает_их_обратно()
    {
        var (a, b) = await Pair();
        a.P1!.Crypto = null; // то же состояние записей, что после «Оставить» в версиях до 2.0.153
        await a.Sync();
        await b.Sync();
        b.Restart();
        await b.Sync();
        b.Engine.RestoreProfile("p1"); // «Вернуть пароль»
        await b.Sync();
        Assert.Equal((false, 1), (b.InCloud("pcrypto/p1")!.X, b.Seal));
        Assert.Empty(b.Engine.LostKeys());
        await a.Sync();
        Assert.Contains("задали пароль на другом устройстве", a.Engine.Skipped["p1"]);
    }

    [Fact]
    public async Task Аватарку_живого_профиля_убирают_везде()
    {
        var (a, b) = await Pair();
        a.Avatar = null;
        await a.Sync();
        await b.Sync();
        Assert.Null(b.Avatar);
    }
}
