using System.IO.Compression;

namespace MyBrowser.UnitTests;

/// <summary>Заготовка инкогнито: сессия берёт копию, обратно не попадает ничего, лишняя заготовка удаляется.</summary>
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

    private static bool Publish(string id = Id, string text = "установлено", Func<bool>? allowed = null)
    {
        var folder = New();
        TestData.WriteText(folder, Extension, text);
        TestData.WriteText(folder, @"EBWebView\WV2Profile_main\Cache\Cache_Data\data_1", "кэш");
        TestData.WriteText(folder, @"EBWebView\WV2Profile_main\Service Worker\ScriptCache\f", "код");
        TestData.WriteText(folder, @"EBWebView\lockfile", "");
        return IncognitoTemplate.Publish(folder, id, Contents, allowed ?? (() => true));
    }

    private static List<string> Left() => Directory.GetDirectories(IncognitoFolders.Root).Select(f => Path.GetFileName(f)).Order().ToList();

    [Fact]
    public void Посещённое_в_сессии_не_видно_ни_заготовке_ни_следующей_сессии()
    {
        TestData.ClearStore();
        Assert.True(Publish());
        Assert.True(IncognitoTemplate.Refill(Id, IncognitoFolders.NewPath(), () => true));
        foreach (var spare in new[] { true, false }) // первая сессия — из запасной копии, вторая — прямо из заготовки
        {
            Assert.Equal(spare, Directory.Exists(IncognitoTemplate.SparePathOf(Id)));
            var session = New();
            Assert.True(IncognitoTemplate.Take(Id, session, ["ext"])!.Matches(Contents.Extensions, Contents.Engine));
            Assert.False(Directory.Exists(IncognitoTemplate.SparePathOf(Id)));
            Assert.Equal("установлено", File.ReadAllText(Path.Combine(session, Extension)));
            Assert.False(File.Exists(Path.Combine(session, Visited)));
            TestData.WriteText(session, Visited, "https://incognito-only.test/");
            File.WriteAllText(Path.Combine(session, Extension), "https://incognito-only.test/");
            if (spare) Assert.True(IncognitoFolders.Remove(session, TimeSpan.Zero)); // вторую оставила упавшая программа
        }
        IncognitoFolders.CleanUp(wait: TimeSpan.Zero);
        Assert.Equal(["t-" + Id], Left());
        Assert.DoesNotContain(Directory.GetFiles(IncognitoFolders.Root, "*", SearchOption.AllDirectories), f => TestData.Contains(File.ReadAllBytes(f), "incognito-only"));
    }

    [Fact]
    public void Кэшей_в_заготовке_нет_а_сервис_воркеры_расширений_есть()
    {
        TestData.ClearStore();
        Publish();
        var profile = Path.Combine(IncognitoTemplate.PathOf(Id), "EBWebView", "WV2Profile_main");
        Assert.False(Directory.Exists(Path.Combine(profile, "Cache")));
        Assert.False(File.Exists(Path.Combine(IncognitoTemplate.PathOf(Id), "EBWebView", "lockfile")));
        Assert.True(File.Exists(Path.Combine(profile, "Service Worker", "ScriptCache", "f")));
    }

    [Fact]
    public void Новая_заготовка_заменяет_прежнюю_вместе_с_запасной_копией()
    {
        TestData.ClearStore();
        Publish();
        IncognitoTemplate.Refill(Id, IncognitoFolders.NewPath(), () => true);
        var extra = IncognitoFolders.NewPath();
        Assert.False(IncognitoTemplate.Refill(Id, extra, () => true)); // запасная уже есть
        Assert.False(Directory.Exists(extra));
        Assert.True(Publish(text: "обновлено"));
        Assert.Equal(["t-" + Id], Left());
        var session = New();
        IncognitoTemplate.Take(Id, session, ["ext"]);
        Assert.Equal("обновлено", File.ReadAllText(Path.Combine(session, Extension)));
    }

    [Fact]
    public void Без_заготовки_и_с_недоделанной_папка_сессии_остаётся_новой()
    {
        TestData.ClearStore();
        var session = New();
        Assert.Null(IncognitoTemplate.Take(Id, session, ["ext"]));
        Assert.Contains("background_mode", File.ReadAllText(Path.Combine(session, "EBWebView", "Local State")));
        TestData.WriteText(IncognitoTemplate.PathOf(Id), Extension, "без отметки");
        Assert.Null(IncognitoTemplate.Take(Id, session, ["ext"]));
        Assert.False(File.Exists(Path.Combine(session, Extension)));
        Assert.False(IncognitoTemplate.Refill(Id, IncognitoFolders.NewPath(), () => true));
        Assert.True(Publish()); // остаток не мешает
        Assert.Null(IncognitoTemplate.Take(Id, session, ["other"])); // у расширения из заготовки сняли галочку
        Assert.False(File.Exists(Path.Combine(session, Extension)));
    }

    [Fact]
    public void Файл_заготовки_занят_сессия_начинает_с_новой_папки()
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
    public void Профилю_с_паролем_и_удалённому_заготовка_не_остаётся()
    {
        TestData.ClearStore();
        Assert.False(Publish(allowed: () => false)); // пароль задали, пока она собиралась
        Assert.False(Directory.Exists(IncognitoTemplate.PathOf(Id)));

        var (crypto, _) = ProfileVault.Create("пароль");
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
    public void Запуск_убирает_заготовки_чужих_профилей_и_не_трогает_остальное()
    {
        TestData.ClearStore();
        Publish();
        Publish("gone");
        TestData.WriteText(Path.Combine(IncognitoFolders.Root, "другое"), "f", "x");
        IncognitoTemplate.CleanUp([Id]);
        IncognitoFolders.CleanUp(wait: TimeSpan.Zero);
        Assert.Contains("t-" + Id, Left());
        Assert.Contains("другое", Left());
        Assert.DoesNotContain("t-gone", Left());
        Assert.False(IncognitoFolders.Remove(IncognitoTemplate.PathOf(Id), TimeSpan.Zero)); // уборка сессий её не удаляет
    }

    [Fact]
    public void Заготовка_не_уходит_в_экспорт()
    {
        TestData.ClearStore();
        Publish();
        var zip = Path.Combine(TestData.NewFolder(), "e.zip");
        DataTransfer.Export(zip);
        using var archive = ZipFile.OpenRead(zip);
        Assert.DoesNotContain(archive.Entries, e => e.FullName.Contains(IncognitoFolders.RootName, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Обновлять_заготовку_надо_когда_поменялись_расширения_их_копии_или_движок()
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
