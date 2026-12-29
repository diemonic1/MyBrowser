namespace MyBrowser.UnitTests;

/// <summary>
/// Password-protected profiles opened as tabs in another profile's windows: there may be several at once, each moves to a window and back, and it
/// can all break off at any point. A profile has one work folder, and nothing written is lost.
/// </summary>
public class OpenedVaultTests : IClassFixture<VaultTests.Keys>, IDisposable
{
    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private const string New = "EBWebView/new";
    private readonly VaultTests.Keys _keys;
    private readonly ProfileInfo _a, _b;
    private readonly List<string> _guarded = new();

    public OpenedVaultTests(VaultTests.Keys keys)
    {
        _keys = keys;
        TestData.ClearStore();
        (_a, _b) = (Profile(), Profile());
        Store.SaveChecked(new AppConfig { Profiles = { new ProfileInfo { Id = "default", IsDefault = true }, _a, _b } });
        ProfileSealing.StartGuard = dir => { lock (_guarded) _guarded.Add(dir); };
        ProfileSealing.Protect = _ => { };
        ProfileSealing.EngineWait = TimeSpan.FromMilliseconds(300);
    }

    public void Dispose()
    {
        foreach (var v in OpenedVault.All) ProfileSealing.Start(v, Task.CompletedTask);
        foreach (var id in ProfileSealing.PendingIds) ProfileSealing.WaitAsync(id).Wait();
        ProfileSealing.StartGuard = ProfileRecovery.StartGuard;
        ProfileSealing.Protect = null;
        ProfileSealing.EngineWait = TimeSpan.FromSeconds(30);
    }

    private ProfileInfo Profile()
    {
        var p = new ProfileInfo { Crypto = _keys.Crypto, CreatedUtc = Stamp };
        ProfileVault.WriteFiles(ProfileStore.WebVaultPath(p.Id), new Dictionary<string, byte[]> { ["EBWebView/old"] = TestData.Bytes(p.Id) }, _keys.Public, Stamp);
        return p;
    }

    private async Task<OpenedVault> Open(ProfileInfo p, bool unpacked = true)
    {
        var files = await ProfileSealing.OpenFilesAsync(p, _keys.Private);
        var vault = OpenedVault.Open(p, files!, _keys.Private);
        if (unpacked) await vault.Work.Unpacked;
        return vault;
    }

    private Dictionary<string, byte[]> Archive(ProfileInfo p) => ProfileVault.ReadFiles(ProfileStore.WebVaultPath(p.Id), _keys.Private);
    private static string[] Folders() => Directory.GetDirectories(ProfileStore.WebRoot);

    [Fact]
    public async Task Two_profiles_are_open_at_once_and_each_is_sealed_into_its_own_archive()
    {
        var (a, b) = (await Open(_a), await Open(_b));
        Assert.Equal(2, _guarded.Distinct().Count()); // every folder has its own guard
        Assert.Equal(2, OpenedVault.All.Count);
        foreach (var v in new[] { a, b })
        {
            TestData.WriteText(v.Work.Path, New, "login " + v.Profile.Id);
            v.Files.WriteText("history.txt", "history " + v.Profile.Id);
            ProfileSealing.Start(v, Task.CompletedTask);
        }
        Assert.Empty(OpenedVault.All);
        // This is how exiting the program waits.
        foreach (var id in ProfileSealing.PendingIds) Assert.True(await ProfileSealing.WaitAsync(id));
        Assert.Empty(Folders());
        foreach (var p in new[] { _a, _b })
        {
            Assert.True(TestData.Contains(Archive(p)[New], "login " + p.Id));
            Assert.True(TestData.Contains(Archive(p)["EBWebView/old"], p.Id));
            Assert.True(TestData.Contains(ProfileVault.ReadFiles(ProfileStore.DataVaultPath(p.Id), _keys.Private)["history.txt"], "history " + p.Id));
        }
    }

    [Fact]
    public async Task While_the_profile_is_unpacked_it_does_not_open_a_second_time()
    {
        var a = await Open(_a);
        TestData.WriteText(a.Work.Path, New, "login");
        Assert.Null(await ProfileSealing.OpenFilesAsync(_a, _keys.Private));
        Assert.Throws<InvalidOperationException>(() => OpenedVault.Open(_a, a.Files, _keys.Private));
        Assert.Single(Folders()); // the refusal did not create a second folder and did not touch the first
        Assert.True(File.Exists(Path.Combine(a.Work.Path, New)));
        ProfileSealing.Start(a, Task.CompletedTask);
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Contains(New, Archive(_a).Keys);
    }

