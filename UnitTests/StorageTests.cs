using System.IO.Compression;

namespace MyBrowser.UnitTests;

/// <summary>Program files: settings and data are not lost even if a file is corrupted.</summary>
public class StorageTests
{
    private static readonly JsonSerializerOptions Json = new();
    private static string Config => Path.Combine(Store.Dir, "config.json");

    [Fact]
    public void First_launch_gives_default_settings()
    {
        TestData.ClearStore();
        var config = Store.Load(out var state);
        Assert.Equal(StoreState.Missing, state);
        Assert.Equal(UiSettings.DefaultStartUrl, config.Ui.StartUrl);
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public void Settings_are_saved_and_read()
    {
        TestData.ClearStore();
        Store.Save(new AppConfig { LastPlainProfileId = "abc", Ui = { StartUrl = "https://a.ru/" } });
        var config = Store.Load(out var state);
        Assert.Equal((StoreState.Ok, "abc", "https://a.ru/"), (state, config.LastPlainProfileId, config.Ui.StartUrl));
    }

    [Fact]
    public void Corrupted_settings_are_taken_from_the_copy_and_not_thrown_away()
    {
        TestData.ClearStore();
        Store.Save(new AppConfig { LastPlainProfileId = "first" });
        Store.Save(new AppConfig { LastPlainProfileId = "second" });
        File.WriteAllText(Config, "\0\0\0");
        Assert.Equal("first", Store.Load(out var state).LastPlainProfileId);
        Assert.Equal(StoreState.FromBackup, state);
        Assert.Single(Directory.GetFiles(Store.Dir, "config.json.broken-*"));
    }

    [Fact]
    public void Everything_is_corrupted_so_files_are_set_aside_and_settings_reset()
    {
        TestData.ClearStore();
        Directory.CreateDirectory(Store.Dir);
        File.WriteAllText(Config, "{");
        File.WriteAllText(Config + ".bak", "{");
        Store.Load(out var state);
        Assert.Equal(StoreState.Broken, state);
        Assert.Equal(2, Directory.GetFiles(Store.Dir, "*.broken-*").Length);
        Assert.NotNull(Store.LoadProblem);
    }

    [Fact]
    public void Locked_settings_file_is_not_considered_empty()
    {
        TestData.ClearStore();
        Store.Save(new AppConfig());
        using var busy = new FileStream(Config, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<StoreUnreadableException>(() => Store.Load(out _));
    }

    [Fact]
    public void Corrupted_file_does_not_push_out_the_good_copy()
    {
        var files = new FolderFiles(TestData.NewFolder());
        files.WriteText("a.json", "[1]");
        files.WriteText("a.json", "[2]");
        File.WriteAllText(files.PathOf("a.json"), "[cut off in the middle");
        files.WriteText("a.json", "[3]");
        Assert.Equal("[3]", files.ReadText("a.json"));
        Assert.Equal("[1]", File.ReadAllText(files.PathOf("a.json.bak")));
        Assert.Single(Directory.GetFiles(files.Root, "*.broken-*"));
    }

    [Fact]
    public void File_with_a_UTF8_mark_and_a_missing_file_are_read()
    {
        var files = new FolderFiles(TestData.NewFolder());
        File.WriteAllBytes(files.PathOf("bom.json"), [0xEF, 0xBB, 0xBF, .. "[7]"u8]);
        Assert.Equal([7], files.ReadJson<List<int>>("bom.json", Json)!);
        Assert.Null(files.ReadJson<List<int>>("none.json", Json));
        files.WriteText("c.json", "[1]");
        files.WriteText("c.json", "[2]");
        File.Delete(files.PathOf("c.json"));
        Assert.Equal([1], files.ReadJson<List<int>>("c.json", Json)!);
    }

    [Fact]
    public void Old_snapshot_does_not_overwrite_a_new_one()
    {
        var written = new List<string>();
        var old = SaveQueue.Take("key", () => written.Add("old"));
        var fresh = SaveQueue.Take("key", () => written.Add("new"));
        SaveQueue.WriteNow(fresh);
        SaveQueue.Enqueue(old);
        SaveQueue.Flush();
        Assert.Equal(["new"], written);
    }

    [Fact]
    public void Old_data_moves_into_the_main_profile()
    {
        TestData.ClearStore();
        TestData.WriteText(Store.Dir, "bookmarks.json", "[]");
        TestData.WriteText(Store.Dir, "icons/a.png", "x");
        TestData.WriteText(Store.Dir, "profiles/lost/profile.json", "{}");
        var config = new AppConfig { Sites = [new SiteConfig { Id = "s1", Url = "https://a.ru/" }] };
        Assert.True(ProfileStore.Migrate(config));
        Assert.False(ProfileStore.Migrate(config));
        Assert.Equal(["default", "lost"], config.Profiles.Select(p => p.Id));
        Assert.Null(config.Sites);
        var files = new FolderFiles(ProfileStore.ProfileDir("default"));
        Assert.Equal("s1", ProfileStore.LoadData(files).Sites.Single().Id);
        Assert.NotNull(files.Read("bookmarks.json"));
        Assert.NotNull(files.Read("icons/a.png"));
        Assert.False(File.Exists(Path.Combine(Store.Dir, "bookmarks.json")));
    }
}

/// <summary>Export and import of all data as one archive.</summary>
public class DataTransferTests
{
    private static string NewZip() => Path.Combine(TestData.NewFolder(), "data.zip");

    private static void Fill(string mark)
    {
        TestData.ClearStore();
        TestData.WriteText(Store.Dir, "config.json", mark);
        TestData.WriteText(Store.WebDataDir, "WebView2/EBWebView/Default/Cookies", mark);
    }

    private static string Mark() => File.ReadAllText(Path.Combine(Store.Dir, "config.json")) + "+" + File.ReadAllText(Path.Combine(Store.WebDataDir, "WebView2/EBWebView/Default/Cookies"));

    private static string Zip(params (string Name, string Text)[] entries)
    {
        var path = NewZip();
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var (name, text) in entries)
        {
            using var w = new StreamWriter(zip.CreateEntry(name).Open());
            w.Write(text);
        }
        return path;
    }

    [Fact]
    public void Export_and_import_return_the_same_data()
    {
        Fill("old");
        TestData.WriteText(Store.WebDataDir, "WebView2/EBWebView/Default/Cache/big", "cache");
        TestData.WriteText(Store.WebDataDir, "Profiles/w-open/secret", "an unpacked password-protected profile");
        TestData.WriteText(Store.WebDataDir, "ErrorReports/1.json", "{}");
        TestData.WriteText(Store.Dir, "debug-input.log", "temporary mouse log");
        TestData.WriteText(Store.Dir, OpenTrace.FileName, "timings");
        var zip = NewZip();
        DataTransfer.Export(zip);
        using (var archive = ZipFile.OpenRead(zip))
            Assert.Equal(["local/WebView2/EBWebView/Default/Cookies", "manifest.json", "roaming/config.json"], archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));

        Fill("new");
        var backup = DataTransfer.Import(zip);
        Assert.Equal("old+old", Mark());
        Assert.Equal("new", File.ReadAllText(Path.Combine(backup, "config.json"))); // the former one is set aside, not deleted
    }

