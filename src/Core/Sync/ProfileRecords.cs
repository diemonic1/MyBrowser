using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Records of the shared data that belong to a profile. They are deleted together with it, and if the user kept a profile deleted elsewhere,
/// they return together too: without the keys its files would go to the cloud without the profile key. Add a new record about a profile here
/// (<see cref="MainName.Record"/> is not needed here: the main profile is not deleted).
/// </summary>
public static class ProfileRecords
{
    public const string Profile = "profile/", Crypto = "pcrypto/", Avatar = "avatar/";
    /// <summary>Everything except the profile itself.</summary>
    private static readonly string[] Belongings = [Crypto, ProfileColor.Key, Avatar];

    /// <summary>The profile is alive for everyone.</summary>
    private static bool IsAlive(SyncState state, string id) => state.Items.TryGetValue(Profile + id, out var it) && !it.X;

    /// <summary>Deleted on another device but still here.</summary>
    private static bool IsGoneElsewhere(SyncItem it) => it is { X: true, HasL: true, L: not null };

    /// <summary>"Keep": the profile and everything that belongs to it are alive again, and for everyone.</summary>
    public static void Restore(SyncState state, string id, long now, string device)
    {
        foreach (var kind in Belongings.Prepend(Profile))
            if (state.Items.TryGetValue(kind + id, out var it) && IsGoneElsewhere(it)) SyncState.Change(it, it.L, now, device);
    }

    /// <summary>Records deleted together with their profile about which the user has not been asked yet: record key → deletion time.</summary>
    public static Dictionary<string, long> DeletedWithProfile(SyncState state)
    {
        var result = new Dictionary<string, long>();
        foreach (var (key, it) in state.Items)
            if (key.StartsWith(Profile, StringComparison.Ordinal) && IsGoneElsewhere(it))
                foreach (var kind in Belongings)
                    if (state.Items.TryGetValue(kind + key[Profile.Length..], out var own) && IsGoneElsewhere(own)) result[kind + key[Profile.Length..]] = own.S;
        return result;
    }

    /// <summary>
    /// The profile came back to life without the user's answer (it was renamed here or kept on another device): what was deleted with it
    /// (<paramref name="before"/>: before reconciliation) returns too. Or the reverse: here it was renamed later than it was deleted there, and the name won;
    /// in that device's file (<paramref name="documents"/>) the profile was deleted at the same instant as the keys, so the password was not removed separately.
    /// </summary>
    public static void RestoreRevived(SyncState state, IReadOnlyDictionary<string, long> before, IEnumerable<IReadOnlyDictionary<string, SyncItem>> documents, long now, string device)
    {
        void Return(string key, long deleted)
        {
            if (state.Items.TryGetValue(key, out var it) && IsGoneElsewhere(it) && it.S == deleted && IsAlive(state, key[(key.IndexOf('/') + 1)..]))
                SyncState.Change(it, it.L, now, device);
        }
        foreach (var (key, deleted) in before) Return(key, deleted);
        foreach (var items in documents)
            foreach (var (key, profile) in items)
                if (profile.X && key.StartsWith(Profile, StringComparison.Ordinal))
                    foreach (var kind in Belongings)
                        if (items.TryGetValue(kind + key[Profile.Length..], out var own) && own.X && own.S == profile.S && own.D == profile.D) Return(kind + key[Profile.Length..], own.S);
    }

    // ───────────────────────────── fields of one record ─────────────────────────────

    /// <summary>Fields of <c>profile/&lt;id&gt;</c> that the user changes, each on its own.</summary>
    private static readonly string[] Fields = ["n", "b"];

    /// <summary>A profile record changed here: what it was on the device, what it became (and when) and what was in the shared data.</summary>
    public sealed record Edit(string Key, JsonObject Base, JsonObject Mine, long Time, SyncItem Shared)
    {
        public bool Changed(string field) => !JsonNode.DeepEquals(Base[field], Mine[field]);
    }

