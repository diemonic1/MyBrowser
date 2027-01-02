using System.Text.Json;

namespace MyBrowser.UnitTests;

/// <summary>Another profile's tabs: saving, restoring and writing into the files of a profile that is not open now.</summary>
public class OtherProfileTabsTests
{
    private const string Url = "https://a.ru/x";
    private static readonly ProfileInfo Main = new() { Id = "default", Name = "Main", IsDefault = true };
    private static readonly ProfileInfo Work = new() { Id = "work", Name = "Work" };
    private static readonly ProfileInfo Locked = new() { Id = "locked", Name = "Personal", Crypto = new ProfileCrypto() };
    private static readonly ProfileInfo[] All = [Main, Work, Locked];

    private static TabState Saved(string profile = "work") => OtherProfileTabs.Save(profile, "t1", Url, "Title", "🔥");

    [Fact]
    public void Password_was_set_and_foreign_data_has_no_addresses_of_its_tabs()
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
    public void Synced_extensions_reach_the_live_ones_and_keep_what_only_they_know()
    {
        var state = new ExtensionProfileState { Enabled = true, Folder = "a_2" };
        var gone = new ExtensionProfileState { Enabled = true, Incognito = true, Folder = "b_1" };
        var live = new ProfileData { Extensions = { ["a"] = state, ["b"] = gone }, PinnedExtensions = ["a", "b"] };
        var pinned = live.PinnedExtensions;
        var disk = new ProfileData
        {
            Extensions = { ["a"] = new() { Enabled = true, Folder = "a_1" }, ["b"] = new() { Hidden = true }, ["c"] = new() { Hidden = true } },
            PinnedExtensions = ["a"],
        };

        Assert.True(SyncedExtensions.Take(live, disk));
        Assert.Same(state, live.Extensions["a"]);
        Assert.Equal((true, "a_2"), (state.Enabled, state.Folder)); // the copy loaded into the running engine
        Assert.Equal((true, false, false), (gone.Hidden, gone.Enabled, gone.Incognito));
        Assert.True(live.Extensions["c"].Hidden);
        Assert.Same(pinned, live.PinnedExtensions);
        Assert.Equal(["a"], pinned);
        Assert.False(SyncedExtensions.Take(live, disk));
    }

    [Fact]
    public void Tab_returns_to_its_own_profile()
    {
        var state = JsonSerializer.Deserialize<TabState>(JsonSerializer.Serialize(Saved(), ProfileStore.Json), ProfileStore.Json)!;
        Assert.Equal((Work, Url), OtherProfileTabs.Read(state, All, Main));
        Assert.Equal(("t1", "Title", "🔥"), (state.Id, state.Title, state.Reaction));
    }

