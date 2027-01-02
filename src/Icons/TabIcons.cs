using System.IO;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyBrowser.Next;

/// <summary>
/// Site icons for lists (address bar suggestions, history): the saved icon of an opened page of the same site.
/// What was read is remembered so files are not re-read for every row; having no icon is remembered too (until a new icon is written).
/// </summary>
public static class Icons
{
    private static readonly Dictionary<string, BitmapImage?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Site icon for this URL (null: not saved).</summary>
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
    /// A bookmark's icon: the one chosen for it manually (pinned to the URL, site pages do not change it), otherwise the icon of
    /// that very page (bookmark-icons/: pages of one site may have different icons, e.g. on github.io), and only without it
    /// the site icon. Missing site icons are fetched by <see cref="BookmarkIconFetch"/>.
    /// </summary>
    public static async Task<BitmapImage?> ForBookmarkAsync(string url)
    {
        var key = BookmarkStore.Key(url);
        if (key.Length == 0) return null;
        if (BookmarkCache.TryGetValue(key, out var cached)) return cached;
        var icon = await BookmarkIcons.LoadAsync(Session.Files, url) ?? await ForUrlAsync(url);
        BookmarkCache[key] = icon;
        return icon;
    }

    /// <summary>The site got a new icon (already written to the file): read it again.</summary>
    public static void Forget(string url)
    {
        var host = UrlUtil.HostOf(url);
        Cache.Remove(host);
        foreach (var key in BookmarkCache.Keys.Where(k => UrlUtil.HostOf(k) == host).ToList()) BookmarkCache.Remove(key);
        Changed?.Invoke(host);
    }

    /// <summary>A site (the argument is its host) got a new icon: the bookmarks bar and lists redraw it.</summary>
    public static event Action<string>? Changed;

    /// <summary>The profile changed, the icons are different.</summary>
    public static void Reset()
    {
        Cache.Clear();
        BookmarkCache.Clear();
        BookmarkIcons.Reset();
    }
}

/// <summary>
/// Site icons of open tabs saved in the profile files (tab-icons/&lt;site&gt;.png): a restored tab
/// shows its icon at once although its page is not loaded yet. The open page provides the icon, and for bookmark sites
/// that lack it, <see cref="BookmarkIconFetch"/>.
/// </summary>
public static class TabIcons
{
    private static string? PathFor(string url)
    {
        var host = UrlUtil.HostOf(url);
        return host.Length == 0 ? null
            : "tab-icons/" + string.Concat(host.Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' ? c : '_')) + ".png";
    }

    /// <summary>Writes the site icon; lists and bookmarks re-read it once the file is written (earlier they did before writing, and "no icon" got remembered).</summary>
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

    /// <summary>Site icon file for this URL (null: not saved). Read off the UI thread.</summary>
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

    /// <summary>Hosts with a saved icon. Read off the UI thread.</summary>
    public static List<string> Hosts(ProfileFiles files) =>
        files.List("tab-icons/").Where(f => f.EndsWith(".png", StringComparison.OrdinalIgnoreCase)).Select(f => f["tab-icons/".Length..^4]).ToList();

    /// <summary>Removes icons of sites no longer among tabs, history and bookmarks.</summary>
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
/// Icons chosen manually for bookmarks (the "Bookmark" window → "Icon"): pinned to the page URL, neither site pages
/// nor re-import change them. Stored as in the WPF version: bookmark-icons/p_&lt;sha1 of key&gt;.png and the list bookmark-icons/pinned.txt,
/// the key is <see cref="BookmarkStore.Key"/>. So icons chosen and accumulated by the old version are visible too.
/// </summary>
public static class BookmarkIcons
{
    private const string Dir = "bookmark-icons/";
    private const string PinnedFile = Dir + "pinned.txt";

    /// <summary>Read and still being written, separately per files: the same page can be open from different profiles.</summary>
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

    /// <summary>Whether the bookmark icon is pinned in the profile with these files.</summary>
    public static bool IsPinned(ProfileFiles? files, string url) => files != null && Pinned(files).Contains(BookmarkStore.Key(url));

    /// <summary>The bookmark icon now: the pinned one or the page's own, otherwise the site icon. Read off the UI thread.</summary>
    public static byte[]? CurrentBytes(ProfileFiles? files, string url, bool pinned)
    {
        if (files == null) return null;
        return files.Read(FileOf(url)) ?? TabIcons.ReadBytes(files, url);
    }

    /// <summary>
    /// An icon given by an open bookmarked page goes to its URL (the same file as a manually chosen one; a chosen one is not touched).
    /// So bookmarks to different pages of one site keep their own icons.
    /// </summary>
    public static void SavePage(ProfileFiles? files, string url, byte[] png)
    {
        if (files == null || BookmarkStore.Key(url).Length == 0 || IsPinned(files, url)) return;
        var path = FileOf(url);
        // A site may change the icon twice in a row (Notion: first the general one, then the page's): the last must stay.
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

    /// <summary>Pins the icon to the bookmark URL; bookmarks redraw once the file is written.</summary>
    public static async Task PinAsync(ProfileFiles? files, string url, byte[] png)
    {
        if (files == null) return;
        var path = FileOf(url);
        await Task.Run(() => files.Write(path, png));
        if (Pinned(files).Add(BookmarkStore.Key(url))) await SaveListAsync(files);
        Icons.Forget(url);
    }

    /// <summary>"Auto": the icon is taken from the site pages again.</summary>
    public static async Task UnpinAsync(ProfileFiles? files, string url)
    {
        if (files == null) return;
        if (Pinned(files).Remove(BookmarkStore.Key(url))) await SaveListAsync(files);
        Icons.Forget(url);
    }

    private static Task SaveListAsync(ProfileFiles files)
    {
        var text = string.Join('\n', Pinned(files));
        return Task.Run(() => files.WriteText(PinnedFile, text));
    }

    /// <summary>The bookmark's own icon, without the site one; null: there is none.</summary>
    public static async Task<BitmapImage?> LoadAsync(ProfileFiles? files, string url)
    {
        if (files == null) return null;
        try { return await Task.Run(() => files.Read(FileOf(url))) is { } bytes ? await TabIcons.DecodeAsync(bytes) : null; }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return null;
        }
    }

    /// <summary>The profile changed, the pinned list is different.</summary>
    public static void Reset()
    {
        if (Session.Files is { } files) States.GetOrCreateValue(files).Pinned = null;
    }
}
