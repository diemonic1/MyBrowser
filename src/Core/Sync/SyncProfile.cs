using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MyBrowser;

/// <summary>
/// Profile data as sync sees it: turns it into separate records (an app, a bookmark, a history page)
/// and back. App and bookmark objects stay the same when applying: open windows rely on them.
/// </summary>
public sealed class SyncProfile
{
    public const int HistoryMax = 5000;

    public required ProfileFiles Files { get; init; }
    public List<SiteConfig> Sites { get; set; } = new();
    public List<BookmarkNode> Bar { get; set; } = new();
    public List<HistoryEntry> History { get; set; } = new();
    public List<string> Pinned { get; set; } = new();
    /// <summary>Extensions removed from this profile.</summary>
    public HashSet<string> HiddenExtensions { get; set; } = new();
    /// <summary>Which sites may send notifications; replaced by a new object when changed from another device.</summary>
    public Dictionary<string, bool> NotifySites { get; set; } = new();

    public static readonly JsonSerializerOptions Json = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private sealed class Bm
    {
        [JsonPropertyName("t")] public string Title { get; set; } = "";
        [JsonPropertyName("u")] public string? Url { get; set; }
        [JsonPropertyName("f")] public string? From { get; set; }
        [JsonPropertyName("p")] public string Parent { get; set; } = "";
    }

    private sealed class Hi
    {
        [JsonPropertyName("u")] public string Url { get; set; } = "";
        [JsonPropertyName("t")] public string Title { get; set; } = "";
        [JsonPropertyName("d")] public long Time { get; set; }
        [JsonPropertyName("s")] public string? Site { get; set; }
    }

    // ───────────────────────────── data → records ─────────────────────────────

    public static string Text<T>(T value) => JsonSerializer.Serialize(value, Json);

    /// <summary>Apps, bookmarks, pinned and removed-from-profile extensions.</summary>
    public Dictionary<string, string> Capture()
    {
        var map = new Dictionary<string, string>();
        foreach (var s in Sites)
            // Popup and window positions are per device: they depend on its screen.
            map["site/" + s.Id] = Text(new SiteConfig { Id = s.Id, Url = s.Url, Name = s.Name, IconUrl = s.IconUrl, Preload = s.Preload, KeepAlive = s.KeepAlive, Extra = s.Extra });
        if (Sites.Count > 0) map["sites"] = Text(Sites.Select(s => s.Id));
        if (Pinned.Count > 0) map["pins"] = Text(Pinned);
        foreach (var id in HiddenExtensions) map["exh/" + id] = "true";
        foreach (var (site, allowed) in NotifySites) map[MyBrowser.NotifySites.Key + site] = Text(allowed);
        void Walk(List<BookmarkNode> list, string parent)
        {
            if (list.Count > 0) map["bmo/" + parent] = Text(list.Select(n => n.Id));
            foreach (var n in list)
            {
                map["bm/" + n.Id] = Text(new Bm { Title = n.Title, Url = n.Url, From = n.From, Parent = parent });
                if (n.Children != null) Walk(n.Children, n.Id);
            }
        }
        Walk(Bar, "");
        return map;
    }

    public Dictionary<string, string> CaptureHistory()
    {
        var map = new Dictionary<string, string>(History.Count);
        foreach (var h in History)
            map["h/" + h.Id] = Text(new Hi { Url = h.Url, Title = h.Title, Time = new DateTimeOffset(DateTime.SpecifyKind(h.TimeUtc, DateTimeKind.Utc)).ToUnixTimeMilliseconds(), Site = h.SiteId });
        return map;
    }

    /// <summary>The time of a history page from its record.</summary>
    public static long HistoryTime(string value) => JsonSerializer.Deserialize<Hi>(value, Json)?.Time ?? 0;

    /// <summary>Every bookmark has its own Id: a duplicate (corrupt file) gets a new one.</summary>
    public static void FixIds(List<BookmarkNode> bar)
    {
        var seen = new HashSet<string>();
        foreach (var n in BookmarkStore.Walk(bar))
            if (string.IsNullOrEmpty(n.Id) || !seen.Add(n.Id)) seen.Add(n.Id = Guid.NewGuid().ToString("N"));
    }