    [Fact]
    public void Previous_version_does_not_see_the_address_of_a_foreign_tab()
    {
        // Previous versions take a tab only if Url is a site or a file; they skip unfamiliar fields.
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Saved(), ProfileStore.Json));
        Assert.Equal("", json.RootElement.GetProperty("Url").GetString());
    }

    [Fact]
    public void Normal_tab_is_stored_as_before()
    {
        var state = new TabState { Id = "t", Url = Url, Title = "a" };
        var json = JsonSerializer.Serialize(state, ProfileStore.Json);
        Assert.DoesNotContain("ProfileId", json);
        Assert.DoesNotContain("OtherUrl", json);
        Assert.Equal((null, Url), OtherProfileTabs.Read(state, All, Main));
    }

    [Fact]
    public void Profile_is_deleted_or_password_protected_and_the_tab_returns_nowhere()
    {
        Assert.Null(OtherProfileTabs.Read(Saved("gone"), All, Main));
        Assert.Null(OtherProfileTabs.Read(Saved("locked"), All, Main));
        Assert.False(OtherProfileTabs.CanOpen(Locked, Main));
        Assert.True(OtherProfileTabs.CanOpen(Locked, Main, unlocked: true)); // the password was entered — it can be opened, remembering is still impossible
        Assert.False(OtherProfileTabs.CanOpen(Locked, Locked, unlocked: true));
        Assert.False(OtherProfileTabs.CanRemember(Locked));
        Assert.True(OtherProfileTabs.CanRemember(Work));
        Assert.False(OtherProfileTabs.CanOpen(Main, Main));
        Assert.True(OtherProfileTabs.CanOpen(Main, Work));
    }

    [Fact]
    public void Tab_of_the_windows_own_profile_becomes_a_normal_one() =>
        Assert.Equal((null, Url), OtherProfileTabs.Read(Saved(), All, Work));

    [Fact]
    public void Tab_does_not_notify_about_a_background_apps_site()
    {
        string[] apps = ["https://www.vk.com/im", "https://web.telegram.org/k/"];
        Assert.True(OtherProfileTabs.NotifiesInBackground(apps, "https://vk.com"));
        Assert.True(OtherProfileTabs.NotifiesInBackground(apps, "https://web.telegram.org/"));
        Assert.False(OtherProfileTabs.NotifiesInBackground(apps, "https://mail.ru"));
        Assert.False(OtherProfileTabs.NotifiesInBackground(apps, ""));
        Assert.False(OtherProfileTabs.NotifiesInBackground(apps, null));
    }

    [Fact]
    public void Notifications_are_appended_without_touching_the_rest_or_each_other()
    {
        var files = new FolderFiles(TestData.NewFolder());
        ProfileStore.SaveData(files, new ProfileData { Tabs = [new TabState { Url = Url }], Notifications = [new() { Title = "old" }] });
        ProfileStore.AddNotifications(files, [new() { Title = "app" }], 10);

        // Sync changed the file between the writes.
        var data = ProfileStore.LoadData(files);
        data.Sites.Add(new SiteConfig { Id = "s", Url = Url, Name = "a" });
        ProfileStore.SaveData(files, data);
        ProfileStore.AddNotifications(files, [new() { Title = "tab 2" }, new() { Title = "tab 1" }], 3);

        data = ProfileStore.LoadData(files);
        Assert.Equal(["tab 2", "tab 1", "app"], data.Notifications.Select(n => n.Title));
        Assert.Single(data.Sites);
        Assert.Single(data.Tabs);
    }

    [Fact]
    public void Notifications_do_not_lose_what_is_still_being_written_from_the_closed_profile()
    {
        var files = new FolderFiles(TestData.NewFolder());
        ProfileStore.SaveDataLater(files, new ProfileData { Tabs = [new TabState { Url = Url }], Notifications = [new() { Title = "from the profile" }] });
        ProfileStore.AddNotifications(files, [new() { Title = "new" }], 10);
        SaveQueue.Flush();
        var data = ProfileStore.LoadData(files);
        Assert.Equal(["new", "from the profile"], data.Notifications.Select(n => n.Title));
        Assert.Single(data.Tabs);
    }

    [Fact]
    public void Notification_history_of_an_open_window_is_written_whole()
    {
        var files = new FolderFiles(TestData.NewFolder());
        ProfileStore.SaveData(files, new ProfileData { Tabs = [new TabState { Url = Url }], Notifications = [new() { Title = "old" }] });
        List<NotificationRecord> history = [.. ProfileStore.LoadData(files).Notifications];
        ProfileStore.PutNotification(history, new() { Title = "10 %", Key = "ext:1" }, 3);
        ProfileStore.PutNotification(history, new() { Title = "mail" }, 3);
        ProfileStore.PutNotification(history, new() { Title = "20 %", Key = "ext:1" }, 3);
        Assert.Equal(["20 %", "mail", "old"], history.Select(n => n.Title));
        ProfileStore.PutNotification(history, new() { Title = "new" }, 3);
        ProfileStore.SaveNotifications(files, history);
        Assert.Equal(["new", "20 %", "mail"], ProfileStore.LoadData(files).Notifications.Select(n => n.Title));

        ProfileStore.SaveNotifications(files, []); // "Clear"
        Assert.Empty(ProfileStore.LoadData(files).Notifications);
        Assert.Single(ProfileStore.LoadData(files).Tabs);
    }

    [Fact]
    public void History_passes_from_tabs_to_the_open_profile_and_back_without_losses()
    {
        var files = new FolderFiles(TestData.NewFolder());
        var tabs = new BrowsingHistory();
        tabs.Reload(files, BrowsingHistory.Load(files));
        tabs.Record("https://1.ru/", "1", null);
        tabs.Replace([new() { Id = "r", Url = "https://remote.ru/", TimeUtc = DateTime.UtcNow }, .. tabs.Items]); // sync
        tabs.Record("https://2.ru/", "2", null);
        tabs.Reload(null); // the profile is made the main one: the file owner changes

        var open = new BrowsingHistory();
        open.Reload(files, BrowsingHistory.Load(files));
        open.Record("https://3.ru/", "3", null);
        tabs.Record("https://late.ru/", "late", null); // the tab is still on screen, but there is nowhere to write for it
        tabs.Flush();
        open.Reload(null);

        Assert.Equal(["https://3.ru/", "https://2.ru/", "https://remote.ru/", "https://1.ru/"], BrowsingHistory.Load(files).Select(h => h.Url));
    }
}
