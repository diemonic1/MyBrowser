using System.IO;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyBrowser.Next;

/// <summary>
/// Значки сайтов для списков (подсказки строки адреса, история): сохранённый значок открывавшейся страницы того же сайта.
/// Прочитанное помнится — файлы не перечитываются при каждой строке; у кого значка нет, тоже помнится (до новой записи значка).
/// </summary>
public static class Icons
{
    private static readonly Dictionary<string, BitmapImage?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Значок сайта этого адреса (null — не сохранён).</summary>
    public static async Task<BitmapImage?> ForUrlAsync(string url)
    {
        var host = UrlUtil.HostOf(url);
        if (host.Length == 0) return null;
        if (Cache.TryGetValue(host, out var cached)) return cached;
        var icon = await TabIcons.LoadAsync(Session.Files, url);
        Cache[host] = icon;
        return icon;
    }

    /// <summary>У сайта появился новый значок — прочитать заново.</summary>
    public static void Forget(string url)
    {
        Cache.Remove(UrlUtil.HostOf(url));
        Changed?.Invoke(UrlUtil.HostOf(url));
    }

    /// <summary>У сайта (аргумент — его адрес-хост) появился новый значок: панель закладок и списки рисуют его заново.</summary>
    public static event Action<string>? Changed;

    /// <summary>Профиль сменился — значки другие.</summary>
    public static void Reset() => Cache.Clear();
}

/// <summary>
/// Значки сайтов открытых вкладок, сохранённые в файлах профиля (tab-icons/&lt;сайт&gt;.png): восстановленная вкладка
/// сразу показывает свой значок, хотя её страница ещё не загружена. Из сети ничего не качается — только то,
/// что отдала открытая пользователем страница.
/// </summary>
public static class TabIcons
{
    private static string? PathFor(string url)
    {
        var host = UrlUtil.HostOf(url);
        return host.Length == 0 ? null
            : "tab-icons/" + string.Concat(host.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_')) + ".png";
    }

    public static void Save(ProfileFiles? files, string url, byte[] png)
    {
        if (files == null || PathFor(url) is not { } path) return;
        Icons.Forget(url);
        Task.Run(() => files.Write(path, png));
    }

    public static async Task<BitmapImage?> LoadAsync(ProfileFiles? files, string url)
    {
        if (files == null || PathFor(url) is not { } path) return null;
        try { return await Task.Run(() => files.Read(path)) is { } bytes ? await DecodeAsync(bytes) : null; }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return null;
        }
    }

    public static async Task<BitmapImage> DecodeAsync(byte[] bytes)
    {
        var image = new BitmapImage();
        using var stream = new MemoryStream(bytes);
        await image.SetSourceAsync(stream.AsRandomAccessStream());
        return image;
    }

    /// <summary>Убирает значки сайтов, которых больше нет среди вкладок.</summary>
    public static void Cleanup(ProfileFiles? files, IEnumerable<string> urls)
    {
        if (files == null) return;
        var keep = urls.Select(PathFor).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        Task.Run(() =>
        {
            try
            {
                foreach (var f in files.List("tab-icons/").ToList())
                    if (!keep.Contains(f)) files.Delete(f);
            }
            catch (Exception ex) { Journal.Log(ex); }
        });
    }
}
