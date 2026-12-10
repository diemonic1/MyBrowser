using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>Посещённая страница в истории профиля.</summary>
public sealed class HistoryEntry
{
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    public DateTime TimeUtc { get; set; }
    /// <summary>Приложение, в котором открыли страницу (null — вкладка).</summary>
    public string? SiteId { get; set; }

    [JsonIgnore] public string DisplayTitle => string.IsNullOrWhiteSpace(Title) ? UrlUtil.HostOf(Url) : Title;
    [JsonIgnore] public string Host => UrlUtil.HostOf(Url);
    [JsonIgnore] public string TimeText => TimeUtc.ToLocalTime().ToString("HH:mm");
    [JsonIgnore] public ImageSource? Icon { get; set; }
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
    private readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(3) };
    private bool _dirty;

    public List<HistoryEntry> Items { get; private set; } = new();

    public BrowsingHistory() => _saveTimer.Tick += (_, _) => Flush();

    public void Reload(ProfileFiles? files)
    {
        Flush();
        _files = files;
        Items = new();
        try
        {
            if (files?.ReadText(FileName) is { } text && JsonSerializer.Deserialize<List<HistoryEntry>>(text, Json) is { } list)
                Items = list;
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Открыли страницу. Тот же адрес подряд не дублируется — у записи обновляется время.</summary>
    public void Record(string url, string title, string? siteId)
    {
        if (_files == null || !Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return;
        if (Items.Count > 0 && Items[0].Url == url)
        {
            Items[0].TimeUtc = DateTime.UtcNow;
            if (title.Length > 0) Items[0].Title = title;
        }
        else
        {
            Items.Insert(0, new HistoryEntry { Url = url, Title = title, TimeUtc = DateTime.UtcNow, SiteId = siteId });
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

    public void Clear()
    {
        Items.Clear();
        Touch();
        Flush();
    }

    private void Touch()
    {
        _dirty = true;
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void Flush()
    {
        _saveTimer.Stop();
        if (!_dirty || _files == null) return;
        _dirty = false;
        try { _files.WriteText(FileName, JsonSerializer.Serialize(Items, Json)); }
        catch (Exception ex) { App.Log(ex); }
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
