using System.IO.Compression;

namespace MyBrowser.UnitTests;

/// <summary>The incognito template: a session takes a copy, nothing goes back, an extra template is deleted.</summary>
public class IncognitoTemplateTests
{
    private const string Id = "p1", Extension = @"EBWebView\WV2Profile_main\Secure Preferences", Visited = @"EBWebView\WV2Profile_main\History";
    private static readonly IncognitoTemplate.Contents Contents = new(new() { ["ext"] = "1.0_a" }, "157.1");

    private static string New()
    {
        var folder = IncognitoFolders.NewPath();
        IncognitoFolders.Create(folder, IncognitoStorage.TempFolder, f => Directory.CreateDirectory(f));
        return folder;
    }

    private static bool Publish(string id = Id, string text = "installed", Func<bool>? allowed = null)
    {
        var folder = New();
        TestData.WriteText(folder, Extension, text);
        TestData.WriteText(folder, @"EBWebView\WV2Profile_main\Cache\Cache_Data\data_1", "cache");
        TestData.WriteText(folder, @"EBWebView\WV2Profile_main\Service Worker\ScriptCache\f", "code");
        TestData.WriteText(folder, @"EBWebView\lockfile", "");
        return IncognitoTemplate.Publish(folder, id, Contents, allowed ?? (() => true));
    }

    private static List<string> Left() => Directory.GetDirectories(IncognitoFolders.Root).Select(f => Path.GetFileName(f)).Order().ToList();

    [Fact]
    public void What_was_visited_in_a_session_is_seen_neither_by_the_template_nor_by_the_next_session()
    {
        TestData.ClearStore();
        Assert.True(Publish());
        Assert.True(IncognitoTemplate.Refill(Id, IncognitoFolders.NewPath(), () => true));
        foreach (var spare in new[] { true, false }) // the first session is from the spare copy, the second straight from the template
        {
            Assert.Equal(spare, Directory.Exists(IncognitoTemplate.SparePathOf(Id)));
            var session = New();
            Assert.True(IncognitoTemplate.Take(Id, session, ["ext"])!.Matches(Contents.Extensions, Contents.Engine));
            Assert.False(Directory.Exists(IncognitoTemplate.SparePathOf(Id)));
            Assert.Equal("installed", File.ReadAllText(Path.Combine(session, Extension)));
            Assert.False(File.Exists(Path.Combine(session, Visited)));
            TestData.WriteText(session, Visited, "https://incognito-only.test/");
            File.WriteAllText(Path.Combine(session, Extension), "https://incognito-only.test/");
            if (spare) Assert.True(IncognitoFolders.Remove(session, TimeSpan.Zero)); // the second one was left by a crashed program
        }
        IncognitoFolders.CleanUp(wait: TimeSpan.Zero);
        Assert.Equal(["t-" + Id], Left());
        Assert.DoesNotContain(Directory.GetFiles(IncognitoFolders.Root, "*", SearchOption.AllDirectories), f => TestData.Contains(File.ReadAllBytes(f), "incognito-only"));
    }

    [Fact]
    public void Template_has_no_caches_but_has_extension_service_workers()
    {
        TestData.ClearStore();
        Publish();
        var profile = Path.Combine(IncognitoTemplate.PathOf(Id), "EBWebView", "WV2Profile_main");
        Assert.False(Directory.Exists(Path.Combine(profile, "Cache")));
        Assert.False(File.Exists(Path.Combine(IncognitoTemplate.PathOf(Id), "EBWebView", "lockfile")));
        Assert.True(File.Exists(Path.Combine(profile, "Service Worker", "ScriptCache", "f")));
    }

    [Fact]
    public void New_template_replaces_the_previous_one_together_with_the_spare_copy()
    {
        TestData.ClearStore();
        Publish();
        IncognitoTemplate.Refill(Id, IncognitoFolders.NewPath(), () => true);
        var extra = IncognitoFolders.NewPath();
        Assert.False(IncognitoTemplate.Refill(Id, extra, () => true)); // there is a spare already
        Assert.False(Directory.Exists(extra));
        Assert.True(Publish(text: "updated"));
        Assert.Equal(["t-" + Id], Left());
        var session = New();
        IncognitoTemplate.Take(Id, session, ["ext"]);
        Assert.Equal("updated", File.ReadAllText(Path.Combine(session, Extension)));
    }

