namespace MyBrowser.UnitTests;

/// <summary>The page owner: every record goes to its own profile, incognito writes nothing.</summary>
public class PageStoreTests
{
    private const string Url = "https://a.ru/";
    private readonly List<string> _muted = ["m.ru"];
    private int _saves;

    private static ProfileInfo Profile(string id) => new() { Id = id, Name = id };

    private ProfilePageStore Open(ProfileInfo profile, ProfileFiles files, BrowsingHistory history, PageOwnerKind kind = PageOwnerKind.OpenProfile) =>
        new(kind, profile, files, history, new BookmarkStore(), () => _muted, () => _saves++);

    [Fact]
    public void Belated_records_do_not_get_into_the_next_profile()
    {
        var history = new BrowsingHistory(); // one per program, like Session.History
        var (first, second) = (new FolderFiles(TestData.NewFolder()), new FolderFiles(TestData.NewFolder()));
        history.Reload(first);
        var a = Open(Profile("a"), first, history);
        a.RecordVisit(Url, "", null);
        history.Reload(null);
        a.Close();
        history.Reload(second);
        var b = Open(Profile("b"), second, history);
        b.RecordVisit(Url, "", "app");

        a.RecordVisit("https://late.ru/", "late", null);
        a.UpdateTitle(Url, "foreign title");
        history.Reload(null);

        var (inFirst, inSecond) = (Assert.Single(BrowsingHistory.Load(first)), Assert.Single(BrowsingHistory.Load(second)));
        Assert.Equal((Url, ""), (inFirst.Url, inFirst.Title));
        Assert.Equal((Url, "", "app"), (inSecond.Url, inSecond.Title, inSecond.SiteId));
        Assert.Null(a.Bookmarks);
        Assert.False(a.KeepsPages);
        Assert.NotNull(b.Bookmarks);
    }

    [Fact]
    public void Another_profile_writes_to_itself_while_this_one_is_open()
    {
        var (mine, other) = (new FolderFiles(TestData.NewFolder()), new FolderFiles(TestData.NewFolder()));
        var (mineHistory, otherHistory) = (new BrowsingHistory(), new BrowsingHistory());
        mineHistory.Reload(mine);
        otherHistory.Reload(other);
        var store = Open(Profile("b"), other, otherHistory, PageOwnerKind.OtherProfile);
        store.RecordVisit(Url, "", null);
        store.UpdateTitle(Url, "Title");
        otherHistory.Reload(null);
        mineHistory.Reload(null);
        Assert.Empty(BrowsingHistory.Load(mine));
        Assert.Equal("Title", Assert.Single(BrowsingHistory.Load(other)).Title);
        Assert.Same(other, store.Files);
    }

    [Fact]
    public void Icon_after_closing_is_written_to_its_own_profile()
    {
        var files = new FolderFiles(TestData.NewFolder());
        var store = Open(Profile("a"), files, new BrowsingHistory());
        store.Close();
        Assert.Same(files, store.Files);
    }

    [Fact]
    public void Icon_after_closing_does_not_land_next_to_encrypted_data()
    {
        var profile = Profile("a");
        var store = Open(profile, new FolderFiles(TestData.NewFolder()), new BrowsingHistory());
        store.Close();
        profile.Crypto = new ProfileCrypto();
        Assert.True(profile.HasPassword);
        Assert.Null(store.Files);
    }

    [Fact]
    public void While_the_password_is_being_set_a_belated_icon_is_not_written()
    {
        TestData.ClearStore();
        var profile = Profile("edit");
        var open = Open(profile, new FolderFiles(TestData.NewFolder()), new BrowsingHistory());
        open.CloseForEdit();
        Assert.Null(open.Files); // both before the mark and after it

        // The profile was closed earlier, the usual way, and the password is being set now.
        var before = Open(profile, new FolderFiles(TestData.NewFolder()), new BrowsingHistory());
        before.Close();
        Assert.NotNull(before.Files);
        Directory.CreateDirectory(ProfileStore.WebRoot);
        File.WriteAllText(Path.Combine(ProfileStore.WebRoot, "edit.change.json"), "{}");
        Assert.True(PasswordChange.IsUnfinished("edit"));
        Assert.Null(before.Files);
    }

    [Fact]
    public void Deleted_profile_is_not_resurrected_by_a_belated_icon()
    {
        var files = new FolderFiles(TestData.NewFolder());
        var store = Open(Profile("a"), files, new BrowsingHistory());
        store.Close();
        Directory.Delete(files.Root, true);
        Assert.Null(store.Files);
    }

    [Fact]
    public void Profile_site_sound_is_stored_in_the_common_settings()
    {
        var store = Open(Profile("a"), new FolderFiles(TestData.NewFolder()), new BrowsingHistory());
        Assert.True(store.IsMuted("m.ru"));
        Assert.True(store.SetMuted("a.ru", true));
        Assert.False(store.SetMuted("a.ru", true));
        Assert.True(store.SetMuted("m.ru", false));
        Assert.Equal(["a.ru"], _muted);
        Assert.Equal(2, _saves);
    }

    [Fact]
    public void Incognito_stores_nothing()
    {
        var store = new IncognitoPageStore(() => _muted);
        store.RecordVisit(Url, "Title", null);
        store.UpdateTitle(Url, "Title");
        Assert.True(store.IsMuted("m.ru"));
        Assert.True(store.SetMuted("m.ru", false));
        Assert.True(store.SetMuted("a.ru", true));
        Assert.Equal((false, true), (store.IsMuted("m.ru"), store.IsMuted("a.ru")));
        Assert.Equal(["m.ru"], _muted);
        Assert.Equal((null, null, false), (store.Files, (object?)store.Bookmarks, store.KeepsPages));
        store.Close();
        Assert.Equal((true, false), (store.IsMuted("m.ru"), store.IsMuted("a.ru")));
    }

    [Fact]
    public void Profile_cannot_be_called_incognito() =>
        Assert.Throws<ArgumentException>(() => Open(Profile("a"), new FolderFiles(TestData.NewFolder()), new BrowsingHistory(), PageOwnerKind.Incognito));
}
