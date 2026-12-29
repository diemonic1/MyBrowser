namespace MyBrowser.UnitTests;

public class IncognitoExtensionTests
{
    private const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", Gone = "cccccccccccccccccccccccccccccccc";

    private static bool? Free(string id) => id == Gone ? null : false;

    private static ProfileData Profile(params (string Id, bool Enabled, bool Incognito)[] list)
    {
        var data = new ProfileData();
        foreach (var (id, enabled, incognito) in list) data.Extensions[id] = new ExtensionProfileState { Enabled = enabled, Incognito = incognito };
        return data;
    }

    [Fact]
    public void By_default_an_extension_is_not_allowed_in_incognito()
    {
        Assert.False(new ExtensionProfileState { Enabled = true }.Incognito);
        Assert.False(JsonSerializer.Deserialize<ExtensionProfileState>("""{"Enabled":true}""")!.Incognito);
        Assert.False(IncognitoExtensions.AnyAllowed(Profile((A, true, false)), Free));
    }

    [Fact]
    public void Only_enabled_and_allowed_one_works()
    {
        Assert.True(IncognitoExtensions.IsAllowed(new() { Enabled = true, Incognito = true }, forbids: false));
        Assert.False(IncognitoExtensions.IsAllowed(new() { Enabled = false, Incognito = true }, forbids: false));
        Assert.False(IncognitoExtensions.IsAllowed(new() { Enabled = true, Incognito = true, Hidden = true }, forbids: false));
        Assert.False(IncognitoExtensions.IsAllowed(new() { Enabled = true, Incognito = true }, forbids: true));
        Assert.False(IncognitoExtensions.IsAllowed(null, forbids: false));
    }

    [Fact]
    public void Session_storage_method_depends_on_permissions()
    {
        Assert.True(IncognitoExtensions.AnyAllowed(Profile((A, true, false), (B, true, true)), Free));
        Assert.False(IncognitoExtensions.AnyAllowed(Profile((B, true, true)), _ => true));
        Assert.False(IncognitoExtensions.AnyAllowed(Profile((Gone, true, true)), Free));
        Assert.False(IncognitoExtensions.AnyAllowed(null, Free));
        var paused = Profile((B, true, true));
        paused.ExtensionsPaused = true;
        Assert.False(IncognitoExtensions.AnyAllowed(paused, Free));
    }

    [Fact]
    public void Session_repeats_the_profile_and_the_profile_does_not_change()
    {
        var profile = Profile((A, true, true), (B, true, false));
        var session = new Dictionary<string, ExtensionProfileState>();
        Assert.True(IncognitoExtensions.Apply(session, profile, Free));
        Assert.Equal([A], session.Keys);
        Assert.True(session[A] is { Enabled: true, Hidden: false });
        Assert.NotSame(profile.Extensions[A], session[A]);
        session[A].Folder = "1.0";
        Assert.False(IncognitoExtensions.Apply(session, profile, Free));
        Assert.Null(profile.Extensions[A].Folder);

        profile.Extensions[A].Incognito = false;
        Assert.True(IncognitoExtensions.Apply(session, profile, Free));
        Assert.True(session[A] is { Enabled: false, Hidden: true }); // removed together with the data
    }

    [Fact]
    public void Another_profile_with_its_own_permissions()
    {
        var session = new Dictionary<string, ExtensionProfileState>();
        IncognitoExtensions.Apply(session, Profile((A, true, true)), Free);
        IncognitoExtensions.Apply(session, null, Free);
        Assert.True(session[A].Hidden);
        IncognitoExtensions.Apply(session, Profile((A, false, true), (B, true, true)), Free);
        Assert.True(session[A].Hidden);
        Assert.True(session[B] is { Enabled: true, Hidden: false });
    }

    [Fact]
    public void Incognito_ban_in_the_manifest()
    {
        ManifestInfo Read(string extra)
        {
            var folder = TestData.NewFolder();
            TestData.WriteText(folder, "manifest.json", "{\"manifest_version\":3,\"name\":\"x\",\"version\":\"1\"" + extra + "}");
            return ExtensionPackage.ReadInfo(folder);
        }
        Assert.True(Read(",\"incognito\":\"not_allowed\"").ForbidsIncognito);
        Assert.False(Read(",\"incognito\":\"split\"").ForbidsIncognito);
        Assert.False(Read("").ForbidsIncognito);
    }

