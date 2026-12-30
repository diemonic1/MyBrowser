using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyBrowser;

/// <summary>Ready JSON text that is written and read as is.</summary>
public sealed class RawJsonConverter : JsonConverter<string>
{
    public override string? Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return doc.RootElement.GetRawText();
    }

    public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options) => writer.WriteRawValue(value, skipInputValidation: true);
}

/// <summary>
/// One record of the shared data: a bookmark, app, setting… The later change wins (S, on equality D).
/// L, HasL and P are only for this device, they do not go to the cloud.
/// </summary>
public sealed class SyncItem
{
    /// <summary>Value (JSON); null: deleted.</summary>
    [JsonPropertyName("v"), JsonConverter(typeof(RawJsonConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? V { get; set; }
    /// <summary>When changed (ms UTC; 0: was on the device before the first sync).</summary>
    [JsonPropertyName("s")] public long S { get; set; }
    /// <summary>Which device changed it.</summary>
    [JsonPropertyName("d")] public string D { get; set; } = "";
    /// <summary>Deleted.</summary>
    [JsonPropertyName("x"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool X { get; set; }

    /// <summary>How this record looks here, if not as in the shared data (not applied yet or expressed differently here).</summary>
    [JsonPropertyName("l"), JsonConverter(typeof(RawJsonConverter)), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? L { get; set; }
    [JsonPropertyName("hl"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool HasL { get; set; }
    /// <summary>Came from another device and is not applied here yet.</summary>
    [JsonPropertyName("p"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] public bool P { get; set; }

    /// <summary>What must be on the device if nothing changed it; null: there must be no record.</summary>
    [JsonIgnore] public string? Expected => HasL ? L : X ? null : V;
    [JsonIgnore] public string? Shared => X ? null : V;

    /// <summary>The real L, HasL and P while the record lies on disk disguised as unknown (<see cref="SyncState.ForDisk"/>).</summary>
    [JsonPropertyName("own"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public SyncItem? Own { get; set; }

    public void SetLocal(string? value)
    {
        HasL = value != Shared;
        L = HasL ? value : null;
    }

    public SyncItem Public() => new() { V = V, S = S, D = D, X = X };
}

/// <summary>Shared data of one section (settings, profile, history) and what of others' files has already been read.</summary>
public sealed class SyncState
{
    [JsonPropertyName("items")] public Dictionary<string, SyncItem> Items { get; set; } = new();
    /// <summary>Device → version of its file already merged here.</summary>
    [JsonPropertyName("seen")] public Dictionary<string, string> Seen { get; set; } = new();

    [JsonIgnore] public bool IsNew { get; set; }

    /// <summary>Records of deletions are kept for half a year: a device that was silent longer may bring the deleted back.</summary>
    public static readonly TimeSpan KeepDeleted = TimeSpan.FromDays(180);

    /// <summary>Records whose disappearance here does not mean "delete everywhere" (the program cleans icons itself).</summary>
    private static bool KeepsWhenGone(string key) => key.StartsWith("f/tab-icons/", StringComparison.Ordinal);

    /// <summary>
    /// A setting where "not chosen" is null: there is then no record. If it disappeared here, an earlier version of the program run on the same
    /// data lost it: do not delete on other devices, apply anew here. If it appeared, it is always the user's choice.
    /// </summary>
    public const string LateSetting = "ui/" + nameof(UiSettings.SpecialTabs);

    /// <summary>Profile folder with the settings of the built-in start page (tablo).</summary>
    public const string TabloDir = "tablo/";
    private static bool IsTablo(string key) => key.StartsWith("f/" + TabloDir, StringComparison.Ordinal);

    /// <summary>
    /// The tablo from another device is not applied here yet: the records were not deleted, but there is no file. This happens without P too,
    /// the record was accepted by a version of the program that did not know these files.
    /// </summary>
    private static bool TabloWaits(string key, SyncItem it) => it is { HasL: true, L: null, X: false } && IsTablo(key);

    /// <summary>
    /// An answer about notifications accepted by a version of the program that did not know such records: it is not applied here, and what the engine
    /// has here is not an edit. Unlike a record just read from disk (<see cref="ForDisk"/>) it has no P.
    /// </summary>
    private static bool AnswerWaits(string key, SyncItem it) => it is { HasL: true, L: null, X: false, P: false } && NotifySites.IsRecord(key, it.V);

    /// <summary>
    /// The first answer about a site: every device has its own from the time they were not synced, and which one is later is unknown. "Allowed" wins: it could only be
    /// given on purpose, while a refusal could not be taken back then. Any later change is newer than both.
    /// </summary>
    private static long? FirstAnswer(string key, string value) => !NotifySites.IsRecord(key, value) ? null : value == "true" ? 2 : 1;

    /// <summary>
    /// State for writing to disk. An earlier version of the program may be run on the same data: it has no record it does not know,
    /// and it would delete it on all devices. So such records lie as unknown ones (protocol section 6.6), with the real marks alongside,
    /// in a field that the earlier version drops. Then the record is applied here anew. pname (<see cref="MainName"/>) has no marks alongside: versions
    /// 2.0.151–2.0.181 already understand this field but not the record itself, and would delete it. After start it is simply applied once more.
    /// Notification answers (<see cref="NotifySites"/>) go the same way.
    /// </summary>
    public SyncState ForDisk()
    {
        if (!Items.Any(Hides)) return this;
        return new SyncState
        {
            Seen = Seen,
            Items = Items.ToDictionary(i => i.Key, i => !Hides(i) ? i.Value : new SyncItem
            {
                V = i.Value.V, S = i.Value.S, D = i.Value.D, HasL = true, P = true,
                Own = i.Key == MainName.Record || i.Key.StartsWith(NotifySites.Key, StringComparison.Ordinal) ? null : new SyncItem { L = i.Value.L, HasL = i.Value.HasL, P = i.Value.P },
            }),
        };
    }

    private static bool Hides(KeyValuePair<string, SyncItem> i) =>
        (i.Key == LateSetting || i.Key.StartsWith(ProfileColor.Key, StringComparison.Ordinal) || i.Key == MainName.Record
            || i.Key.StartsWith(NotifySites.Key, StringComparison.Ordinal)) && i.Value is { X: false, Expected: not null };

    /// <summary>Back after <see cref="ForDisk"/>.</summary>
    public SyncState FromDisk()
    {
        foreach (var it in Items.Values)
            if (it.Own is { } own) (it.L, it.HasL, it.P, it.Own) = (own.L, own.HasL, own.P, null);
        return this;
    }

    /// <summary>
    /// Finds what changed on the device since last time. <paramref name="join"/>: first sync with an already
    /// non-empty cloud: the local data is considered the oldest, the cloud prevails.
    /// </summary>
    public void Diff(IReadOnlyDictionary<string, string> local, long now, string device, bool join)
    {
        // Each device transfers the tablo settings from the page once (TabloPage): those appearing for the first time are the oldest (S = 0),
        // otherwise the device updated last would overwrite the others' settings with them. An untouched main profile name (MainName) yields to a typed one.
        foreach (var (key, value) in local)
        {
            if (!Items.TryGetValue(key, out var it))
            {
                Items[key] = new SyncItem { V = value, S = join || IsTablo(key) ? 0 : MainName.IsUntouched(key, local) ? 1 : FirstAnswer(key, value) ?? now, D = device };
                continue;
            }
            if (value == it.Expected) continue;
            if (!it.X && value == it.V) { Settle(it); continue; }
            // A setting appeared after a program update while its value from another device was already waiting: this is not a change.
            if (it is { P: true, HasL: true, L: null } && key != LateSetting && key.StartsWith("ui/", StringComparison.Ordinal)) { it.L = value; continue; }
            if (TabloWaits(key, it) || AnswerWaits(key, it)) { it.L = value; it.P = true; continue; }
            Change(it, value, now, device);
        }
        foreach (var (key, it) in Items)
        {
            if (local.ContainsKey(key)) continue;
            if (TabloWaits(key, it) || AnswerWaits(key, it)) it.P = true;
            if (it.Expected == null) continue;
            if (it.X) Settle(it);
            else if (key == LateSetting || NotifySites.IsRecord(key, it.V)) { it.HasL = true; it.L = null; it.P = true; }
            else if (KeepsWhenGone(key)) { it.HasL = true; it.L = null; it.P = false; }
            else Change(it, null, now, device);
        }
    }

    /// <summary>Records that Diff would consider deleted.</summary>
    public IEnumerable<string> Missing(IReadOnlyDictionary<string, string> local) =>
        Items.Where(i => !i.Value.X && i.Value.Expected != null && !local.ContainsKey(i.Key)).Select(i => i.Key);

    private static void Settle(SyncItem it)
    {
        it.HasL = false;
        it.L = null;
        it.P = false;
    }

    public static void Change(SyncItem it, string? value, long now, string device)
    {
        (it.V, it.X, it.S, it.D) = (value, value == null, Math.Max(now, it.S + 1), device);
        Settle(it);
    }

    /// <summary>Adds records of another device: where they are newer, they are taken and wait to be applied (P).</summary>
    public void Merge(IReadOnlyDictionary<string, SyncItem> other, long now)
    {
        var old = now - (long)KeepDeleted.TotalMilliseconds;
        foreach (var (key, r) in other)
        {
            if (!Items.TryGetValue(key, out var it))
            {
                if (r.X && r.S < old) continue;
                Items[key] = it = r.Public();
                if (!r.X) { it.HasL = true; it.P = true; }
                continue;
            }
            if (r.S < it.S || r.S == it.S && string.CompareOrdinal(r.D, it.D) <= 0) continue;
            var here = it.Expected;
            (it.V, it.S, it.D, it.X) = (r.V, r.S, r.D, r.X);
            it.SetLocal(here);
            it.P = it.HasL;
        }
        foreach (var key in Items.Where(i => i.Value.X && !i.Value.HasL && i.Value.S < old).Select(i => i.Key).ToList()) Items.Remove(key);
    }
}

/// <summary>A section file in the cloud.</summary>
public sealed class SyncDocument
{
    [JsonPropertyName("items")] public Dictionary<string, SyncItem> Items { get; set; } = new();
}

/// <summary>The main file of a device: written last and says which versions of its other files are in force.</summary>
public sealed class SyncManifest
{
    public int Format { get; set; } = 1;
    public string Name { get; set; } = "";
    public DateTime Utc { get; set; }
    /// <summary>File → version (content fingerprint).</summary>
    public Dictionary<string, string> Files { get; set; } = new();
    /// <summary>How many requests this device made in a month; null: an old version.</summary>
    public RequestCounts? Requests { get; set; }
    /// <summary>The last call to sync: each new one has its own value (time). Compared for equality only.</summary>
    public string? Call { get; set; }
}

/// <summary>Where in a pack an image or another file lies.</summary>
public sealed record BlobPlace(string Pack, int Offset, int Length);

/// <summary>Tabs open on another device.</summary>
public sealed class DeviceTabs
{
    /// <summary>A device's folder in the cloud.</summary>
    public string DeviceId { get; set; } = "";
    public string Device { get; set; } = "";
    public DateTime Utc { get; set; }
    public List<TabState> Tabs { get; set; } = new();
}
