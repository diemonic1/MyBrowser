using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>Закладка или папка закладок (у папки нет адреса, есть дети).</summary>
public sealed class BookmarkNode
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Title { get; set; } = "";
    /// <summary>Адрес закладки; null — это папка.</summary>
    public string? Url { get; set; }
    public List<BookmarkNode>? Children { get; set; }
    /// <summary>Откуда импортирована (название браузера или файла); null — добавлена здесь.</summary>
    public string? From { get; set; }

    [JsonIgnore] public bool IsFolder => Url == null;

    public static BookmarkNode Folder(string title, List<BookmarkNode>? children = null) =>
        new() { Title = title, Children = children ?? new() };

    public static BookmarkNode Link(string title, string url) => new() { Title = title, Url = url };
}

/// <summary>
/// Закладки — панель закладок под строкой адреса. Хранятся в Store.Dir\bookmarks.json
/// (значит, попадают и в общий экспорт/импорт данных).
/// </summary>
public sealed class BookmarkStore
{
    private static string FilePath => Path.Combine(Store.Dir, "bookmarks.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>Закладки и папки на панели — по порядку слева направо.</summary>
    public List<BookmarkNode> Bar { get; private set; } = new();

    public event Action? Changed;

    public static BookmarkStore Load()
    {
        var store = new BookmarkStore();
        foreach (var path in new[] { FilePath, FilePath + ".bak" })
        {
            try
            {
                if (File.Exists(path) && JsonSerializer.Deserialize<List<BookmarkNode>>(File.ReadAllText(path), Json) is { } list)
                {
                    store.Bar = list;
                    break;
                }
            }
            catch (Exception ex) { App.Log(ex); }
        }
        return store;
    }

    /// <summary>Сохраняет (так же надёжно, как настройки: через временный файл и резервную копию) и сообщает об изменении.</summary>
    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Store.Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(Bar, Json), new UTF8Encoding(false));
            if (!File.Exists(FilePath)) File.Move(tmp, FilePath);
            else
            {
                try { File.Replace(tmp, FilePath, FilePath + ".bak", ignoreMetadataErrors: true); }
                catch (IOException)
                {
                    File.Copy(tmp, FilePath, overwrite: true);
                    File.Delete(tmp);
                }
            }
        }
        catch (Exception ex) { App.Log(ex); }
        Changed?.Invoke();
    }

    public void Replace(List<BookmarkNode> bar)
    {
        Bar = bar;
        Save();
    }

    /// <summary>Все закладки (без папок), во всех папках.</summary>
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

    /// <summary>Закладка на этот адрес (адреса сравниваются без «/» в конце и без #якоря).</summary>
    public BookmarkNode? FindByUrl(string? url)
    {
        if (string.IsNullOrEmpty(url)) return null;
        var key = Key(url);
        return AllLinks().FirstOrDefault(n => Key(n.Url!) == key);
    }

    private static string Key(string url)
    {
        var hash = url.IndexOf('#');
        if (hash >= 0) url = url[..hash];
        return url.TrimEnd('/').ToLowerInvariant();
    }

    /// <summary>Список, в котором лежит узел (сама панель или дети папки).</summary>
    public List<BookmarkNode>? ParentList(BookmarkNode node)
    {
        if (Bar.Contains(node)) return Bar;
        return Walk(Bar).FirstOrDefault(n => n.Children?.Contains(node) == true)?.Children;
    }

    /// <summary>
    /// Импорт из источника: закладки, раньше импортированные из него же, заменяются свежими (на их месте — в начале панели),
    /// а добавленные здесь и импортированные из других источников остаются. Возвращает число закладок.
    /// </summary>
    public int ImportFrom(string from, List<BookmarkNode> imported)
    {
        foreach (var n in Walk(imported)) n.From = from;
        Prune(Bar, from);
        Bar.InsertRange(0, imported);
        Save();
        return Walk(imported).Count(n => !n.IsFolder);
    }

    private static void Prune(List<BookmarkNode> list, string from)
    {
        // Папку из источника, куда вы положили свои закладки, оставляем ради них.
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

    /// <summary>Переносит узел в список <paramref name="target"/> на место <paramref name="index"/> (папку — не внутрь себя самой).</summary>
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

/// <summary>Импорт закладок из браузеров на Chromium (Яндекс, Chrome, Edge…) и из HTML; экспорт в HTML.</summary>
public static class BookmarkTransfer
{
    /// <summary>Профиль браузера, у которого есть файл закладок.</summary>
    public sealed record Source(string Browser, string Profile, string File)
    {
        public string Title => Profile.Length == 0 ? Browser : $"{Browser} — {Profile}";
    }

    private static readonly (string Browser, string Folder, bool Roaming)[] Browsers =
    [
        ("Яндекс Браузер", @"Yandex\YandexBrowser\User Data", false),
        ("Google Chrome", @"Google\Chrome\User Data", false),
        ("Microsoft Edge", @"Microsoft\Edge\User Data", false),
        ("Brave", @"BraveSoftware\Brave-Browser\User Data", false),
        ("Vivaldi", @"Vivaldi\User Data", false),
        ("Opera", @"Opera Software\Opera Stable", true),
        ("Opera GX", @"Opera Software\Opera GX Stable", true),
    ];

    /// <summary>Браузеры и их профили на этом компьютере, где есть закладки.</summary>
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
                // У Оперы профиль — сама папка; у остальных — Default, Profile 1, …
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
            catch (Exception ex) { App.Log(ex); }
        }
        // Если у браузера один профиль, его имя не нужно.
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
        catch { /* имена профилей необязательны */ }
        return map;
    }

    /// <summary>Закладки панели закладок браузера; «Другие закладки» — отдельной папкой в конце.</summary>
    public static List<BookmarkNode> ReadChromium(string file)
    {
        string text;
        using (var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var reader = new StreamReader(fs))
            text = reader.ReadToEnd();
        var roots = JsonNode.Parse(text)?["roots"] ?? throw new InvalidDataException("Файл закладок не распознан.");
        var bar = Convert(roots["bookmark_bar"]?["children"] as JsonArray);
        var other = Convert(roots["other"]?["children"] as JsonArray);
        if (other.Count > 0) bar.Add(BookmarkNode.Folder("Другие закладки", other));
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

    // ───────────────────────────── HTML (формат Netscape — его понимают все браузеры) ─────────────────────────────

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
        sb.AppendLine($"    <DT><H3 ADD_DATE=\"{now}\" LAST_MODIFIED=\"{now}\" PERSONAL_TOOLBAR_FOLDER=\"true\">Панель закладок</H3>");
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
    /// Читает HTML-файл закладок. Если в нём есть папка панели закладок (PERSONAL_TOOLBAR_FOLDER) — берём её содержимое
    /// как панель, а остальное — папкой «Другие закладки».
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
        if (rest.Count > 0) bar.Add(BookmarkNode.Folder("Другие закладки", rest));
        return bar;
    }

    private static string Strip(string s) => Regex.Replace(s, "<[^>]+>", "").Trim();
}
