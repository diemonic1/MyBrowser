using System.Net;
using System.Text.Json;

namespace MyBrowser.Next;

/// <summary>
/// Background download of icons for bookmarks that have none. Only the site root is requested (/apple-touch-icon.png, /favicon.ico,
/// icons of the home page), not the bookmark address itself: an address may trigger an action (webhook, button), and a request ran it.
/// Local network addresses are not requested at all. A site where no icon was found is checked again after a few days.
/// </summary>
public static class BookmarkIconFetch
{
    private const string MissesFile = "bookmark-icon-misses.json";
    private const int EnoughPx = 32;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromDays(3);

    private static bool _started, _running, _again;
    private static int _wanted;

    /// <summary>Start watching bookmarks (opening a profile also counts as their change). Call on the UI thread.</summary>
    public static void Start()
    {
        if (_started) return;
        _started = true;
        Session.Bookmarks.Changed += () => Schedule(TimeSpan.FromSeconds(5));
        Schedule(TimeSpan.FromSeconds(15)); // do not load program startup
    }

    private static async void Schedule(TimeSpan delay)
    {
        try
        {
            var mine = ++_wanted;
            await Task.Delay(delay);
            if (mine != _wanted) return; // bookmarks changed again: wait until the edits are over
            if (_running) { _again = true; return; }
            _running = true;
            try
            {
                do
                {
                    _again = false;
                    await RunAsync();
                } while (_again);
            }
            finally { _running = false; }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static async Task RunAsync()
    {
        if (Session.Files is not { } files) return;
        var urls = Session.Bookmarks.AllLinks().Select(n => n.Url!).ToList();
        var misses = ReadMisses(files);
        var known = misses.Count;
        foreach (var old in misses.Where(m => DateTime.UtcNow - m.Value > RetryAfter).Select(m => m.Key).ToList()) misses.Remove(old);

        var sites = await Task.Run(() => FindMissing(files, urls, misses));
        var failed = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Task.Run(() => Parallel.ForEachAsync(sites, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (site, _) =>
        {
            if (Session.Files != files) return; // the profile was closed
            if (!await IsPublicAsync(site.Root)) return;
            var icon = await IconFetch.FetchBestAsync(site.Root.ToString(), goodEnough: EnoughPx);
            if (icon == null) { failed.Add(site.Host); return; }
            UiThread.Post(() =>
            {
                // While we were looking, the site could have been opened: its own icon takes precedence.
                if (Session.Files == files && TabIcons.ReadBytes(files, site.Root.ToString()) == null)
                    TabIcons.Save(files, site.Root.ToString(), icon.Png);
            });
        }));

        if (Session.Files != files || (failed.IsEmpty && misses.Count == known)) return;
        foreach (var host in failed) misses[host] = DateTime.UtcNow;
        files.WriteText(MissesFile, JsonSerializer.Serialize(misses));
    }

    /// <summary>Bookmark sites that have neither a site icon nor an icon of the page itself.</summary>
    private static List<(string Host, Uri Root)> FindMissing(ProfileFiles files, List<string> urls, Dictionary<string, DateTime> misses)
    {
        var result = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || UrlUtil.IsLocalNetwork(u)) continue;
            var host = UrlUtil.HostOf(url);
            if (host.Length == 0 || result.ContainsKey(host) || misses.ContainsKey(host)) continue;
            if (BookmarkIcons.CurrentBytes(files, url, false) != null) continue;
            result[host] = new Uri($"{u.Scheme}://{u.Authority}/"); // without user name and password, if they were in the address
        }
        return result.Select(r => (r.Key, r.Value)).ToList();
    }

    /// <summary>The site name leads to the internet, not the local network (work sites behind a VPN). Not found in DNS: leave it alone.</summary>
    private static async Task<bool> IsPublicAsync(Uri root)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(root.DnsSafeHost);
            return addresses.Length > 0 && !addresses.Any(UrlUtil.IsLocalAddress);
        }
        catch { return false; }
    }

    private static Dictionary<string, DateTime> ReadMisses(ProfileFiles files)
    {
        try
        {
            if (files.ReadText(MissesFile) is { Length: > 0 } text)
                return new(JsonSerializer.Deserialize<Dictionary<string, DateTime>>(text) ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) { Journal.Log(ex); }
        return new(StringComparer.OrdinalIgnoreCase);
    }
}
