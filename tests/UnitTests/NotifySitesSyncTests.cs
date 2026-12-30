namespace MyBrowser.UnitTests;

/// <summary>Answers about site notifications in sync: the state goes through the disk after every pass, as after a restart.</summary>
public class NotifySitesSyncTests
{
    private const string Key = "ns/https://a.ru";
    private static long _now = 1_800_000_000_000;

    private sealed class Device(string id)
    {
        public SyncState State = new();
        public SyncProfile Data = new() { Files = new FolderFiles(TestData.NewFolder()) };

        public Device Answer(bool allowed) { Data.NotifySites["https://a.ru"] = allowed; return this; }
        public bool? Value => Data.NotifySites.TryGetValue("https://a.ru", out var v) ? v : null;

        public void Pass(params Device[] others)
        {
            State.Diff(Data.Capture(), ++_now, id, join: false);
            foreach (var o in others) State.Merge(o.State.Items.ToDictionary(i => i.Key, i => i.Value.Public()), _now);
            var pending = State.Items.Where(i => i.Value.P).ToDictionary(i => i.Key, i => i.Value.Shared);
            Data.Apply(pending);
            var after = Data.Capture();
            foreach (var k in pending.Keys) { State.Items[k].SetLocal(after.GetValueOrDefault(k)); State.Items[k].P = false; }
        }

        public void Restart() => State = JsonSerializer.Deserialize<SyncState>(JsonSerializer.Serialize(State.ForDisk()))!;

        /// <summary>An older version ran on the same data: it does not know the record and drops the field of the profile data.</summary>
        public void OlderVersion()
        {
            Restart();
            Data.NotifySites = new();
            State.Diff(new Dictionary<string, string>(), ++_now, id, join: false);
            foreach (var it in State.Items.Values.Where(i => i.P)) { it.SetLocal(null); it.P = false; }
        }
    }

    [Fact]
    public void Answer_and_its_change_arrive()
    {
        var (a, b) = (new Device("a").Answer(true), new Device("b"));
        a.Pass();
        b.Pass(a);
        Assert.True(b.Value);
        b.Answer(false).Pass(a);
        a.Pass(b);
        Assert.False(a.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Of_the_first_answers_the_permission_wins_whoever_was_first(bool firstAllows)
    {
        var (a, b) = (new Device("a").Answer(firstAllows), new Device("b").Answer(!firstAllows));
        a.Pass();
        b.Pass(a);
        a.Pass(b);
        Assert.True(a.Value);
        Assert.True(b.Value);
        b.Answer(false).Pass(a); // a later change wins over it
        a.Pass(b);
        Assert.False(a.Value);
    }

    [Fact]
    public void Change_before_a_restart_is_an_edit()
    {
        var (a, b) = (new Device("a").Answer(true), new Device("b"));
        a.Pass();
        b.Pass(a);
        b.Restart();
        b.Answer(false).Pass(a);
        a.Pass(b);
        Assert.False(a.Value);
    }

    [Fact]
    public void Nothing_changes_after_a_restart()
    {
        var a = new Device("a").Answer(true);
        a.Pass();
        var before = JsonSerializer.Serialize(a.State.ForDisk());
        a.Restart();
        a.Pass();
        Assert.Equal(before, JsonSerializer.Serialize(a.State.ForDisk()));
        Assert.False(a.State.Items[Key].HasL);
    }

    [Fact]
    public void Older_version_on_the_same_data_does_not_delete_the_answer()
    {
        var (a, b) = (new Device("a").Answer(true), new Device("b"));
        a.Pass();
        b.Pass(a);
        a.OlderVersion();
        Assert.False(a.State.Items[Key].X);
        b.Pass(a);
        Assert.True(b.Value);
        a.Pass(b); // updated again: the answer returns
        Assert.True(a.Value);
    }

    [Fact]
    public void After_an_update_the_answer_from_the_cloud_wins_over_the_old_one_of_the_engine()
    {
        var (a, b) = (new Device("a").Answer(true), new Device("b"));
        a.Pass();
        b.Pass(a);
        b.OlderVersion();
        b.Answer(false).Pass(a); // the engine's old refusal was taken into the profile
        Assert.True(b.Value);
    }

    [Fact]
    public void Lost_answers_are_not_deleted_elsewhere()
    {
        var a = new Device("a").Answer(true);
        a.Pass();
        a.Data.NotifySites = new();
        a.Pass();
        Assert.True(a.Value);
    }

    [Fact]
    public void Unknown_value_is_passed_on_untouched()
    {
        var a = new Device("a");
        a.State.Items[Key] = new SyncItem { V = "\"later\"", S = 5, D = "z", HasL = true, P = true };
        a.Pass();
        a.Restart();
        a.Pass();
        Assert.Null(a.Value);
        Assert.Equal(("\"later\"", 5L, "z", false), (a.State.Items[Key].V, a.State.Items[Key].S, a.State.Items[Key].D, a.State.Items[Key].P));
    }
}
