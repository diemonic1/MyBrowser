using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;

namespace MyBrowser.Next;

/// <summary>
/// Apps of the open profile: the list (main and extra "⋯"), add, remove, move behind "⋯", icon.
/// One list for both panels; <see cref="Changed"/> rebuilds them. The order is as in <c>profile.json</c> (Sites).
/// </summary>
public static class Apps
{
    /// <summary>Apps of the open profile (a new list is substituted on profile switch).</summary>
    public static List<Site> All { get; private set; } = new();

    /// <summary>Apps were added, removed, moved behind "⋯" or got an icon: the panels are redrawn.</summary>
    public static event Action? Changed;

    public static EdgeController? Edge { get; set; }

    public static void Load(TabContext context, IEnumerable<SiteConfig> configs) =>
        All = configs.Where(s => !string.IsNullOrWhiteSpace(s.Url)).Select(s => new Site(s, context)).ToList();

    public static Site Add(string url, string name, string? iconUrl, bool extra, byte[]? png)
    {
        var sc = new SiteConfig { Id = Guid.NewGuid().ToString("N"), Url = url, Name = name, IconUrl = iconUrl, Extra = extra };
        if (png != null) Session.Files?.Write(Store.IconFile(sc.Id), png);
        Session.Data.Sites.Add(sc);
        var site = new Site(sc, TabContext.Open);
        All.Add(site);
        Session.SaveSoon();
        Changed?.Invoke();
        if (site.Preload) Edge?.Preload(site);
        _ = FetchIconAsync(site);
        return site;
    }

