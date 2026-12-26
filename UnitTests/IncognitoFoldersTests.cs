using System.IO.Compression;

namespace MyBrowser.UnitTests;

/// <summary>Папки движка инкогнито: удаляются только свои и только отпущенные движком, в экспорт не попадают.</summary>
public class IncognitoFoldersTests
{
    private const string Page = "https://incognito-only.test/";

    private static string New(IncognitoStorage storage, Action<string>? protect = null)
    {
        var folder = IncognitoFolders.NewPath();
        IncognitoFolders.Create(folder, storage, protect);
        return folder;
    }

    private static string WithPage(string folder)
    {
        TestData.WriteText(folder, @"EBWebView\WV2Profile_main\History", Page);
        TestData.WriteText(folder, @"EBWebView\lockfile", "");
        return folder;
    }

    [Fact]
    public void Способ_зависит_от_разрешённых_расширений()
    {
        Assert.Equal(IncognitoStorage.Private, IncognitoFolders.Choose(anyExtensionAllowed: false));
        Assert.Equal(IncognitoStorage.TempFolder, IncognitoFolders.Choose(anyExtensionAllowed: true));
    }

    [Fact]
    public void Временная_папка_закрывается_до_первого_файла_а_приватной_это_не_нужно()
    {
        TestData.ClearStore();
        var closed = new List<string>();
        var temp = New(IncognitoStorage.TempFolder, f => { Assert.False(Directory.Exists(f)); Directory.CreateDirectory(f); closed.Add(f); });
        var inMemory = New(IncognitoStorage.Private, closed.Add);
        Assert.Equal([temp], closed);
        Assert.NotEqual(temp, inMemory);
        Assert.True(IncognitoFolders.IsOurs(temp) && IncognitoFolders.IsOurs(inMemory));
        Assert.True(Directory.Exists(inMemory));
    }

    [Fact]
    public void Папка_сессии_удаляется_вместе_со_страницами()
    {
        TestData.ClearStore();
        var folder = WithPage(New(IncognitoStorage.TempFolder));
        Assert.True(IncognitoFolders.Remove(folder, TimeSpan.Zero));
        Assert.False(Directory.Exists(folder));
        Assert.True(IncognitoFolders.Remove(folder, TimeSpan.Zero)); // второй раз — уже нечего
    }

    [Fact]
    public void Папку_которую_держит_движок_не_трогают_а_следующая_уборка_удаляет()
    {
        TestData.ClearStore();
        var folder = WithPage(New(IncognitoStorage.Private));
        var history = Path.Combine(folder, @"EBWebView\WV2Profile_main\History");
        using (new FileStream(Path.Combine(folder, @"EBWebView\lockfile"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.False(IncognitoFolders.Remove(folder, TimeSpan.Zero));
            IncognitoFolders.CleanUp(wait: TimeSpan.Zero);
            Assert.True(File.Exists(history));
        }
        IncognitoFolders.CleanUp(wait: TimeSpan.Zero);
        Assert.False(Directory.Exists(folder));
    }

    [Fact]
    public void Уборка_удаляет_только_свои_папки_и_не_идущую_сессию()
    {
        TestData.ClearStore();
        var (left, current) = (WithPage(New(IncognitoStorage.Private)), WithPage(New(IncognitoStorage.Private)));
        string[] foreign = ["i-", "i-0123", "i-0123456789ABCDEF", "x-0123456789abcdef", "i-0123456789abcdefg", "main"];
        foreach (var name in foreign) TestData.WriteText(Path.Combine(IncognitoFolders.Root, name), "f", "x");
        IncognitoFolders.CleanUp(f => f == current, TimeSpan.Zero);
        Assert.False(Directory.Exists(left));
        Assert.True(Directory.Exists(current));
        foreach (var name in foreign) Assert.True(File.Exists(Path.Combine(IncognitoFolders.Root, name, "f")), name);
        // То же имя в другом месте — не наше.
        var elsewhere = Path.Combine(ProfileStore.WebRoot, "i-0123456789abcdef");
        TestData.WriteText(elsewhere, "f", "x");
        Assert.False(IncognitoFolders.Remove(elsewhere, TimeSpan.Zero));
        Assert.True(Directory.Exists(elsewhere));
    }

    [Fact]
    public void Пока_открыто_инкогнито_в_журнале_нет_адресов()
    {
        TestData.ClearStore();
        var log = Path.Combine(Store.Dir, "errors.log");
        void Fail(string where)
        {
            try { throw new IOException("Не открылось " + where, new IOException("сервер clinic.example.com не ответил")); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        try
        {
            PrivateJournal.Incognito = true;
            Assert.True(ErrorReports.Paused);
            Fail(Page + "secret?q=1");
            var text = File.ReadAllText(log);
            Assert.DoesNotContain("incognito-only", text);
            Assert.DoesNotContain("clinic", text);
            Assert.Contains("System.IO.IOException", text);
            Assert.Contains(nameof(IncognitoFoldersTests), text); // стек остаётся: по нему ошибку и ищут
        }
        finally { PrivateJournal.Incognito = false; }
        Assert.False(ErrorReports.Paused);
        Fail(Page);
        Assert.Contains(Page, File.ReadAllText(log));
    }

    [Fact]
    public void Инкогнито_не_попадает_в_экспорт()
    {
        TestData.ClearStore();
        TestData.WriteText(Store.Dir, "config.json", "{}");
        TestData.WriteText(Store.WebDataDir, @"Profiles\a\EBWebView\History", "x");
        WithPage(New(IncognitoStorage.TempFolder));
        var zip = Path.Combine(TestData.NewFolder(), "e.zip");
        DataTransfer.Export(zip);
        using var archive = ZipFile.OpenRead(zip);
        Assert.Contains(archive.Entries, e => e.FullName.EndsWith("a/EBWebView/History"));
        Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains(IncognitoFolders.RootName, StringComparison.OrdinalIgnoreCase));
    }
}
