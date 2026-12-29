using System.Security.Cryptography;

namespace MyBrowser.UnitTests;

/// <summary>
/// The work folder of a password-protected profile: the interface opens before it is unpacked, so leaving, exiting or crashing can happen at any moment.
/// In any order the archive stays intact and a partly unpacked folder is not sealed. Without EFS (protect).
/// </summary>
public class WorkFolderTests : IClassFixture<VaultTests.Keys>
{
    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private static readonly TimeSpan Soon = TimeSpan.FromMilliseconds(400);
    private readonly VaultTests.Keys _keys;
    private readonly ProfileInfo _p;
    private readonly string _vault;

    public WorkFolderTests(VaultTests.Keys keys)
    {
        _keys = keys;
        TestData.ClearStore();
        _p = new() { Crypto = keys.Crypto, CreatedUtc = Stamp };
        _vault = ProfileStore.WebVaultPath(_p.Id);
    }

    private WorkFolder Open(Task<bool>? previous = null, Action<string>? guard = null) =>
        WorkFolder.Open(_p, _keys.Private, previous, guard, protect: _ => { });

    /// <summary>Engine archive: many small files in different folders, an empty one and one larger than the memory limit for a single file.</summary>
    private Dictionary<string, byte[]> MakeVault(int small = 300, string? path = null)
    {
        var files = new Dictionary<string, byte[]> { ["EBWebView/Local State"] = "{}"u8.ToArray(), ["EBWebView/empty"] = [] };
        for (var i = 0; i < small; i++) files[$"EBWebView/WV2Profile_main/d{i % 17}/s{i % 5}/{i}"] = RandomNumberGenerator.GetBytes(i * 37 % 9000);
        files["EBWebView/big"] = RandomNumberGenerator.GetBytes((16 << 20) + 12345);
        ProfileVault.WriteFiles(path ?? _vault, files, _keys.Public, Stamp);
        return files;
    }

    private static void Same(Dictionary<string, byte[]> expected, Dictionary<string, byte[]> actual)
    {
        Assert.Equal(expected.Keys.Order(), actual.Keys.Order());
        foreach (var (k, v) in expected) Assert.True(v.AsSpan().SequenceEqual(actual[k]), k);
    }

    private static string[] Folders() => Directory.Exists(ProfileStore.WebRoot) ? Directory.GetDirectories(ProfileStore.WebRoot) : [];

    [Fact]
    public async Task There_and_back_without_losses_and_the_new_is_saved()
    {
        var files = MakeVault();
        var key = _keys.Private.ToArray();
        var work = WorkFolder.Open(_p, key, protect: _ => { });
        Array.Clear(key); // the program wipes its key at once, unpacking goes with its own copy
        await work.Unpacked;
        Assert.False(File.Exists(Path.Combine(work.Path, ProfileVault.UnpackingMarker)));
        Assert.True(File.Exists(Path.Combine(work.Path, ProfileVault.OwnerFile)));
        TestData.WriteText(work.Path, "EBWebView/new", "login");
        files["EBWebView/new"] = TestData.Bytes("login");

        await work.SealAsync(Soon);
        Assert.Empty(Folders());
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
        Assert.Equal(Stamp, File.GetLastWriteTimeUtc(_vault));
        await work.SealAsync(Soon); // the second time spoils nothing
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
    }

