namespace MyBrowser;

/// <summary>
/// Who holds an incognito session (each of its windows and each of its tabs in an ordinary window) or another profile (its windows and tabs). When the last one leaves,
/// the session ends. The same one is never counted twice, on entry or on exit: an extra call will not keep the session alive forever or close it under someone else's tab.
/// </summary>
public sealed class SessionUsers
{
    private readonly HashSet<object> _users = new(ReferenceEqualityComparer.Instance);

    public bool IsEmpty => _users.Count == 0;

    public void Enter(object user) => _users.Add(user);

    /// <returns>The last one left.</returns>
    public bool Leave(object user) => _users.Remove(user) && _users.Count == 0;

    /// <summary>If all of these leave, the session ends.</summary>
    public bool EndsWithout(IEnumerable<object> leaving)
    {
        if (_users.Count == 0) return false;
        var gone = new HashSet<object>(leaving, ReferenceEqualityComparer.Instance);
        return _users.All(gone.Contains);
    }
}

/// <summary>Where a tab may be moved.</summary>
public static class TabMoves
{
    /// <summary>
    /// An incognito tab fits into any window, but an incognito window takes only incognito tabs: another tab would write from there into the profile although the window promises
    /// that nothing will remain. In another profile's window only tabs of that profile: otherwise it is unclear whose window it is.
    /// </summary>
    /// <param name="tabProfile">Id of the tab's profile; null: incognito.</param>
    /// <param name="windowProfile">Id of the profile whose window it is; null: incognito window.</param>
    public static bool CanJoin(PageOwnerKind tab, string? tabProfile, PageOwnerKind window, string? windowProfile) => window switch
    {
        PageOwnerKind.OpenProfile => true,
        PageOwnerKind.Incognito => tab == PageOwnerKind.Incognito,
        _ => tab == PageOwnerKind.OtherProfile && tabProfile != null && tabProfile == windowProfile,
    };
}

/// <summary>Link menu items "Open in Incognito window", "Open in Incognito tab".</summary>
public static class LinkMenu
{
    /// <summary>
    /// Sites always, files only from a page that was itself opened from a file: the engine does not let a site link open file://, and the menu must
    /// not get around it (an address like file://server/… would give a foreign server the Windows logon data).
    /// </summary>
    public static bool CanOpen(string? link, string? page)
    {
        if (!Uri.TryCreate(link, UriKind.Absolute, out var to)) return false;
        if (to.Scheme == Uri.UriSchemeHttp || to.Scheme == Uri.UriSchemeHttps) return to.Host.Length > 0;
        return to.IsFile && Uri.TryCreate(page, UriKind.Absolute, out var from) && from.IsFile;
    }
}
