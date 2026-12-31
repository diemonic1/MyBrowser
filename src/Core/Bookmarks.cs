using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>A bookmark or a bookmark folder (a folder has no address but has children).</summary>
public sealed class BookmarkNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    /// <summary>Bookmark address; null means a folder.</summary>
    public string? Url { get; set; }
    public List<BookmarkNode>? Children { get; set; }
    /// <summary>Where it was imported from (browser or file name); null means it was added here.</summary>
    public string? From { get; set; }

    [JsonIgnore] public bool IsFolder => Url == null;

    public static BookmarkNode Folder(string title, List<BookmarkNode>? children = null) =>
        new() { Title = title, Children = children ?? new() };

    public static BookmarkNode Link(string title, string url) => new() { Title = title, Url = url };
}

/// <summary>
/// Bookmarks: the bookmarks bar under the address bar. Each profile has its own: bookmarks.json among the profile files
/// (encrypted only, for a password-protected profile). The store is reloaded when the profile is switched (Reload).
/// </summary>
public sealed class BookmarkStore
{
    private const string FileName = "bookmarks.json";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private ProfileFiles? _files;

    /// <summary>Files of the opened profile (null: no profile is open).</summary>
    public ProfileFiles? Files => _files;

    /// <summary>Bookmarks and folders on the bar, left to right.</summary>
    public List<BookmarkNode> Bar { get; private set; } = new();

    public event Action? Changed;

    /// <summary>Reads the profile's bookmarks (called when the profile is opened).</summary>
    /// <param name="ready">What has already been read from <paramref name="files"/> (<see cref="Load"/>); null: read now.</param>
    public void Reload(ProfileFiles? files, List<BookmarkNode>? ready = null)
    {
        _files = files;
        _byUrl = null;
        Bar = ready ?? (files != null ? Load(files) : new());
        Changed?.Invoke();
    }

    /// <summary>Reads bookmarks from the profile files without changing anything in the opened ones (safe in the background).</summary>
    public static List<BookmarkNode> Load(ProfileFiles files)
    {
        try { return files.ReadJson<List<BookmarkNode>>(FileName, Json) ?? new(); }
        catch (Exception ex) { Journal.Log(ex); return new(); }
    }

    /// <summary>Saves to the profile files and reports the change.</summary>
    public void Save()
    {
        _byUrl = null;
        try { _files?.WriteText(FileName, JsonSerializer.Serialize(Bar, Json)); }
        catch (Exception ex) { Journal.Log(ex); }
        Changed?.Invoke();
    }

    public void Replace(List<BookmarkNode> bar)
    {
        Bar = bar;
        Save();
    }

    /// <summary>All bookmarks (no folders), from all folders.</summary>
    public IEnumerable<BookmarkNode> AllLinks() => Walk(Bar).Where(n => !n.IsFolder);

    public static IEnumerable<BookmarkNode> Walk(IEnumerable<BookmarkNode> nodes)
    {
        foreach (var n in nodes)
        {
            yield return n;
            if (n.Children != null)
                foreach (var c in Walk(n.Children)) yield return c;
        }
    }

    /// <summary>
    /// Bookmarks by address (Key → the first such bookmark): FindByUrl is called on every load and favicon, and walking the
    /// whole tree each time is expensive. Rebuilt after any change (Save, Reload), on the first lookup.
    /// </summary>
    private Dictionary<string, BookmarkNode>? _byUrl;

