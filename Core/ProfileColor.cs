using System.Text;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Profile color. If not chosen, it is taken from a set by id: looks random but is the same on all devices and stored nowhere.
/// A hand-picked one lies in <see cref="ProfileInfo.Color"/> and is synced as its own record pcolor/&lt;id&gt;.
/// The set, the calculation and the examples are part of the protocol (docs/SYNC.md, 5.1; sync-vectors.json, profileColor): Android computes the same.
/// </summary>
public static class ProfileColor
{
    public const string Key = "pcolor/";

    /// <summary>Order matters: which color a profile gets depends on it. There is none equal to incognito's (#554AD9); the closest is blue #2F5FD0.</summary>
    public static readonly IReadOnlyList<string> Palette =
    [
        "#FF4060", "#C43300", "#EE7430", "#946320", "#C29200", "#8AA80F",
        "#0A8F35", "#22AD96", "#107C96", "#1FA2FF", "#2F5FD0", "#CC1A73",
    ];

    /// <summary>FNV-1a (32 bits) of UTF-8.</summary>
    public static uint HashOf(string id)
    {
        var h = 2166136261u;
        foreach (var b in Encoding.UTF8.GetBytes(id)) h = unchecked((h ^ b) * 16777619u);
        return h;
    }

    public static string Default(string id) => Palette[(int)(HashOf(id) % (uint)Palette.Count)];

    /// <summary>Which color to show the profile with.</summary>
    public static string Of(ProfileInfo p) => Normal(p.Color) ?? Default(p.Id);

    /// <summary>"#RRGGBB" in upper case; null: not a color.</summary>
    public static string? Normal(string? text) =>
        text is { Length: 7 } && text[0] == '#' && text.Skip(1).All(char.IsAsciiHexDigit) ? text.ToUpperInvariant() : null;

    /// <summary>A white letter is not visible on a light color, a dark one is needed.</summary>
    public static bool NeedsDarkLetter(string color)
    {
        var c = Convert.ToInt32(color[1..], 16);
        return 299 * (c >> 16) + 587 * (c >> 8 & 255) + 114 * (c & 255) > 160_000;
    }

    // ───────────────────────────── sync ─────────────────────────────

    /// <summary>Records of chosen colors; a default color has no record.</summary>
    public static void Capture(IEnumerable<ProfileInfo> profiles, IDictionary<string, string> map)
    {
        foreach (var p in profiles)
            if (Normal(p.Color) is { } color) map[Key + p.Id] = SyncProfile.Text(color);
    }

    /// <summary>
    /// Colors from another device; returns the profiles whose color changed. The color of a profile that
    /// is not here yet does not go into <paramref name="done"/>: it will wait for it. <paramref name="isDeleted"/>: the profile (id) was deleted on another device, and the color
    /// was deleted with it, but here the profile is still alive and the user may keep it (SyncHub.AskDeletedProfilesAsync).
    /// </summary>
    public static List<ProfileInfo> Apply(IReadOnlyCollection<ProfileInfo> profiles, IReadOnlyDictionary<string, string?> changes, ICollection<string> done, Func<string, bool> isDeleted)
    {
        var changed = new List<ProfileInfo>();
        foreach (var (k, value) in changes)
        {
            if (!k.StartsWith(Key, StringComparison.Ordinal)) continue;
            var id = k[Key.Length..];
            var color = value == null ? null : Read(value);
            var skip = !ProfileStore.IsSafeId(id) || (value == null ? isDeleted(id) : color == null);
            var p = profiles.FirstOrDefault(x => x.Id == id);
            if (p == null && !skip && value != null) continue;
            done.Add(k);
            if (p == null || skip || p.Color == color) continue;
            p.Color = color;
            changed.Add(p);
        }
        return changed;
    }

    /// <summary>
    /// The settings were overwritten by an earlier version of the program that does not know colors (it was run on the same data): the chosen colors
    /// are restored from the sync state, otherwise their loss would look like "returned to default".
    /// </summary>
    public static bool Restore(IEnumerable<ProfileInfo> profiles, SyncState state)
    {
        var any = false;
        lock (state)
            foreach (var p in profiles)
                if (Normal(p.Color) == null && state.Items.TryGetValue(Key + p.Id, out var it) && it.Expected is { } value && Read(value) is { } color)
                {
                    p.Color = color;
                    any = true;
                }
        return any;
    }

    /// <summary>Value of the record; null: not a string or not a color.</summary>
    public static string? Read(string json)
    {
        try { return Normal(JsonSerializer.Deserialize<string>(json)); }
        catch (JsonException) { return null; }
    }
}
