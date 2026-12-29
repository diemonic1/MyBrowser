namespace MyBrowser.UnitTests;

/// <summary>Profile color: calculation by id (examples shared with Android — SyncVectorsTests) and exchange between devices.</summary>
public class ProfileColorTests
{
    private const string Red = "#FF0000", Blue = "#0000FF", Record = "pcolor/p1";
    private static readonly byte[] Key = new byte[32];

    /// <summary>A device: only the profile list. An old one knows neither pcolor records nor the Color field — like versions before 2.0.151 and Android without stage 5.</summary>
    private sealed class Device(IObjectStore cloud, string id, bool old = false) : ISyncHost
    {
        public List<ProfileInfo> Items = [new() { Id = "default", Name = "Main", IsDefault = true }, new() { Id = "p1", Name = "Work" }];
        /// <summary>The settings were written by a version that knows colors (AppConfig.KnowsProfileColors).</summary>
        public bool Knows = true;
        public SyncEngine Engine = new(null!, cloud, Key, "f", id, id);
        public ProfileInfo? P1 => Items.FirstOrDefault(p => p.Id == "p1");
        public string? Color { get => P1?.Color; set => P1!.Color = value; }
        public string StateDir { get; } = TestData.NewFolder();
        public string StateFile => Path.Combine(StateDir, "common.json");

        public Device Start()
        {
            Engine = new SyncEngine(this, cloud, Key, "f", id, "Device " + id);
            return this;
        }

        public async Task Sync()
        {
            await Task.Delay(3); // the next edit gets a later time
            await Engine.RunAsync(force: true);
        }

        /// <summary>What this device keeps in the cloud.</summary>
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
                if (v == null) continue; // one deleted on another device stays until the user answers
                if (Items.All(p => p.Id != k[8..])) Items.Add(new ProfileInfo { Id = k[8..] });
                Items.First(p => p.Id == k[8..]).StoredName = JsonNode.Parse(v)!["n"]!.ToString();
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
    public void Colors_of_the_set_differ_and_do_not_look_like_incognito()
    {
        Assert.Equal(12, ProfileColor.Palette.Distinct().Count());
        Assert.All(ProfileColor.Palette, c => Assert.Equal(c, ProfileColor.Normal(c)));
        Assert.All(ProfileColor.Palette, c => Assert.False(ProfileColor.NeedsDarkLetter(c)));
        // Each is visible on both the white and the dark frame background (contrast at least 2.5).
        Assert.All(ProfileColor.Palette, c => Assert.True(Contrast(c, "#FFFFFF") >= 2.5 && Contrast(c, "#202024") >= 2.5, c));
        Assert.All(ProfileColor.Palette, c => Assert.True(Math.Abs(Hue(c) - Hue("#554AD9")) > 20, c));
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
    public void Default_color_is_not_saved()
    {
        var p = new ProfileInfo { Id = "p1" };
        Assert.Equal(ProfileColor.Default("p1"), ProfileColor.Of(p));
        Assert.DoesNotContain("Color", JsonSerializer.Serialize(p, ProfileStore.Json));
        p.Color = Red;
        Assert.Equal(Red, ProfileColor.Of(JsonSerializer.Deserialize<ProfileInfo>(JsonSerializer.Serialize(p, ProfileStore.Json), ProfileStore.Json)!));
        p.Color = "not a color";
        Assert.Equal(ProfileColor.Default("p1"), ProfileColor.Of(p));
    }

    [Fact]
    public async Task While_no_color_is_chosen_there_is_no_record()
    {
        var (a, b) = (New("a"), New("b"));
        foreach (var d in new[] { a, b, a, b }) await d.Sync();
        Assert.All(new[] { a, b }, d => Assert.Null(d.InCloud()));
        Assert.DoesNotContain("pcolor", File.ReadAllText(a.StateFile));
    }

    [Fact]
    public async Task Color_travels_changes_and_is_reset()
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
        a.Color = null; // "Restore the default color"
        await a.Sync();
        await b.Sync();
        Assert.Null(b.Color);
        Assert.True(b.InCloud()!.X);
        b.Color = Red; // and choose again after the reset
        await b.Sync();
        await a.Sync();
        Assert.Equal(Red, a.Color);
    }