    [Theory]
    [InlineData(400, false)]
    [InlineData(5, false)] // almost the whole file is a random tail
    [InlineData(300, true)]
    public async Task Unpacking_bar_only_goes_forward_and_reaches_the_end(int small, bool big)
    {
        var files = new Dictionary<string, byte[]>();
        for (var i = 0; i < small; i++) files["f" + i] = RandomNumberGenerator.GetBytes(i * 211 % 60000);
        if (big) files["big"] = RandomNumberGenerator.GetBytes(20 << 20);
        ProfileVault.WriteFiles(_vault, files, _keys.Public, Stamp);
        var previous = new TaskCompletionSource<bool>();
        var work = Open(previous.Task);
        await Task.Delay(30);
        Assert.Null(work.Progress.Value); // waits for the previous sealing — nothing to show
        previous.SetResult(true);
        var seen = new List<double>();
        while (!work.Unpacked.IsCompleted)
        {
            if (work.Progress.Value is { } v) seen.Add(v);
            await Task.Delay(1);
        }
        await work.Unpacked;
        Assert.Equal(1, work.Progress.Value);
        Assert.Equal(seen.Order(), seen);
        Assert.All(seen, v => Assert.InRange(v, 0, 1));
        await work.SealAsync(Soon);
    }

    [Fact]
    public void Bar_accounts_for_the_archive_tail_and_the_unwritten()
    {
        var p = new UnpackProgress();
        Assert.Null(p.Value);
        p.Start(1000);
        Assert.Equal(0, p.Value);
        p.Take(0);
        p.Take(0);
        p.ReadTo(500);
        Assert.Equal(0, p.Value); // read but not written
        p.FileDone();
        Assert.Equal(0.25, p.Value!.Value, 3);
        p.Take(10_000_000); // a big file ahead — it does not go back
        Assert.Equal(0.25, p.Value!.Value, 3);
        p.ReadTo(1200);
        p.Wrote(10_000_000);
        p.FileDone();
        p.FileDone();
        Assert.Equal(1, p.Value!.Value, 3);
    }

    [Fact]
    public async Task Unpacking_failed_and_the_bar_does_not_reach_the_end()
    {
        MakeVault();
        var whole = File.ReadAllBytes(_vault);
        File.WriteAllBytes(_vault, whole[..(whole.Length / 2)]);
        var work = Open();
        await Assert.ThrowsAnyAsync<Exception>(() => work.Unpacked);
        Assert.True(work.Progress.Value is null or < 1);
    }

    [Fact]
    public async Task No_archive_yet_so_the_profile_opens_empty_and_is_sealed()
    {
        var work = Open();
        await work.Unpacked;
        TestData.WriteText(work.Path, "Cookies", "logins");
        await work.SealAsync(Soon);
        Assert.Equal(["Cookies"], ProfileVault.ReadFiles(_vault, _keys.Private).Keys);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(0.3)]
    [InlineData(0.95)]
    public async Task Truncated_archive_does_not_open_and_does_not_change(double part)
    {
        MakeVault();
        var whole = File.ReadAllBytes(_vault);
        await Broken(whole[..(int)(whole.Length * part)]);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(2_000_000)]
    [InlineData(17_000_000)]
    public async Task Corrupted_archive_does_not_open_and_does_not_change(int at)
    {
        MakeVault();
        var spoiled = File.ReadAllBytes(_vault);
        spoiled[at] ^= 1;
        await Broken(spoiled);
    }

    private async Task Broken(byte[] vault)
    {
        File.WriteAllBytes(_vault, vault);
        var work = Open();
        await Assert.ThrowsAnyAsync<Exception>(() => work.Unpacked);
        Assert.False(work.Unpacked.IsCanceled); // this is an error, not leaving the profile: it has to be told
        await work.SealAsync(Soon);
        Assert.Empty(Folders());
        Assert.True(vault.AsSpan().SequenceEqual(File.ReadAllBytes(_vault)));
    }