    /// <summary>A copy for processing in the background: while it is processed the user may change the original.</summary>
    public SyncProfile Copy()
    {
        static List<BookmarkNode> CopyNodes(List<BookmarkNode> list) => list.Select(n => new BookmarkNode
        {
            Id = n.Id, Title = n.Title, Url = n.Url, From = n.From, Children = n.Children == null ? null : CopyNodes(n.Children),
        }).ToList();
        return new SyncProfile
        {
            Files = Files,
            Sites = Sites.Select(s => new SiteConfig { Id = s.Id, Url = s.Url, Name = s.Name, IconUrl = s.IconUrl, Preload = s.Preload, KeepAlive = s.KeepAlive, Extra = s.Extra }).ToList(),
            Bar = CopyNodes(Bar),
            History = History.Select(h => h.Copy()).ToList(),
            Pinned = Pinned.ToList(),
            HiddenExtensions = HiddenExtensions.ToHashSet(),
            NotifySites = new(NotifySites),
        };
    }

    // ───────────────────────────── records → data ─────────────────────────────

    private static List<string> Ids(string? json) => json == null ? [] : JsonSerializer.Deserialize<List<string>>(json, Json) ?? [];

    /// <summary>By the order list; what is not in it goes to the end, by Id (the same on all devices).</summary>
    private static List<T> Ordered<T>(IEnumerable<T> items, Func<T, string> id, List<string> order)
    {
        var place = new Dictionary<string, int>();
        for (var i = 0; i < order.Count; i++) place.TryAdd(order[i], i);
        return items.OrderBy(x => place.GetValueOrDefault(id(x), int.MaxValue)).ThenBy(id, StringComparer.Ordinal).ToList();
    }

    /// <summary>Applies changes from other devices (value null: delete).</summary>
    public void Apply(IReadOnlyDictionary<string, string?> changes)
    {
        if (changes.Keys.Any(k => k == "sites" || k.StartsWith("site/", StringComparison.Ordinal)))
        {
            var sites = Sites.ToDictionary(s => s.Id);
            foreach (var (key, value) in changes)
            {
                if (!key.StartsWith("site/", StringComparison.Ordinal)) continue;
                var id = key[5..];
                if (value == null) { sites.Remove(id); continue; }
                if (JsonSerializer.Deserialize<SiteConfig>(value, Json) is not { } r) continue;
                if (!sites.TryGetValue(id, out var s)) sites[id] = s = new SiteConfig { Id = id };
                (s.Url, s.Name, s.IconUrl, s.Preload, s.KeepAlive, s.Extra) = (r.Url, r.Name, r.IconUrl, r.Preload, r.KeepAlive, r.Extra);
            }
            Sites = Ordered(sites.Values, s => s.Id, changes.TryGetValue("sites", out var order) && order != null ? Ids(order) : Sites.Select(s => s.Id).ToList());
        }
        if (changes.TryGetValue("pins", out var pins)) Pinned = Ids(pins);
        foreach (var (key, value) in changes)
            if (key.StartsWith("exh/", StringComparison.Ordinal))
                if (value == null) HiddenExtensions.Remove(key[4..]); else HiddenExtensions.Add(key[4..]);
        var answers = changes.Where(c => MyBrowser.NotifySites.IsRecord(c.Key, c.Value)).ToList();
        if (answers.Count > 0)
        {
            NotifySites = new(NotifySites);
            foreach (var (key, value) in answers) NotifySites[key[MyBrowser.NotifySites.Key.Length..]] = value == "true";
        }
        if (changes.Keys.Any(k => k.StartsWith("bm/", StringComparison.Ordinal) || k.StartsWith("bmo/", StringComparison.Ordinal))) ApplyBookmarks(changes);
    }

