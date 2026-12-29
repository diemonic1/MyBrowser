namespace MyBrowser;

/// <summary>
/// A tab of another profile in the window of the open one: how it is kept between runs and when it returns. Kept only in
/// <see cref="WindowState.Tabs"/>. The address is not in <see cref="TabState.Url"/> but in its own field: earlier versions of the program do not know
/// <see cref="TabState.ProfileId"/> and would open it in the current profile, while they skip a tab without an address.
/// </summary>
public static class OtherProfileTabs
{
    /// <summary>Whether a tab of this profile may be opened. With a password: while it is decrypted, that is, the password was entered and at least one of its tabs is still open.</summary>
    public static bool CanOpen(ProfileInfo profile, ProfileInfo? opened, bool unlocked = false) => profile != opened && (!profile.HasPassword || unlocked);

    /// <summary>
    /// Whether such a tab may be remembered outside its profile: in window settings, among closed ones. Not for a password-protected profile: address and title
    /// would lie in the clear in another profile's data. So its tabs do not return after a restart.
    /// </summary>
    public static bool CanRemember(ProfileInfo profile) => !profile.HasPassword;

    public static TabState Save(string profileId, string id, string url, string title, string? reaction) =>
        new() { Id = id, Url = "", Title = title, Reaction = reaction, ProfileId = profileId, OtherUrl = url };

    /// <summary>
    /// The profile was given a password: its tabs are removed from the data of closed profiles <paramref name="others"/>, including the backup copy, hence
    /// the double write. The open profile rewrites its own itself.
    /// </summary>
    public static void Forget(string profileId, IEnumerable<string> others)
    {
        foreach (var id in others)
        {
            var dir = ProfileStore.ProfileDir(id);
            if (!File.Exists(Path.Combine(dir, ProfileStore.DataFile))) continue;
            var files = new FolderFiles(dir);
            var data = ProfileStore.LoadData(files);
            if (data.Windows.Sum(w => w.Tabs.RemoveAll(t => t.ProfileId == profileId)) == 0) continue;
            ProfileStore.SaveData(files, data);
            ProfileStore.SaveData(files, data);
        }
    }

    /// <summary>
    /// Whose saved tab it is and its address; Owner == null: the window's profile. The profile was deleted or given a password: null, the tab does not return,
    /// still less opens in another profile.
    /// </summary>
    public static (ProfileInfo? Owner, string Url)? Read(TabState state, IEnumerable<ProfileInfo> profiles, ProfileInfo? opened)
    {
        if (state.ProfileId is not { } id) return (null, state.Url);
        if (opened?.Id == id) return (null, state.OtherUrl ?? "");
        return profiles.FirstOrDefault(p => p.Id == id) is { } owner && CanOpen(owner, opened) ? (owner, state.OtherUrl ?? "") : null;
    }

    /// <summary>
    /// A background app of the same profile already notifies about this site: the tab stays silent, otherwise one message would produce two notifications.
    /// </summary>
    public static bool NotifiesInBackground(IEnumerable<string> appUrls, string? origin) =>
        UrlUtil.HostOf(origin) is { Length: > 0 } host && appUrls.Any(u => UrlUtil.HostOf(u).Equals(host, StringComparison.OrdinalIgnoreCase));
}