    /// <summary>The bookmark for this address (addresses are compared without the trailing "/" and the #anchor).</summary>
    public BookmarkNode? FindByUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var key = Key(url);
        if (_byUrl == null)
        {
            _byUrl = new();
            foreach (var n in AllLinks()) _byUrl.TryAdd(Key(n.Url!), n);
        }
        // The node may have been edited before Save (address changed), then check against the tree.
        if (_byUrl.TryGetValue(key, out var found) && found.Url != null && Key(found.Url) == key) return found;
        return found == null ? null : AllLinks().FirstOrDefault(n => Key(n.Url!) == key);
    }

    /// <summary>Addresses of bookmarks for this page: the same address, or for Notion the same page under any of its addresses (<see cref="UrlUtil.NotionPageId"/>).</summary>
    public List<string> UrlsOfPage(string url)
    {
        if (UrlUtil.NotionPageId(url) == null) return FindByUrl(url)?.Url is { } one ? [one] : [];
        return AllLinks().Select(n => n.Url!).Where(u => SamePage(u, url)).DistinctBy(Key).ToList();
    }

    /// <summary>Two addresses lead to the same page.</summary>
    public static bool SamePage(string a, string b) =>
        Key(a) == Key(b) || (UrlUtil.NotionPageId(a) is { } id && id == UrlUtil.NotionPageId(b));

    /// <summary>Address key: without #anchor and trailing "/", lower case (bookmark icons are keyed by it too).</summary>
    public static string Key(string url)
    {
        var hash = url.IndexOf('#');
        if (hash >= 0) url = url[..hash];
        return url.TrimEnd('/').ToLowerInvariant();
    }

    /// <summary>The list that holds the node (the bar itself or a folder's children).</summary>
    public List<BookmarkNode>? ParentList(BookmarkNode node)
    {
        if (Bar.Contains(node)) return Bar;
        return Walk(Bar).FirstOrDefault(n => n.Children?.Contains(node) == true)?.Children;
    }

    /// <summary>
    /// Import from a source: bookmarks imported from it before are replaced with fresh ones (in their place, at the start of the bar),
    /// while those added here or imported from other sources stay. Returns the number of bookmarks.
    /// </summary>
    public int ImportFrom(string from, List<BookmarkNode> imported)
    {
        foreach (var n in Walk(imported)) n.From = from;
        KeepIds(imported, from);
        Prune(Bar, from);
        Bar.InsertRange(0, imported);
        SyncProfile.FixIds(Bar); // the old folder stayed for the sake of your bookmarks, so the Id went to the new one
        Save();
        return Walk(imported).Count(n => !n.IsFolder);
    }

    /// <summary>
    /// Repeated import: the same bookmarks (folder, title, address) keep their Ids, so for sync it is not a removal
    /// of all bookmarks and an addition of new ones but only the real differences.
    /// </summary>
    private void KeepIds(List<BookmarkNode> imported, string from)
    {
        var old = new Dictionary<(string, string, string?), Queue<string>>();
        void Read(List<BookmarkNode> list, string path)
        {
            foreach (var n in list)
            {
                if (n.From == from)
                {
                    if (!old.TryGetValue((path, n.Title, n.Url), out var ids)) old[(path, n.Title, n.Url)] = ids = new();
                    ids.Enqueue(n.Id);
                }
                if (n.Children != null) Read(n.Children, path + "/" + n.Title);
            }
        }
        void Give(List<BookmarkNode> list, string path)
        {
            foreach (var n in list)
            {
                if (old.TryGetValue((path, n.Title, n.Url), out var ids) && ids.TryDequeue(out var id)) n.Id = id;
                if (n.Children != null) Give(n.Children, path + "/" + n.Title);
            }
        }
        Read(Bar, "");
        Give(imported, "");
    }

    private static void Prune(List<BookmarkNode> list, string from)
    {
        // A folder from the source that you have put your own bookmarks into is kept for their sake.
        for (var i = list.Count - 1; i >= 0; i--)
        {
            var n = list[i];
            if (n.Children != null) Prune(n.Children, from);
            if (n.From == from && (n.Children == null || n.Children.Count == 0)) list.RemoveAt(i);
            else if (n.From == from) n.From = null;
        }
    }

    public void Remove(BookmarkNode node)
    {
        ParentList(node)?.Remove(node);
        Save();
    }

    /// <summary>Removes the page from bookmarks: all bookmarks with this address, in every folder. Returns how many there were.</summary>
    public int RemoveByUrl(string url)
    {
        var key = Key(url);
        var found = AllLinks().Where(n => Key(n.Url!) == key).ToList();
        if (found.Count == 0) return 0;
        foreach (var n in found) ParentList(n)?.Remove(n);
        Save();
        return found.Count;
    }

    /// <summary>Moves a node into the <paramref name="target"/> list at <paramref name="index"/> (a folder never into itself).</summary>
    public void Move(BookmarkNode node, List<BookmarkNode> target, int index)
    {
        if (node.Children != null && (node.Children == target || Walk(node.Children).Any(n => n.Children == target))) return;
        var from = ParentList(node);
        if (from == null) return;
        var old = from.IndexOf(node);
        from.RemoveAt(old);
        if (from == target && old < index) index--;
        target.Insert(Math.Clamp(index, 0, target.Count), node);
        Save();
    }
}

