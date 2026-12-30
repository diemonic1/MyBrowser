using System.Text.Json;

namespace MyBrowser;

/// <summary>A sync journal line: how much of what was sent and received in one pass. Without names and addresses.</summary>
public sealed class SyncReport
{
    public DateTime Utc { get; set; } = DateTime.UtcNow;
    public Dictionary<string, int> Sent { get; set; } = new();
    public Dictionary<string, int> Received { get; set; } = new();
    /// <summary>Devices whose tabs were updated.</summary>
    public List<string> TabsFrom { get; set; } = new();
    public string? Error { get; set; }

    public bool IsEmpty => Sent.Count == 0 && Received.Count == 0 && TabsFrom.Count == 0 && Error == null;

    /// <summary>Which kind a record of the shared data belongs to (docs/SYNC.md, section 5).</summary>
    public static string KindOf(string key) => key[..Math.Max(0, key.IndexOf('/'))] switch
    {
        "bm" => "bookmarks",
        "site" => "apps",
        "h" => "history",
        "ui" or "ns" => "settings",
        "profile" or "pname" or "pcrypto" or "pcolor" or "avatar" => "profiles",
        "ext" or "exh" => "extensions",
        "f" => key.StartsWith("f/" + SyncState.TabloDir, StringComparison.Ordinal) ? "start_page" : "icons",
        _ => key == "pins" ? "extensions" : "order",
    };

    public static void Count(Dictionary<string, int> to, string kind, int n = 1) => to[kind] = to.GetValueOrDefault(kind) + n;

    /// <summary>Before translations existed, the journal stored the Russian name of a kind instead of its code; such entries are still read.</summary>
    private static readonly Dictionary<string, string> OldKinds = new()
    {
        ["закладки"] = "bookmarks",
        ["приложения"] = "apps",
        ["история"] = "history",
        ["настройки"] = "settings",
        ["профили"] = "profiles",
        ["расширения"] = "extensions",
        ["стартовая страница"] = "start_page",
        ["значки"] = "icons",
        ["порядок закладок и приложений"] = "order",
        ["вкладки"] = "tabs",
        ["просьбы закрыть вкладку"] = "close_requests",
        ["закрыто вкладок"] = "closed_tabs",
    };

    // l10n-keys: sync.journal.kind.*
    private static string KindName(string kind) => L.T("sync.journal.kind." + OldKinds.GetValueOrDefault(kind, kind));

    private static string Text(Dictionary<string, int> counts) => string.Join(", ", counts.GroupBy(c => KindName(c.Key), c => c.Value)
        .OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => g.Key + " — " + g.Sum()));

    /// <summary>Lines for display.</summary>
    public List<string> Lines()
    {
        var lines = new List<string>();
        if (Sent.Count > 0) lines.Add(L.T("sync.journal.sent", ("items", Text(Sent))));
        if (Received.Count > 0) lines.Add(L.T("sync.journal.received", ("items", Text(Received))));
        if (TabsFrom.Count > 0) lines.Add(L.T("sync.journal.tabs_updated", ("devices", string.Join(", ", TabsFrom.Select(L.Quoted)))));
        if (Error != null) lines.Add(Error);
        return lines;
    }
}

/// <summary>The latest journal entries, in this device's sync folder, not synced themselves. Newest first.</summary>
public sealed class SyncJournal(string dir)
{
    private const int Max = 50;
    private const string FileName = "journal.json";
    private List<SyncReport>? _items;

    public IReadOnlyList<SyncReport> Items => _items ??= new FolderFiles(dir).ReadJson<List<SyncReport>>(FileName, SyncProfile.Json) ?? new();

    public void Add(SyncReport report)
    {
        if (report.IsEmpty) return;
        _ = Items;
        _items = _items!.Prepend(report).Take(Max).ToList();
        try { new FolderFiles(dir).Write(FileName, JsonSerializer.SerializeToUtf8Bytes(_items, SyncProfile.Json)); }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