    [Fact]
    public void Without_a_template_and_with_an_unfinished_one_the_session_folder_stays_new()
    {
        TestData.ClearStore();
        var session = New();
        Assert.Null(IncognitoTemplate.Take(Id, session, ["ext"]));
        Assert.Contains("background_mode", File.ReadAllText(Path.Combine(session, "EBWebView", "Local State")));
        TestData.WriteText(IncognitoTemplate.PathOf(Id), Extension, "no mark");
        Assert.Null(IncognitoTemplate.Take(Id, session, ["ext"]));
        Assert.False(File.Exists(Path.Combine(session, Extension)));
        Assert.False(IncognitoTemplate.Refill(Id, IncognitoFolders.NewPath(), () => true));
        Assert.True(Publish()); // the leftover does not get in the way
        Assert.Null(IncognitoTemplate.Take(Id, session, ["other"])); // an extension of the template was unchecked
        Assert.False(File.Exists(Path.Combine(session, Extension)));
    }

    [Fact]
    public void Template_file_is_locked_and_the_session_starts_with_a_new_folder()
    {
        TestData.ClearStore();
        Publish();
        var session = New();
        using (new FileStream(Path.Combine(IncognitoTemplate.PathOf(Id), Extension), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Null(IncognitoTemplate.Take(Id, session, ["ext"]));
        Assert.Equal(["Local State"], Directory.GetFiles(session, "*", SearchOption.AllDirectories).Select(Path.GetFileName));
        Assert.NotNull(IncognitoTemplate.Take(Id, session, ["ext"]));
    }

    [Fact]
    public void Password_protected_and_deleted_profiles_keep_no_template()
    {
        TestData.ClearStore();
        Assert.False(Publish(allowed: () => false)); // the password was set while it was being built
        Assert.False(Directory.Exists(IncognitoTemplate.PathOf(Id)));

        var (crypto, _) = ProfileVault.Create("password");
        Publish();
        IncognitoTemplate.Refill(Id, IncognitoFolders.NewPath(), () => true);
        Assert.False(IncognitoTemplate.Refill(Id, IncognitoFolders.NewPath(), () => false));
        PasswordChange.Finish(new ProfileInfo { Id = Id, Name = "x", Crypto = crypto });
        Assert.DoesNotContain(Left(), f => f.EndsWith(Id));

        Publish("p2");
        IncognitoTemplate.Refill("p2", IncognitoFolders.NewPath(), () => true);
        ProfileStore.DeleteAll(new ProfileInfo { Id = "p2", Name = "x" });
        Assert.DoesNotContain(Left(), f => f.EndsWith("p2"));
    }

    [Fact]
    public void Startup_removes_templates_of_foreign_profiles_and_leaves_the_rest()
    {
        TestData.ClearStore();
        Publish();
        Publish("gone");
        TestData.WriteText(Path.Combine(IncognitoFolders.Root, "other"), "f", "x");
        IncognitoTemplate.CleanUp([Id]);
        IncognitoFolders.CleanUp(wait: TimeSpan.Zero);
        Assert.Contains("t-" + Id, Left());
        Assert.Contains("other", Left());
        Assert.DoesNotContain("t-gone", Left());
        Assert.False(IncognitoFolders.Remove(IncognitoTemplate.PathOf(Id), TimeSpan.Zero)); // session cleanup does not delete it
    }

    [Fact]
    public void Template_does_not_go_into_an_export()
    {
        TestData.ClearStore();
        Publish();
        var zip = Path.Combine(TestData.NewFolder(), "e.zip");
        DataTransfer.Export(zip);
        using var archive = ZipFile.OpenRead(zip);
        Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains(IncognitoFolders.RootName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Template_needs_updating_when_extensions_their_copies_or_the_engine_changed()
    {
        Assert.True(Contents.Matches(new Dictionary<string, string> { ["ext"] = "1.0_a" }, "157.1"));
        Assert.False(Contents.Matches(new Dictionary<string, string> { ["ext"] = "1.1_b" }, "157.1"));
        Assert.False(Contents.Matches(new Dictionary<string, string> { ["ext"] = "1.0_a" }, "158.0"));
        Assert.False(Contents.Matches(new Dictionary<string, string> { ["ext"] = "1.0_a", ["new"] = "1" }, "157.1"));
        Assert.False(Contents.Matches(new Dictionary<string, string>(), "157.1"));

        var data = new ProfileData();
        data.Extensions["yes"] = new() { Enabled = true, Incognito = true };
        data.Extensions["off"] = new() { Enabled = false, Incognito = true };
        data.Extensions["not-allowed"] = new() { Enabled = true };
        data.Extensions["forbids"] = new() { Enabled = true, Incognito = true };
        data.Extensions["lost"] = new() { Enabled = true, Incognito = true };
        Assert.Equal([new("yes", "yes-1")], IncognitoExtensions.Wanted(data, id => id == "lost" ? null : id == "forbids", id => id + "-1"));
    }
}
