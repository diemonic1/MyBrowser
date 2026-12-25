namespace MyBrowser.UnitTests;

/// <summary>Части синхронизации: данные профиля ↔ записи, настройки подключения, счётчик запросов, журнал, просьбы закрыть вкладку.</summary>
public class SyncPartsTests
{
    private static SyncProfile Profile(params BookmarkNode[] bar) => new() { Files = new FolderFiles(TestData.NewFolder()), Bar = [.. bar] };
    private static BookmarkNode Link(string id) => new() { Id = id, Title = id, Url = "https://" + id + ".ru/" };
    private static BookmarkNode Folder(string id, params BookmarkNode[] children) => new() { Id = id, Title = id, Children = [.. children] };
    private static Dictionary<string, string?> Changes(params (string Key, string? Value)[] all) => all.ToDictionary(x => x.Key, x => x.Value);
    private static string Show(List<BookmarkNode> list) => string.Join(",", list.Select(n => n.Id + (n.IsFolder ? "[" + Show(n.Children!) + "]" : "")));

    [Fact]
    public void Данные_профиля_переносятся_записями_без_потерь()
    {
        var from = Profile(Link("a"), Folder("f", Link("b"), Folder("g")), Link("c"));
        from.Sites = [new SiteConfig { Id = "2", Url = "https://2.ru/", Extra = true, Popup = new PopupPlace() }, new SiteConfig { Id = "1", Url = "https://1.ru/" }];
        from.HiddenExtensions = ["e"];
        var to = Profile();
        to.Apply(from.Capture().ToDictionary(x => x.Key, x => (string?)x.Value));
        Assert.Equal("a,f[b,g[]],c", Show(to.Bar));
        Assert.Equal(from.Capture(), to.Capture());
        Assert.Equal(["2", "1"], to.Sites.Select(s => s.Id));
        Assert.Null(to.Sites[0].Popup); // место попапа у каждого устройства своё
    }

    [Fact]
    public void Закладка_из_удалённой_папки_встаёт_на_панель()
    {
        var p = Profile(Folder("f", Link("a")));
        p.Apply(Changes(("bm/f", null)));
        Assert.Equal("a", Show(p.Bar));
    }

    [Fact]
    public void Папки_положенные_друг_в_друга_не_пропадают()
    {
        var p = Profile(Folder("f", Link("a")), Folder("g", Link("b")));
        p.Apply(Changes(("bm/f", """{"t":"f","p":"g"}"""), ("bm/g", """{"t":"g","p":"f"}""")));
        Assert.Equal(["a", "b", "f", "g"], BookmarkStore.Walk(p.Bar).Select(n => n.Id).Order());
    }

    [Fact]
    public void Повторы_Id_исправляются()
    {
        var bar = new List<BookmarkNode> { Link("a"), Folder("a", Link("a")) };
        SyncProfile.FixIds(bar);
        Assert.Equal(3, BookmarkStore.Walk(bar).Select(n => n.Id).Distinct().Count());
        Assert.Equal("a", bar[0].Id);
    }

    [Fact]
    public void Удалённое_полгода_назад_забывается()
    {
        var now = 1_766_430_000_000;
        var old = now - (long)SyncState.KeepDeleted.TotalMilliseconds - 1;
        var state = new SyncState { Items = { ["bm/старое"] = new() { X = true, S = old }, ["bm/недавнее"] = new() { X = true, S = now } } };
        state.Merge(new Dictionary<string, SyncItem>(), now);
        Assert.Equal(["bm/недавнее"], state.Items.Keys);
    }

    private static SyncSettings Settings() => new() { Bucket = "b", KeyId = "key", TenantId = " tenant ", Secret = "тайна-ключа", Password = "тайный-пароль" };

    [Fact]
    public void Чего_не_хватает_для_подключения()
    {
        Assert.Null(Settings().Problem());
        Assert.Equal("tenant:key", Settings().AccessKey);
        string? Without(Action<SyncSettings> spoil) { var s = Settings(); spoil(s); return s.Problem(); }
        Assert.Contains("https://", Without(s => s.Endpoint = "http://s3.ru"));
        Assert.Contains("бакета", Without(s => s.Bucket = " "));
        Assert.Contains("Key ID", Without(s => s.KeyId = ""));
        Assert.Contains("Key Secret", Without(s => s.Secret = ""));
        Assert.Contains("не короче 8", Without(s => s.Password = "1234567"));
    }

