using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Svg;
using Windows.Foundation;

namespace MyBrowser.Next;

/// <summary>
/// The screenshots build (configuration "Demo", tools/screenshots): a separate MyBrowserDemo.exe whose data is invented and lies in the folder
/// the script gives. It is set before anything is read, so the user's own profile is never opened. This folder is not compiled into the real program.
/// </summary>
internal static class DemoMode
{
    /// <summary>Where the pictures and the "done" or "error.txt" mark go.</summary>
    public static string Out { get; private set; } = "";

    private static string Files => Path.Combine(AppContext.BaseDirectory, "Demo");

    public static string PageText(string name) => File.ReadAllText(Path.Combine(Files, "pages", name));

    private static readonly Dictionary<string, byte[]> Icons = new();

    /// <summary>An invented site: its tab title and its icon (Demo/icons or a picture of the program itself).</summary>
    public sealed record Place(string Name, string Url, string Title, string Icon, int Unread = 0);

    public const string TelegramUrl = "https://web.telegram.org/a/";

    public static readonly Place[] Apps =
    [
        new("Telegram", TelegramUrl, "", "telegram.png"),
        new("Mail", "https://mail.example/", "Inbox", "mail", 12),
        new("Calendar", "https://calendar.example/", "Calendar", "calendar"),
        new("Notes", "https://notes.example/", "Notes", "notes"),
        new("Music", "https://music.example/", "Music", "music"),
        new("ChatGPT", "https://chatgpt.com/", "ChatGPT", "search-chatgpt.png"),
        new("YouTube", "https://www.youtube.com/", "YouTube", "search-youtube.png"),
    ];

    /// <summary>Open as tabs, in this order; the last one is the page behind the popup of the sidebar.</summary>
    public static readonly Place[] Tabs =
    [
        new("Morning Paper", "https://paper.example/today", "Morning Paper: today's stories", "news"),
        new("Trip budget", "https://sheets.example/trip", "Trip budget, May", "budget"),
        new("Wander Journal", "https://wander.example/coast", "Five coastal towns to visit in May", "travel"),
    ];

    private static readonly ProfileInfo
        Alex = new() { Id = ProfileStore.DefaultId, Name = "Alex", IsDefault = true, Color = "#4C8DFF" },
        Work = new() { Id = "work", Name = "Work", Color = "#F2994A" },
        Family = new() { Id = "family", Name = "Family", Color = "#2FB86B" };

    /// <summary>Tabs of other owners in the same window, after the first of <see cref="Tabs"/>; null: incognito.</summary>
    public static readonly (string? ProfileId, Place Page)[] SpecialTabs =
    [
        (Work.Id, new("Planner", "https://planner.example/", "Design review \u2013 Planner", "calendar")),
        (null, new("Gift Shop", "https://gifts.example/", "Birthday gift ideas", "gifts")),
        (Family.Id, new("Recipes", "https://recipes.example/", "Fluffy pancakes with berries", "recipes")),
    ];

    /// <summary>The bookmarks bar; a name instead of null: these are in a folder.</summary>
    private static readonly (string? Folder, Place[] Links)[] Bookmarks =
    [
        (null, [new("Morning Paper", "https://paper.example/", "", "news")]),
        ("Travel", [new("Wander Journal", "https://wander.example/", "", "travel"), new("Maps", "https://maps.example/", "", "maps"), new("Trip budget", "https://sheets.example/trip", "", "budget")]),
        ("Work", [new("Mail", "https://mail.example/", "", "mail"), new("Calendar", "https://calendar.example/", "", "calendar"), new("Notes", "https://notes.example/", "", "notes")]),
        (null, [new("Recipes", "https://recipes.example/", "", "recipes")]),
        ("Learning", [new("Design course", "https://notes.example/design", "", "notes"), new("Podcasts", "https://music.example/podcasts", "", "music")]),
        ("Home", [new("Dinner ideas", "https://recipes.example/dinner", "", "recipes"), new("Bills", "https://sheets.example/bills", "", "budget")]),
        (null, [new("Playlists", "https://music.example/playlists", "", "music")]),
    ];