    [Fact]
    public async Task Repeated_pass_and_restart_send_nothing()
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
    public async Task New_profile_arrives_with_its_color_at_once()
    {
        var (a, b) = (New("a"), New("b"));
        a.Items.Add(new ProfileInfo { Id = "p2", Name = "Second", Color = Red });
        a.Items.Add(new ProfileInfo { Id = "p3", Name = "Third" });
        await a.Sync();
        await b.Sync();
        Assert.Equal(Red, b.Items.Single(p => p.Id == "p2").Color);
        Assert.Null(b.Items.Single(p => p.Id == "p3").Color);
    }

    [Fact]
    public async Task Old_device_between_two_new_ones_does_not_lose_the_color()
    {
        var (a, old, c) = (New("a"), New("old", old: true), New("c"));
        await old.Sync(); // was in the cloud before everyone
        a.Color = Red;
        await a.Sync();
        var made = a.InCloud()!;
        for (var i = 0; i < 2; i++) await old.Sync();
        old.P1!.StoredName = "Renamed"; // the old one changes the profile itself
        await old.Sync();
        await old.Start().Sync();
        var passed = old.InCloud()!;
        Assert.Equal((made.V, made.S, made.D, false), (passed.V, passed.S, passed.D, passed.X));

        // The new device sees only the old one's folder.
        foreach (var f in _cloud.Files.Keys.Where(k => k.StartsWith("f/devices/a/")).ToList()) _cloud.Files.Remove(f, out _);
        await c.Sync();
        Assert.Equal((Red, "Renamed"), (c.Color, c.P1!.Name));

        // A reset also passes through the old one.
        c.Color = null;
        await c.Sync();
        await old.Sync();
        Assert.True(old.InCloud()!.X);
        await a.Sync();
        Assert.Null(a.Color);
    }

    [Fact]
    public async Task Previous_version_updated_and_took_the_waiting_color()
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

    /// <summary>The previous version was run on the new one's data: it rewrote the settings without the color and dropped the unfamiliar field in the sync state.</summary>
    [Theory, InlineData(true), InlineData(false)]
    public async Task Previous_version_on_the_same_data_does_not_remove_the_color(bool synced)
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
    public async Task Edit_right_before_exit_goes_out_after_a_restart()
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
    public async Task Deleted_profile_takes_the_color_away_and_a_kept_one_returns_with_it()
    {
        var (a, b) = (New("a"), New("b"));
        a.Color = Red;
        await a.Sync();
        await b.Sync();
        a.Items.RemoveAll(p => p.Id == "p1");
        await a.Sync();
        Assert.True(a.InCloud()!.X);
        await b.Sync();
        await b.Start().Sync(); // the user has not answered yet
        Assert.Equal(["profile/p1"], b.Engine.DeletedElsewhere("profile/"));
        Assert.Equal(Red, b.Color);

        b.Engine.RestoreProfile("p1"); // "Keep"
        await b.Sync();
        await a.Sync();
        Assert.Equal((Red, Red), (a.Color, b.Color));

        a.Items.RemoveAll(p => p.Id == "p1");
        await a.Sync();
        await b.Sync();
        b.Items.RemoveAll(p => p.Id == "p1"); // "Delete"
        await b.Sync();
        await a.Sync();
        Assert.Null(a.P1);
        Assert.True(b.InCloud()!.X);
    }

    [Fact]
    public void Foreign_and_invalid_ones_are_skipped()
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
        Assert.Single(done); // there will never be such a profile
        done.Clear();
        Assert.Empty(Apply("pcolor/p9", "\"#00FF00\""));
        Assert.Empty(done); // the profile may still arrive
        Assert.Same(p, Apply(Record, "\"#00ff00\"").Single());
        Assert.Equal("#00FF00", p.Color);
    }
}
