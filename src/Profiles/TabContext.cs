using Microsoft.UI.Xaml.Media.Imaging;

namespace MyBrowser.Next;

/// <summary>Whose tab it is, for display: name, color and icon. No profile means incognito.</summary>
public sealed record TabOwner(ProfileInfo? Profile)
{
    public string Name => Profile?.Name ?? L.T("incognito.title");
    public string Color => Profile is { } p ? ProfileColor.Of(p) : TabContext.IncognitoColor;

    /// <summary>Round icon: profile avatar or mask.</summary>
    public Microsoft.UI.Xaml.FrameworkElement Badge(double size) => Profile is { } p ? ProfileBadge.Create(p, size) : IncognitoMask.Badge(size);
}

/// <summary>
/// Page owner: which engine opens it and where history, icons, downloads and site sound are written. Every page has one
/// (<see cref="PageView.Context"/>) and it does not change while the page lives: a tab moved to another window takes its owner along.
/// A link, a new window from a page, a tab copy, image search get the owner of the page they were opened from; "+", address bar,
/// bookmarks, history get the window's owner (<see cref="MainWindow.WindowContext"/>). It is a required parameter everywhere: a forgotten owner is
/// a build error, not a write to the wrong place.
/// </summary>
public sealed class TabContext(PageStore store, EngineHost engine, DownloadList downloads, ProfileInfo? profile)
{
    /// <summary>Incognito color: tab outline or stripe. Icon colors are in <see cref="IncognitoMask"/>.</summary>
    public const string IncognitoColor = "#554AD9";

    public PageStore Store { get; } = store;
    /// <summary>For another profile the first access starts the engine (<see cref="OtherProfile.Engine"/>).</summary>
    public EngineHost Engine => Other?.Engine ?? engine;
    /// <summary>The other profile this page belongs to; null: a page of the open profile or incognito.</summary>
    internal OtherProfile? Other { get; init; }
    /// <summary>The owner's data is read, the page may be opened. Waiting is needed only for another profile.</summary>
    internal Task ReadyAsync() => Other?.ReadyAsync() ?? Task.CompletedTask;
    /// <summary>No profile has been opened yet: this is not an owner but its absence.</summary>
    internal bool IsNone => Other == null && engine == EngineHost.None;
    public DownloadList Downloads { get; } = downloads;
    /// <summary>The page's profile; null: incognito.</summary>
    public ProfileInfo? Profile { get; } = profile;

    public PageOwnerKind Kind => Store.Kind;
    /// <summary>Incognito page. While no profile has ever been opened there is no owner at all, which is not this.</summary>
    public bool IsIncognito => Kind == PageOwnerKind.Incognito && !IsNone;
    /// <summary>The profile was closed: new pages do not open, old ones do not write.</summary>
    public bool IsClosed => Store.IsClosed;
    /// <summary>A page of the profile open now: only such tabs are saved, visible to extensions and write to the notification history.</summary>
    public bool IsOpenProfile => Kind == PageOwnerKind.OpenProfile && !IsClosed;

    /// <summary>Extensions of the incognito session; null for a profile or when the session runs in private mode, where they do not work.</summary>
    internal SessionExtensions? SessionExtensions { get; set; }
    /// <summary>The extension environment that sees this owner's pages; null: none or still starting.</summary>
    internal ExtensionRuntime? Extensions => IsOpenProfile ? ExtensionsHub.Runtime : Other != null ? Other.Extensions.Runtime : SessionExtensions?.Runtime;
    /// <summary>Extensions work on this owner's pages, even if still starting. Another profile starts its environment with its first window.</summary>
    internal bool HasExtensions => IsOpenProfile || Other != null || SessionExtensions != null;

    public TabOwner Owner { get; } = new(profile);
    public string Name => Owner.Name;
    public string Color => Owner.Color;

    /// <summary>Saved page icon: the lists and icon cache belong to the open profile, others read from their own files.</summary>
    public async Task<BitmapImage?> IconForAsync(string url) => IsOpenProfile ? await Icons.ForBookmarkAsync(url)
        : await BookmarkIcons.LoadAsync(Store.Files, url) ?? await TabIcons.LoadAsync(Store.Files, url);

    // ───────────────────────────── the open profile ─────────────────────────────

    /// <summary>
    /// Owner of the open profile's pages. With no profile now, the last closed one (or <see cref="EngineHost.None"/>): it will not open a page
    /// and writes nothing.
    /// </summary>
    public static TabContext Open { get; private set; } = None();

    private static TabContext None()
    {
        var store = new IncognitoPageStore(() => []);
        store.Close();
        return new TabContext(store, EngineHost.None, new DownloadList(), null);
    }

    /// <summary>The profile is open (<see cref="Session.Open"/>), its engine is starting: further pages are its.</summary>
    public static void OpenProfile(ProfileInfo profile, ProfileFiles files, EngineHost engine) =>
        MyBrowser.Next.Downloads.Open.Owner = Open = new TabContext(
            new ProfilePageStore(PageOwnerKind.OpenProfile, profile, files, Session.History, Session.Bookmarks, () => Session.Ui.MutedSites, Session.SaveSoon),
            engine, MyBrowser.Next.Downloads.Open, profile);

    /// <summary>Profile data is saved and released: its pages that have not answered yet write nowhere.</summary>
    /// <param name="forEdit">Closed to change the password: late icons are not written to its folder either.</param>
    public static void CloseProfile(bool forEdit = false)
    {
        if (forEdit && Open.Store is ProfilePageStore store) store.CloseForEdit();
        else Open.Store.Close();
        ImageDrag.Forget(Open); // pictures from pages of a password-protected profile do not stay open on disk
    }
}
