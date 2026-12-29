using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyBrowser;

/// <summary>A visited page in the profile history.</summary>
public sealed class HistoryEntry
{
    /// <summary>Permanent name of the record: sync recognizes it by this on another device.</summary>
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime TimeUtc { get; set; }
    /// <summary>The app the page was opened in (null: a tab).</summary>
    public string? SiteId { get; set; }

    [JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? UrlUtil.HostOf(Url) : Title;
    [JsonIgnore] public string Host => UrlUtil.HostOf(Url);
    [JsonIgnore] public string TimeText => L.Date(TimeUtc.ToLocalTime(), "HH:mm");
    [JsonIgnore] public object? Icon { get; set; }

    public HistoryEntry Copy() => new() { Id = Id, Url = Url, Title = Title, TimeUtc = TimeUtc, SiteId = SiteId };

    public static string NewId() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    /// <summary>Id of a record made before Ids existed: built from address and time, so that a copy of the data on another device gets the same one.</summary>
    public static string LegacyId(string url, DateTime time) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url + "|" + time.Ticks)))[..16].ToLowerInvariant();
}

/// <summary>For what time history is cleared: counted back from now.</summary>
public enum HistoryPeriod { Hour, Day, Week, All }

/// <summary>Day heading in the history list ("Today", "Yesterday", "December 5").</summary>
public sealed record HistoryDay(string Text);

/// <summary>
/// Browsing history of a profile: which pages were opened in tabs and apps. Each profile has its own
/// (history.json among the profile files, encrypted only for a password-protected profile). Newest records first.
/// </summary>
public sealed class BrowsingHistory
{
    private const string FileName = "history.json";
    private const int Max = 5000;

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private ProfileFiles? _files;
    // Written at most once in 10 seconds and in the background: the history holds up to 5000 records, and serializing and writing it on every
    // navigation on the UI thread noticeably slowed things down.
    private readonly UiTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    /// <summary>Number of the last change and of the written one: an old snapshot will not overwrite a newer file.</summary>
    private long _changes, _saved;
    /// <summary>A background write is running: the next one waits (one at a time).</summary>
    private volatile bool _writing;
    /// <summary>Background and immediate (Flush) writes never write the file at the same time.</summary>
    private readonly object _writeLock = new();

    public List<HistoryEntry> Items { get; private set; } = new();

    public BrowsingHistory() => _saveTimer.Tick += (_, _) => FlushInBackground();

    /// <param name="ready">What has already been read from <paramref name="files"/> (<see cref="Load"/>); null: read now.</param>
    public void Reload(ProfileFiles? files, List<HistoryEntry>? ready = null)
    {
        Flush();
        _files = files;
        Items = ready ?? (files != null ? Load(files) : new());
        lock (_writeLock) _saved = _changes;
    }