/// <summary>Import of bookmarks from Chromium browsers (Yandex, Chrome, Edge…) and from HTML; export to HTML.</summary>
public static class BookmarkTransfer
{
    /// <summary>A browser profile that has a bookmarks file.</summary>
    public sealed record Source(string Browser, string Profile, string File)
    {
        /// <summary>Source label of bookmarks (<see cref="BookmarkNode.From"/>): it is stored and synced, so it does not depend on the interface language.</summary>
        public string Mark => Browser == L.T("import_browsers.yandex") ? "Яндекс Браузер" : Browser;

        public string Title => Profile.Length == 0 ? Browser : $"{Browser} — {Profile}";
    }

    private static readonly (string Browser, string Folder, bool Roaming)[] Browsers =
    [
        (L.T("import_browsers.yandex"), @"Yandex\YandexBrowser\User Data", false),
        ("Google Chrome", @"Google\Chrome\User Data", false),
        ("Microsoft Edge", @"Microsoft\Edge\User Data", false),
        ("Brave", @"BraveSoftware\Brave-Browser\User Data", false),
        ("Vivaldi", @"Vivaldi\User Data", false),
        ("Opera", @"Opera Software\Opera Stable", true),
        ("Opera GX", @"Opera Software\Opera GX Stable", true),
    ];

    /// <summary>Browsers and their profiles on this computer that have bookmarks.</summary>
    public static List<Source> FindSources()
    {
        var result = new List<Source>();
        foreach (var (browser, folder, roaming) in Browsers)
        {
            var root = Path.Combine(Environment.GetFolderPath(roaming
                ? Environment.SpecialFolder.ApplicationData
                : Environment.SpecialFolder.LocalApplicationData), folder);
            if (!Directory.Exists(root)) continue;
            try
            {
                // For Opera the profile is the folder itself; for the others it is Default, Profile 1, …
                if (File.Exists(Path.Combine(root, "Bookmarks")))
                {
                    result.Add(new Source(browser, "", Path.Combine(root, "Bookmarks")));
                    continue;
                }
                var names = ProfileNames(root);
                foreach (var dir in Directory.GetDirectories(root))
                {
                    var file = Path.Combine(dir, "Bookmarks");
                    if (!File.Exists(file)) continue;
                    var id = Path.GetFileName(dir);
                    result.Add(new Source(browser, names.TryGetValue(id, out var n) ? n : id, file));
                }
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
        // A browser with a single profile does not need its name.
        return result.GroupBy(s => s.Browser)
            .SelectMany(g => g.Count() == 1 ? [g.First() with { Profile = "" }] : g.AsEnumerable())
            .ToList();
    }

    private static Dictionary<string, string> ProfileNames(string root)
    {
        var map = new Dictionary<string, string>();
        try
        {
            var state = JsonNode.Parse(File.ReadAllText(Path.Combine(root, "Local State")));
            if (state?["profile"]?["info_cache"] is JsonObject cache)
                foreach (var (id, info) in cache)
                    if (info?["name"]?.GetValue<string>() is { Length: > 0 } name) map[id] = name;
        }
        catch { /* profile names are optional */ }
        return map;
    }

    /// <summary>Bookmarks of the browser's bookmarks bar; "Other bookmarks" go into a separate folder at the end.</summary>
    public static List<BookmarkNode> ReadChromium(string file)
    {
        string text;
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs))
            text = reader.ReadToEnd();
        var roots = JsonNode.Parse(text)?["roots"] ?? throw new InvalidDataException(L.T("bookmarks.file_unrecognized"));
        var bar = Convert(roots["bookmark_bar"]?["children"] as JsonArray);
        var other = Convert(roots["other"]?["children"] as JsonArray);
        if (other.Count > 0) bar.Add(BookmarkNode.Folder(L.T("bookmarks.other_folder"), other));
        return bar;
    }

    private static List<BookmarkNode> Convert(JsonArray? items)
    {
        var list = new List<BookmarkNode>();
        if (items == null) return list;
        foreach (var item in items)
        {
            var type = item?["type"]?.GetValue<string>();
            var name = item?["name"]?.GetValue<string>() ?? "";
            if (type == "folder") list.Add(BookmarkNode.Folder(name, Convert(item?["children"] as JsonArray)));
            else if (type == "url" && item?["url"]?.GetValue<string>() is { Length: > 0 } url) list.Add(BookmarkNode.Link(name, url));
        }
        return list;
    }

    // ───────────────────────────── HTML (Netscape format, every browser understands it) ─────────────────────────────