    [Fact]
    public void Foreign_or_too_new_archive_does_not_touch_the_data()
    {
        Fill("mine");
        Assert.Throws<InvalidDataException>(() => DataTransfer.Import(Zip(("roaming/config.json", "foreign"))));
        Assert.Throws<InvalidDataException>(() => DataTransfer.Import(Zip(("manifest.json", """{"Format":99}"""), ("roaming/config.json", "foreign"))));
        Assert.Equal("mine+mine", Mark());
    }

    [Fact]
    public void Failed_import_brings_everything_back_as_it_was()
    {
        Fill("mine");
        // The name is taken by a file, and further on it is a folder: unpacking breaks off halfway.
        var zip = Zip(("manifest.json", """{"Format":2}"""), ("roaming/config.json", "foreign"), ("roaming/a", "file"), ("roaming/a/b", "folder"));
        Assert.ThrowsAny<Exception>(() => DataTransfer.Import(zip));
        Assert.Equal("mine+mine", Mark());
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(Store.Dir)!, "*.before-import-*"));
    }

    [Fact]
    public void Archive_cannot_write_past_the_data_folder()
    {
        Fill("mine");
        DataTransfer.Import(Zip(("manifest.json", """{"Format":2}"""), ("roaming/../../thief.txt", "x"), ("roaming/config.json", "ok")));
        Assert.Empty(Directory.GetFiles(TestData.Root, "thief.txt", SearchOption.AllDirectories));
        Assert.Equal("ok", File.ReadAllText(Path.Combine(Store.Dir, "config.json")));
    }

    [Fact]
    public void Icon_is_written_even_though_it_is_being_read_right_then()
    {
        var files = new FolderFiles(TestData.NewFolder());
        files.WriteChecked("tab-icons/a.png", [1]);
        var reading = File.Open(files.PathOf("tab-icons/a.png"), FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = Task.Delay(50).ContinueWith(_ => reading.Dispose());
        files.WriteChecked("tab-icons/a.png", [2, 3]);
        Assert.Equal([2, 3], files.Read("tab-icons/a.png"));
        // Locked for long — an error, and the former icon is intact.
        using (File.Open(files.PathOf("tab-icons/a.png"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => files.WriteChecked("tab-icons/a.png", [4]));
        Assert.Equal([2, 3], files.Read("tab-icons/a.png"));
    }

    [Fact]
    public void One_icon_is_written_by_many_at_once()
    {
        var files = new FolderFiles(TestData.NewFolder());
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i => files.WriteChecked("tab-icons/a.png", Enumerable.Repeat((byte)i, 5000).ToArray()));
        var left = files.Read("tab-icons/a.png")!;
        Assert.Equal(5000, left.Length);
        Assert.Single(left.Distinct());
    }
}
