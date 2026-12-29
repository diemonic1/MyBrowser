namespace MyBrowser;

/// <summary>
/// Which extensions work in incognito: those enabled in the open profile with the "Allow in incognito" checkbox. A session has its own engine and
/// its own list of states: it writes nothing into the profile's states.
/// </summary>
public static class IncognitoExtensions
{
    /// <param name="forbids">The extension itself forbids incognito (<see cref="ManifestInfo.ForbidsIncognito"/>).</param>
    public static bool IsAllowed(ExtensionProfileState? state, bool forbids) => state is { Enabled: true, Hidden: false, Incognito: true } && !forbids;

    /// <summary>
    /// Whether there is anything to run: how the session stores pages depends on it (<see cref="IncognitoFolders.Choose"/>). All extensions turned off
    /// with the manager's switch: nothing to run.
    /// </summary>
    /// <param name="profile">Open profile; null: there is no profile now.</param>
    /// <param name="forbids">By library extension id; null: the extension is not in the library.</param>
    public static bool AnyAllowed(ProfileData? profile, Func<string, bool?> forbids) =>
        profile is { ExtensionsPaused: false } && profile.Extensions.Any(x => forbids(x.Key) is { } f && IsAllowed(x.Value, f));

    /// <summary>What must be in the profile's incognito template: the allowed extensions and their current copies.</summary>
    /// <param name="folderOf">Copy of the extension in the library (<see cref="ExtensionEntry.Folder"/>); null: the extension is not in the library.</param>
    public static Dictionary<string, string> Wanted(ProfileData profile, Func<string, bool?> forbids, Func<string, string?> folderOf)
    {
        var wanted = new Dictionary<string, string>();
        foreach (var (id, state) in profile.Extensions)
            if (forbids(id) is { } f && IsAllowed(state, f) && folderOf(id) is { } folder) wanted[id] = folder;
        return wanted;
    }

    /// <summary>
    /// Brings the session states in line with the profile: allowed ones are enabled, the others are removed from the engine together with data. The session
    /// itself remembers which copy of an extension is loaded (<see cref="ExtensionProfileState.Folder"/>).
    /// </summary>
    /// <param name="profile">Open profile; null: there is no profile now, nothing is allowed.</param>
    /// <returns>Something changed.</returns>
    public static bool Apply(Dictionary<string, ExtensionProfileState> session, ProfileData? profile, Func<string, bool?> forbids)
    {
        var changed = false;
        foreach (var id in session.Keys.Concat(profile?.Extensions.Keys.AsEnumerable() ?? []).ToHashSet())
        {
            var allowed = forbids(id) is { } f && IsAllowed(profile?.Extensions.GetValueOrDefault(id), f);
            if (!session.TryGetValue(id, out var state))
            {
                if (!allowed) continue;
                session[id] = state = new ExtensionProfileState { Hidden = true };
            }
            if (state.Enabled == allowed && state.Hidden != allowed) continue;
            state.Enabled = allowed;
            state.Hidden = !allowed;
            changed = true;
        }
        return changed;
    }
}