    public static void ExportHtml(IEnumerable<BookmarkNode> bar, string file)
    {
        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE NETSCAPE-Bookmark-file-1>");
        sb.AppendLine("<!-- This is an automatically generated file. It will be read and overwritten. DO NOT EDIT! -->");
        sb.AppendLine("<META HTTP-EQUIV=\"Content-Type\" CONTENT=\"text/html; charset=UTF-8\">");
        sb.AppendLine("<TITLE>Bookmarks</TITLE>");
        sb.AppendLine("<H1>Bookmarks</H1>");
        sb.AppendLine("<DL><p>");
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        sb.AppendLine($"    <DT><H3 ADD_DATE=\"{now}\" LAST_MODIFIED=\"{now}\" PERSONAL_TOOLBAR_FOLDER=\"true\">{WebUtility.HtmlEncode(L.T("bookmarks.bar_folder"))}</H3>");
        sb.AppendLine("    <DL><p>");
        WriteNodes(sb, bar, 2, now);
        sb.AppendLine("    </DL><p>");
        sb.AppendLine("</DL><p>");
        File.WriteAllText(file, sb.ToString(), new UTF8Encoding(false));
    }

    private static void WriteNodes(StringBuilder sb, IEnumerable<BookmarkNode> nodes, int depth, long now)
    {
        var pad = new string(' ', depth * 4);
        foreach (var n in nodes)
        {
            if (n.IsFolder)
            {
                sb.AppendLine($"{pad}<DT><H3 ADD_DATE=\"{now}\" LAST_MODIFIED=\"{now}\">{WebUtility.HtmlEncode(n.Title)}</H3>");
                sb.AppendLine($"{pad}<DL><p>");
                WriteNodes(sb, n.Children ?? [], depth + 1, now);
                sb.AppendLine($"{pad}</DL><p>");
            }
            else
                sb.AppendLine($"{pad}<DT><A HREF=\"{WebUtility.HtmlEncode(n.Url)}\" ADD_DATE=\"{now}\">{WebUtility.HtmlEncode(n.Title)}</A>");
        }
    }

    private static readonly Regex Token = new(
        @"<DT>\s*<H3([^>]*)>(.*?)</H3>|<DT>\s*<A\s+[^>]*?HREF=""([^""]*)""[^>]*>(.*?)</A>|<DL>|</DL>",
        RegexOptions.IgnoreCase | RegexOptions.Singleline);

    /// <summary>
    /// Reads an HTML bookmarks file. If it has a bookmarks bar folder (PERSONAL_TOOLBAR_FOLDER), its content is taken
    /// as the bar, and the rest goes into the "Other bookmarks" folder.
    /// </summary>
    public static List<BookmarkNode> ImportHtml(string file)
    {
        var html = File.ReadAllText(file);
        var root = BookmarkNode.Folder("");
        var stack = new Stack<BookmarkNode>();
        stack.Push(root);
        BookmarkNode? pendingFolder = null;
        BookmarkNode? toolbar = null;
        var depth = 0;
        foreach (Match m in Token.Matches(html))
        {
            if (m.Groups[2].Success && m.Value.Contains("<H3", StringComparison.OrdinalIgnoreCase))
            {
                pendingFolder = BookmarkNode.Folder(WebUtility.HtmlDecode(Strip(m.Groups[2].Value)));
                stack.Peek().Children!.Add(pendingFolder);
                if (m.Groups[1].Value.Contains("PERSONAL_TOOLBAR_FOLDER", StringComparison.OrdinalIgnoreCase)) toolbar = pendingFolder;
            }
            else if (m.Groups[3].Success)
            {
                stack.Peek().Children!.Add(BookmarkNode.Link(WebUtility.HtmlDecode(Strip(m.Groups[4].Value)), WebUtility.HtmlDecode(m.Groups[3].Value)));
            }
            else if (m.Value.Equals("<DL>", StringComparison.OrdinalIgnoreCase))
            {
                depth++;
                if (depth > 1) stack.Push(pendingFolder ?? stack.Peek());
                pendingFolder = null;
            }
            else if (m.Value.Equals("</DL>", StringComparison.OrdinalIgnoreCase))
            {
                if (depth > 1 && stack.Count > 1) stack.Pop();
                depth--;
            }
        }

        if (toolbar == null) return root.Children!;
        var bar = toolbar.Children ?? new();
        var rest = root.Children!.Where(n => n != toolbar).ToList();
        if (rest.Count > 0) bar.Add(BookmarkNode.Folder(L.T("bookmarks.other_folder"), rest));
        return bar;
    }

    private static string Strip(string s) => Regex.Replace(s, "<[^>]+>", "").Trim();
}
