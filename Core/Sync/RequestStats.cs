using System.Globalization;
using System.Text.Json;

namespace MyBrowser;

/// <summary>How many requests to the storage were made in a month: method (GET, PUT…) → number.</summary>
public class RequestCounts
{
    /// <summary>"2026-12" by the device clock.</summary>
    public string Month { get; set; } = "";
    public Dictionary<string, long> Counts { get; set; } = new();
}

public sealed class DeviceRequests : RequestCounts
{
    public string Name { get; set; } = "";
}

/// <summary>
/// Counter of sync requests (docs/SYNC.md, section 4). Own numbers go to other devices inside manifest: statistics makes no separate
/// requests. On the 1st of every month counting starts anew. Every attempt is a request, a failed one too.
/// </summary>
public sealed class RequestStats(string dir)
{
    /// <summary>What to show; the remaining methods are added into "other".</summary>
    public static readonly string[] Methods = ["GET", "PUT", "POST", "DELETE"];
    public const string Other = "other";
    private const string FileName = "requests.json";

    public static RequestStats Current { get; } = new(SyncSettings.Dir);

    private sealed class Saved : RequestCounts
    {
        /// <summary>Other devices: id → what they sent last.</summary>
        public Dictionary<string, DeviceRequests> Devices { get; set; } = new();
    }

    private readonly Lock _lock = new();
    private Saved? _data;
    private bool _changed;

    public static string MonthOf(DateTime local) => local.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>Under the lock: numbers of the current month, past ones discarded.</summary>
    private Saved Data()
    {
        _data ??= new FolderFiles(dir).ReadJson<Saved>(FileName, SyncProfile.Json) ?? new();
        var month = MonthOf(DateTime.Now);
        if (_data.Month == month) return _data;
        _data.Month = month;
        _data.Counts = new();
        foreach (var old in _data.Devices.Where(d => string.CompareOrdinal(d.Value.Month, month) < 0).Select(d => d.Key).ToList()) _data.Devices.Remove(old);
        _changed = true;
        return _data;
    }

    public void Count(string method)
    {
        lock (_lock)
        {
            var counts = Data().Counts;
            counts[method] = counts.GetValueOrDefault(method) + 1;
            _changed = true;
        }
    }

    /// <summary>A copy of own numbers, for manifest.</summary>
    public RequestCounts Own()
    {
        lock (_lock) { var d = Data(); return new() { Month = d.Month, Counts = new(d.Counts) }; }
    }

    /// <summary>Numbers of another device from its manifest.</summary>
    public void Received(string device, string name, RequestCounts counts)
    {
        lock (_lock)
        {
            var d = Data();
            if (string.CompareOrdinal(counts.Month, d.Month) < 0) return;
            d.Devices[device] = new() { Name = name, Month = counts.Month, Counts = new(counts.Counts) };
            _changed = true;
        }
    }

    /// <summary>Devices with numbers for this month, own first.</summary>
    public List<DeviceRequests> Devices(string ownName)
    {
        lock (_lock)
        {
            var d = Data();
            var all = new List<DeviceRequests> { new() { Name = ownName, Month = d.Month, Counts = new(d.Counts) } };
            all.AddRange(d.Devices.Values.Where(x => x.Month == d.Month).OrderBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase));
            return all;
        }
    }

    /// <summary>By kinds in display order; unknown methods as one "Other" line.</summary>
    public static List<(string Kind, long Count)> ByKind(IEnumerable<RequestCounts> devices)
    {
        var all = devices.SelectMany(d => d.Counts).ToList();
        var result = Methods.Select(m => (m, all.Where(c => c.Key == m).Sum(c => c.Value))).ToList();
        result.Add((Other, all.Where(c => !Methods.Contains(c.Key)).Sum(c => c.Value)));
        return result;
    }

    /// <summary>Once per pass: to disk only if something changed.</summary>
    public void Save()
    {
        try
        {
            lock (_lock)
            {
                if (!_changed) return;
                new FolderFiles(dir).Write(FileName, JsonSerializer.SerializeToUtf8Bytes(_data, SyncProfile.Json));
                _changed = false;
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
