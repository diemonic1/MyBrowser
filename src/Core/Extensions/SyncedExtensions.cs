namespace MyBrowser;

/// <summary>What sync changed in the extensions of a profile whose window is open: moved into the live data without touching the rest.</summary>
public static class SyncedExtensions
{
    /// <summary>
    /// Takes from <paramref name="from"/> (just written to disk) which extensions are removed from the profile and which are pinned. Live objects stay the same:
    /// the running environment holds them, and the folder of the loaded copy is known only there. Returns whether anything changed.
    /// </summary>
    public static bool Take(ProfileData live, ProfileData from)
    {
        var changed = false;
        foreach (var (id, state) in from.Extensions)
        {
            if (!live.Extensions.TryGetValue(id, out var own)) live.Extensions[id] = own = new ExtensionProfileState();
            if (own.Hidden == state.Hidden) continue;
            (own.Hidden, own.Enabled, own.Incognito) = (state.Hidden, state.Enabled, state.Incognito);
            changed = true;
        }
        if (live.PinnedExtensions.SequenceEqual(from.PinnedExtensions)) return changed;
        var pinned = from.PinnedExtensions.ToList();
        live.PinnedExtensions.Clear();
        live.PinnedExtensions.AddRange(pinned);
        return true;
    }
}