    public static void Remove(Site site)
    {
        Edge?.Release(site);
        site.Unload();
        All.Remove(site);
        Session.Data.Sites.Remove(site.Config);
        Session.Files?.Delete(Store.IconFile(site.Id));
        Session.SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>
    /// The app list after sync. Remaining apps are the same objects (their pages are not reloaded),
    /// those whose name or address changed are redrawn; ones removed on another device are closed.
    /// </summary>
    public static void ApplySynced(List<SiteConfig> configs)
    {
        var list = new List<Site>();
        foreach (var c in configs.Where(c => !string.IsNullOrWhiteSpace(c.Url)))
            list.Add(All.FirstOrDefault(s => s.Config == c) ?? new Site(c, TabContext.Open));
        var added = list.Except(All).ToList();
        foreach (var gone in All.Except(list).ToList())
        {
            Edge?.Release(gone);
            gone.Unload();
        }
        All = list;
        if (!ReferenceEquals(Session.Data.Sites, configs))
        {
            var copy = configs.ToList();
            Session.Data.Sites.Clear();
            Session.Data.Sites.AddRange(copy);
        }
        Session.SaveSoon();
        Changed?.Invoke();
        foreach (var site in added.Where(s => s.Preload)) Edge?.Preload(site);
    }

    /// <summary>The app icon file was replaced (sync).</summary>
    public static async Task ReloadIconAsync(Site site)
    {
        try
        {
            if (Site.BuiltinIcon(site.StartUrl) != null || Session.Files is not { } files) return;
            if (await Task.Run(() => files.Read(Store.IconFile(site.Id))) is not { } png || !All.Contains(site)) return;
            var image = await TabIcons.DecodeAsync(png);
            site.SetIcon(image, image.PixelWidth);
            Changed?.Invoke();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Moves an app behind "⋯" (or back): it goes to the end of its list.</summary>
    public static void SetExtra(Site site, bool extra)
    {
        if (site.IsExtra == extra) return;
        site.IsExtra = extra;
        All.Remove(site);
        All.Add(site);
        Session.Data.Sites.Remove(site.Config);
        Session.Data.Sites.Add(site.Config);
        Session.SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>Moves an app one place up or down among the apps of its list (main or "⋯").</summary>
    public static void Move(Site site, int delta)
    {
        var group = All.Where(s => s.IsExtra == site.IsExtra).ToList();
        var from = group.IndexOf(site);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= group.Count) return;
        var other = group[to];
        var (a, b) = (All.IndexOf(site), All.IndexOf(other));
        All[a] = other;
        All[b] = site;
        var (ca, cb) = (Session.Data.Sites.IndexOf(site.Config), Session.Data.Sites.IndexOf(other.Config));
        if (ca >= 0 && cb >= 0) (Session.Data.Sites[ca], Session.Data.Sites[cb]) = (Session.Data.Sites[cb], Session.Data.Sites[ca]);
        Session.SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>
    /// New order of the main apps (dragged on the sidebar). Extra ones ("⋯") stay in their order after them.
    /// </summary>
    public static void Reorder(IReadOnlyList<Site> main)
    {
        var rest = All.Where(s => !main.Contains(s)).ToList();
        var order = main.Where(All.Contains).Concat(rest).ToList();
        if (order.SequenceEqual(All)) return;
        All = order;
        var configs = order.Select(s => s.Config).ToList();
        var others = Session.Data.Sites.Where(c => !configs.Contains(c)).ToList(); // without an address (not loaded): at the end, as before
        Session.Data.Sites.Clear();
        Session.Data.Sites.AddRange(configs.Concat(others));
        Session.SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>
    /// Refines the app icon from its open page (RefreshSiteIconAsync of the WPF version): the icon the page showed and the icons
    /// it declares (&lt;link rel=icon&gt;, apple-touch-icon); the largest is taken if larger than the current one.
    /// The program does not request the page address itself, only pictures named by the open page. Up to 3 attempts per session while below 128 px.
    /// </summary>
    public static async Task RefreshIconFromPageAsync(Site site, Microsoft.Web.WebView2.Core.CoreWebView2 cw)
    {
        if (site.IconWidth >= 128 || site.IconAttempts >= 3) return;
        site.IconAttempts++;
        try
        {
            await Task.Delay(1500); // the page has time to insert its <link>s (single-page sites add them with a script)
            if (site.View?.CoreWebView2 != cw) return;
            IconFetch.Result? best = null;

            // The icon shown by the page itself, without network.
            using (var stream = await cw.GetFaviconAsync(Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png))
            {
                if (stream != null && stream.Size > 0)
                {
                    using var memory = new System.IO.MemoryStream();
                    await stream.AsStreamForRead().CopyToAsync(memory);
                    best = await IconFetch.FromBytesAsync(memory.ToArray());
                }
            }

            var raw = await cw.ExecuteScriptAsync(NotifyScripts.DeclaredIcons);
            var json = System.Text.Json.JsonSerializer.Deserialize<string>(raw);
            if (!string.IsNullOrEmpty(json))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var declared = doc.RootElement.EnumerateArray()
                    .Select(el => (Url: el.GetProperty("h").GetString() ?? "", Size: el.GetProperty("s").GetInt32()))
                    .Where(x => x.Url.Length > 0).OrderByDescending(x => x.Size).Select(x => x.Url).Distinct().Take(6);
                foreach (var url in declared)
                {
                    if (best is { Width: >= 128 }) break;
                    var r = await IconFetch.FetchOneAsync(url);
                    if (r != null && (best == null || r.Width > best.Width)) best = r;
                }
            }

            if (best == null || best.Width <= site.IconWidth || !All.Contains(site)) return;
            site.Context.Store.Files?.Write(MyBrowser.Store.IconFile(site.Id), best.Png);
            site.SetIcon(await TabIcons.DecodeAsync(best.Png), best.Width);
            Changed?.Invoke();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Looks for the app logo on the site itself; if larger than the current one is found, saves it and updates the panels.</summary>
    public static async Task FetchIconAsync(Site site)
    {
        try
        {
            var r = await IconFetch.FetchBestAsync(site.StartUrl, site.IconUrl);
            if (r == null || r.Width <= site.IconWidth || !All.Contains(site)) return;
            site.Context.Store.Files?.Write(MyBrowser.Store.IconFile(site.Id), r.Png);
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(r.Png.AsBuffer());
            stream.Seek(0);
            var image = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
            await image.SetSourceAsync(stream);
            site.SetIcon(image, r.Width);
            Changed?.Invoke();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
