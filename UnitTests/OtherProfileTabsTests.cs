using System.Text.Json;

namespace MyBrowser.UnitTests;

/// <summary>Вкладки другого профиля: сохранение, возврат и запись в файлы профиля, который сейчас не открыт.</summary>
public class OtherProfileTabsTests
{
    private const string Url = "https://a.ru/x";
    private static readonly ProfileInfo Main = new() { Id = "default", Name = "Основной", IsDefault = true };
    private static readonly ProfileInfo Work = new() { Id = "work", Name = "Работа" };
    private static readonly ProfileInfo Locked = new() { Id = "locked", Name = "Личный", Crypto = new ProfileCrypto() };
    private static readonly ProfileInfo[] All = [Main, Work, Locked];

    private static TabState Saved(string profile = "work") => OtherProfileTabs.Save(profile, "t1", Url, "Заголовок", "🔥");

    [Fact]
    public void Задали_пароль_адресов_его_вкладок_в_чужих_данных_нет()
    {
        var id = "forget-" + Guid.NewGuid().ToString("N")[..8];
        var dir = ProfileStore.ProfileDir(id);
        Directory.CreateDirectory(dir);
        try
        {
            var files = new FolderFiles(dir);
            var data = new ProfileData { Windows = [new WindowState { Tabs = [Saved(), Saved("third")] }] };
            ProfileStore.SaveData(files, data);
            ProfileStore.SaveData(files, data);
            OtherProfileTabs.Forget("work", [id, "no-such-profile"]);
            Assert.Equal("third", Assert.Single(ProfileStore.LoadData(files).Windows[0].Tabs).ProfileId);
            foreach (var file in Directory.GetFiles(dir)) Assert.DoesNotContain("\"work\"", File.ReadAllText(file));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Вкладка_возвращается_в_свой_профиль()
    {
        var state = JsonSerializer.Deserialize<TabState>(JsonSerializer.Serialize(Saved(), ProfileStore.Json), ProfileStore.Json)!;
        Assert.Equal((Work, Url), OtherProfileTabs.Read(state, All, Main));
        Assert.Equal(("t1", "Заголовок", "🔥"), (state.Id, state.Title, state.Reaction));
    }

    [Fact]
    public void Прежняя_версия_не_видит_адреса_чужой_вкладки()
    {
        // Прежние версии берут вкладку, только если Url — сайт или файл; незнакомые поля они пропускают.
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Saved(), ProfileStore.Json));
        Assert.Equal("", json.RootElement.GetProperty("Url").GetString());
    }

    [Fact]
    public void Обычная_вкладка_хранится_как_раньше()
    {
        var state = new TabState { Id = "t", Url = Url, Title = "a" };
        var json = JsonSerializer.Serialize(state, ProfileStore.Json);
        Assert.DoesNotContain("ProfileId", json);
        Assert.DoesNotContain("OtherUrl", json);
        Assert.Equal((null, Url), OtherProfileTabs.Read(state, All, Main));
    }

    [Fact]
    public void Профиль_удалён_или_с_паролем_вкладка_не_возвращается_нигде()
    {
        Assert.Null(OtherProfileTabs.Read(Saved("gone"), All, Main));
        Assert.Null(OtherProfileTabs.Read(Saved("locked"), All, Main));
        Assert.False(OtherProfileTabs.CanOpen(Locked, Main));
        Assert.True(OtherProfileTabs.CanOpen(Locked, Main, unlocked: true)); // пароль ввели — открыть можно, запомнить всё равно нельзя
        Assert.False(OtherProfileTabs.CanOpen(Locked, Locked, unlocked: true));
        Assert.False(OtherProfileTabs.CanRemember(Locked));
        Assert.True(OtherProfileTabs.CanRemember(Work));
        Assert.False(OtherProfileTabs.CanOpen(Main, Main));
        Assert.True(OtherProfileTabs.CanOpen(Main, Work));
    }

    [Fact]
    public void Вкладка_профиля_самого_окна_становится_обычной() =>
        Assert.Equal((null, Url), OtherProfileTabs.Read(Saved(), All, Work));

    [Fact]
    public void О_сайте_фонового_приложения_вкладка_не_уведомляет()
    {
        string[] apps = ["https://www.vk.com/im", "https://web.telegram.org/k/"];
        Assert.True(OtherProfileTabs.NotifiesInBackground(apps, "https://vk.com"));
        Assert.True(OtherProfileTabs.NotifiesInBackground(apps, "https://web.telegram.org/"));
        Assert.False(OtherProfileTabs.NotifiesInBackground(apps, "https://mail.ru"));
        Assert.False(OtherProfileTabs.NotifiesInBackground(apps, ""));
        Assert.False(OtherProfileTabs.NotifiesInBackground(apps, null));
    }

    [Fact]
    public void Уведомления_дописываются_не_трогая_остального_и_друг_друга()
    {
        var files = new FolderFiles(TestData.NewFolder());
        ProfileStore.SaveData(files, new ProfileData { Tabs = [new TabState { Url = Url }], Notifications = [new() { Title = "старое" }] });
        ProfileStore.AddNotifications(files, [new() { Title = "приложение" }], 10);

        // Между записями файл поменяла синхронизация.
        var data = ProfileStore.LoadData(files);
        data.Sites.Add(new SiteConfig { Id = "s", Url = Url, Name = "a" });
        ProfileStore.SaveData(files, data);
        ProfileStore.AddNotifications(files, [new() { Title = "вкладка 2" }, new() { Title = "вкладка 1" }], 3);

        data = ProfileStore.LoadData(files);
        Assert.Equal(["вкладка 2", "вкладка 1", "приложение"], data.Notifications.Select(n => n.Title));
        Assert.Single(data.Sites);
        Assert.Single(data.Tabs);
    }

    [Fact]
    public void Уведомления_не_теряют_того_что_ещё_пишется_из_закрытого_профиля()
    {
        var files = new FolderFiles(TestData.NewFolder());
        ProfileStore.SaveDataLater(files, new ProfileData { Tabs = [new TabState { Url = Url }], Notifications = [new() { Title = "из профиля" }] });
        ProfileStore.AddNotifications(files, [new() { Title = "новое" }], 10);
        SaveQueue.Flush();
        var data = ProfileStore.LoadData(files);
        Assert.Equal(["новое", "из профиля"], data.Notifications.Select(n => n.Title));
        Assert.Single(data.Tabs);
    }

    [Fact]
    public void История_переходит_от_вкладок_к_открытому_профилю_и_обратно_без_потерь()
    {
        var files = new FolderFiles(TestData.NewFolder());
        var tabs = new BrowsingHistory();
        tabs.Reload(files, BrowsingHistory.Load(files));
        tabs.Record("https://1.ru/", "1", null);
        tabs.Replace([new() { Id = "r", Url = "https://remote.ru/", TimeUtc = DateTime.UtcNow }, .. tabs.Items]); // синхронизация
        tabs.Record("https://2.ru/", "2", null);
        tabs.Reload(null); // профиль делают основным: владелец файла меняется

        var open = new BrowsingHistory();
        open.Reload(files, BrowsingHistory.Load(files));
        open.Record("https://3.ru/", "3", null);
        tabs.Record("https://late.ru/", "поздно", null); // вкладка ещё на экране, но писать ей уже некуда
        tabs.Flush();
        open.Reload(null);

        Assert.Equal(["https://3.ru/", "https://2.ru/", "https://remote.ru/", "https://1.ru/"], BrowsingHistory.Load(files).Select(h => h.Url));
    }
}
