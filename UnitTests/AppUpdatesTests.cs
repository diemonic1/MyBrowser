using System.IO.Compression;

namespace MyBrowser.UnitTests;

public class AppUpdatesTests
{
    private static JsonObject Release(string tag, string asset = "MyBrowser.zip", bool draft = false, bool prerelease = false) => new()
    {
        ["tag_name"] = tag, ["draft"] = draft, ["prerelease"] = prerelease, ["body"] = "- One\n- Two\n", ["html_url"] = "https://github.com/x/" + tag,
        ["published_at"] = "2026-12-29T11:35:24Z",
        ["assets"] = new JsonArray(new JsonObject { ["name"] = asset, ["size"] = 5, ["digest"] = "sha256:ABCD", ["browser_download_url"] = "https://github.com/x/" + asset }),
    };

    private static AppRelease? Newest(params JsonObject[] releases) => AppUpdates.Newest(new JsonArray([.. releases]).ToJsonString());

    [Fact]
    public void The_newest_version_wins_whatever_the_order() =>
        Assert.Equal(new Version(2, 0, 200), Newest(Release("windows-v2.0.99"), Release("windows-v2.0.200"), Release("windows-v2.0.100"))!.Version);

    [Fact]
    public void Releases_of_another_client_are_not_ours()
    {
        Assert.Null(Newest(Release("android-v9.0.1", "MyBrowser.apk"), Release("v9.0.1"), Release("windows-vNext")));
        Assert.Equal(new Version(2, 0, 1), Newest(Release("android-v9.0.1"), Release("windows-v2.0.1"))!.Version);
    }

    [Fact]
    public void Unfinished_releases_are_skipped() => Assert.Null(Newest(
        Release("windows-v2.0.5", draft: true), Release("windows-v2.0.6", prerelease: true), Release("windows-v2.0.7", "notes.txt")));

    [Fact]
    public void Everything_the_window_needs_is_read()
    {
        var r = Newest(Release("windows-v2.0.5"))!;
        Assert.Equal("- One\n- Two", r.Notes);
        Assert.Equal("ABCD", r.Sha256);
        Assert.Equal("https://github.com/x/MyBrowser.zip", r.PackageUrl);
        Assert.Equal(new DateTime(2026, 12, 29, 11, 35, 24, DateTimeKind.Utc), r.PublishedUtc);
    }

    [Fact]
    public void No_releases_yet() => Assert.Null(Newest());

    /// <summary>An installed program with a file of an old version and the user's own file, and a new one unpacked next to it.</summary>
    private static (string Exe, string NewExe) Installed()
    {
        var root = TestData.NewFolder();
        TestData.WriteText(root, "MyBrowser.exe", "old exe");
        TestData.WriteText(root, "app/MyBrowser.dll", "old dll");
        TestData.WriteText(root, "app/Assets/gone.txt", "old only");
        TestData.WriteText(root, "folder.ico", "user");
        var fresh = Path.Combine(root, ".mybrowser-update", "new", "MyBrowser");
        TestData.WriteText(fresh, "MyBrowser.exe", "new exe");
        TestData.WriteText(fresh, "app/MyBrowser.dll", "new dll");
        TestData.WriteText(fresh, "app/Locales/en.json", "new only");
        return (Path.Combine(root, "MyBrowser.exe"), Path.Combine(fresh, "MyBrowser.exe"));
    }

    private static string Read(string exe, string file) => File.ReadAllText(Path.Combine(Path.GetDirectoryName(exe)!, file));

    [Fact]
    public void The_program_is_replaced_and_the_users_files_stay()
    {
        var (exe, fresh) = Installed();
        // A library loaded by a process: it cannot be deleted or written, only moved.
        using (new FileStream(Path.Combine(Path.GetDirectoryName(exe)!, "app", "MyBrowser.dll"), FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            AppUpdates.Replace(fresh, exe);
        Assert.Equal("new exe", Read(exe, "MyBrowser.exe"));
        Assert.Equal("new dll", Read(exe, "app/MyBrowser.dll"));
        Assert.Equal("new only", Read(exe, "app/Locales/en.json"));
        Assert.Equal("user", Read(exe, "folder.ico"));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "app", "Assets", "gone.txt")));
        AppUpdates.CleanUp(exe);
        Assert.False(Directory.Exists(AppUpdates.WorkFolder(exe)));
    }

    [Fact]
    public void A_renamed_exe_keeps_its_name()
    {
        var (exe, fresh) = Installed();
        var renamed = Path.Combine(Path.GetDirectoryName(exe)!, "Browser.exe");
        File.Move(exe, renamed);
        AppUpdates.Replace(fresh, renamed);
        Assert.Equal("new exe", File.ReadAllText(renamed));
        Assert.False(File.Exists(exe));
    }

    [Fact]
    public void A_program_renamed_in_a_new_version_still_updates_the_old_one()
    {
        var folder = TestData.NewFolder();
        var some = Directory.GetFiles(AppContext.BaseDirectory, "*.exe").First(f => System.Diagnostics.FileVersionInfo.GetVersionInfo(f).FileVersion is { Length: > 0 });
        TestData.WriteText(folder, "p/Other/app/Other.dll", "new dll");
        File.Copy(some, Path.Combine(folder, "p", "Other", "Other.exe"));
        var package = Path.Combine(folder, "a.zip");
        ZipFile.CreateFromDirectory(Path.Combine(folder, "p"), package);
        var fresh = AppUpdates.Unpack(package, Path.Combine(folder, "1"), new Version(0, 0, 0));
        Assert.Equal("Other.exe", Path.GetFileName(fresh));

        var (exe, _) = Installed();
        AppUpdates.Replace(fresh, exe);
        Assert.Equal(new FileInfo(some).Length, new FileInfo(exe).Length);
        Assert.Equal("new dll", Read(exe, "app/Other.dll"));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "app", "MyBrowser.dll")));
    }

    [Fact]
    public void On_a_failure_the_previous_version_is_put_back()
    {
        var (exe, fresh) = Installed();
        // The exe is replaced last, so by then everything else is already new.
        using (new FileStream(exe, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.ThrowsAny<IOException>(() => AppUpdates.Replace(fresh, exe));
        Assert.Equal("old exe", Read(exe, "MyBrowser.exe"));
        Assert.Equal("old dll", Read(exe, "app/MyBrowser.dll"));
        Assert.Equal("old only", Read(exe, "app/Assets/gone.txt"));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(exe)!, "app", "Locales", "en.json")));
    }

    [Fact]
    public void A_wrong_archive_is_refused()
    {
        var folder = TestData.NewFolder();
        var broken = TestData.NewFile("a.zip", "not a zip");
        Assert.Throws<BadPackageException>(() => AppUpdates.Unpack(broken, Path.Combine(folder, "1"), new Version(2, 0, 0)));

        TestData.WriteText(folder, "p/MyBrowser/MyBrowser.exe", "no version inside");
        var noLibrary = Path.Combine(folder, "b.zip");
        ZipFile.CreateFromDirectory(Path.Combine(folder, "p"), noLibrary);
        Assert.Throws<BadPackageException>(() => AppUpdates.Unpack(noLibrary, Path.Combine(folder, "2"), new Version(2, 0, 0)));

        TestData.WriteText(folder, "p/MyBrowser/app/MyBrowser.dll", "");
        var noVersion = Path.Combine(folder, "c.zip");
        ZipFile.CreateFromDirectory(Path.Combine(folder, "p"), noVersion);
        Assert.Throws<BadPackageException>(() => AppUpdates.Unpack(noVersion, Path.Combine(folder, "3"), new Version(2, 0, 0)));
    }
}