    private static string Data(string dir, string kind = "Local Extension Settings") => Path.Combine(dir, kind, A);

    [Fact]
    public void Extension_data_is_copied_and_the_profile_is_only_read()
    {
        var (from, to) = (TestData.NewFolder(), TestData.NewFolder());
        TestData.WriteText(Data(from), "CURRENT", "MANIFEST-1");
        TestData.WriteText(Data(from), "LOCK", "");
        TestData.WriteText(Data(from), "000003.log", "settings");
        TestData.WriteText(Data(to), "old.ldb", "foreign");
        // The file is opened by the engine: that does not prevent reading it.
        using (var live = new FileStream(Path.Combine(Data(from), "000003.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.True(ExtensionImport.CopyData(from, A, to));
        Assert.Equal(["000003.log", "CURRENT"], Directory.GetFiles(Data(to)).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
        Assert.Equal("settings", File.ReadAllText(Path.Combine(Data(to), "000003.log")));
        Assert.Equal(3, Directory.GetFiles(Data(from)).Length);
    }

    [Fact]
    public void Nothing_to_copy_or_too_much_stays_empty()
    {
        var (from, to) = (TestData.NewFolder(), TestData.NewFolder());
        Assert.False(ExtensionImport.CopyData(from, A, to));
        TestData.WriteText(Data(from), "000003.log", new string('x', 100));
        Assert.False(ExtensionImport.CopyData(from, A, to, maxBytes: 50));
        Assert.False(ExtensionImport.CopyData(from, "..\\..", to));
        Assert.False(Directory.Exists(Data(to)));
    }

    [Fact]
    public void Locked_file_does_not_leave_half_of_the_copy()
    {
        var (from, to) = (TestData.NewFolder(), TestData.NewFolder());
        TestData.WriteText(Data(from), "000003.log", "a");
        TestData.WriteText(Data(from), "000004.ldb", "b");
        using (new FileStream(Path.Combine(Data(from), "000004.ldb"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(ExtensionImport.CopyData(from, A, to));
        Assert.False(Directory.Exists(Data(to)));
    }

    [Fact]
    public void Data_leftovers_are_removed_before_installation()
    {
        var to = TestData.NewFolder();
        TestData.WriteText(Data(to, "Sync Extension Settings"), "000003.log", "a");
        ExtensionImport.DropData(to, A);
        Assert.False(ExtensionImport.HasData(to, A));
    }

    [Fact]
    public void Addresses_leave_the_file_mark_and_the_warning_stays()
    {
        var file = TestData.NewFile("f.zip", "data");
        var mark = file + ":Zone.Identifier";
        Assert.True(ZoneMark.RemoveAddresses(file)); // no mark — no new one appears
        Assert.False(File.Exists(mark));
        File.WriteAllText(mark, "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://a.ru/page\r\nHostUrl=https://a.ru/f.zip?token=1\r\n");
        Assert.True(ZoneMark.RemoveAddresses(file));
        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", File.ReadAllText(mark));
        Assert.Equal("data", File.ReadAllText(file));
        Assert.True(ZoneMark.RemoveAddresses(file + ".none"));
    }

    [Fact]
    public void Failed_cleanup_leaves_the_mark_as_it_was()
    {
        var file = TestData.NewFile("f.exe", "x");
        var mark = file + ":Zone.Identifier";
        const string text = "[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://a.ru/f.exe\r\n";
        File.WriteAllText(mark, text);
        using (new FileStream(mark, FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.False(ZoneMark.RemoveAddresses(file, attempts: 1));
        Assert.Equal(text, File.ReadAllText(mark));
    }

    [Theory]
    [InlineData("[ZoneTransfer]\nZoneId=4\nHostUrl=https://a.ru", "4")]
    [InlineData("[ZoneTransfer]\r\nHostUrl=https://a.ru", "3")]
    [InlineData("[ZoneTransfer]\r\nZoneId=0", "3")]
    [InlineData("", "3")]
    public void Mark_zone_is_not_weaker_than_internet(string before, string zone) => Assert.Equal("[ZoneTransfer]\r\nZoneId=" + zone + "\r\n", ZoneMark.Clean(before));
}
