using System.IO;

namespace MyBrowser;

/// <summary>Whose page.</summary>
public enum PageOwnerKind
{
    /// <summary>The profile open in the program.</summary>
    OpenProfile,
    /// <summary>Another profile: with its own files, and for a password-protected one with its own key.</summary>
    OtherProfile,
    /// <summary>Incognito: nothing is written to disk.</summary>
    Incognito,
}

/// <summary>
/// Where a page writes what is remembered about it: visits, titles, icons, site sound. Each page has its own owner, one until the end:
/// answers arriving when the window already has another profile do not get into someone else's data. There is deliberately no default value.
/// Use from the UI thread.
/// </summary>
public abstract class PageStore
{
    public abstract PageOwnerKind Kind { get; }

    /// <summary>The profile is closed (or incognito ended): history and bookmarks no longer accept records.</summary>
    public bool IsClosed { get; private set; }

    /// <summary>The owner's files for icons; null: nowhere to write. Ask right before writing, not before waiting.</summary>
    public abstract ProfileFiles? Files { get; }

    /// <summary>The owner's bookmarks; null: there are none or the owner is closed.</summary>
    public abstract BookmarkStore? Bookmarks { get; }

    /// <summary>Whether the page may be remembered: closed tabs, tabs on disk, tabs for other devices.</summary>
    public abstract bool KeepsPages { get; }

    /// <param name="siteId">The app the page was opened in; null: a tab.</param>
    public abstract void RecordVisit(string url, string title, string? siteId);

    /// <summary>The page title arrived after the address.</summary>
    public abstract void UpdateTitle(string url, string title);

    /// <summary>Sound of the site (domain) is turned off permanently.</summary>
    public abstract bool IsMuted(string site);

    /// <returns>false: it was so already.</returns>
    public abstract bool SetMuted(string site, bool muted);

    public virtual void Close() => IsClosed = true;
}

/// <summary>A page of a profile, the open one or another.</summary>
public sealed class ProfilePageStore(PageOwnerKind kind, ProfileInfo profile, ProfileFiles files, BrowsingHistory history, BookmarkStore? bookmarks,
    Func<List<string>> mutedSites, Action settingsChanged) : PageStore
{
    private readonly bool _hadPassword = profile.HasPassword;

    public override PageOwnerKind Kind { get; } = kind != PageOwnerKind.Incognito ? kind : throw new ArgumentException("Incognito has its own PageStore.", nameof(kind));

    private bool _forEdit;

    /// <summary>The profile was closed to set or remove a password: late icons are no longer needed.</summary>
    public void CloseForEdit()
    {
        _forEdit = true;
        Close();
    }

    /// <summary>
    /// After closing, icons are still written into their profile. Except when the profile has meanwhile been deleted, given a password, or is just being
    /// given one: a late file would lie in the clear next to encrypted data, and the password change, seeing a file newer than the verified copies,
    /// would not dare to delete the clear ones (<see cref="PasswordChange"/>).
    /// </summary>
    public override ProfileFiles? Files =>
        IsClosed && (_forEdit || PasswordChange.IsUnfinished(profile.Id) || profile.HasPassword != _hadPassword || files is FolderFiles folder && !Directory.Exists(folder.Root)) ? null : files;

    // History and bookmarks of the open profile are single objects for the program: after a profile switch they already hold the next one's data.
    public override BookmarkStore? Bookmarks => IsClosed ? null : bookmarks;
    public override bool KeepsPages => !IsClosed;

    public override void RecordVisit(string url, string title, string? siteId)
    {
        if (!IsClosed) history.Record(url, title, siteId);
    }

    public override void UpdateTitle(string url, string title)
    {
        if (!IsClosed) history.UpdateTitle(url, title);
    }

    /// <summary>
    /// A tab of a password-protected profile in another window: the common list of muted sites lies in open settings and goes to the cloud, so what is chosen here
    /// lives until the profile is closed.
    /// </summary>
    private readonly Dictionary<string, bool>? _muted = kind == PageOwnerKind.OtherProfile && profile.HasPassword ? new() : null;

    public override bool IsMuted(string site) => _muted != null && _muted.TryGetValue(site, out var muted) ? muted : mutedSites().Contains(site);

    public override bool SetMuted(string site, bool muted)
    {
        if (_muted != null)
        {
            if (IsMuted(site) == muted) return false;
            _muted[site] = muted;
            return true;
        }
        var sites = mutedSites();
        if (sites.Contains(site) == muted) return false;
        if (muted) sites.Add(site); else sites.Remove(site);
        settingsChanged();
        return true;
    }
}

/// <summary>An incognito page. Site sound starts from the common list, while what is chosen here lives until closing and does not get into settings.</summary>
public sealed class IncognitoPageStore(Func<List<string>> mutedSites) : PageStore
{
    private readonly Dictionary<string, bool> _muted = new();

    public override PageOwnerKind Kind => PageOwnerKind.Incognito;
    public override ProfileFiles? Files => null;
    public override BookmarkStore? Bookmarks => null;
    public override bool KeepsPages => false;
    public override void RecordVisit(string url, string title, string? siteId) { }
    public override void UpdateTitle(string url, string title) { }
    public override bool IsMuted(string site) => _muted.TryGetValue(site, out var muted) ? muted : mutedSites().Contains(site);

    public override bool SetMuted(string site, bool muted)
    {
        if (IsMuted(site) == muted) return false;
        _muted[site] = muted;
        return true;
    }

    public override void Close()
    {
        base.Close();
        _muted.Clear();
    }
}
