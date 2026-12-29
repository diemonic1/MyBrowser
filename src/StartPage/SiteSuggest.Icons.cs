namespace MyBrowser.Next;

// Icons of found services: separate from the queries because they look into the profile (SiteSuggest.cs is also linked into Tests).
public static partial class SiteSuggest
{
    /// <summary>
    /// Service icon: the saved one if the site was opened before, otherwise from the Yandex icon collection. The site itself is not requested:
    /// it was only suggested, not opened.
    /// </summary>
    public static async Task<byte[]?> IconAsync(Service s)
    {
        // The saved icon is one per site; sections (Google Sheets, Yandex Maps) have their own.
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
