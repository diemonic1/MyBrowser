using System.Runtime.CompilerServices;

namespace MyBrowser.UnitTests;

/// <summary>
/// Папки для проверок — только временные. Настоящие %APPDATA%\MyBrowser и %LOCALAPPDATA%\MyBrowser подменяются до первой
/// проверки (при загрузке сборки), поэтому ни одна из них до данных пользователя не дотянется.
/// </summary>
internal static class TestData
{
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "MyBrowser.UnitTests-" + Guid.NewGuid().ToString("N"));

    [ModuleInitializer]
    internal static void UseTempFolders()
    {
        Store.TestRoot = Root;
        L.Use("ru"); // тексты в проверках — русские, на каком бы языке ни была Windows
        Directory.CreateDirectory(Root);
        AppDomain.CurrentDomain.ProcessExit += (_, _) =>
        {
            SaveQueue.Flush(TimeSpan.FromSeconds(5));
            try { Directory.Delete(Root, true); } catch { /* временная папка */ }
        };
    }

    public static string NewFolder()
    {
        var dir = Path.Combine(Root, "t", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static string NewFile(string name, string text)
    {
        var file = Path.Combine(NewFolder(), name);
        File.WriteAllText(file, text);
        return file;
    }

    public static void WriteText(string folder, string relative, string text)
    {
        var file = Path.Combine(folder, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllText(file, text);
    }

    /// <summary>Чистые папки данных программы (временные).</summary>
    public static void ClearStore()
    {
        SaveQueue.Flush();
        foreach (var dir in new[] { "Roaming", "Local" })
            if (Directory.Exists(Path.Combine(Root, dir))) Directory.Delete(Path.Combine(Root, dir), true);
    }

    public static byte[] Bytes(string text) => Encoding.UTF8.GetBytes(text);
    public static bool Contains(byte[] data, string text) => data.AsSpan().IndexOf(Bytes(text)) >= 0;
}

public class SafetyTests
{
    [Fact]
    public void Настоящие_данные_пользователя_не_задеваются()
    {
        var real = new[] { Environment.SpecialFolder.ApplicationData, Environment.SpecialFolder.LocalApplicationData }.Select(f => Path.Combine(Environment.GetFolderPath(f), "MyBrowser"));
        foreach (var dir in new[] { Store.Dir, Store.WebDataDir, SyncSettings.Dir, ExtensionLibrary.Dir, ProfileStore.WebRoot })
        {
            Assert.StartsWith(TestData.Root, dir);
            Assert.DoesNotContain(real, r => dir.Equals(r, StringComparison.OrdinalIgnoreCase) || dir.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase));
        }
        Assert.NotEqual(Store.Dir, Store.WebDataDir);
    }
}
