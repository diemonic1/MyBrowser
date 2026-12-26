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

    private static readonly Dictionary<string, BitmapImage?> BookmarkCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Значок закладки: выбранный для неё вручную (закреплён за адресом — страницы сайта его не меняют), иначе значок самой
    /// этой страницы (bookmark-icons/: у страниц одного сайта бывают разные значки, например на github.io), и только если его нет —
    /// значок сайта. Недостающие значки сайтов приносит <see cref="BookmarkIconFetch"/>.
    /// </summary>
    public static async Task<BitmapImage?> ForBookmarkAsync(string url)
    {
        var key = BookmarkStore.Key(url);
        if (key.Length == 0) return null;
        if (BookmarkCache.TryGetValue(key, out var cached)) return cached;
        var icon = await BookmarkIcons.LoadAsync(BookmarkIcons.FileOf(url)) ?? await ForUrlAsync(url);
        BookmarkCache[key] = icon;
        return icon;
    }

    /// <summary>У сайта появился новый значок (уже записан в файл) — прочитать заново.</summary>
    public static void Forget(string url)
    {
        var host = UrlUtil.HostOf(url);
        Cache.Remove(host);
        foreach (var key in BookmarkCache.Keys.Where(k => UrlUtil.HostOf(k) == host).ToList()) BookmarkCache.Remove(key);
        Changed?.Invoke(host);
    }

    /// <summary>У сайта (аргумент — его адрес-хост) появился новый значок: панель закладок и списки рисуют его заново.</summary>
    public static event Action<string>? Changed;

    /// <summary>Профиль сменился — значки другие.</summary>
    public static void Reset()
    {
        Cache.Clear();
        BookmarkCache.Clear();
        BookmarkIcons.Reset();
    }
}