    [Fact]
    public void Ключи_подключения_на_диске_зашифрованы_и_привязаны_к_компьютеру()
    {
        var file = Path.Combine(SyncSettings.Dir, "settings.json");
        if (Directory.Exists(SyncSettings.Dir)) Directory.Delete(SyncSettings.Dir, true);
        var s = SyncSettings.Load();
        (s.Enabled, s.Secret, s.Password) = (true, "тайна-ключа", "тайный-пароль");
        s.Save();
        var raw = File.ReadAllText(file);
        Assert.DoesNotContain("тайн", raw);
        var again = SyncSettings.Load();
        Assert.Equal((true, "тайна-ключа", "тайный-пароль", s.DeviceId), (again.Enabled, again.Secret, again.Password, again.DeviceId));

        // Файл приехал с другого компьютера: своё устройство, ключи — заново.
        again.MachineCheck = Convert.ToBase64String(new byte[100]);
        again.Save();
        var moved = SyncSettings.Load();
        Assert.Equal((false, "", ""), (moved.Enabled, moved.Secret, moved.Password));
        Assert.NotEqual(s.DeviceId, moved.DeviceId);
    }

    [Fact]
    public void Счётчик_запросов()
    {
        var dir = TestData.NewFolder();
        var stats = new RequestStats(dir);
        stats.Count("GET");
        stats.Count("GET");
        stats.Count("HEAD");
        var month = RequestStats.MonthOf(DateTime.Now);
        stats.Received("t", "Телефон", new RequestCounts { Month = month, Counts = { ["PUT"] = 5 } });
        stats.Received("o", "Старый", new RequestCounts { Month = "2020-01", Counts = { ["PUT"] = 99 } });
        stats.Save();
        var devices = new RequestStats(dir).Devices("ПК");
        Assert.Equal(["ПК", "Телефон"], devices.Select(d => d.Name));
        Assert.Equal([("GET", 2L), ("PUT", 5L), ("POST", 0L), ("DELETE", 0L), (RequestStats.Other, 1L)], RequestStats.ByKind(devices));
    }

    [Fact]
    public void Прошлый_месяц_не_считается()
    {
        var dir = TestData.NewFolder();
        TestData.WriteText(dir, "requests.json", """{"Month":"2020-01","Counts":{"GET":7},"Devices":{"t":{"Name":"Т","Month":"2020-01","Counts":{"GET":7}}}}""");
        Assert.Empty(new RequestStats(dir).Devices("ПК").Single().Counts);
    }

    [Fact]
    public void Журнал_хранит_последние_полсотни_проходов()
    {
        var dir = TestData.NewFolder();
        var journal = new SyncJournal(dir);
        journal.Add(new SyncReport()); // пустой проход не пишется
        for (var i = 1; i <= 60; i++) journal.Add(new SyncReport { Sent = { ["закладки"] = i } });
        var items = new SyncJournal(dir).Items;
        Assert.Equal((50, 60), (items.Count, items[0].Sent["закладки"]));
        Assert.Equal(["Отправлено: закладки — 60"], items[0].Lines());
    }

    [Theory]
    [InlineData("bm/1", "закладки")]
    [InlineData("h/1", "история")]
    [InlineData("pins", "расширения")]
    [InlineData("bmo/", "порядок закладок и приложений")]
    [InlineData("f/tablo/settings.json", "стартовая страница")]
    [InlineData("f/icons/1.png", "значки")]
    public void Вид_записи_в_журнале(string key, string kind) => Assert.Equal(kind, SyncReport.KindOf(key));

    [Fact]
    public void Просьба_закрыть_вкладку_снимается_когда_выполнена()
    {
        var files = new FolderFiles(TestData.NewFolder());
        var tab = new TabState { Id = "t1", Url = "https://a.ru/" };
        TabRequests.Add(files, "d", tab);
        TabRequests.Add(files, "d", tab);
        TabRequests.Add(files, "d", new TabState { Id = "плохой id", Url = "https://a.ru/" });
        Assert.Single(TabRequests.Read(files)["d"]);
        Assert.Single(TabRequests.Prune(files, _ => true, _ => null)); // вкладки устройства ещё не известны
        Assert.Single(TabRequests.Prune(files, _ => true, _ => [tab]));
        Assert.Empty(TabRequests.Prune(files, _ => true, _ => []));
        Assert.Empty(TabRequests.Read(files));
    }
}
