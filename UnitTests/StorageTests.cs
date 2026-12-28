using System.IO.Compression;

namespace MyBrowser.UnitTests;

/// <summary>Файлы программы: настройки и данные не теряются, даже если файл испорчен.</summary>
public class StorageTests
{
    private static readonly JsonSerializerOptions Json = new();
    private static string Config => Path.Combine(Store.Dir, "config.json");

    [Fact]
    public void Первый_запуск_даёт_настройки_по_умолчанию()
    {
        TestData.ClearStore();
        var config = Store.Load(out var state);
        Assert.Equal(StoreState.Missing, state);
        Assert.Equal(UiSettings.DefaultStartUrl, config.Ui.StartUrl);
        Assert.False(File.Exists(Config));
    }

    [Fact]
    public void Настройки_сохраняются_и_читаются()
    {
        TestData.ClearStore();
        Store.Save(new AppConfig { LastPlainProfileId = "abc", Ui = { StartUrl = "https://a.ru/" } });
        var config = Store.Load(out var state);
        Assert.Equal((StoreState.Ok, "abc", "https://a.ru/"), (state, config.LastPlainProfileId, config.Ui.StartUrl));
    }

    [Fact]
    public void Испорченные_настройки_берутся_из_копии_и_не_выбрасываются()
    {
        TestData.ClearStore();
        Store.Save(new AppConfig { LastPlainProfileId = "первый" });
        Store.Save(new AppConfig { LastPlainProfileId = "второй" });
        File.WriteAllText(Config, "\0\0\0");
        Assert.Equal("первый", Store.Load(out var state).LastPlainProfileId);
        Assert.Equal(StoreState.FromBackup, state);
        Assert.Single(Directory.GetFiles(Store.Dir, "config.json.broken-*"));
    }

