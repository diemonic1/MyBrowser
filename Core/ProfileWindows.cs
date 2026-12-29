namespace MyBrowser;

/// <summary>
/// Windows of another profile when that profile is made the main one: they close and reopen as its ordinary windows. Between the two,
/// addresses and positions are only here, in memory: they reach the disk already with their own profile's data. Only that profile can get them.
/// </summary>
public sealed class WindowHandover
{
    private readonly Dictionary<string, List<WindowState>> _windows = new();

    /// <summary>A window with only the start page open is not remembered: there is nothing to return in it.</summary>
    public void Keep(string profileId, IEnumerable<WindowState> windows)
    {
        var kept = windows.Where(w => w.Tabs.Count > 0).ToList();
        if (kept.Count == 0) return;
        if (_windows.TryGetValue(profileId, out var already)) already.AddRange(kept);
        else _windows[profileId] = kept;
    }

    /// <summary>Windows of this profile; a second time, nothing.</summary>
    public List<WindowState> Take(string? profileId) => profileId != null && _windows.Remove(profileId, out var windows) ? windows : [];

    /// <summary>
    /// The profile they were closed for did not open: whose remained and what addresses were in them. They are not here afterwards. A password-protected profile is never in the answer:
    /// its addresses must not be given to another profile.
    /// </summary>
    public List<(ProfileInfo Profile, string Url)> Drop(IEnumerable<ProfileInfo> profiles)
    {
        var left = profiles.Where(p => _windows.ContainsKey(p.Id) && OtherProfileTabs.CanRemember(p))
            .SelectMany(p => _windows[p.Id].SelectMany(w => w.Tabs).Select(t => (p, t.Url))).ToList();
        _windows.Clear();
        return left;
    }
}
