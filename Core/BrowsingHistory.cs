using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyBrowser;

/// <summary>Посещённая страница в истории профиля.</summary>
public sealed class HistoryEntry
{
    /// <summary>Постоянное имя записи: по нему синхронизация узнаёт её на другом устройстве.</summary>
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime TimeUtc { get; set; }
    /// <summary>Приложение, в котором открыли страницу (null — вкладка).</summary>
    public string? SiteId { get; set; }

    [JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? UrlUtil.HostOf(Url) : Title;
    [JsonIgnore] public string Host => UrlUtil.HostOf(Url);
    [JsonIgnore] public string TimeText => TimeUtc.ToLocalTime().ToString("HH:mm");
    [JsonIgnore] public object? Icon { get; set; }

    public HistoryEntry Copy() => new() { Id = Id, Url = Url, Title = Title, TimeUtc = TimeUtc, SiteId = SiteId };

    public static string NewId() => Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();

    /// <summary>Id записи, сделанной до появления Id: из адреса и времени, чтобы у копии данных на другом устройстве он вышел тем же.</summary>
    public static string LegacyId(string url, DateTime time) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(url + "|" + time.Ticks)))[..16].ToLowerInvariant();
}

/// <summary>Заголовок дня в списке истории («Сегодня», «Вчера», «5 декабря»).</summary>
public sealed record HistoryDay(string Text);

/// <summary>
/// История просмотров профиля: какие страницы открывали во вкладках и приложениях. У каждого профиля своя
/// (history.json в файлах профиля — у профиля с паролем только зашифрованной). Новые записи — первыми.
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
    // Запись — не чаще раза в 10 секунд и в фоне: история до 5000 записей, сериализовать и писать её на каждый
    // переход в окне программы заметно подтормаживало.
    private readonly UiTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(10) };
    /// <summary>Номер последней правки и номер записанной: старый снимок не перезапишет более свежий файл.</summary>
    private long _changes, _saved;
    /// <summary>Фоновая запись идёт — следующая подождёт (одна за раз).</summary>
    private volatile bool _writing;
    /// <summary>Фоновая и немедленная (Flush) записи не пишут файл одновременно.</summary>
    private readonly object _writeLock = new();

    public List<HistoryEntry> Items { get; private set; } = new();

    public BrowsingHistory() => _saveTimer.Tick += (_, _) => FlushInBackground();

    /// <param name="ready">Уже прочитанное из <paramref name="files"/> (<see cref="Load"/>); null — прочитать сейчас.</param>
    public void Reload(ProfileFiles? files, List<HistoryEntry>? ready = null)
    {
        Flush();
        _files = files;
        Items = ready ?? (files != null ? Load(files) : new());
        lock (_writeLock) _saved = _changes;
    }

    /// <summary>Читает историю из файлов профиля, ничего не меняя в открытой (можно в фоне).</summary>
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
    /// Открыли страницу. Тот же адрес подряд не дублируется — у записи обновляется время. Не дублируется и адрес,
    /// открытый только что среди последних записей (перенаправления туда и обратно, сайты, меняющие адрес на лету), —
    /// запись поднимается наверх.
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

    /// <summary>Заголовок страницы пришёл позже адреса.</summary>
    public void UpdateTitle(string url, string title)
    {
        if (_files == null || title.Length == 0) return;
        var e = Items.Take(5).FirstOrDefault(x => x.Url == url);
        if (e == null || e.Title == title) return;
        e.Title = title;
        Touch();
    }

    /// <summary>Удалить одну запись (корзина у строки в списке истории).</summary>
    public void Remove(HistoryEntry entry)
    {
        if (Items.Remove(entry)) Touch();
    }

    public void Clear()
    {
        Items.Clear();
        Touch();
        Flush();
    }

    /// <summary>Записи, объединённые с другими устройствами (синхронизация); новые — первыми.</summary>
    public void Replace(List<HistoryEntry> items)
    {
        if (_files == null) return;
        Items = items;
        Touch();
    }

    /// <summary>История изменилась (открыли страницу, удалили запись).</summary>
    public event Action? Changed;

    private void Touch()
    {
        Changed?.Invoke();
        _changes++;
        // Не откладываем запись при каждом переходе — иначе при постоянной работе она не наступила бы никогда.
        if (!_saveTimer.IsEnabled) _saveTimer.Start();
    }

    /// <summary>Снимок записей (копии: пока пишется файл, у записей в окне программы меняются время и заголовок).</summary>
    private List<HistoryEntry> Snapshot() =>
        Items.Select(x => x.Copy()).ToList();

    /// <summary>Плановая запись: снимок — здесь, сериализация и запись файла — в фоне.</summary>
    private void FlushInBackground()
    {
        _saveTimer.Stop();
        if (_files is not { } files) return;
        var version = _changes;
        lock (_writeLock) if (version <= _saved) return;
        if (_writing) { _saveTimer.Start(); return; } // прошлая запись ещё идёт — попробуем позже
        _writing = true;
        var snapshot = Snapshot();
        Task.Run(() =>
        {
            try
            {
                var json = JsonSerializer.Serialize(snapshot, Json);
                lock (_writeLock)
                {
                    if (version <= _saved) return; // пока сериализовали, Flush уже записал свежее
                    files.WriteText(FileName, json);
                    _saved = version;
                }
            }
            catch (Exception ex) { Journal.Log(ex); }
            finally { _writing = false; }
        });
    }

    /// <summary>Записать сейчас и дождаться (закрытие профиля, выход, очистка): после этого файл на диске свежий.</summary>
    public void Flush()
    {
        _saveTimer.Stop();
        if (_files == null) return;
        // Ждёт фоновую запись, если она идёт, и пишет, только если с тех пор что-то поменялось.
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
        if (d == DateTime.Today) return "Сегодня";
        if (d == DateTime.Today.AddDays(-1)) return "Вчера";
        var culture = System.Globalization.CultureInfo.GetCultureInfo("ru-RU");
        return d.Year == DateTime.Today.Year ? d.ToString("d MMMM, dddd", culture) : d.ToString("d MMMM yyyy", culture);
    }
}
