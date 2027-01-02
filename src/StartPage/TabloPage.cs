using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// The built-in "Tablo" start page (Assets/tablo): clock, search, tiles, wallpaper. Lives at the former URL
/// <see cref="UiSettings.DefaultStartUrl"/>, but the site is not requested: the program serves responses from memory, so the page
/// opens at once and without a network. The URL is deliberately kept: the user's tiles and wallpaper are already stored there
/// (localStorage), from where they move once into the profile files, and StartUrl means the same on other sync devices.
///
/// Tablo settings are profile files tablo/settings.json and tablo/wallpaper, so they get into the common export and sync by themselves.
/// They are written right into the page HTML (not a separate script: any site could include and read a script).
///
/// Exchange with the page is strings "mb:tablo|{json}" (Assets/tablo/tablo.js, the browser communication section).
/// </summary>
public static class TabloPage
{
    public const string SettingsFile = SyncState.TabloDir + "settings.json";
    public const string WallpaperFile = SyncState.TabloDir + "wallpaper";

    private const string Origin = "https://bodaiot.github.io";
    private const string Folder = "/TabloPage/";
    private const string Page = "TabloPage.html";
    private const string WallpaperPath = "mb-wallpaper";
    private const string DataMark = "<!--mb-data-->";
    private const string TextsMark = "<!--mb-texts-->";
    private const string Prefix = "mb:tablo|";

    // ───────────────────────────── page files ─────────────────────────────

