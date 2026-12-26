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
    public void По_умолчанию_расширение_в_инкогнито_не_разрешено()
    {
        Assert.False(new ExtensionProfileState { Enabled = true }.Incognito);
        Assert.False(JsonSerializer.Deserialize<ExtensionProfileState>("""{"Enabled":true}""")!.Incognito);
        Assert.False(IncognitoExtensions.AnyAllowed(Profile((A, true, false)), Free));
    }

    [Fact]
    public void Работает_только_включённое_и_разрешённое()
    {
        Assert.True(IncognitoExtensions.IsAllowed(new() { Enabled = true, Incognito = true }, forbids: false));
        Assert.False(IncognitoExtensions.IsAllowed(new() { Enabled = false, Incognito = true }, forbids: false));
        Assert.False(IncognitoExtensions.IsAllowed(new() { Enabled = true, Incognito = true, Hidden = true }, forbids: false));
        Assert.False(IncognitoExtensions.IsAllowed(new() { Enabled = true, Incognito = true }, forbids: true));
        Assert.False(IncognitoExtensions.IsAllowed(null, forbids: false));
    }

    [Fact]
    public void Способ_хранения_сессии_зависит_от_разрешений()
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
    public void Сессия_повторяет_профиль_а_профиль_не_меняется()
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
        Assert.True(session[A] is { Enabled: false, Hidden: true }); // убирается вместе с данными
    }

    [Fact]
    public void Другой_профиль_со_своими_разрешениями()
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
    public void Запрет_инкогнито_в_манифесте()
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
    public void Данные_расширения_копируются_а_профиль_только_читается()
    {
        var (from, to) = (TestData.NewFolder(), TestData.NewFolder());
        TestData.WriteText(Data(from), "CURRENT", "MANIFEST-1");
        TestData.WriteText(Data(from), "LOCK", "");
        TestData.WriteText(Data(from), "000003.log", "настройки");
        TestData.WriteText(Data(to), "старое.ldb", "чужое");
        // Файл открыт движком: читать его это не мешает.
        using (var live = new FileStream(Path.Combine(Data(from), "000003.log"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete))
            Assert.True(ExtensionImport.CopyData(from, A, to));
        Assert.Equal(["000003.log", "CURRENT"], Directory.GetFiles(Data(to)).Select(f => Path.GetFileName(f)!).Order(StringComparer.Ordinal));
        Assert.Equal("настройки", File.ReadAllText(Path.Combine(Data(to), "000003.log")));
        Assert.Equal(3, Directory.GetFiles(Data(from)).Length);
    }

    [Fact]
    public void Нечего_копировать_или_слишком_много_остаётся_пусто()
    {
        var (from, to) = (TestData.NewFolder(), TestData.NewFolder());
        Assert.False(ExtensionImport.CopyData(from, A, to));
        TestData.WriteText(Data(from), "000003.log", new string('x', 100));
        Assert.False(ExtensionImport.CopyData(from, A, to, maxBytes: 50));
        Assert.False(ExtensionImport.CopyData(from, "..\\..", to));
        Assert.False(Directory.Exists(Data(to)));
    }

    [Fact]
    public void Занятый_файл_не_оставляет_половины_копии()
    {
        var (from, to) = (TestData.NewFolder(), TestData.NewFolder());
        TestData.WriteText(Data(from), "000003.log", "a");
        TestData.WriteText(Data(from), "000004.ldb", "b");
        using (new FileStream(Path.Combine(Data(from), "000004.ldb"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(ExtensionImport.CopyData(from, A, to));
        Assert.False(Directory.Exists(Data(to)));
    }

    [Fact]
    public void Остатки_данных_убираются_перед_установкой()
    {
        var to = TestData.NewFolder();
        TestData.WriteText(Data(to, "Sync Extension Settings"), "000003.log", "a");
        ExtensionImport.DropData(to, A);
        Assert.False(ExtensionImport.HasData(to, A));
    }

    [Fact]
    public void Из_метки_файла_уходят_адреса_а_предупреждение_остаётся()
    {
        var file = TestData.NewFile("f.zip", "данные");
        var mark = file + ":Zone.Identifier";
        Assert.True(ZoneMark.RemoveAddresses(file)); // метки нет — новой не появляется
        Assert.False(File.Exists(mark));
        File.WriteAllText(mark, "[ZoneTransfer]\r\nZoneId=3\r\nReferrerUrl=https://a.ru/page\r\nHostUrl=https://a.ru/f.zip?token=1\r\n");
        Assert.True(ZoneMark.RemoveAddresses(file));
        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", File.ReadAllText(mark));
        Assert.Equal("данные", File.ReadAllText(file));
        Assert.True(ZoneMark.RemoveAddresses(file + ".нет"));
    }

    [Fact]
    public void Не_вышло_почистить_метка_прежняя()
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
    public void Зона_метки_не_слабее_интернета(string before, string zone) => Assert.Equal("[ZoneTransfer]\r\nZoneId=" + zone + "\r\n", ZoneMark.Clean(before));
}
