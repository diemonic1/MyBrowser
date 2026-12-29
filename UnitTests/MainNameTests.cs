using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser.UnitTests;

/// <summary>The main profile's name: an untouched one is shown in the device's language and renames no one, a typed one wins (docs/SYNC.md, 5.1).</summary>
public class MainNameTests
{
    private const string Profile = "profile/default", Typed = "pname/default";
    private static readonly byte[] Key = new byte[32];

    /// <summary>A device: only the profile list. An old one does not know pname and shows the stored name — like versions before 2.0.181 and Android before 1.0.139.</summary>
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
        /// <summary>What the user of this device sees.</summary>
        public string Shown => _old ? Main.StoredName : In(_language, () => Main.Name);
        public void Rename(string name)
        {
            if (_old) Main.StoredName = name;
            else In(_language, () => { MainName.Rename(Main, name); return 0; });
        }
        public void Restart() => Engine = new SyncEngine(this, _cloud, Key, "f", _id, _id);
        public async Task Sync()
        {
            await Task.Delay(3); // the next edit gets a later time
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

    /// <summary>All have converged: from now on no one writes anything, neither at once nor after a restart.</summary>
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
    public void Words_are_the_same_as_in_translations_and_as_stored()
    {
        foreach (var language in new[] { "ru", "en" })
            Assert.Contains(In(language, () => L.T("profiles.default_name")), MainName.Words);
        Assert.Equal(("Основной", "Main", "Main"), (MainName.First("Основной"), MainName.First("Main"), MainName.First("Ana"))); // a third language
    }

    [Fact]
    public void Settings_of_the_previous_version_are_read_and_it_reads_the_new_ones()
    {
        const string old = """{"Id":"default","Name":"Основной","IsDefault":true,"NotifyInBackground":true,"CreatedUtc":"2026-01-01T00:00:00Z","Crypto":null}""";
        var p = JsonSerializer.Deserialize<ProfileInfo>(old, ProfileStore.Json)!;
        Assert.Equal(("Основной", "Основной", "Main"), (p.StoredName, p.Name, In("en", () => p.Name)));
        // Neither showing nor the language changes anything in the settings: the file is the same to the character.
        var text = In("en", () => { _ = p.Name; return JsonSerializer.Serialize(p, ProfileStore.Json); });
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(old), JsonNode.Parse(text)), text);
        MainName.Rename(p, "Main");
        var node = JsonNode.Parse(JsonSerializer.Serialize(p, ProfileStore.Json))!;
        Assert.Equal(("Main", "Main"), (node["Name"]!.ToString(), node["TypedName"]!.ToString()));
        Assert.Equal("Main", JsonSerializer.Deserialize<ProfileInfo>(node.ToJsonString(), ProfileStore.Json)!.Name);
    }

    [Fact]
    public void Other_profiles_are_shown_as_named()
    {
        var p = new ProfileInfo { Id = "p1", Name = "Main" };
        Assert.Equal("Main", p.Name);
        MainName.Rename(p, "Основной");
        Assert.Equal(("Основной", (string?)null), (In("en", () => p.Name), p.TypedName));
    }

    [Fact]
    public void Typing_what_is_shown_is_not_an_edit()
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

    /// <summary>A fresh device connects to the cloud: everyone has the name in their own language, the cloud holds the first one's word, even if the new id is greater.</summary>
    [Theory, MemberData(nameof(Pairs))]
    public async Task Untouched_name_is_in_each_ones_own_language(string one, string two, bool oldOne, bool oldTwo, bool swap)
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

    /// <summary>Both are already synced by previous versions and update in any order, also offline: nothing changes and nothing is sent.</summary>
    [Theory, InlineData("Основной", false), InlineData("Основной", true), InlineData("Main", false), InlineData("Home", false), InlineData("Home", true)]
    public async Task Update_changes_nothing(string name, bool reverse)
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

    [Theory, InlineData("Home", false), InlineData("Main", false), InlineData("Основной", false), InlineData("Home", true)]
    public async Task Typed_name_reaches_everyone(string name, bool offline)
    {
        var (a, b, c) = (New("a", "ru"), New("b", "en"), New("c", "en"));
        await Rounds(a, b, c);
        var from = name == "Основной" ? b : a; // typing what is shown is not an edit
        if (offline) b.Main.NotifyInBackground = false;
        from.Rename(name);
        await from.Sync();
        await Quiet(a, b, c);
        Assert.All(new[] { a, b, c }, d => Assert.Equal(name, d.Shown));
        Assert.Equal(MainName.Words.Contains(name), a.InCloud(Typed) != null);
    }

    [Fact]
    public async Task After_a_typed_default_word_another_name_and_the_word_again()
    {
        var (a, b) = (New("a", "ru"), New("b", "en"));
        await Rounds(a, b);
        foreach (var name in new[] { "Main", "Home", "Основной", "Main", "Work" })
        {
            (name == "Home" ? b : a).Rename(name);
            await Quiet(a, b);
            Assert.Equal((name, name), (a.Shown, b.Shown));
        }
    }

    [Theory, InlineData("Home", "Work"), InlineData("Main", "Home"), InlineData("Home", "Main")]
    public async Task Renamed_on_two_offline_the_later_one_wins(string first, string second)
    {
        var (a, b) = (New("a", "ru"), New("b", "ru"));
        await Rounds(a, b);
        var saved = _cloud.Files.ToDictionary();
        a.Rename(first);
        await a.Sync(); // the time of an edit is the pass that found it
        var sent = _cloud.Files.Where(f => f.Key.Contains("/a/")).ToList();
        foreach (var f in sent) _cloud.Files[f.Key] = saved[f.Key]; // the second device does not see the edit yet
        b.Rename(second);
        await b.Sync();
        foreach (var f in sent) _cloud.Files[f.Key] = f.Value;
        await Quiet(b, a);
        Assert.Equal((second, second), (a.Shown, b.Shown));
    }

    /// <summary>One device renamed offline, another switched notifications: both stay, whoever gets online first.</summary>
    [Theory, InlineData("default", true), InlineData("default", false), InlineData("p1", true), InlineData("p1", false)]
    public async Task Rename_and_notifications_offline(string id, bool renamedFirst)
    {
        var (a, b) = (New("a", "ru"), New("b", "en"));
        a.Items.Add(new ProfileInfo { Id = "p1", Name = "Work", CreatedUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc) });
        await Quiet(a, b);
        MainName.Rename(a.Items.Single(p => p.Id == id), "Home");
        var other = b.Items.Single(p => p.Id == id);
        other.NotifyInBackground = !other.NotifyInBackground;
        var expected = other.NotifyInBackground;
        if (renamedFirst) { await a.Sync(); await b.Sync(); } else { await b.Sync(); await a.Sync(); }
        await Quiet(a, b);
        Assert.All(new[] { a, b }, d => Assert.Equal(("Home", expected), (d.Items.Single(p => p.Id == id).StoredName, d.Items.Single(p => p.Id == id).NotifyInBackground)));
    }

    /// <summary>A word already typed before is typed again, and another one on a different offline device: the mark and the name go to the same one.</summary>
    [Theory, InlineData(false), InlineData(true)]
    public async Task Different_default_words_offline(bool restart)
    {
        var (a, b) = (New("a", "ru"), New("b", "en"));
        a.Rename("Main");
        await Rounds(a, b);
        a.Rename("Home");
        await Quiet(a, b);
        var saved = _cloud.Files.ToDictionary();
        b.Rename("Основной");
        await b.Sync();
        var sent = _cloud.Files.Where(f => f.Key.Contains("/b/")).ToList();
        foreach (var f in sent) _cloud.Files[f.Key] = saved[f.Key];
        a.Rename("Main"); // the Main mark is already here
        if (restart) a.Restart();
        await a.Sync();
        foreach (var f in sent) _cloud.Files[f.Key] = f.Value;
        await Quiet(a, b);
        Assert.Equal(("Main", "Main"), (a.Shown, b.Shown));
    }

    /// <summary>The name was typed before connecting, while no one had named the main profile in the cloud — or the other way round.</summary>
    [Theory]
    [InlineData("Home", null, "Home")]
    [InlineData(null, "Home", "Home")]
    [InlineData("Work", "Home", "Work")]
    [InlineData("Main", null, "Main")]
    [InlineData(null, "Main", "Main")]
    [InlineData("Main", "Home", "Main")]
    public async Task On_connecting_a_typed_name_beats_an_untouched_one(string? inCloud, string? joining, string expected)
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
            Assert.Equal((true, true), (a.Main.NotifyInBackground, b.Main.NotifyInBackground)); // the rest is from the cloud
        }
    }

    /// <summary>Two devices were connected to an empty cloud without seeing each other: the second one's untouched name does not rename the first.</summary>
    [Fact]
    public async Task Simultaneous_first_connection()
    {
        var (a, b) = (New("a", "ru", "Home"), New("b", "en"));
        await a.Sync();
        var sent = _cloud.Files.ToDictionary();
        _cloud.Files.Clear();
        await b.Sync(); // later than the first
        foreach (var f in sent) _cloud.Files[f.Key] = f.Value;
        await Quiet(a, b);
        Assert.Equal(("Home", "Home"), (a.Shown, b.Shown));
    }

    [Fact]
    public async Task Old_device_passes_the_mark_on_and_sees_a_plain_name()
    {
        var (a, old) = (New("a", "ru"), New("b", "ru", old: true));
        await Rounds(old, a);
        a.Rename("Main");
        await a.Sync();
        var made = a.InCloud(Typed)!;
        await Rounds(old);
        Assert.Equal("Main", old.Shown);
        old.Main.NotifyInBackground = true; // the old one changes the profile itself
        await old.Sync();
        old.Restart();
        await old.Sync();
        var passed = old.InCloud(Typed)!;
        Assert.Equal((made.V, made.S, made.D, false), (passed.V, passed.S, passed.D, passed.X));
        // The new one sees only the old one's folder.
        foreach (var f in _cloud.Files.Keys.Where(k => k.Contains("/a/")).ToList()) _cloud.Files.Remove(f);
        var c = New("c", "ru");
        await c.Sync();
        Assert.Equal(("Main", true), (c.Shown, c.Main.NotifyInBackground));
        // A name typed on the old one reaches the new ones.
        old.Rename("Home");
        await Quiet(old, a, c);
        Assert.All(new[] { a, old, c }, d => Assert.Equal("Home", d.Shown));
    }

    [Fact]
    public async Task Updated_after_the_mark_arrived()
    {
        var (a, old) = (New("a", "ru"), New("b", "ru", old: true));
        await Rounds(a, old);
        a.Rename("Main");
        await Rounds(a, old);
        var b = new Device(_cloud, "b", "ru") { Items = old.Items, StateDir = old.StateDir };
        await Quiet(b, a);
        Assert.Equal(("Main", "Main"), (a.Shown, b.Shown));
    }

    /// <summary>The previous version was run on the new one's data: it rewrote the settings without the mark. The record is not deleted, the mark comes back.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public async Task Previous_version_on_the_same_data(bool synced)
    {
        var (a, b) = (New("a", "ru"), New("b", "ru"));
        await Rounds(a, b);
        a.Rename("Main");
        await Rounds(a, b);
        a.Main.TypedName = null;
        Assert.Null(JsonNode.Parse(File.ReadAllText(a.StateFile))!["items"]![Typed]!["own"]); // 2.0.151–2.0.181 understand it for an unknown record too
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
    public async Task State_is_lost_and_the_name_is_taken_from_the_cloud()
    {
        var (a, b) = (New("a", "ru"), New("b", "ru"));
        a.Rename("Main");
        await Rounds(a, b);
        a.Main.StoredName = "Основной"; // the settings are corrupted and created anew
        a.Main.TypedName = null;
        foreach (var f in Directory.GetFiles(a.StateDir)) File.Delete(f);
        a.Restart();
        await Quiet(a, b);
        Assert.Equal(("Main", "Main"), (a.Shown, b.Shown));
    }

    [Fact]
    public void Wrong_record_changes_nothing()
    {
        var p = new ProfileInfo { Id = "default", Name = "Main", IsDefault = true, TypedName = "Main" };
        foreach (var bad in new[] { "5", "{}", "null", "[]" })
        {
            var done = new HashSet<string>();
            Assert.False(MainName.Apply([p], new Dictionary<string, string?> { [Typed] = bad }, done));
            Assert.Equal(("Main", 1), (p.TypedName, done.Count));
        }
        var other = new HashSet<string>();
        Assert.False(MainName.Apply([p], new Dictionary<string, string?> { ["pname/p1"] = "\"x\"" }, other)); // an unknown record waits as is
        Assert.Empty(other);
    }
}