    private void ApplyBookmarks(IReadOnlyDictionary<string, string?> changes)
    {
        var nodes = new Dictionary<string, BookmarkNode>();
        var parents = new Dictionary<string, string>();
        var orders = new Dictionary<string, List<string>>();
        void Walk(List<BookmarkNode> list, string parent)
        {
            orders[parent] = list.Select(n => n.Id).ToList();
            foreach (var n in list)
            {
                nodes[n.Id] = n;
                parents[n.Id] = parent;
                if (n.Children != null) Walk(n.Children, n.Id);
            }
        }
        Walk(Bar, "");
        foreach (var (key, value) in changes)
        {
            if (key.StartsWith("bmo/", StringComparison.Ordinal)) orders[key[4..]] = Ids(value);
            else if (key.StartsWith("bm/", StringComparison.Ordinal))
            {
                var id = key[3..];
                if (value == null) { nodes.Remove(id); parents.Remove(id); continue; }
                if (JsonSerializer.Deserialize<Bm>(value, Json) is not { } r) continue;
                if (!nodes.TryGetValue(id, out var n)) nodes[id] = n = new BookmarkNode { Id = id };
                (n.Title, n.Url, n.From) = (r.Title, r.Url, r.From);
                parents[id] = r.Parent;
            }
        }
        // A folder was deleted on one device while on another a bookmark was put into it, or two folders were moved into each other:
        // the bookmarks do not disappear but go to the bar.
        foreach (var id in nodes.Keys.OrderBy(x => x, StringComparer.Ordinal))
        {
            var seen = new HashSet<string> { id };
            for (var p = parents[id]; p != ""; p = parents[p])
                if (!nodes.TryGetValue(p, out var folder) || folder.Url != null || !seen.Add(p)) { parents[id] = ""; break; }
        }
        var children = nodes.Values.ToLookup(n => parents[n.Id]);
        foreach (var n in nodes.Values)
            n.Children = n.Url != null ? null : Ordered(children[n.Id], x => x.Id, orders.GetValueOrDefault(n.Id) ?? []);
        Bar = Ordered(children[""], x => x.Id, orders.GetValueOrDefault("") ?? []);
    }

    public void ApplyHistory(IReadOnlyDictionary<string, string?> changes)
    {
        var items = new Dictionary<string, HistoryEntry>();
        foreach (var h in History) items.TryAdd(h.Id, h);
        foreach (var (key, value) in changes)
        {
            var id = key[2..];
            if (value == null) { items.Remove(id); continue; }
            if (JsonSerializer.Deserialize<Hi>(value, Json) is not { } r) continue;
            if (!items.TryGetValue(id, out var h)) items[id] = h = new HistoryEntry { Id = id };
            (h.Url, h.Title, h.TimeUtc, h.SiteId) = (r.Url, r.Title, DateTimeOffset.FromUnixTimeMilliseconds(r.Time).UtcDateTime, r.Site);
        }
        History = items.Values.OrderByDescending(h => h.TimeUtc).Take(HistoryMax).ToList();
    }

    // ───────────────────────────── first sync ─────────────────────────────

    /// <summary>
    /// First sync with a non-empty cloud: identical apps (by address) and bookmarks (same folder, title and address)
    /// get the cloud Ids, otherwise they would double. Changes Ids right in the profile data; true: something changed.
    /// </summary>
    public bool AdoptIds(IReadOnlyDictionary<string, SyncItem> remote)
    {
        var changed = false;
        var sites = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var bms = new Dictionary<string, Bm>();
        foreach (var (key, it) in remote)
        {
            if (it.X || it.V == null) continue;
            if (key.StartsWith("site/", StringComparison.Ordinal) && JsonSerializer.Deserialize<SiteConfig>(it.V, Json) is { } s) sites.TryAdd(s.Url.TrimEnd('/'), key[5..]);
            else if (key.StartsWith("bm/", StringComparison.Ordinal) && JsonSerializer.Deserialize<Bm>(it.V, Json) is { } b) bms[key[3..]] = b;
        }
        var have = Sites.Select(s => s.Id).ToHashSet();
        foreach (var s in Sites)
            if (!sites.ContainsValue(s.Id) && sites.TryGetValue(s.Url.TrimEnd('/'), out var id) && have.Add(id))
            {
                foreach (var h in History.Where(h => h.SiteId == s.Id)) h.SiteId = id;
                s.Id = id;
                changed = true;
            }

        var byPlace = bms.OrderBy(b => b.Key, StringComparer.Ordinal).GroupBy(b => (b.Value.Parent, b.Value.Title, b.Value.Url))
            .ToDictionary(g => g.Key, g => new Queue<string>(g.Select(x => x.Key)));
        var taken = BookmarkStore.Walk(Bar).Select(n => n.Id).ToHashSet();
        void Walk(List<BookmarkNode> list, string parent)
        {
            foreach (var n in list)
            {
                if (!bms.ContainsKey(n.Id) && byPlace.TryGetValue((parent, n.Title, n.Url), out var ids))
                    while (ids.TryDequeue(out var id))
                        if (taken.Add(id)) { n.Id = id; changed = true; break; }
                if (n.Children != null) Walk(n.Children, n.Id);
            }
        }
        Walk(Bar, "");
        return changed;
    }
}