    [Fact]
    public async Task Only_one_seals_and_the_key_is_wiped()
    {
        var a = await Open(_a);
        var copy = a.CopyKey()!;
        Assert.Equal(_keys.Private, copy);
        Array.Clear(copy); // the copy is separate
        Assert.Equal(_keys.Private, a.CopyKey());
        TestData.WriteText(a.Work.Path, New, "login");
        var engine = new TaskCompletionSource();
        ProfileSealing.Start(a, engine.Task);
        Assert.Null(a.CopyKey());
        ProfileSealing.Start(a, Task.CompletedTask); // the second time is the program exiting: the engine still has to be waited for
        await Task.Delay(100);
        Assert.True(ProfileSealing.IsBusy(_a));
        Assert.Single(Folders());
        engine.SetResult();
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Contains(New, Archive(_a).Keys);
    }

    [Fact]
    public async Task Reopened_while_being_sealed_shows_the_latest_data()
    {
        var first = await Open(_a);
        TestData.WriteText(first.Work.Path, New, "login");
        first.Files.WriteText("history.txt", "history");
        ProfileSealing.Start(first, Task.Delay(200));
        var second = await Open(_a);
        Assert.NotEqual(first.Work.Path, second.Work.Path);
        Assert.Equal("login", File.ReadAllText(Path.Combine(second.Work.Path, New)));
        Assert.Equal("history", second.Files.ReadText("history.txt"));
        Assert.Single(Folders());
    }

