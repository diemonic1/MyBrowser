namespace MyBrowser.UnitTests;

/// <summary>
/// Setting and removing a password, interrupted at any step: after the next start the data is intact and opens, there are no extra copies;
/// when in doubt, the open copy stays.
/// </summary>
public class PasswordChangeTests : IClassFixture<VaultTests.Keys>, IDisposable
{
    private sealed class Crash : Exception;

    private static readonly DateTime Stamp = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);
    private readonly VaultTests.Keys _keys;
    private readonly AppConfig _config = new();
    private readonly ProfileInfo _p = new() { Id = "p1", Name = "Work", CreatedUtc = Stamp };
    private string Dir => ProfileStore.ProfileDir(_p.Id);
    private string Web => ProfileStore.PlainWebDir(_p);
    private string DataVault => ProfileStore.DataVaultPath(_p.Id);
    private string WebVault => ProfileStore.WebVaultPath(_p.Id);
    private string MarkFile => Path.Combine(ProfileStore.WebRoot, "p1.change.json");

    public PasswordChangeTests(VaultTests.Keys keys)
    {
        _keys = keys;
        TestData.ClearStore();
        Store.LoadProblem = null; // could be left over from the tests of corrupted settings
        _config.Profiles.RemoveAll(p => p.Id == "p1");
        _config.Profiles.Add(_p);
        TestData.WriteText(Dir, "profile.json", "{\"a\":1}");
        TestData.WriteText(Dir, "icons/s.png", "icon");
        TestData.WriteText(Dir, "avatar.png", "face");
        TestData.WriteText(Web, "EBWebView/Default/Cookies", "logins");
        Store.SaveChecked(_config);
    }

    public void Dispose()
    {
        PasswordChange.Checkpoint = null;
        Store.LoadProblem = null;
    }

    private void Set()
    {
        PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
        _p.Crypto = _keys.Crypto;
        Store.SaveChecked(_config);
        PasswordChange.Checkpoint?.Invoke("settings");
        PasswordChange.Finish(_p);
    }

    private void Remove()
    {
        PasswordChange.Unseal(_p, _keys.Private);
        _p.Crypto = null;
        Store.SaveChecked(_config);
        PasswordChange.Checkpoint?.Invoke("settings");
        PasswordChange.Finish(_p);
    }

    [Fact]
    public void Background_page_hung_at_start_so_the_password_is_not_set_and_data_is_untouched()
    {
        // The profile is no longer waited for, but WebView2 may still start an engine in its folder: open logins would appear there after encryption.
        using (EngineFolders.Open(Web))
            Assert.Throws<IOException>(() => PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero));
        Assert.True(File.Exists(Path.Combine(Web, "EBWebView", "Default", "Cookies")));
        Assert.True(File.Exists(Path.Combine(Dir, "profile.json")));
        Assert.False(File.Exists(DataVault));
        Set();
        AssertSealed();
    }

    /// <summary>The program crashed at step <paramref name="step"/> (counting from zero); false — there are not that many steps.</summary>
    private static bool CrashAt(int step, Action change)
    {
        var n = 0;
        PasswordChange.Checkpoint = _ => { if (n++ == step) throw new Crash(); };
        try { change(); return false; }
        catch (Crash) { return true; }
        finally { PasswordChange.Checkpoint = null; }
    }

    /// <summary>The next start of the program: the profile is as recorded in the settings.</summary>
    private ProfileInfo Restart()
    {
        PasswordChange.SettleAll();
        return Store.Load().Profiles.Single(p => p.Id == "p1");
    }

    private void AssertSealed()
    {
        var data = ProfileVault.ReadFiles(DataVault, _keys.Private);
        Assert.Equal(["icons/s.png", "profile.json"], data.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("icon", Encoding.UTF8.GetString(data["icons/s.png"]));
        Assert.Equal("logins", Encoding.UTF8.GetString(ProfileVault.ReadFiles(WebVault, _keys.Private)["EBWebView/Default/Cookies"]));
    }

    private void AssertOpen()
    {
        Assert.Equal("{\"a\":1}", File.ReadAllText(Path.Combine(Dir, "profile.json")));
        Assert.Equal("icon", File.ReadAllText(Path.Combine(Dir, "icons", "s.png")));
        Assert.Equal("logins", File.ReadAllText(Path.Combine(Web, "EBWebView", "Default", "Cookies")));
    }

    private void AssertNoOpen()
    {
        Assert.Equal(["avatar.png", "data.vault"], Directory.GetFiles(Dir, "*", SearchOption.AllDirectories).Select(Path.GetFileName).Order(StringComparer.Ordinal));
        Assert.False(Directory.Exists(Path.Combine(ProfileStore.WebRoot, "p1")));
    }

    private void AssertClean(ProfileInfo p)
    {
        if (p.HasPassword) { AssertSealed(); AssertNoOpen(); }
        else
        {
            AssertOpen();
            Assert.False(File.Exists(DataVault) || File.Exists(WebVault));
        }
        Assert.False(File.Exists(MarkFile));
        Assert.Equal("face", File.ReadAllText(Path.Combine(Dir, "avatar.png")));
    }

    [Fact]
    public void There_and_back()
    {
        Set();
        AssertClean(Restart());
        Assert.True(_p.HasPassword);
        Remove();
        AssertClean(Restart());
        Assert.False(_p.HasPassword);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Crashed_at_any_step_and_the_start_finishes_or_rolls_back(bool sets)
    {
        var results = new HashSet<bool>();
        var steps = 0;
        for (; ; steps++)
        {
            TestData.ClearStore();
            _p.Crypto = null;
            TestData.WriteText(Dir, "profile.json", "{\"a\":1}");
            TestData.WriteText(Dir, "icons/s.png", "icon");
            TestData.WriteText(Dir, "avatar.png", "face");
            TestData.WriteText(Web, "EBWebView/Default/Cookies", "logins");
            Store.SaveChecked(_config);
            if (!sets) Set();
            if (!CrashAt(steps, sets ? Set : Remove)) break;
            var p = Restart();
            AssertClean(p);
            results.Add(p.HasPassword);
        }
        Assert.True(steps > 8, "steps: " + steps);
        Assert.Equal(2, results.Count); // there were both rollbacks and completions
    }

    [Fact]
    public void Broken_archive_leaves_the_open_copy()
    {
        foreach (var vault in new[] { DataVault, WebVault })
        {
            Assert.True(CrashAt(0, () =>
            {
                PasswordChange.Checkpoint = null;
                PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
                _p.Crypto = _keys.Crypto;
                Store.SaveChecked(_config);
                throw new Crash();
            }));
            var bytes = File.ReadAllBytes(vault);
            bytes[bytes.Length / 2] ^= 1;
            File.WriteAllBytes(vault, bytes);
            Restart();
            if (vault == DataVault) Assert.True(File.Exists(Path.Combine(Dir, "profile.json")));
            else Assert.True(File.Exists(Path.Combine(Web, "EBWebView", "Default", "Cookies")));
            Assert.True(File.Exists(MarkFile));

            TestData.ClearStore();
            _p.Crypto = null;
            TestData.WriteText(Dir, "profile.json", "{\"a\":1}");
            TestData.WriteText(Web, "EBWebView/Default/Cookies", "logins");
            Store.SaveChecked(_config);
        }
    }

    [Fact]
    public void Open_data_newer_than_the_archive_or_without_a_mark_stays()
    {
        PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
        _p.Crypto = _keys.Crypto;
        Store.SaveChecked(_config);
        File.SetLastWriteTimeUtc(Path.Combine(Dir, "profile.json"), DateTime.UtcNow.AddMinutes(5));
        File.SetLastWriteTimeUtc(Path.Combine(Web, "EBWebView", "Default", "Cookies"), DateTime.UtcNow.AddMinutes(5));
        Restart();
        AssertOpen();
        File.Delete(MarkFile);
        Restart();
        AssertOpen();
        AssertSealed();
    }

    [Fact]
    public void Locked_file_is_removed_at_the_next_start_even_if_the_profile_was_already_used()
    {
        using (new FileStream(Path.Combine(Dir, "icons", "s.png"), FileMode.Open, FileAccess.Read, FileShare.Read)) Set();
        Assert.True(File.Exists(Path.Combine(Dir, "icons", "s.png")));
        Assert.True(PasswordChange.IsUnfinished("p1"));
        // The profile was opened with the password, it rewrote the archive — more than once.
        for (var i = 0; i < 3; i++)
        {
            var files = VaultFiles.Open(_p, _keys.Private);
            files.Write("new", [(byte)i]);
            Assert.True(files.Close());
        }
        Restart();
        AssertNoOpen();
        Assert.False(File.Exists(MarkFile));
        Assert.Equal([2], ProfileVault.ReadFiles(DataVault, _keys.Private)["new"]);
    }

    [Fact]
    public void Settings_went_back_to_old_ones_and_nothing_is_deleted()
    {
        using (new FileStream(Path.Combine(Dir, "icons", "s.png"), FileMode.Open, FileAccess.Read, FileShare.Read)) Set();
        _p.Crypto = null; // config.json from an old copy: as if there were no password
        Store.SaveChecked(_config);
        Restart();
        AssertSealed();
        Assert.True(File.Exists(MarkFile));
    }

    [Fact]
    public void Settings_from_a_backup_copy_mean_nothing_is_touched()
    {
        PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
        File.WriteAllText(Path.Combine(Store.Dir, "config.json"), "{");
        PasswordChange.SettleAll();
        AssertOpen();
        AssertSealed();
        PasswordChange.SettleAll(); // the second time Store.Load already says Ok
        AssertSealed();
    }

    [Fact]
    public void Without_room_for_the_last_session_the_password_is_not_removed()
    {
        Set();
        var files = VaultFiles.Open(_p, _keys.Private);
        files.Write("new", [1]);
        using (new FileStream(DataVault, FileMode.Open, FileAccess.Read, FileShare.Read)) // the archive cannot be written
        {
            Assert.False(files.Close());
            Assert.True(VaultFiles.HasPending);
            Assert.Throws<IOException>(() => PasswordChange.Unseal(_p, _keys.Private));
            Assert.True(VaultFiles.HasPending);
        }
        VaultFiles.FlushPending();
        Assert.False(VaultFiles.HasPending);
        PasswordChange.Settle(_p);
        AssertNoOpen();
        Assert.Equal([1], ProfileVault.ReadFiles(DataVault, _keys.Private)["new"]);
    }

    [Fact]
    public void Mark_goes_with_the_profile_and_does_not_reveal_file_names()
    {
        PasswordChange.Seal(_p, _keys.Crypto, _keys.Private, TimeSpan.Zero);
        Assert.DoesNotContain("s.png", File.ReadAllText(MarkFile));
        Assert.Equal(Stamp, File.GetLastWriteTimeUtc(MarkFile));
        ProfileStore.DeleteAll(_p);
        Assert.Empty(Directory.GetFileSystemEntries(ProfileStore.WebRoot));
    }

    [Fact]
    public void Deleted_profile_with_a_locked_file_is_finished_off_by_the_next_start()
    {
        var cookies = Path.Combine(Web, "EBWebView", "Default", "Cookies");
        using (File.Open(cookies, FileMode.Open, FileAccess.Read, FileShare.None)) ProfileStore.DeleteAll(_p);
        Assert.True(File.Exists(cookies));
        Assert.False(Directory.Exists(Dir));

        // The settings still remember the profile — it came back: do not touch it, remove the mark.
        File.Copy(Path.Combine(ProfileStore.WebRoot, "p1.deleted"), Path.Combine(ProfileStore.WebRoot, "p2.deleted"));
        TestData.WriteText(ProfileStore.ProfileDir("p2"), "profile.json", "{}");
        _config.Profiles.Remove(_p);
        _config.Profiles.Add(new ProfileInfo { Id = "p2" });
        Store.SaveChecked(_config);
        PasswordChange.SettleAll();
        Assert.Empty(Directory.GetFileSystemEntries(ProfileStore.WebRoot));
        Assert.True(File.Exists(Path.Combine(ProfileStore.ProfileDir("p2"), "profile.json")));
        ProfileStore.DeleteAll(new ProfileInfo { Id = "p2" });
    }

    [Fact]
    public void Start_does_not_touch_a_profile_folder_without_a_deletion_mark()
    {
        _config.Profiles.Remove(_p);
        Store.SaveChecked(_config);
        PasswordChange.SettleAll();
        AssertOpen();
    }

    [Fact]
    public void Finishing_the_deletion_does_not_trust_settings_from_a_backup()
    {
        File.WriteAllText(Path.Combine(ProfileStore.WebRoot, "p1.deleted"), "");
        _config.Profiles.Remove(_p);
        Store.SaveChecked(_config);
        Store.SaveChecked(_config);
        File.WriteAllText(Path.Combine(Store.Dir, "config.json"), "{broken");
        PasswordChange.SettleAll();
        AssertOpen();
    }

    [Fact]
    public void Deleted_profile_whose_folder_the_engine_is_still_opening_is_finished_off_by_the_next_start()
    {
        var mark = Path.Combine(ProfileStore.WebRoot, "p1.deleted");
        using (EngineFolders.Open(Web)) ProfileStore.DeleteAll(_p);
        Assert.True(File.Exists(mark));
        Assert.False(Directory.Exists(Dir));
        // The hung engine started after all and created the folder anew.
        TestData.WriteText(Web, "Local State", "{}");
        _config.Profiles.Remove(_p);
        Store.SaveChecked(_config);
        PasswordChange.SettleAll();
        Assert.Empty(Directory.GetFileSystemEntries(ProfileStore.WebRoot));
    }

    [Fact]
    public void Profile_came_back_after_deletion_while_the_folder_was_opening_and_its_data_is_intact()
    {
        using (EngineFolders.Open(Web)) ProfileStore.DeleteAll(_p);
        TestData.WriteText(Web, "Local State", "{}");
        TestData.WriteText(Dir, "profile.json", "{}");
        Store.SaveChecked(_config); // "Keep": the profile is in the list again
        PasswordChange.SettleAll();
        Assert.True(File.Exists(Path.Combine(Web, "Local State")));
        Assert.True(File.Exists(Path.Combine(Dir, "profile.json")));
        Assert.False(File.Exists(Path.Combine(ProfileStore.WebRoot, "p1.deleted")));
    }

    [Fact]
    public void Opening_another_profiles_folder_does_not_hold_back_the_mark()
    {
        using (EngineFolders.Open(ProfileStore.PlainWebDir(new ProfileInfo { Id = "p11" }))) ProfileStore.DeleteAll(_p);
        Assert.False(File.Exists(Path.Combine(ProfileStore.WebRoot, "p1.deleted")));
    }
}
