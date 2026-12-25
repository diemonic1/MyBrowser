namespace MyBrowser.Next;

// Значки найденных сервисов: отдельно от запросов, потому что смотрят в профиль (SiteSuggest.cs подключён и к Tests).
public static partial class SiteSuggest
{
    /// <summary>
    /// Значок сервиса: сохранённый, если сайт уже открывали, иначе — из собрания значков Яндекса. Сам сайт не запрашивается:
    /// его только предложили, а не открыли.
    /// </summary>
    public static async Task<byte[]?> IconAsync(Service s)
    {
        // Сохранённый значок — один на сайт; у разделов (Google Таблицы, Яндекс Карты) он свой.
        var files = s.Icon == null && new Uri(s.Url).AbsolutePath == "/" ? Session.Files : null;
        if (files != null && await Task.Run(() => TabIcons.ReadBytes(files, s.Url)) is { } own) return own;
        if (IconCache.TryGetValue(s.Host, out var known)) return known;
        try
        {
            var bytes = await FetchIconAsync(s);
            return IconCache[s.Host] = bytes.Length > 100 ? bytes : null;
        }
        catch { return null; }
    }
}