    /// <summary>The bell panel, newest first: the app, who, what, the time of today.</summary>
    private static readonly (string App, string Title, string Body, TimeSpan At)[] Notifications =
    [
        ("Telegram", "Weekend hike", "Lena: Meeting at the station at 8:40", new(9, 41, 0)),
        ("Telegram", "Mia Brooks", "The photos came out great!", new(9, 36, 0)),
        ("Mail", "Harbour Guesthouse", "Your booking for May 21 is confirmed", new(9, 28, 0)),
        ("Calendar", "Design review", "Starts in 15 minutes, meeting room 2", new(9, 15, 0)),
        ("Mail", "Tom Keller", "New icons are in the folder, take a look when you have a minute", new(8, 52, 0)),
        ("Music", "New release", "An album by an artist you follow is out", new(8, 30, 0)),
    ];

    public static Place? Find(Uri url) => Apps.Concat(Tabs).Concat(SpecialTabs.Select(t => t.Page)).FirstOrDefault(p => new Uri(p.Url).Host == url.Host);

    /// <summary>Called first in Main. false: not started by the script, there is nowhere to put the data.</summary>
    public static bool Prepare()
    {
        var data = Environment.GetEnvironmentVariable("MYBROWSER_DEMO_DATA");
        var output = Environment.GetEnvironmentVariable("MYBROWSER_DEMO_OUT");
        if (string.IsNullOrEmpty(data) || string.IsNullOrEmpty(output)) return false;
        (Store.TestRoot, Out) = (data, output);
        // Otherwise a computer in another language is offered to translate the English pages.
        CultureInfo.DefaultThreadCurrentUICulture = CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        try { Write(); }
        catch (Exception ex)
        {
            Fail(ex);
            return false;
        }
        return true;
    }

    public static void Fail(Exception ex) => File.WriteAllText(Path.Combine(Out, "error.txt"), ex.ToString());

    private static void Write()
    {
        Directory.CreateDirectory(Store.Dir);
        L.Setting = "en";
        File.WriteAllText(Path.Combine(Store.Dir, "winui3-backup.txt"), "demo"); // no earlier version to back up
        var files = new FolderFiles(Directory.CreateDirectory(ProfileStore.ProfileDir(Alex.Id)).FullName);
        foreach (var other in new[] { Work, Family }) ProfileStore.SaveData(new FolderFiles(Directory.CreateDirectory(ProfileStore.ProfileDir(other.Id)).FullName), new ProfileData());

        var sites = Apps.Select(a => new SiteConfig { Id = a.Name.ToLowerInvariant(), Name = a.Name, Url = a.Url, Preload = a.Url == TelegramUrl || a.Unread > 0 }).ToList();
        foreach (var (app, site) in Apps.Zip(sites)) files.Write(Store.IconFile(site.Id), Icon(app.Icon));
        var notifications = Notifications.Select(n => new NotificationRecord
        {
            SiteId = n.App.ToLowerInvariant(), App = n.App, Title = n.Title, Body = n.Body, TimeUtc = (DateTime.Today + n.At).ToUniversalTime(),
        }).ToList();
        ProfileStore.SaveData(files, new ProfileData { Sites = sites, Notifications = notifications });

        foreach (var b in Bookmarks.SelectMany(x => x.Links)) files.Write(BookmarkIcons.FileOf(b.Url), Icon(b.Icon));
        var bookmarks = new BookmarkStore();
        bookmarks.Reload(files);
        bookmarks.Replace(Bookmarks.SelectMany(x =>
        {
            var links = x.Links.Select(b => BookmarkNode.Link(b.Name, b.Url)).ToList();
            return x.Folder == null ? links : [BookmarkNode.Folder(x.Folder, links)];
        }).ToList());

        files.Write(TabloPage.SettingsFile, Encoding.UTF8.GetBytes(Tablo().ToJsonString()));
        Store.Save(new AppConfig
        {
            Profiles = [Alex, Work, Family], LastPlainProfileId = Alex.Id, ErrorReports = false, CheckUpdates = false, KnowsProfileColors = true,
            MainWindow = WindowFrame(),
            Ui = new UiSettings
            {
                StartInTray = false, HideTrayIcon = true, NotifyVolume = 0, ExtAutoUpdate = false, GlassPopups = true, GlassStrength = 45,
                WindowMonitor = WindowMonitorMode.Remember, EdgeMonitors = EdgeMonitors.PrimaryOnly,
            },
        });
    }

