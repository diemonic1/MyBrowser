using System.IO;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyBrowser.Next;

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
        if (files != null && PathFor(url) is { } path) Task.Run(() => files.Write(path, png));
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
