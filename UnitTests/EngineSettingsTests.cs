using System.Text.Json.Nodes;

namespace MyBrowser.UnitTests;

/// <summary>Настройка движка «не работать в фоне» дописывается в его файл, а остальное в нём — и ключ от cookie — остаётся.</summary>
public class EngineSettingsTests
{
    private static string StateOf(string folder) => Path.Combine(folder, "EBWebView", "Local State");

    [Fact]
    public void Настройка_дописывается_а_остальное_остаётся_как_было()
    {
        var folder = TestData.NewFolder();
        TestData.WriteText(folder, @"EBWebView\Local State", """{"os_crypt":{"encrypted_key":"RFBBUEk+/=="},"background_mode":{"enabled":true,"x":1},"n":13379999999999999,"d":1.50,"s":"профиль"}""");
        Assert.True(EngineSettings.StayOutOfBackground(folder));
        var state = JsonNode.Parse(File.ReadAllText(StateOf(folder)))!;
        Assert.Equal("RFBBUEk+/==", (string?)state["os_crypt"]!["encrypted_key"]);
        Assert.False((bool)state["background_mode"]!["enabled"]!);
        Assert.Equal(1, (int)state["background_mode"]!["x"]!);
        Assert.Equal(13379999999999999, (long)state["n"]!);
        Assert.Equal("профиль", (string?)state["s"]);
        Assert.Single(Directory.GetFiles(Path.Combine(folder, "EBWebView"))); // временного файла не осталось
    }

    [Fact]
    public void В_новой_папке_файл_создаётся_а_готовый_не_переписывается()
    {
        var folder = TestData.NewFolder();
        Assert.True(EngineSettings.StayOutOfBackground(folder));
        var written = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(StateOf(folder), written);
        Assert.True(EngineSettings.StayOutOfBackground(folder));
        Assert.Equal(written, File.GetLastWriteTimeUtc(StateOf(folder)));
    }

    [Fact]
    public void Файл_работающего_движка_и_испорченный_файл_не_трогаются()
    {
        var folder = TestData.NewFolder();
        TestData.WriteText(folder, @"EBWebView\Local State", """{"a":1}""");
        TestData.WriteText(folder, @"EBWebView\lockfile", "");
        using (new FileStream(Path.Combine(folder, "EBWebView", "lockfile"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.False(EngineSettings.StayOutOfBackground(folder));
        Assert.Equal("""{"a":1}""", File.ReadAllText(StateOf(folder)));
        foreach (var broken in new[] { "", "{\"a\":", "[]" })
        {
            File.WriteAllText(StateOf(folder), broken);
            Assert.False(EngineSettings.StayOutOfBackground(folder));
            Assert.Equal(broken, File.ReadAllText(StateOf(folder)));
        }
    }
}