    [Fact]
    public void Испорчено_всё_файлы_отложены_настройки_сброшены()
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
    public void Занятый_файл_настроек_не_считается_пустым()
    {
        TestData.ClearStore();
        Store.Save(new AppConfig());
        using var busy = new FileStream(Config, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Throws<StoreUnreadableException>(() => Store.Load(out _));
    }

    [Fact]
    public void Испорченный_файл_не_вытесняет_хорошую_копию()
    {
        var files = new FolderFiles(TestData.NewFolder());
        files.WriteText("a.json", "[1]");
        files.WriteText("a.json", "[2]");
        File.WriteAllText(files.PathOf("a.json"), "[обрыв посередине");
        files.WriteText("a.json", "[3]");
        Assert.Equal("[3]", files.ReadText("a.json"));
        Assert.Equal("[1]", File.ReadAllText(files.PathOf("a.json.bak")));
        Assert.Single(Directory.GetFiles(files.Root, "*.broken-*"));
    }

    [Fact]
    public void Файл_с_меткой_UTF8_и_пропавший_файл_читаются()
    {
        var files = new FolderFiles(TestData.NewFolder());
        File.WriteAllBytes(files.PathOf("bom.json"), [0xEF, 0xBB, 0xBF, .. "[7]"u8]);
        Assert.Equal([7], files.ReadJson<List<int>>("bom.json", Json)!);
        Assert.Null(files.ReadJson<List<int>>("нет.json", Json));
        files.WriteText("c.json", "[1]");
        files.WriteText("c.json", "[2]");
        File.Delete(files.PathOf("c.json"));
        Assert.Equal([1], files.ReadJson<List<int>>("c.json", Json)!);
    }

    [Fact]
    public void Старый_снимок_не_перезаписывает_новый()
    {
        var written = new List<string>();
        var old = SaveQueue.Take("ключ", () => written.Add("старый"));
        var fresh = SaveQueue.Take("ключ", () => written.Add("новый"));
        SaveQueue.WriteNow(fresh);
        SaveQueue.Enqueue(old);
        SaveQueue.Flush();
        Assert.Equal(["новый"], written);
    }

    [Fact]
    public void Старые_данные_переезжают_в_основной_профиль()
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

/// <summary>Экспорт и импорт всех данных одним архивом.</summary>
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
    public void Экспорт_и_импорт_возвращают_те_же_данные()
    {
        Fill("старое");
        TestData.WriteText(Store.WebDataDir, "WebView2/EBWebView/Default/Cache/big", "кэш");
        TestData.WriteText(Store.WebDataDir, "Profiles/w-open/secret", "открытый профиль с паролем");
        TestData.WriteText(Store.WebDataDir, "ErrorReports/1.json", "{}");
        TestData.WriteText(Store.Dir, "debug-input.log", "временный журнал мыши");
        TestData.WriteText(Store.Dir, OpenTrace.FileName, "замеры");
        var zip = NewZip();
        DataTransfer.Export(zip);
        using (var archive = ZipFile.OpenRead(zip))
            Assert.Equal(["local/WebView2/EBWebView/Default/Cookies", "manifest.json", "roaming/config.json"], archive.Entries.Select(e => e.FullName).Order(StringComparer.Ordinal));

        Fill("новое");
        var backup = DataTransfer.Import(zip);
        Assert.Equal("старое+старое", Mark());
        Assert.Equal("новое", File.ReadAllText(Path.Combine(backup, "config.json"))); // прежнее отложено, а не удалено
    }

    [Fact]
    public void Чужой_или_слишком_новый_архив_данные_не_трогает()
    {
        Fill("моё");
        Assert.Throws<InvalidDataException>(() => DataTransfer.Import(Zip(("roaming/config.json", "чужое"))));
        Assert.Throws<InvalidDataException>(() => DataTransfer.Import(Zip(("manifest.json", """{"Format":99}"""), ("roaming/config.json", "чужое"))));
        Assert.Equal("моё+моё", Mark());
    }

    [Fact]
    public void Сорвавшийся_импорт_возвращает_всё_как_было()
    {
        Fill("моё");
        // Имя занято файлом, а дальше оно же — папка: распаковка обрывается на середине.
        var zip = Zip(("manifest.json", """{"Format":2}"""), ("roaming/config.json", "чужое"), ("roaming/a", "файл"), ("roaming/a/b", "папка"));
        Assert.ThrowsAny<Exception>(() => DataTransfer.Import(zip));
        Assert.Equal("моё+моё", Mark());
        Assert.Empty(Directory.GetDirectories(Path.GetDirectoryName(Store.Dir)!, "*.before-import-*"));
    }

    [Fact]
    public void Архив_не_может_писать_мимо_папки_данных()
    {
        Fill("моё");
        DataTransfer.Import(Zip(("manifest.json", """{"Format":2}"""), ("roaming/../../вор.txt", "x"), ("roaming/config.json", "ok")));
        Assert.Empty(Directory.GetFiles(TestData.Root, "вор.txt", SearchOption.AllDirectories));
        Assert.Equal("ok", File.ReadAllText(Path.Combine(Store.Dir, "config.json")));
    }

    [Fact]
    public void Значок_пишется_хотя_его_как_раз_читают()
    {
        var files = new FolderFiles(TestData.NewFolder());
        files.WriteChecked("tab-icons/a.png", [1]);
        var reading = File.Open(files.PathOf("tab-icons/a.png"), FileMode.Open, FileAccess.Read, FileShare.Read);
        _ = Task.Delay(50).ContinueWith(_ => reading.Dispose());
        files.WriteChecked("tab-icons/a.png", [2, 3]);
        Assert.Equal([2, 3], files.Read("tab-icons/a.png"));
        // Занят надолго — ошибка, а прежний значок цел.
        using (File.Open(files.PathOf("tab-icons/a.png"), FileMode.Open, FileAccess.Read, FileShare.Read))
            Assert.Throws<IOException>(() => files.WriteChecked("tab-icons/a.png", [4]));
        Assert.Equal([2, 3], files.Read("tab-icons/a.png"));
    }

    [Fact]
    public void Один_значок_пишут_сразу_многие()
    {
        var files = new FolderFiles(TestData.NewFolder());
        Parallel.For(0, 200, new ParallelOptions { MaxDegreeOfParallelism = 16 }, i => files.WriteChecked("tab-icons/a.png", Enumerable.Repeat((byte)i, 5000).ToArray()));
        var left = files.Read("tab-icons/a.png")!;
        Assert.Equal(5000, left.Length);
        Assert.Single(left.Distinct());
    }
}
