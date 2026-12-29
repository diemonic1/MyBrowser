using System.Text.Json.Nodes;

namespace MyBrowser.UnitTests;

/// <summary>The engine setting "do not run in background" is added to its file, and the rest in it — the cookie key too — stays.</summary>
public class EngineSettingsTests
{
    private static string StateOf(string folder) => Path.Combine(folder, "EBWebView", "Local State");

    [Fact]
    public void Setting_is_added_and_the_rest_stays_as_it_was()
    {
        var folder = TestData.NewFolder();
        TestData.WriteText(folder, @"EBWebView\Local State", """{"os_crypt":{"encrypted_key":"RFBBUEk+/=="},"background_mode":{"enabled":true,"x":1},"n":13379999999999999,"d":1.50,"s":"prófíl"}""");
        Assert.True(EngineSettings.StayOutOfBackground(folder));
        var state = JsonNode.Parse(File.ReadAllText(StateOf(folder)))!;
        Assert.Equal("RFBBUEk+/==", (string?)state["os_crypt"]!["encrypted_key"]);
        Assert.False((bool)state["background_mode"]!["enabled"]!);
        Assert.Equal(1, (int)state["background_mode"]!["x"]!);
        Assert.Equal(13379999999999999, (long)state["n"]!);
        Assert.Equal("prófíl", (string?)state["s"]);
        Assert.Single(Directory.GetFiles(Path.Combine(folder, "EBWebView"))); // no temporary file is left
    }

    [Fact]
    public void In_a_new_folder_the_file_is_created_and_a_ready_one_is_not_rewritten()
    {
        var folder = TestData.NewFolder();
        Assert.True(EngineSettings.StayOutOfBackground(folder));
        var written = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(StateOf(folder), written);
        Assert.True(EngineSettings.StayOutOfBackground(folder));
        Assert.Equal(written, File.GetLastWriteTimeUtc(StateOf(folder)));
    }

    [Fact]
    public void File_of_a_running_engine_and_a_broken_file_are_not_touched()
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