    [Fact]
    public async Task Closed_in_the_middle_of_unpacking_leaves_the_archive_as_it_was()
    {
        var before = File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id));
        ProfileSealing.Start(await Open(_a, unpacked: false), Task.CompletedTask);
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Empty(Folders());
        Assert.Equal(before, File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id)));
    }

    [Fact]
    public async Task Damaged_archive_does_not_open_the_profile_and_stays_unchanged()
    {
        var path = ProfileStore.WebVaultPath(_a.Id);
        var bad = File.ReadAllBytes(path)[..300]; // the file ends with a random tail, cutting it does not concern the data
        File.WriteAllBytes(path, bad);
        var a = await Open(_a, unpacked: false);
        await Assert.ThrowsAnyAsync<Exception>(() => a.Work.Unpacked);
        ProfileSealing.Start(a, Task.CompletedTask);
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Empty(Folders());
        Assert.Equal(bad, File.ReadAllBytes(path));
    }

    [Fact]
    public async Task One_that_failed_to_seal_does_not_hinder_the_other_and_the_data_is_intact()
    {
        var (a, b) = (await Open(_a), await Open(_b));
        TestData.WriteText(a.Work.Path, New, "login a");
        TestData.WriteText(b.Work.Path, New, "login b");
        var before = File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id));
        using (new FileStream(Path.Combine(a.Work.Path, "EBWebView", "lockfile"), FileMode.Create, FileAccess.ReadWrite, FileShare.None))
        {
            ProfileSealing.Start(a, Task.CompletedTask);
            ProfileSealing.Start(b, Task.CompletedTask);
            Assert.True(await ProfileSealing.WaitAsync(_b.Id));
            Assert.False(await ProfileSealing.WaitAsync(_a.Id));
            Assert.True(ProfileSealing.SealFailed(_a.Id));
            Assert.Equal(before, File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id)));
        }
        Assert.Contains(New, Archive(_b).Keys);
        // The engine released the folder: before a new opening it is sealed, the fresh one opens.
        var again = await Open(_a);
        Assert.Equal("login a", File.ReadAllText(Path.Combine(again.Work.Path, New)));
        Assert.False(ProfileSealing.SealFailed(_a.Id));
    }

    [Fact]
    public async Task Page_was_connecting_longer_than_the_wait_and_the_folder_is_sealed_by_itself_when_that_ends()
    {
        var a = await Open(_a);
        var before = File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id));
        using (EngineFolders.Open(a.Work.Path))
        {
            ProfileSealing.Start(a, Task.CompletedTask); // there is no engine process — seemingly nothing to wait for
            Assert.False(await ProfileSealing.WaitAsync(_a.Id));
            Assert.Equal(before, File.ReadAllBytes(ProfileStore.WebVaultPath(_a.Id)));
            await Assert.ThrowsAsync<PreviousSessionException>(() => // and the old copy must not be opened either
                WorkFolder.Open(_a, _keys.Private, ProfileSealing.WaitAsync(_a.Id), protect: _ => { }).Unpacked);
            TestData.WriteText(a.Work.Path, New, "login");
        }
        for (var i = 0; i < 100 && ProfileSealing.SealFailed(_a.Id); i++) await Task.Delay(50);
        Assert.True(await ProfileSealing.EnsureAsync(_a));
        Assert.DoesNotContain(a.Work.Path, Folders());
        Assert.Contains(New, Archive(_a).Keys);
    }

    /// <summary>This is how a tab closes: whichever step breaks, the last tab still goes away and the profile is sealed.</summary>
    [Fact]
    public async Task Error_while_closing_a_tab_does_not_leave_the_profile_unpacked()
    {
        var a = await Open(_a);
        TestData.WriteText(a.Work.Path, New, "login");
        var (users, tab, closed) = (new SessionUsers(), new object(), false);
        users.Enter(tab);
        Steps.Each(
            () => throw new InvalidOperationException("tab strip"),
            () => closed = true,
            () => throw new ArgumentException("page"),
            () => { if (users.Leave(tab)) ProfileSealing.Start(a, Task.CompletedTask); });
        Assert.True(closed);
        Assert.False(OpenedVault.IsOpen(_a.Id));
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Contains(New, Archive(_a).Keys);
    }

    /// <summary>The profile's own window holds it like the tabs do: first the window, then the last tab in a foreign window — and only then is it sealed.</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Window_and_tabs_hold_the_profile_together_and_it_is_sealed_once_with_the_last(bool windowFirst)
    {
        var a = await Open(_a);
        TestData.WriteText(a.Work.Path, New, "login");
        var (users, window, inside, outside) = (new SessionUsers(), new object(), new object(), new object());
        foreach (var user in new[] { window, inside, outside }) users.Enter(user);
        var ends = 0;
        void Leave(object user)
        {
            if (!users.Leave(user)) return;
            ends++;
            ProfileSealing.Start(a, Task.CompletedTask);
        }
        // This is how a window closes: its tabs, then itself; broken layout does not prevent that.
        void CloseWindow() => Steps.Each(() => throw new InvalidOperationException("panels"), () => Leave(inside), () => Leave(window));
        Action[] steps = windowFirst ? [CloseWindow, () => Leave(outside)] : [() => Leave(outside), CloseWindow];
        steps[0]();
        Assert.True(OpenedVault.IsOpen(_a.Id));
        steps[1]();
        CloseWindow(); // closing came a second time
        Assert.Equal(1, ends);
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.Contains(New, Archive(_a).Keys);
    }

    /// <summary>The engine crashed with the window open: it moves to the next owner before leaving the previous one, and the same work folder is not sealed under it.</summary>
    [Fact]
    public async Task Window_moves_on_after_an_engine_crash_and_the_profile_stays_open()
    {
        var a = await Open(_a);
        var (dead, next, window, tab) = (new SessionUsers(), new SessionUsers(), new object(), new object());
        dead.Enter(window);
        dead.Enter(tab);
        OpenedVault? held = null, moved = a; // the next one took the folder: the previous one, ending, does not seal it
        void Left(SessionUsers users, object user, OpenedVault? vault) { if (users.Leave(user) && vault != null) ProfileSealing.Start(vault, Task.CompletedTask); }
        next.Enter(window);
        Left(dead, tab, held);
        Left(dead, window, held);
        Assert.True(OpenedVault.IsOpen(_a.Id));
        Assert.False(next.IsEmpty); // an empty window, without tabs, holds too
        TestData.WriteText(a.Work.Path, New, "login after the crash");
        Left(next, window, moved);
        Assert.False(OpenedVault.IsOpen(_a.Id));
        Assert.True(await ProfileSealing.WaitAsync(_a.Id));
        Assert.True(TestData.Contains(Archive(_a)[New], "login after the crash"));
    }

    [Fact]
    public async Task Hung_work_does_not_hold_longer_than_the_limit_and_its_error_does_not_interfere()
    {
        Assert.False(await Steps.WithinAsync(new TaskCompletionSource().Task, TimeSpan.FromMilliseconds(50)));
        Assert.True(await Steps.WithinAsync(Task.CompletedTask, TimeSpan.FromSeconds(5)));
        Assert.True(await Steps.WithinAsync(Task.FromException(new IOException()), TimeSpan.FromSeconds(5)));
    }

    /// <summary>Where the session broke off (power cut): unpacking, work, writing the new archive, deleting the sealed folder.</summary>
    public enum Cut { Unpacking, Working, WritingArchive, Deleting }

    private string CutAt(ProfileInfo p, Cut cut)
    {
        var dir = Path.Combine(ProfileStore.WebRoot, ProfileStore.WorkPrefix + p.Id);
        TestData.WriteText(dir, "EBWebView/old", p.Id);
        if (cut == Cut.Unpacking) { TestData.WriteText(dir, ProfileVault.UnpackingMarker, ""); return dir; }
        TestData.WriteText(dir, ProfileVault.OwnerFile, "{\"Id\":\"" + p.Id + "\"}");
        TestData.WriteText(dir, New, "login " + p.Id);
        if (cut == Cut.WritingArchive) File.WriteAllText(ProfileStore.WebVaultPath(p.Id) + ".tmp", "half of the archive");
        if (cut != Cut.Deleting) return dir;
        ProfileVault.SealFolder(dir, ProfileStore.WebVaultPath(p.Id), _keys.Public, Stamp, deleteAfter: false);
        TestData.WriteText(dir, ProfileVault.SealedMarker, "");
        File.Delete(Path.Combine(dir, New)); // only a part was deleted: sealing that would lose the login
        return dir;
    }

    public static TheoryData<Cut, Cut> Cuts()
    {
        var data = new TheoryData<Cut, Cut>();
        foreach (var a in Enum.GetValues<Cut>()) foreach (var b in Enum.GetValues<Cut>()) data.Add(a, b);
        return data;
    }

    [Theory]
    [MemberData(nameof(Cuts))]
    public async Task Power_cut_with_two_profiles_open_and_the_next_start_saves_both(Cut first, Cut second)
    {
        CutAt(_a, first);
        CutAt(_b, second);
        ProfileRecovery.SealOrphans(TimeSpan.FromMilliseconds(300));
        Assert.Empty(Folders()); // nothing unpacked is left
        Assert.Empty(Directory.GetFiles(ProfileStore.WebRoot, "*.tmp"));
        foreach (var (p, cut) in new[] { (_a, first), (_b, second) })
        {
            var vault = await Open(p);
            Assert.Equal(p.Id, File.ReadAllText(Path.Combine(vault.Work.Path, "EBWebView/old")));
            // In the middle of unpacking there was nothing new yet; in all other cases the login made before the cut is in place.
            Assert.Equal(cut != Cut.Unpacking, File.Exists(Path.Combine(vault.Work.Path, New)));
            if (cut != Cut.Unpacking) Assert.Equal("login " + p.Id, File.ReadAllText(Path.Combine(vault.Work.Path, New)));
            Assert.Equal(cut is Cut.Working or Cut.WritingArchive, vault.TellRecovered());
            Assert.False(vault.TellRecovered()); // this is told once, whoever holds it
        }
    }

    [Fact]
    public void Errors_with_password_profile_tabs_do_not_get_into_the_common_log_or_foreign_files()
    {
        var (a, b) = (VaultFiles.Open(_a, _keys.Private), VaultFiles.Open(_b, _keys.Private));
        var log = Path.Combine(Store.Dir, "errors.log");
        try
        {
            PrivateJournal.Opened(null); // the window belongs to a profile without a password
            PrivateJournal.OpenedInTab(a);
            Assert.True(ErrorReports.Paused);
            Journal.Log(new Exception("classified-1"));
            Assert.Contains("classified-1", a.ReadText("errors.log"));
            PrivateJournal.OpenedInTab(b); // a tab of a second one was opened too: whose the error is can no longer be told
            Journal.Log(new Exception("classified-2"));
            PrivateJournal.Closing(b);
            Journal.Log(new Exception("classified-3"));
            PrivateJournal.Closed(b);
            PrivateJournal.Opened(a); // the first was made the main one
            Journal.Log(new Exception("classified-4"));
            Assert.Contains("classified-4", a.ReadText("errors.log"));
            foreach (var hidden in new[] { "classified-2", "classified-3" }) Assert.DoesNotContain(hidden, a.ReadText("errors.log") + b.ReadText("errors.log"));
            PrivateJournal.Closing(a);
            PrivateJournal.Closed(a);
            Assert.False(ErrorReports.Paused); // it did not stay in the list a second time
            Assert.DoesNotContain("classified", File.Exists(log) ? File.ReadAllText(log) : "");
        }
        finally
        {
            foreach (var f in new[] { a, b }) { PrivateJournal.Closed(f); f.Discard(); }
            PrivateJournal.Opened(null);
        }
    }

    [Fact]
    public void Site_sound_in_a_password_profile_tab_is_not_written_to_the_common_settings()
    {
        var files = VaultFiles.Open(_a, _keys.Private);
        List<string> shared = ["quiet.example"];
        var saves = 0;
        ProfilePageStore Store(PageOwnerKind kind, ProfileInfo p) => new(kind, p, files, new BrowsingHistory(), null, () => shared, () => saves++);
        var tab = Store(PageOwnerKind.OtherProfile, _a);
        Assert.True(tab.SetMuted("secret.example", true));
        Assert.True(tab.IsMuted("secret.example") && tab.IsMuted("quiet.example"));
        Assert.True(tab.SetMuted("quiet.example", false));
        Assert.False(tab.IsMuted("quiet.example"));
        Assert.Equal(["quiet.example"], shared);
        Assert.Equal(0, saves);
        files.Discard();
    }
}