    /// <summary>Reads history from the profile files without changing anything in the opened one (safe in the background).</summary>
    public static List<HistoryEntry> Load(ProfileFiles files)
    {
        var items = new List<HistoryEntry>();
        try
        {
            items = files.ReadJson<List<HistoryEntry>>(FileName, Json) ?? items;
            var ids = new HashSet<string>();
            foreach (var x in items)
            {
                if (string.IsNullOrEmpty(x.Id)) x.Id = HistoryEntry.LegacyId(x.Url, x.TimeUtc);
                if (!ids.Add(x.Id)) ids.Add(x.Id = HistoryEntry.NewId());
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
        return items;
    }

    /// <summary>
    /// A page was opened. The same address in a row is not duplicated: the record's time is updated. Neither is an address
    /// opened just now among the latest records (redirects back and forth, sites that change the address on the fly):
    /// the record is moved to the top.
    /// </summary>
    public void Record(string url, string title, string? siteId)
    {
        if (_files == null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return;
        var now = DateTime.UtcNow;
        var recent = Items.Count > 0 && Items[0].Url == url ? 0
            : Items.FindIndex(0, Math.Min(Items.Count, 5), x => x.Url == url && now - x.TimeUtc < TimeSpan.FromMinutes(2));
        if (recent >= 0)
        {
            var e = Items[recent];
            if (recent > 0) { Items.RemoveAt(recent); Items.Insert(0, e); }
            e.TimeUtc = now;
            if (title.Length > 0) e.Title = title;
        }
        else
        {
            Items.Insert(0, new HistoryEntry { Id = HistoryEntry.NewId(), Url = url, Title = title, TimeUtc = now, SiteId = siteId });
            if (Items.Count > Max) Items.RemoveRange(Max, Items.Count - Max);
        }
        Touch();
    }

    /// <summary>The page title arrived after the address.</summary>
    public void UpdateTitle(string url, string title)
    {
        if (_files == null || title.Length == 0) return;
        var e = Items.Take(5).FirstOrDefault(x => x.Url == url);
        if (e == null || e.Title == title) return;
        e.Title = title;
        Touch();
    }

    /// <summary>Delete one record (the trash button of a row in the history list).</summary>
    public void Remove(HistoryEntry entry)
    {
        if (Items.Remove(entry)) Touch();
    }

    public void Clear() => Clear(HistoryPeriod.All, DateTime.UtcNow);

    /// <summary>Deletes the records of the last <paramref name="period"/> before <paramref name="nowUtc"/> (and everything newer).</summary>
    public void Clear(HistoryPeriod period, DateTime nowUtc)
    {
        var from = From(period, nowUtc);
        Items.RemoveAll(x => x.TimeUtc >= from);
        Touch();
        Flush();
    }

    /// <summary>How many records <see cref="Clear(HistoryPeriod, DateTime)"/> would delete.</summary>
    public int Count(HistoryPeriod period, DateTime nowUtc)
    {
        var from = From(period, nowUtc);
        return Items.Count(x => x.TimeUtc >= from);
    }

    private static DateTime From(HistoryPeriod period, DateTime nowUtc) => period switch
    {
        HistoryPeriod.Hour => nowUtc.AddHours(-1),
        HistoryPeriod.Day => nowUtc.AddDays(-1),
        HistoryPeriod.Week => nowUtc.AddDays(-7),
        _ => DateTime.MinValue,
    };

    /// <summary>Records merged with other devices (sync); newest first.</summary>
    public void Replace(List<HistoryEntry> items)
    {
        if (_files == null) return;
        Items = items;
        Touch();
    }

    /// <summary>History changed (a page was opened, a record deleted).</summary>
    public event Action? Changed;

    private void Touch()
    {
        Changed?.Invoke();
        _changes++;
        // The write is not postponed on every navigation, otherwise under constant use it would never happen.
        if (!_saveTimer.IsEnabled) _saveTimer.Start();
    }

    /// <summary>Snapshot of the records (copies: while the file is being written, time and title of records change on the UI thread).</summary>
    private List<HistoryEntry> Snapshot() =>
        Items.Select(x => x.Copy()).ToList();

    /// <summary>Scheduled write: the snapshot is taken here, serialization and file writing happen in the background.</summary>
    private void FlushInBackground()
    {
        _saveTimer.Stop();
        if (_files is not { } files) return;
        var version = _changes;
        lock (_writeLock) if (version <= _saved) return;
        if (_writing) { _saveTimer.Start(); return; } // the previous write is still running, try later
        _writing = true;
        var snapshot = Snapshot();
        Task.Run(() =>
        {
            try
            {
                var json = JsonSerializer.Serialize(snapshot, Json);
                lock (_writeLock)
                {
                    if (version <= _saved) return; // while serializing, Flush has already written something newer
                    files.WriteText(FileName, json);
                    _saved = version;
                }
            }
            catch (Exception ex) { Journal.Log(ex); }
            finally { _writing = false; }
        });
    }

    /// <summary>Write now and wait (closing a profile, exit, clearing): after this the file on disk is up to date.</summary>
    public void Flush()
    {
        _saveTimer.Stop();
        if (_files == null) return;
        // Waits for the background write, if running, and writes only if something changed since.
        lock (_writeLock)
        {
            if (_changes <= _saved) return;
            try { _files.WriteText(FileName, JsonSerializer.Serialize(Items, Json)); }
            catch (Exception ex) { Journal.Log(ex); }
            _saved = _changes;
        }
    }

    public static string DayText(DateTime utc)
    {
        var d = utc.ToLocalTime().Date;
        if (d == DateTime.Today) return L.T("common.today");
        if (d == DateTime.Today.AddDays(-1)) return L.T("common.yesterday");
        return d.Year == DateTime.Today.Year ? L.Date(d, "d MMMM, dddd") : L.Date(d, "d MMMM yyyy");
    }
}
