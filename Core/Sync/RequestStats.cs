using System.Globalization;
using System.Text.Json;

namespace MyBrowser;

/// <summary>Сколько запросов к хранилищу сделано за месяц: метод (GET, PUT…) → число.</summary>
public class RequestCounts
{
    /// <summary>«2026-12» по часам устройства.</summary>
    public string Month { get; set; } = "";
    public Dictionary<string, long> Counts { get; set; } = new();
}

public sealed class DeviceRequests : RequestCounts
{
    public string Name { get; set; } = "";
}

/// <summary>
/// Счётчик запросов синхронизации (docs/SYNC.md, раздел 4). Свои числа уходят другим устройствам внутри manifest — отдельных запросов
/// статистика не делает. 1 числа каждого месяца счёт начинается заново. Каждая попытка — запрос, и неудачная тоже.
/// </summary>
public sealed class RequestStats(string dir)
{
    /// <summary>Что показывать; остальные методы складываются в «Прочие».</summary>
    public static readonly string[] Methods = ["GET", "PUT", "POST", "DELETE"];
    public const string Other = "Прочие";
    private const string FileName = "requests.json";

    public static RequestStats Current { get; } = new(SyncSettings.Dir);

    private sealed class Saved : RequestCounts
    {
        /// <summary>Другие устройства: id → что они прислали последним.</summary>
        public Dictionary<string, DeviceRequests> Devices { get; set; } = new();
    }

    private readonly Lock _lock = new();
    private Saved? _data;
    private bool _changed;

    public static string MonthOf(DateTime local) => local.ToString("yyyy-MM", CultureInfo.InvariantCulture);

    /// <summary>Под замком: числа текущего месяца, прошлые отброшены.</summary>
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

    /// <summary>Копия своих чисел — для manifest.</summary>
    public RequestCounts Own()
    {
        lock (_lock) { var d = Data(); return new() { Month = d.Month, Counts = new(d.Counts) }; }
    }

    /// <summary>Числа другого устройства из его manifest.</summary>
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

    /// <summary>Устройства с числами за этот месяц, своё — первым.</summary>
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

    /// <summary>По видам в порядке показа; незнакомые методы — одной строкой «Прочие».</summary>
    public static List<(string Kind, long Count)> ByKind(IEnumerable<RequestCounts> devices)
    {
        var all = devices.SelectMany(d => d.Counts).ToList();
        var result = Methods.Select(m => (m, all.Where(c => c.Key == m).Sum(c => c.Value))).ToList();
        result.Add((Other, all.Where(c => !Methods.Contains(c.Key)).Sum(c => c.Value)));
        return result;
    }

    /// <summary>Раз за проход: на диск — только если что-то изменилось.</summary>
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
