using System.Text.Json;

namespace MyBrowser;

/// <summary>Строка журнала синхронизации: сколько чего отправлено и получено за один проход. Без названий и адресов.</summary>
public sealed class SyncReport
{
    public DateTime Utc { get; set; } = DateTime.UtcNow;
    public Dictionary<string, int> Sent { get; set; } = new();
    public Dictionary<string, int> Received { get; set; } = new();
    /// <summary>Устройства, чьи вкладки обновились.</summary>
    public List<string> TabsFrom { get; set; } = new();
    public string? Error { get; set; }

    public bool IsEmpty => Sent.Count == 0 && Received.Count == 0 && TabsFrom.Count == 0 && Error == null;

    /// <summary>К какому виду относится запись общих данных (docs/SYNC.md, раздел 5).</summary>
    public static string KindOf(string key) => key[..Math.Max(0, key.IndexOf('/'))] switch
    {
        "bm" => "закладки",
        "site" => "приложения",
        "h" => "история",
        "ui" => "настройки",
        "profile" or "pcrypto" or "pcolor" or "avatar" => "профили",
        "ext" or "exh" => "расширения",
        "f" => key.StartsWith("f/" + SyncState.TabloDir, StringComparison.Ordinal) ? "стартовая страница" : "значки",
        _ => key == "pins" ? "расширения" : "порядок закладок и приложений",
    };

    public static void Count(Dictionary<string, int> to, string kind, int n = 1) => to[kind] = to.GetValueOrDefault(kind) + n;

    private static string Text(Dictionary<string, int> counts) => string.Join(", ", counts.OrderBy(c => c.Key, StringComparer.Ordinal).Select(c => c.Key + " — " + c.Value));

    /// <summary>Строки для показа.</summary>
    public List<string> Lines()
    {
        var lines = new List<string>();
        if (Sent.Count > 0) lines.Add("Отправлено: " + Text(Sent));
        if (Received.Count > 0) lines.Add("Получено: " + Text(Received));
        if (TabsFrom.Count > 0) lines.Add("Обновились вкладки: " + string.Join(", ", TabsFrom.Select(n => "«" + n + "»")));
        if (Error != null) lines.Add(Error);
        return lines;
    }
}

/// <summary>Последние записи журнала — в папке синхронизации этого устройства, сами не синхронизируются. Новые первыми.</summary>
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
