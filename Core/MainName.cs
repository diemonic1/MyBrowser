using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Name of the main profile. While the user has not changed it, the default name in the interface language is shown, while what is stored and synced is
/// the word the profile was created with. If exactly such a word was typed by hand, <see cref="ProfileInfo.TypedName"/> says so, the pname/default record.
/// The rules and examples are part of the protocol (docs/SYNC.md, 5.1; sync-vectors.json, mainName): Android computes the same.
/// </summary>
public static class MainName
{
    public const string Key = "pname/";
    /// <summary>Only the main profile has the record.</summary>
    public const string Record = Key + ProfileStore.DefaultId;
    private const string Profile = ProfileRecords.Profile + ProfileStore.DefaultId;

    /// <summary>Words the main profile has been created with. The list does not change even with new languages: in another version it would differ.</summary>
    public static readonly IReadOnlyList<string> Words = ["Основной", "Main"];

    /// <summary>No name was typed. <paramref name="typed"/>: the word was typed by hand.</summary>
    public static bool IsUntouched(string name, string? typed) => Words.Contains(name) && name != typed;

    /// <summary>How to show the profile.</summary>
    public static string Shown(ProfileInfo p) => p.IsDefault && IsUntouched(p.StoredName, p.TypedName) ? L.T("profiles.default_name") : p.StoredName;

    /// <summary>With which word to create the main profile: <paramref name="byLanguage"/> is the default name in the interface language.</summary>
    public static string First(string byLanguage) => Words.Contains(byLanguage) ? byLanguage : "Main";

    /// <summary>The user typed a name. The same as is already shown is not an edit: when the language changes, the name changes too.</summary>
    public static void Rename(ProfileInfo p, string name)
    {
        if (name == Shown(p)) return;
        p.StoredName = name;
        if (p.IsDefault && Words.Contains(name)) p.TypedName = name;
    }

    // ───────────────────────────── sync ─────────────────────────────

    public static void Capture(IEnumerable<ProfileInfo> profiles, IDictionary<string, string> map)
    {
        if (profiles.FirstOrDefault(p => p.IsDefault)?.TypedName is { } typed) map[Record] = SyncProfile.Text(typed);
    }

    /// <summary>A record from another device; true: the mark changed.</summary>
    public static bool Apply(IEnumerable<ProfileInfo> profiles, IReadOnlyDictionary<string, string?> changes, ICollection<string> done)
    {
        if (!changes.TryGetValue(Record, out var value)) return false;
        done.Add(Record);
        if (profiles.FirstOrDefault(p => p.IsDefault) is not { } main || value != null && Read(value) == null) return false;
        var typed = value == null ? null : Read(value);
        if (main.TypedName == typed) return false;
        main.TypedName = typed;
        return true;
    }

    /// <summary>Value of the record; null: not a string.</summary>
    public static string? Read(string json)
    {
        try { return JsonSerializer.Deserialize<string>(json); }
        catch (JsonException) { return null; }
    }

    private static string? NameOf(string? profile)
    {
        try { return profile != null && JsonNode.Parse(profile) is JsonObject o && o["n"] is JsonValue n && n.TryGetValue<string>(out var name) ? name : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>This record is the main profile with an untouched name. When it first gets into the shared data, it is older than any typed name.</summary>
    public static bool IsUntouched(string key, IReadOnlyDictionary<string, string> local) =>
        key == Profile && NameOf(local.GetValueOrDefault(Profile)) is { } name && IsUntouched(name, local.GetValueOrDefault(Record) is { } typed ? Read(typed) : null);

    /// <summary>
    /// The default word was typed again and a mark for it already exists: it is written once more, together with the name. Otherwise a mark from another device, where
    /// a different word was typed while offline, would be newer and the name older, and it would be considered untouched. Call before merging with other records.
    /// </summary>
    public static void Retype(SyncState state, IEnumerable<ProfileRecords.Edit> edits, string device)
    {
        if (edits.FirstOrDefault(e => e.Key == Profile) is not { } edit || !edit.Changed("n") || NameOf(edit.Mine.ToJsonString()) is not { } name || !Words.Contains(name)) return;
        if (state.Items.TryGetValue(Record, out var it) && it.Shared is { } value && !it.HasL && Read(value) == name && it.S < edit.Time) SyncState.Change(it, value, edit.Time, device);
    }

    /// <summary>
    /// First sync with a non-empty cloud, after merging: here a name was typed while in the cloud it is untouched, the typed one wins.
    /// In everything else the cloud prevails.
    /// </summary>
    public static void KeepTyped(SyncState state, IReadOnlyDictionary<string, string> local, long now, string device)
    {
        if (NameOf(local.GetValueOrDefault(Profile)) is not { } mine || IsUntouched(Profile, local)) return;
        if (!state.Items.TryGetValue(Profile, out var it) || NameOf(it.Shared) is not { } shared) return;
        var typed = state.Items.GetValueOrDefault(Record);
        if (!IsUntouched(shared, typed?.Shared is { } word ? Read(word) : null)) return;
        var value = JsonNode.Parse(it.V!)!;
        value["n"] = mine;
        var here = it.Expected;
        SyncState.Change(it, value.ToJsonString(SyncProfile.Json), now, device);
        it.SetLocal(here);
        it.P = it.HasL;
        if (Words.Contains(mine) && typed != null && (typed.Shared is not { } known || Read(known) != mine)) SyncState.Change(typed, SyncProfile.Text(mine), now, device);
    }
}
