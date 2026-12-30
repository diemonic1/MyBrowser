namespace MyBrowser;

/// <summary>
/// The user's answers "may this site send notifications" of a profile: site address → allowed. The engine acts by its own copy, but it cannot be synced,
/// so the profile data holds the answers (<see cref="ProfileData.NotifySites"/>) and the engine is brought to them.
/// In sync each answer is a record "ns/&lt;address&gt;" with the value true or false (docs/SYNC.md, 5.2). An answer is changed but never deleted.
/// </summary>
public static class NotifySites
{
    public const string Key = "ns/";

    /// <summary>The address in the one form used as a key: scheme, host, the port if it is not the usual one. null: not a site.</summary>
    public static string? Origin(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.Host.Length == 0) return null;
        var host = u.HostNameType == UriHostNameType.IPv6 ? u.Host : u.IdnHost;
        return u.Scheme + "://" + host.ToLowerInvariant() + (u.IsDefaultPort ? "" : ":" + u.Port);
    }

    /// <summary>A record this version understands; anything else from the cloud is passed on as is.</summary>
    public static bool IsRecord(string key, string? value) =>
        value is "true" or "false" && key.StartsWith(Key, StringComparison.Ordinal) && Origin(key[Key.Length..]) == key[Key.Length..];

    /// <summary>
    /// Saved answers against what the engine has: ours win, those only the engine knows (given before the answers were saved here) are added.
    /// </summary>
    /// <returns>All answers and those the engine must be told.</returns>
    public static (Dictionary<string, bool> All, List<KeyValuePair<string, bool>> ForEngine) Reconcile(
        IReadOnlyDictionary<string, bool> saved, IReadOnlyDictionary<string, bool> engine)
    {
        var all = new Dictionary<string, bool>(saved);
        foreach (var (site, allowed) in engine) all.TryAdd(site, allowed);
        return (all, all.Where(s => !engine.TryGetValue(s.Key, out var has) || has != s.Value).ToList());
    }
}