/// <summary>
/// Значки сайтов открытых вкладок, сохранённые в файлах профиля (tab-icons/&lt;сайт&gt;.png): восстановленная вкладка
/// сразу показывает свой значок, хотя её страница ещё не загружена. Значок отдаёт открытая страница, а сайтам закладок,
/// у которых его ещё нет, — <see cref="BookmarkIconFetch"/>.
/// </summary>
public static class TabIcons
{
    private static string? PathFor(string url)
    {
        var host = UrlUtil.HostOf(url);
        return host.Length == 0 ? null
            : "tab-icons/" + string.Concat(host.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_')) + ".png";
    }

    /// <summary>Записывает значок сайта; списки и закладки перечитывают его, когда файл уже записан (раньше — до записи, и запоминалось «значка нет»).</summary>
    public static void Save(ProfileFiles? files, string url, byte[] png)
    {
        if (files == null || PathFor(url) is not { } path) return;
        _ = SaveAsync();

        async Task SaveAsync()
        {
            try { await Task.Run(() => files.Write(path, png)); }
            catch (Exception ex) { Journal.Log(ex); }
            Icons.Forget(url);
        }
    }

    /// <summary>Файл значка сайта этого адреса (null — не сохранён). Читать не в потоке интерфейса.</summary>
    public static byte[]? ReadBytes(ProfileFiles? files, string url) =>
        files != null && PathFor(url) is { } path ? files.Read(path) : null;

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

    /// <summary>Убирает значки сайтов, которых больше нет среди вкладок, истории и закладок.</summary>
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

/// <summary>
/// Иконки, выбранные для закладок вручную (окно «Закладка» → «Иконка»): закреплены за адресом страницы — ни страницы сайта,
/// ни повторный импорт их не меняют. Хранятся как в WPF-версии: bookmark-icons/p_&lt;sha1 ключа&gt;.png и список bookmark-icons/pinned.txt,
/// ключ — <see cref="BookmarkStore.Key"/>. Поэтому видны и иконки, выбранные и накопленные старой версией.
/// </summary>
public static class BookmarkIcons
{
    private const string Dir = "bookmark-icons/";
    private const string PinnedFile = Dir + "pinned.txt";

    /// <summary>Прочитанное и ещё пишущееся — отдельно у каждых файлов: одна и та же страница бывает открыта из разных профилей.</summary>
    private sealed class State
    {
        public HashSet<string>? Pinned;
        public readonly Dictionary<string, byte[]> Latest = new();
    }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<ProfileFiles, State> States = new();

    public static string FileOf(string url)
    {
        var digest = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(BookmarkStore.Key(url)));
        return Dir + "p_" + Convert.ToHexString(digest).ToLowerInvariant() + ".png";
    }

    private static HashSet<string> Pinned(ProfileFiles files)
    {
        var state = States.GetOrCreateValue(files);
        if (state.Pinned is { } known) return known;
        var pinned = state.Pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var line in (files.ReadText(PinnedFile) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                pinned.Add(line);
        }
        catch (Exception ex) { Journal.Log(ex); }
        return pinned;
    }

    /// <summary>Закреплена ли иконка закладки открытого профиля.</summary>
    public static bool IsPinned(string url) => Session.Files is { } files && IsPinned(files, url);

    private static bool IsPinned(ProfileFiles files, string url) => Pinned(files).Contains(BookmarkStore.Key(url));

    /// <summary>Иконка закладки сейчас: закреплённая или значок самой страницы, иначе значок сайта. Читать не в потоке интерфейса.</summary>
    public static byte[]? CurrentBytes(ProfileFiles? files, string url, bool pinned)
    {
        if (files == null) return null;
        return files.Read(FileOf(url)) ?? TabIcons.ReadBytes(files, url);
    }

    /// <summary>
    /// Значок, который отдала открытая страница-закладка, — за её адресом (тот же файл, что у выбранной вручную; выбранную не трогает).
    /// Так у закладок на разные страницы одного сайта остаются свои значки.
    /// </summary>
    public static void SavePage(ProfileFiles? files, string url, byte[] png)
    {
        if (files == null || BookmarkStore.Key(url).Length == 0 || IsPinned(files, url)) return;
        var path = FileOf(url);
        // Сайт может сменить значок дважды подряд (Notion: сначала общий, потом значок страницы) — остаться должен последний.
        var latest = States.GetOrCreateValue(files).Latest;
        lock (latest) latest[path] = png;
        _ = SaveAsync();

        async Task SaveAsync()
        {
            try
            {
                var same = await Task.Run(() =>
                {
                    lock (latest)
                    {
                        if (latest.TryGetValue(path, out var last) && last != png) return true;
                        if (files.Read(path) is { } old && old.AsSpan().SequenceEqual(png)) return true;
                        files.Write(path, png);
                        return false;
                    }
                });
                if (!same) Icons.Forget(url);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    /// <summary>Закрепляет иконку за адресом закладки; закладки перерисовываются, когда файл записан.</summary>
    public static async Task PinAsync(string url, byte[] png)
    {
        if (Session.Files is not { } files) return;
        var path = FileOf(url);
        await Task.Run(() => files.Write(path, png));
        if (Pinned(files).Add(BookmarkStore.Key(url))) await SaveListAsync(files);
        Icons.Forget(url);
    }

    /// <summary>«Авто»: иконка снова берётся со страниц сайта.</summary>
    public static async Task UnpinAsync(string url)
    {
        if (Session.Files is not { } files) return;
        if (Pinned(files).Remove(BookmarkStore.Key(url))) await SaveListAsync(files);
        Icons.Forget(url);
    }

    private static Task SaveListAsync(ProfileFiles files)
    {
        var text = string.Join('\n', Pinned(files));
        return Task.Run(() => files.WriteText(PinnedFile, text));
    }

    public static async Task<BitmapImage?> LoadAsync(string path)
    {
        if (Session.Files is not { } files) return null;
        try { return await Task.Run(() => files.Read(path)) is { } bytes ? await TabIcons.DecodeAsync(bytes) : null; }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return null;
        }
    }

    /// <summary>Профиль сменился — список закреплённых другой.</summary>
    public static void Reset()
    {
        if (Session.Files is { } files) States.GetOrCreateValue(files).Pinned = null;
    }
}