    /// <summary>Page files: read once, in the background; by the first request they are already in memory.</summary>
    private static readonly Task<Dictionary<string, byte[]>> Assets = Task.Run(() =>
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Assets", "tablo");
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), Read, StringComparer.OrdinalIgnoreCase);
    });

    /// <summary>A page file with texts in the interface language: the language does not change until restart, so they are substituted once.</summary>
    private static byte[] Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Path.GetFileName(path) switch
        {
            Page => Encoding.UTF8.GetBytes(L.InHtml(Encoding.UTF8.GetString(bytes)).Replace(TextsMark, TextsHtml())),
            "panel.js" => Encoding.UTF8.GetBytes(L.InScript(Encoding.UTF8.GetString(bytes))),
            _ => bytes,
        };
    }

    /// <summary>Texts for tablo.js and the clock format. The characters &lt; &gt; &amp; inside are escaped.</summary>
    private static string TextsHtml() => "<script type=\"application/json\" id=\"mb-texts\" data-clock=\"" + (L.Is24Hour ? "h23" : "h12") + "\">" + L.Page("tablo.") + "</script>";

    /// <summary>Start reading the page files while the engine attaches.</summary>
    public static void Warm() => _ = Assets;

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".png" => "image/png",
        ".jpg" => "image/jpeg",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        _ => "application/octet-stream",
    };

    /// <summary>The page file for a request URL; null: the URL is not ours.</summary>
    private static string? FileOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.GetLeftPart(UriPartial.Authority).Equals(Origin, StringComparison.OrdinalIgnoreCase)
        && u.AbsolutePath.StartsWith(Folder, StringComparison.OrdinalIgnoreCase) ? u.AbsolutePath[Folder.Length..] : null;

    /// <summary>The URL is the built-in start page.</summary>
    internal static bool IsPage(string? url) => string.Equals(FileOf(url), Page, StringComparison.OrdinalIgnoreCase);

    // ───────────────────────────── attaching to a page ─────────────────────────────

    /// <summary>Pages where the tablo may be open: changes from another window and other devices are sent to them.</summary>
    private static readonly List<WeakReference<CoreWebView2>> Pages = new();

    /// <summary>Attaches the tablo to a tab or start page. <paramref name="open"/>: open a bookmark URL or a file from disk (URL, in a new tab).</summary>
    /// <param name="keeps">Edits on the page itself (tiles, wallpaper) are saved into the open profile; in incognito and another profile they live until it is closed.
    /// Another profile has its former tiles on the same page (localStorage), and it would move them into the wrong profile.</param>
    /// <param name="bookmarks">Bookmarks the search looks in: of the page's profile, in incognito of the open one.</param>
    public static void Attach(CoreWebView2 cw, bool keeps, BookmarkStore bookmarks, Action<string, bool> open)
    {
        Pages.RemoveAll(p => !p.TryGetTarget(out _));
        Pages.Add(new WeakReference<CoreWebView2>(cw));
        cw.AddWebResourceRequestedFilter(Origin + Folder + "*", CoreWebView2WebResourceContext.All);
        cw.WebResourceRequested += (_, e) =>
        {
            try
            {
                if (FileOf(e.Request.Uri) is not { } file) return;
                if (Content(file) is not var (bytes, mime)) return;
                e.Response = cw.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false).AsRandomAccessStream(), 200, "OK",
                    "Content-Type: " + mime + "\r\nCache-Control: no-cache\r\nX-Content-Type-Options: nosniff");
            }
            catch (Exception ex) { Journal.Log(ex); }
        };
        var asked = new Asked();
        cw.WebMessageReceived += (_, e) =>
        {
            string? message;
            try { message = e.TryGetWebMessageAsString(); } catch { return; /* not a string */ }
            if (message == null || !message.StartsWith(Prefix, StringComparison.Ordinal) || !IsPage(e.Source)) return;
            try { OnMessage(cw, message[Prefix.Length..], keeps, bookmarks, open, asked); }
            catch (Exception ex) { Journal.Log(ex); }
        };
    }

    /// <summary>The tablo wallpaper has loaded (or changed): the window frame should take its color from the ready page.</summary>
    public static void OnWallpaper(CoreWebView2 cw, Action shown) => cw.WebMessageReceived += (_, e) =>
    {
        try { if (IsPage(e.Source) && e.TryGetWebMessageAsString() == Prefix + "{\"op\":\"shown\"}") shown(); }
        catch { /* not a string */ }
    };

    private static (byte[] Bytes, string Mime)? Content(string file)
    {
        var assets = Assets.GetAwaiter().GetResult();
        if (file.Equals(WallpaperPath, StringComparison.OrdinalIgnoreCase))
            return Data()?.Wallpaper is { } image ? (image, ImageMime(image)) : null;
        if (!assets.TryGetValue(file, out var bytes)) return null;
        if (!file.Equals(Page, StringComparison.OrdinalIgnoreCase)) return (bytes, Mime(file));
        var html = Encoding.UTF8.GetString(bytes).Replace(DataMark, DataHtml());
        return (Encoding.UTF8.GetBytes(html), Mime(file));
    }

    private static string ImageMime(byte[] b) => b switch
    {
        [0x89, 0x50, ..] => "image/png",
        [0xFF, 0xD8, ..] => "image/jpeg",
        [0x47, 0x49, 0x46, ..] => "image/gif",
        [0x42, 0x4D, ..] => "image/bmp",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "image/webp",
        [_, _, _, _, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66, ..] => "image/avif",
        _ => "application/octet-stream",
    };

    // ───────────────────────────── tablo settings ─────────────────────────────

    private sealed class Stored
    {
        public required ProfileFiles Files;
        public JsonObject? Settings;
        /// <summary>Defaults while the settings were never changed: tile ids must stay the same.</summary>
        public JsonObject? Defaults;
        public byte[]? Wallpaper;
        /// <summary>Changes together with the picture: the page learns by it that the wallpaper is new.</summary>
        public string? Version;

        public void SetWallpaper(byte[]? image)
        {
            Wallpaper = image is { Length: > 0 } ? image : null;
            Version = Wallpaper == null ? null : Convert.ToHexString(SHA1.HashData(Wallpaper))[..12].ToLowerInvariant();
        }
    }

    private static Stored? _data;

    /// <summary>Tablo settings of the open profile (null: the profile is closed). UI thread only.</summary>
    private static Stored? Data()
    {
        if (Session.Files is not { } files) return _data = null;
        if (_data?.Files == files) return _data;
        var data = new Stored { Files = files, Settings = files.ReadJson<JsonObject>(SettingsFile, JsonSerializerOptions.Default) };
        data.SetWallpaper(files.Read(WallpaperFile));
        return _data = data;
    }

    private static JsonObject DataJson() => new()
    {
        ["settings"] = Data()?.Settings?.DeepClone(),
        ["wallpaper"] = Data()?.Version is { } v ? WallpaperPath + "?v=" + v : null,
        ["search"] = SearchJson(),
        ["glass"] = Glass.On ? Glass.Css() : null,
    };

    /// <summary>Search engine and search buttons come from the browser settings, the tablo has none of its own: the same as in the address bar.</summary>
    private static JsonObject SearchJson() => new()
    {
        ["url"] = UrlUtil.SearchUrl(Session.Ui.SearchEngine, ""),
        ["buttons"] = new JsonArray((Session.Ui.SearchButtons ?? SearchButton.Defaults()).Where(b => b.On).Select(b => (JsonNode)new JsonObject
        {
            ["builtin"] = b.Builtin,
            ["name"] = b.Name,
            ["hint"] = b.Hint,
            ["url"] = b.Url,
            ["icon"] = b.Icon?.StartsWith("res:") == true ? $"icons/btn-{b.Icon[4..]}.png" : b.Icon is { Length: > 0 } own ? own : null,
        }).ToArray()),
    };

    /// <summary>The search engine, search buttons or glass popups were changed in the browser settings.</summary>
    public static void BrowserSettingsChanged() => Broadcast(null);

    /// <summary>
    /// Data for the page. Wallpaper goes at once as a style: it is drawn by the very first frame, without waiting for the script.
    /// The serializer itself escapes &lt; &gt; &amp; in JSON, so text from the settings cannot close the script tag.
    /// </summary>
    private static string DataHtml()
    {
        var data = DataJson();
        var custom = data["settings"]?["wallpaper"] is JsonObject w && w["custom"] is JsonValue c && c.TryGetValue<bool>(out var on) && on;
        if (_show != null) { data["show"] = _show; _show = null; }
        var image = custom && data["wallpaper"] is { } own ? own.ToString() : "back1.jpg";
        return "<style>#bg{background-image:url(\"" + image + "\")}</style>\n"
            + "<script type=\"application/json\" id=\"mb-data\">" + data.ToJsonString(Safe) + "</script>";
    }

    private static readonly JsonSerializerOptions Safe = new() { Encoder = JavaScriptEncoder.Default };

    private static void Save(ProfileFiles files, string path, byte[]? bytes) =>
        SaveQueue.Enqueue(SaveQueue.Take("tablo:" + Session.Profile?.Id + ":" + path, () =>
        {
            if (bytes == null) files.Delete(path);
            else files.Write(path, bytes);
            UiThread.Post(SyncHub.Touch);
        }));

    /// <summary>Tablo files came from another device: open pages are redrawn.</summary>
    public static void Synced()
    {
        _data = null;
        Broadcast(null);
        Changed?.Invoke();
    }

    // ───────────────────────────── tablo settings from the browser settings ─────────────────────────────

    /// <summary>Settings or wallpaper changed on the page itself or came from another device.</summary>
    public static event Action? Changed;

    private static JsonObject? _panel;

    /// <summary>Description of the tablo settings (Assets/tablo/panel.js): tabs, rows, fonts, defaults, shared with the page.</summary>
    public static JsonObject Panel
    {
        get
        {
            if (_panel != null) return _panel;
            var js = Encoding.UTF8.GetString(Assets.GetAwaiter().GetResult()["panel.js"]);
            var from = js.IndexOf('{', js.IndexOf("const PANEL", StringComparison.Ordinal));
            return _panel = (JsonObject)JsonNode.Parse(js[from..(js.LastIndexOf('}') + 1)])!;
        }
    }

    /// <summary>
    /// Settings as the page sees them: saved over defaults (null: the profile is closed). Change only through <see cref="Edit"/>.
    /// While never changed, <see cref="Stored.Settings"/> stays null: by it the page learns that old settings should be moved.
    /// </summary>
    public static JsonObject? Settings()
    {
        if (Data() is not { } data) return null;
        if (data.Settings is { } saved) return Merge(saved);
        return data.Defaults ??= Merge(null);
    }

    private static JsonObject Merge(JsonObject? saved)
    {
        var all = (JsonObject)Panel["defaults"]!.DeepClone();
        if (saved != null) Over(all, saved);
        FixFonts(all);
        if (all["items"] is not JsonArray) all["items"] = TabloDefaults.Items(Panel, "ru"); // everyone who gets a different set has their own settings
        return all;
    }

    /// <summary>Fonts selectable for this setting: some have only digits, they are for the clock only.</summary>
    public static JsonArray FontsFor(string path) =>
        new(Panel["fonts"]!.AsArray().Where(f => f!.AsArray().Count < 3 || f[2]!.ToString() == path).Select(f => f!.DeepClone()).ToArray());

    /// <summary>A removed font (Special Sans, Tablo Sans, which was also called Yandex Sans) and a font out of place go to the standard one. The same is in loadSettings in tablo.js.</summary>
    private static void FixFonts(JsonObject all)
    {
        foreach (var part in new[] { "clock", "date", "search" })
        {
            if (all[part] is not JsonObject o) continue;
            var font = o["font"]?.ToString();
            var only = Panel["fonts"]!.AsArray().FirstOrDefault(f => f![0]!.ToString() == font)?.AsArray() is { Count: > 2 } own ? own[2]!.ToString() : null;
            if (font == "Special Sans" || font?.StartsWith("Tablo Sans ") == true || font?.StartsWith("Yandex Sans ") == true || only != null && only != part + ".font") o["font"] = Panel["defaults"]![part]!["font"]!.DeepClone();
        }
    }

    /// <summary>Like deepMerge in tablo.js.</summary>
    private static void Over(JsonObject target, JsonObject saved)
    {
        foreach (var (key, value) in saved)
            if (target[key] is JsonObject into && value is JsonObject from) Over(into, from);
            else if (target[key] is not JsonObject) target[key] = value?.DeepClone();
    }

    public static string NewId() => TabloDefaults.NewId();

    /// <summary>
    /// A profile was just created: for languages with their own set (<see cref="TabloDefaults"/>) write it at once. If that fails, the set will be Russian.
    /// </summary>
    public static void Start(ProfileInfo created)
    {
        try
        {
            if (TabloDefaults.Starter(Panel, L.Code) is { } starter)
                new FolderFiles(ProfileStore.ProfileDir(created.Id)).WriteChecked(SettingsFile, Encoding.UTF8.GetBytes(starter.ToJsonString()));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Changes the settings; writing and open pages later, at once: a slider yields dozens of changes per second.</summary>
    public static void Edit(Action<JsonObject> change)
    {
        if (Settings() is not { } settings || Data() is not { } data) return;
        change(settings);
        data.Settings = settings;
        if (_flush == data) return;
        _flush = data;
        _ = FlushSoonAsync();
    }

    private static Stored? _flush;

    private static async Task FlushSoonAsync()
    {
        await Task.Delay(100);
        Flush();
    }

    private static void Flush()
    {
        var data = _flush;
        _flush = null;
        if (data?.Settings == null || data != _data || Session.Files != data.Files) return; // the profile changed or data came from another device
        Save(data.Files, SettingsFile, Encoding.UTF8.GetBytes(data.Settings.ToJsonString()));
        Broadcast(null);
    }

    /// <summary>All settings and tiles to defaults for the current language, wallpaper to the standard one.</summary>
    public static void Reset()
    {
        Edit(s =>
        {
            var fresh = Merge(TabloDefaults.Starter(Panel, L.Code));
            s.Clear();
            foreach (var (key, value) in fresh) s[key] = value?.DeepClone();
        });
        SetWallpaper(null);
    }

    public static void ResetItems() => Edit(s => s["items"] = TabloDefaults.Items(Panel, L.Code));

    /// <summary>Own wallpaper; null: restore the standard one. false: the file is not a picture.</summary>
    public static bool SetWallpaper(byte[]? image)
    {
        if (Data() is not { } data || image != null && ImageMime(image) == "application/octet-stream") return false;
        Edit(s => s["wallpaper"]!["custom"] = image != null);
        data.SetWallpaper(image);
        Save(data.Files, WallpaperFile, data.Wallpaper);
        Flush();
        return true;
    }

    /// <summary>The wallpaper on the tablo now.</summary>
    public static byte[] Wallpaper() => Data() is { Wallpaper: { } own } && Settings()?["wallpaper"]?["custom"]?.ToJsonString() == "true"
        ? own : Assets.GetAwaiter().GetResult()["back1.jpg"];

    private static JsonObject? _show;

    /// <summary>Asks the page to show something itself: { what: "tile", id } is the tile editor, { what: "folder" } the animation. null: the one about to open.</summary>
    public static void Show(CoreWebView2? page, JsonObject show)
    {
        Edit(_ => { }); // the page must have the same ids of the standard tiles
        Flush();
        if (page != null)
        {
            show["op"] = "show";
            Post(page, show);
        }
        else _show = show;
    }

    /// <summary>
    /// Another profile (or none) is open: tablos in incognito windows survived the change and still show the previous one. The other pages were closed
    /// with their profile.
    /// </summary>
    public static void ProfileChanged() => Broadcast(null);

    private static void Broadcast(CoreWebView2? except)
    {
        var message = DataJson();
        message["op"] = "data";
        foreach (var page in Pages.ToList())
            if (page.TryGetTarget(out var cw) && cw != except) Post(cw, message);
    }

    private static void Post(CoreWebView2 cw, JsonObject message)
    {
        try { if (IsPage(cw.Source)) cw.PostWebMessageAsString(Prefix + message.ToJsonString()); }
        catch { /* the page was closed */ }
    }

    // ───────────────────────────── page messages ─────────────────────────────

    private static void OnMessage(CoreWebView2 cw, string json, bool keeps, BookmarkStore bookmarks, Action<string, bool> open, Asked asked)
    {
        if (JsonNode.Parse(json) is not JsonObject m) return;
        switch (m["op"]?.ToString())
        {
            case "save" or "wallpaper" when !keeps: break;
            case "save" when m["settings"] is JsonObject settings && Data() is { } data:
                if (JsonNode.DeepEquals(settings, data.Settings)) return;
                data.Settings = (JsonObject)settings.DeepClone();
                Save(data.Files, SettingsFile, Encoding.UTF8.GetBytes(data.Settings.ToJsonString()));
                Broadcast(cw);
                Changed?.Invoke();
                break;
            case "wallpaper" when Data() is { } data:
                data.SetWallpaper(m["image"]?.ToString() is { Length: > 0 } image ? Convert.FromBase64String(image) : null);
                Save(data.Files, WallpaperFile, data.Wallpaper);
                Broadcast(null); // and to the page itself: it needs the new picture's URL
                Changed?.Invoke();
                break;
            case "find":
                asked.Query = m["q"]?.ToString() ?? "";
                _ = FindAsync(cw, asked.Query, bookmarks);
                _ = FindServicesAsync(cw, asked.Query, asked);
                _ = FindWebAsync(cw, asked.Query, asked);
                break;
            case "weather" when m["lat"] is JsonValue lat && m["lon"] is JsonValue lon:
                _ = WeatherAsync(cw, m["key"]?.ToString(), lat.GetValue<double>(), lon.GetValue<double>());
                break;
            case "cities":
                _ = CitiesAsync(cw, m["q"]?.ToString() ?? "");
                break;
            case "open" when m["url"]?.ToString() is { } url:
                // Only bookmark URLs: the page opens the rest by ordinary navigation.
                if (bookmarks.AllLinks().Any(n => n.Url == url)) open(url, m["newTab"]?.GetValue<bool>() == true);
                break;
            case "file" when UrlUtil.DiskFileUrl(m["path"]?.ToString()) is { } file: // a path typed in the search: an https page itself cannot navigate to file://
                open(file, m["newTab"]?.GetValue<bool>() == true);
                break;
        }
    }

    /// <summary>Weather in the city chosen in the tablo settings; no answer: null, the page asks later.</summary>
    private static async Task WeatherAsync(CoreWebView2 cw, string? key, double latitude, double longitude)
    {
        try { Post(cw, new JsonObject { ["op"] = "weather", ["key"] = key, ["weather"] = await OpenMeteo.WeatherAsync(latitude, longitude) }); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static async Task CitiesAsync(CoreWebView2 cw, string q)
    {
        try { Post(cw, new JsonObject { ["op"] = "cities", ["q"] = q, ["list"] = await OpenMeteo.CitiesAsync(q) }); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>What was typed last in the page search field.</summary>
    private sealed class Asked { public string Query = ""; }

    /// <summary>Popular services for the tablo search field. Asked when typing pauses for a moment, not on every letter.</summary>
    private static async Task FindServicesAsync(CoreWebView2 cw, string q, Asked asked)
    {
        try
        {
            await Task.Delay(120);
            if (asked.Query != q) return;
            var found = await SiteSuggest.FindAsync(q.Trim());
            if (asked.Query != q) return;
            var icons = await Task.WhenAll(found.Select(SiteSuggest.IconAsync));
            Post(cw, new JsonObject
            {
                ["op"] = "services",
                ["q"] = q,
                ["list"] = new JsonArray(found.Select((s, i) => (JsonNode)Row(s.Title, s.Url, s.Host, icons[i])).ToArray()),
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Suggestions of the search engine chosen in the browser settings, the same as under the address bar.</summary>
    private static async Task FindWebAsync(CoreWebView2 cw, string q, Asked asked)
    {
        await Task.Delay(120);
        if (asked.Query != q) return;
        List<string> found = [];
        if (SiteSuggest.IsQuery(q.Trim()))
            try { found = await SearchSuggest.FetchAsync(Session.Ui.SearchEngine, q.Trim(), CancellationToken.None); }
            catch { /* no network: no search engine suggestions */ }
        if (asked.Query != q) return;
        Post(cw, new JsonObject { ["op"] = "web", ["q"] = q, ["list"] = new JsonArray(found.Select(t => (JsonNode)t).ToArray()) });
    }

    private static JsonObject Row(string title, string url, string host, byte[]? icon) => new()
    {
        ["title"] = title,
        ["url"] = url,
        ["host"] = host,
        ["icon"] = icon != null ? "data:image/png;base64," + Convert.ToBase64String(icon) : null,
    };

    /// <summary>Bookmarks for the tablo search field, the same as under the address bar, with icons.</summary>
    private static async Task FindAsync(CoreWebView2 cw, string q, BookmarkStore bookmarks)
    {
        try
        {
            var files = bookmarks.Files;
            var found = q.Trim().Length == 0 ? [] : MainWindow.MatchBookmarks(q.Trim(), bookmarks).Select(n => (n.Title, Url: n.Url!)).ToList();
            var icons = await Task.Run(() => found.Select(n => BookmarkIcons.CurrentBytes(files, n.Url, false)).ToList());
            if (bookmarks.Files != files) return; // the profile changed
            Post(cw, new JsonObject
            {
                ["op"] = "found",
                ["q"] = q,
                ["list"] = new JsonArray(found.Select((n, i) => (JsonNode)Row(n.Title.Length > 0 ? n.Title : n.Url, n.Url,
                    MainWindow.BookmarkHost(n.Url), icons[i])).ToArray()),
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