    [Fact]
    public async Task A_file_was_not_written_and_unpacking_fails_as_a_whole()
    {
        // "a" is both a file and a folder: one of the writing threads gets an error.
        var files = new Dictionary<string, byte[]> { ["a"] = [1] };
        for (var i = 0; i < 200; i++) files["a/" + i] = [2];
        ProfileVault.WriteFiles(_vault, files, _keys.Public, Stamp);
        var before = File.ReadAllBytes(_vault);
        var work = Open();
        await Assert.ThrowsAnyAsync<Exception>(() => work.Unpacked);
        Assert.False(work.Unpacked.IsCanceled);
        await work.SealAsync(Soon);
        Assert.Empty(Folders());
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(_vault)));
    }

    [Fact]
    public async Task Leaving_at_any_moment_of_unpacking_does_not_spoil_the_archive()
    {
        var files = MakeVault(600);
        for (var i = 0; i < 25; i++)
        {
            var work = Open();
            await Task.Delay(i * 4);
            await work.SealAsync(TimeSpan.FromSeconds(5));
            Assert.Empty(Folders());
        }
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
    }

    [Fact]
    public async Task Left_at_once_so_the_folder_is_deleted_and_the_archive_is_the_same()
    {
        MakeVault();
        var before = File.ReadAllBytes(_vault);
        WorkFolder? work = null;
        var opened = new TaskCompletionSource();
        work = Open(guard: _ => { opened.Task.Wait(); work!.Leave(); });
        opened.SetResult();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => work.Unpacked);
        Assert.True(work.Unpacked.IsCanceled);
        await work.SealAsync(Soon);
        Assert.Empty(Folders());
        Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(_vault)));
    }

    [Fact]
    public async Task New_opening_waits_for_the_previous_sealing()
    {
        MakeVault(20);
        var first = Open();
        await first.Unpacked;
        TestData.WriteText(first.Path, "EBWebView/new", "login");
        async Task<bool> SealFirst() { await Task.Delay(200); await first.SealAsync(Soon); return true; }
        var second = Open(SealFirst());
        await second.Unpacked;
        Assert.Equal("login", File.ReadAllText(Path.Combine(second.Path, "EBWebView/new")));
        // Left the second one too and opened a third at once, without waiting.
        async Task<bool> SealSecond() { await second.SealAsync(Soon); return true; }
        var third = Open(SealSecond());
        await third.SealAsync(Soon); // left before the second one ended: waits for it and writes nothing
        Assert.Empty(Folders());
        Assert.Equal("login", TestData.Contains(ProfileVault.ReadFiles(_vault, _keys.Private)["EBWebView/new"], "login") ? "login" : "");
    }

    [Fact]
    public async Task Previous_session_was_not_sealed_and_the_old_copy_does_not_open()
    {
        MakeVault(5);
        var work = Open(Task.FromResult(false));
        await Assert.ThrowsAsync<PreviousSessionException>(() => work.Unpacked);
        Assert.Empty(Folders());
    }

    [Fact]
    public async Task Engine_holds_the_folder_and_nothing_is_lost_and_it_works_the_second_time()
    {
        var files = MakeVault(5);
        var work = Open();
        await work.Unpacked;
        TestData.WriteText(work.Path, "EBWebView/new", "login");
        using (new FileStream(Path.Combine(work.Path, "EBWebView", "lockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            await Assert.ThrowsAsync<IOException>(() => work.SealAsync(Soon));
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
        Assert.True(File.Exists(Path.Combine(work.Path, "EBWebView/new")));
        await work.SealAsync(Soon);
        Assert.Contains("EBWebView/new", ProfileVault.ReadFiles(_vault, _keys.Private).Keys);
        Assert.Empty(Folders());
    }

    [Fact]
    public async Task Page_is_still_connecting_with_no_engine_or_lockfile_and_the_folder_is_not_sealed()
    {
        var files = MakeVault(5);
        var work = Open();
        await work.Unpacked;
        using (EngineFolders.Open(work.Path + "\\")) // the same place written differently
        {
            Assert.False(File.Exists(Path.Combine(work.Path, "EBWebView", "lockfile")));
            await Assert.ThrowsAsync<IOException>(() => work.SealAsync(Soon));
            Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));
            Assert.True(Directory.Exists(work.Path));
            TestData.WriteText(work.Path, "EBWebView/new", "login"); // the engine started after all and wrote
        }
        await work.SealAsync(Soon);
        Assert.Contains("EBWebView/new", ProfileVault.ReadFiles(_vault, _keys.Private).Keys);
        Assert.Empty(Folders());
    }

    [Fact]
    public async Task Crash_in_the_middle_of_unpacking_deletes_the_folder_and_keeps_the_archive()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var files = MakeVault(5);
        // As after a crash: the mark and part of the files, the owner might have been written already.
        var half = Path.Combine(ProfileStore.WebRoot, "w-half");
        TestData.WriteText(half, ProfileVault.UnpackingMarker, "");
        TestData.WriteText(half, "EBWebView/Local State", "{}");
        TestData.WriteText(half, ProfileVault.OwnerFile, "{\"Id\":\"" + _p.Id + "\"}");
        Assert.Throws<InvalidOperationException>(() => ProfileVault.SealFolder(half, _vault, _keys.Public, Stamp));
        Assert.True(Directory.Exists(half));
        ProfileRecovery.SealOrphans();
        Assert.Empty(Folders());
        Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));
        Same(files, ProfileVault.ReadFiles(_vault, _keys.Private));

        // A complete folder is rescued, and the profile opens from it.
        var work = Open();
        await work.Unpacked;
        Assert.False(work.Recovered);
        TestData.WriteText(work.Path, "EBWebView/new", "login");
        ProfileRecovery.SealOrphans();
        Assert.Empty(Folders());
        var again = Open();
        await again.Unpacked;
        Assert.True(again.Recovered);
        Assert.Equal("login", File.ReadAllText(Path.Combine(again.Path, "EBWebView/new")));
        Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));
        await again.SealAsync(Soon);
        Assert.Contains("EBWebView/new", ProfileVault.ReadFiles(_vault, _keys.Private).Keys);
    }

    // ── A folder of the previous run that was never sealed ──

    private string Leftover(string name, string text, DateTime? time = null, string? id = null)
    {
        var dir = Path.Combine(ProfileStore.WebRoot, name);
        TestData.WriteText(dir, "EBWebView/data", text);
        TestData.WriteText(dir, ProfileVault.OwnerFile, "{\"Id\":\"" + (id ?? _p.Id) + "\"}");
        if (time is { } t) SetTime(dir, t, t);
        return dir;
    }

    private static void SetTime(string dir, DateTime created, DateTime written)
    {
        foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories)) File.SetLastWriteTimeUtc(f, written);
        Directory.SetCreationTimeUtc(dir, created);
    }

    private static FileStream Hold(string dir) =>
        new(Path.Combine(dir, "EBWebView", "lockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);

    private string Data(string vault) => System.Text.Encoding.UTF8.GetString(ProfileVault.ReadFiles(vault, _keys.Private)["EBWebView/data"]);

    private WorkFolder OpenSoon() => WorkFolder.Open(_p, _keys.Private, protect: _ => { }, leftoverWait: Soon);

    [Fact]
    public async Task Folder_of_the_previous_run_is_sealed_before_opening_and_the_fresh_one_opens()
    {
        MakeVault(5);
        Leftover("w-old", "fresh");
        var foreign = Leftover("w-foreign", "foreign", id: "other");
        var work = OpenSoon();
        await work.Unpacked;
        Assert.True(work.Recovered);
        Assert.Equal("fresh", File.ReadAllText(Path.Combine(work.Path, "EBWebView/data")));
        Assert.Equal(new[] { foreign, work.Path }.Order(), Folders().Order());
        await work.SealAsync(Soon);
        Assert.Equal("fresh", Data(_vault));
    }

    /// <summary>The guard was waiting, and meanwhile the program was started again: its session is already sealed, and work goes on in a new work folder.</summary>
    [Fact]
    public async Task Guard_does_not_take_the_folder_of_a_just_started_program()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        MakeVault(5);
        var mine = Leftover("w-mine", "past session");
        var known = ProfileRecovery.Leftovers(_p.Id);
        var (locked, go) = (new ManualResetEventSlim(), new ManualResetEventSlim());
        string? fresh = null;
        var program = new Thread(() =>
        {
            using (ProfileRecovery.Lock(mine))
            {
                locked.Set();
                go.Wait();
                Directory.Delete(mine, true); // sealed itself
                fresh = Leftover("w-fresh", "running session");
            }
        });
        program.Start();
        locked.Wait();
        var guard = Task.Run(() => ProfileRecovery.SealThese(known, _p.Id, _keys.Public, Stamp, Soon));
        await Task.Delay(100);
        go.Set();
        Assert.Null(await guard);
        program.Join();
        Assert.Equal([fresh!], Folders());
        Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));

        ProfileRecovery.RunGuard(int.MaxValue, mine); // and entirely: its folder is gone — nothing to do
        var late = Leftover("w-late", "past session", new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc));
        ProfileRecovery.RunGuard(int.MaxValue, late); // there is a fresher folder — not its business
        Assert.Equal(new[] { fresh!, late }.Order(), Folders().Order());
    }

    [Fact]
    public void Guard_seals_its_folder_and_does_not_leave_an_old_one_nearby_over_it()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var time = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        Leftover("w-old", "old", time);
        ProfileRecovery.RunGuard(int.MaxValue, Leftover("w-mine", "fresh", time.AddHours(1)));
        Assert.Empty(Folders());
        Assert.Equal("fresh", Data(ProfileStore.RecoveryVaultPath(_p.Id)));
    }

    [Fact]
    public async Task Engine_holds_the_previous_runs_folder_so_the_profile_does_not_open_and_startup_leaves_it()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        MakeVault(5);
        var before = File.ReadAllBytes(_vault);
        var old = Leftover("w-old", "fresh");
        using (Hold(old))
        {
            ProfileRecovery.SealOrphans(Soon); // the engine did not exit: before, the folder was sealed half written
            Assert.Equal([old], Folders());
            Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));
            Assert.True(ProfileRecovery.HasLeftovers(_p.Id));
            await Assert.ThrowsAsync<PreviousSessionException>(() => OpenSoon().Unpacked);
            Assert.Equal([old], Folders());
            Assert.True(before.AsSpan().SequenceEqual(File.ReadAllBytes(_vault)));
        }
        var work = OpenSoon();
        await work.Unpacked;
        Assert.False(ProfileRecovery.HasLeftovers("no such"));
        Assert.Equal("fresh", File.ReadAllText(Path.Combine(work.Path, "EBWebView/data")));
        await work.SealAsync(Soon);
    }

    [Theory]
    [InlineData("w-a", "w-b")]
    [InlineData("w-b", "w-a")]
    public void Of_two_folders_the_fresher_one_wins_not_the_last_by_name(string fresh, string old)
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var now = DateTime.UtcNow;
        Leftover(old, "old", now.AddHours(-3));
        Leftover(fresh, "fresh", now.AddHours(-1));
        ProfileRecovery.SealOrphans(Soon);
        Assert.Empty(Folders());
        Assert.Equal("fresh", Data(ProfileStore.RecoveryVaultPath(_p.Id)));
        Assert.Empty(Directory.GetFiles(ProfileStore.WebRoot, "*.old.vault"));
    }

    [Fact]
    public void Order_of_folders_is_unclear_so_both_are_kept()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var now = DateTime.UtcNow;
        var a = Leftover("w-a", "first");
        SetTime(a, now.AddHours(-3), now.AddHours(-1)); // created earlier but written to later
        var b = Leftover("w-b", "second");
        SetTime(b, now.AddHours(-2), now.AddHours(-2));
        ProfileRecovery.SealOrphans(Soon);
        Assert.Empty(Folders());
        Assert.Equal("second", Data(ProfileStore.RecoveryVaultPath(_p.Id)));
        Assert.Equal("first", Data(ProfileStore.OldCopyPath(_p.Id, "w-a")));
        ProfileStore.DeleteAll(_p);
        Assert.Empty(Directory.GetFiles(ProfileStore.WebRoot, "*.vault"));
    }

    [Fact]
    public void Engine_holds_the_fresh_folder_and_the_old_one_is_not_touched_either()
    {
        Store.SaveChecked(new AppConfig { Profiles = { _p } });
        var now = DateTime.UtcNow;
        var old = Leftover("w-z", "old", now.AddHours(-3));
        var fresh = Leftover("w-a", "fresh", now.AddHours(-1));
        using (Hold(fresh)) ProfileRecovery.SealOrphans(Soon);
        Assert.Equal([fresh, old], Folders().Order());
        Assert.False(File.Exists(ProfileStore.RecoveryVaultPath(_p.Id)));
        SetTime(fresh, now.AddHours(-1), now.AddHours(-1));
        ProfileRecovery.SealOrphans(Soon);
        Assert.Equal("fresh", Data(ProfileStore.RecoveryVaultPath(_p.Id)));
    }

    [Fact]
    public async Task Left_while_opening_the_rescued_copy_and_it_stays()
    {
        MakeVault(5);
        var saved = MakeVault(7, ProfileStore.RecoveryVaultPath(_p.Id));
        WorkFolder? work = null;
        var opened = new TaskCompletionSource();
        work = Open(guard: _ => { opened.Task.Wait(); work!.Leave(); });
        opened.SetResult();
        await work.SealAsync(Soon);
        Same(saved, ProfileVault.ReadFiles(ProfileStore.RecoveryVaultPath(_p.Id), _keys.Private));
        var again = Open();
        await again.Unpacked;
        await again.SealAsync(Soon);
        Same(saved, ProfileVault.ReadFiles(_vault, _keys.Private));
    }

    [Fact]
    public void Errors_of_a_password_profile_do_not_get_into_the_common_log()
    {
        var log = Path.Combine(Store.Dir, "errors.log");
        string General() => File.Exists(log) ? File.ReadAllText(log) : "";
        VaultFiles Files() => VaultFiles.Open(new() { Crypto = _keys.Crypto, CreatedUtc = Stamp }, _keys.Private);
        var (a, b) = (Files(), Files());
        try
        {
            PrivateJournal.Opened(a);
            Assert.True(ErrorReports.Paused);
            Journal.Log(new Exception("classified-1"));
            // Left "a", a profile without a password is open, while the engine of "a" is still closing.
            PrivateJournal.Closing(a);
            PrivateJournal.Opened(null);
            Assert.True(ErrorReports.Paused);
            Journal.Log(new Exception("classified-2"));
            // Another password-protected profile was opened: details of "a" do not stay in it.
            PrivateJournal.Opened(b);
            Journal.Log(new Exception("classified-3"));
            PrivateJournal.Closed(a);
            Journal.Log(new Exception("classified-4"));
            Assert.Contains("classified-1", a.ReadText("errors.log"));
            Assert.Contains("classified-2", a.ReadText("errors.log"));
            Assert.Contains("System.Exception", b.ReadText("errors.log"));
            Assert.DoesNotContain("classified-3", b.ReadText("errors.log"));
            Assert.Contains("classified-4", b.ReadText("errors.log"));
            PrivateJournal.LogGeneral("Not sealed", new IOException("C:\\classified-5"));
            PrivateJournal.Closing(b);
            PrivateJournal.Closed(b);
            Assert.False(ErrorReports.Paused);
            Assert.DoesNotContain("classified", General());
            Assert.Contains("Not sealed: IOException", General());
            Journal.Log(new Exception("ordinary"));
            Assert.Contains("ordinary", General());
        }
        finally
        {
            PrivateJournal.Closed(a);
            PrivateJournal.Closed(b);
            PrivateJournal.Opened(null);
            a.Discard();
            b.Discard();
        }
    }
}