    /// <summary>Live profile records before reconciliation: the local view and the shared one.</summary>
    public static Dictionary<string, (string Here, SyncItem Shared)> Before(SyncState state) =>
        state.Items.Where(i => i.Key.StartsWith(Profile, StringComparison.Ordinal) && !i.Value.X && i.Value.Expected != null)
            .ToDictionary(i => i.Key, i => (i.Value.Expected!, i.Value.Public()));

    /// <summary>What of <paramref name="before"/> was changed here. Call after reconciling with own data, before merging with others'.</summary>
    public static List<Edit> Edits(SyncState state, IReadOnlyDictionary<string, (string Here, SyncItem Shared)> before)
    {
        var edits = new List<Edit>();
        foreach (var (key, (here, shared)) in before)
            if (state.Items.TryGetValue(key, out var it) && !it.X && it.S != shared.S && Object(here) is { } was && Object(it.V) is { } mine)
                edits.Add(new(key, was, mine, it.S, shared));
        return edits;
    }

    /// <summary>
    /// After the merge: the record is one for name and notifications, and a device that had not yet seen a rename elsewhere wrote it whole. What was changed only
    /// on one side is taken from where it was changed; changed on both, the later wins, as with all records.
    /// </summary>
    public static void MergeFields(SyncState state, IEnumerable<Edit> edits, IReadOnlyCollection<IReadOnlyDictionary<string, SyncItem>> documents, long now, string device)
    {
        foreach (var e in edits)
        {
            if (!state.Items.TryGetValue(e.Key, out var it) || it.X) continue;
            var theirs = e.Shared;
            foreach (var items in documents)
                if (items.TryGetValue(e.Key, out var r) && !r.X && IsLater(r, theirs.S, theirs.D)) theirs = r;
            if (Object(theirs.V) is not { } result) continue;
            var theyWin = IsLater(theirs, e.Time, device);
            foreach (var field in Fields)
                if (e.Changed(field) && (!theyWin || JsonNode.DeepEquals(e.Base[field], result[field]))) result[field] = e.Mine[field]?.DeepClone();
            if (JsonNode.DeepEquals(result, Object(it.V))) continue;
            var here = it.Expected;
            SyncState.Change(it, result.ToJsonString(SyncProfile.Json), now, device);
            it.SetLocal(here);
            it.P = it.HasL;
        }
    }

    private static bool IsLater(SyncItem it, long time, string device) => it.S > time || it.S == time && string.CompareOrdinal(it.D, device) > 0;

    private static JsonObject? Object(string? json)
    {
        try { return json == null ? null : JsonNode.Parse(json) as JsonObject; }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// Profiles that have a password here while their keys were removed from the shared data although the profile itself is alive: the password was removed on another device
    /// or the profile returned without keys (versions before 2.0.153 did that). The records cannot tell one from the other, the user decides.
    /// </summary>
    public static List<string> LostKeys(SyncState state) =>
        state.Items.Where(i => i.Key.StartsWith(Crypto, StringComparison.Ordinal) && IsGoneElsewhere(i.Value) && IsAlive(state, i.Key[Crypto.Length..]))
            .Select(i => i.Key[Crypto.Length..]).ToList();

    /// <summary>
    /// An avatar from another device goes into the file <paramref name="path"/> (<paramref name="value"/> null: removed); false: the image has not downloaded yet. <paramref name="profileDeleted"/>:
    /// the profile itself was deleted with it: until the user answers the file stays, otherwise "Keep" would have nothing to return.
    /// </summary>
    public static async Task<bool> ApplyAvatarAsync(string path, string? value, bool profileDeleted, Func<string, Task<byte[]?>> blob)
    {
        if (value == null)
        {
            if (!profileDeleted && File.Exists(path)) File.Delete(path);
            return true;
        }
        if (SyncEngine.HashOf(value) is not { } hash || await blob(hash) is not { } png) return false;
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllBytesAsync(path, png);
        return true;
    }
}