    /// <summary>The same window on any screen that can hold it: 1440×800 at the scale of the primary monitor.</summary>
    private static WindowPlace WindowFrame()
    {
        var m = Native.Monitors().First(x => x.IsPrimary);
        int w = Math.Min((int)(1440 * m.Scale), m.Work.Width), h = Math.Min((int)(800 * m.Scale), m.Work.Height);
        return new WindowPlace { Maximized = false, Left = m.Work.Left + (m.Work.Width - w) / 2, Top = m.Work.Top + (m.Work.Height - h) / 2, Width = w, Height = h };
    }

    private static JsonObject Tablo()
    {
        JsonObject Tile(string title, string url, string bg, string? icon) => new()
        {
            ["type"] = "link", ["id"] = TabloDefaults.NewId(), ["title"] = title, ["url"] = url, ["bg"] = bg,
            ["logoMode"] = icon == null ? "auto" : "custom", ["logoData"] = icon == null ? null : DataUrl(Icon(icon)),
        };
        JsonObject Folder(string title, params JsonNode[] tiles) => new()
        {
            ["type"] = "folder", ["id"] = TabloDefaults.NewId(), ["title"] = title, ["items"] = new JsonArray(tiles),
        };
        return new JsonObject
        {
            ["date"] = new JsonObject { ["font"] = "Segoe UI" }, // not a font from the network
            ["weather"] = new JsonObject { ["show"] = true, ["site"] = "weathercom", ["city"] = new JsonObject { ["name"] = "London", ["region"] = "United Kingdom", ["lat"] = 51.5, ["lon"] = -0.12 } },
            ["items"] = new JsonArray(
                Tile("YouTube", "https://www.youtube.com/", "#c52020", null), Tile("ChatGPT", "https://chatgpt.com/", "#2b2f38", "search-chatgpt.png"),
                Folder("Work",
                    Tile("Mail", "https://mail.example/", "#7c2f3d", "mail"), Tile("Calendar", "https://calendar.example/", "#3b4560", "calendar"),
                    Tile("Notes", "https://notes.example/", "#6b5320", "notes"), Tile("Budget", "https://sheets.example/", "#155e52", "budget")),
                Folder("Leisure",
                    Tile("Maps", "https://maps.example/", "#1d5c40", "maps"), Tile("Music", "https://music.example/", "#3a2a78", "music"),
                    Tile("Travel", "https://wander.example/", "#1f5484", "travel"), Tile("Recipes", "https://recipes.example/", "#7a3a1d", "recipes"))),
        };
    }

    public static string DataUrl(byte[] png) => "data:image/png;base64," + Convert.ToBase64String(png);

    /// <summary>An icon as PNG: a drawn one (Demo/icons/name.svg) or a picture of the program (Assets/name.png).</summary>
    public static byte[] Icon(string name)
    {
        if (Icons.TryGetValue(name, out var ready)) return ready;
        if (name.EndsWith(".png")) return Icons[name] = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Assets", name));
        var device = CanvasDevice.GetSharedDevice();
        using var target = new CanvasRenderTarget(device, 128, 128, 96);
        using (var svg = CanvasSvgDocument.LoadFromXml(device, File.ReadAllText(Path.Combine(Files, "icons", name + ".svg"))))
        using (var ds = target.CreateDrawingSession())
        {
            ds.Clear(Microsoft.UI.Colors.Transparent);
            ds.DrawSvg(svg, new Size(128, 128));
        }
        using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
        target.SaveAsync(stream, CanvasBitmapFileFormat.Png).AsTask().GetAwaiter().GetResult();
        var png = new byte[stream.Size];
        stream.AsStreamForRead().ReadExactly(png);
        return Icons[name] = png;
    }
}
