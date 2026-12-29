using System.IO;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>A site cookie (wrapper over the engine cookie, to delete exactly it).</summary>
public sealed class SiteCookie
{
    public required CoreWebView2Cookie Raw { get; init; }
    public string Name => Raw.Name;
    public string Value => Raw.Value;
    public string Domain => Raw.Domain;
    public string Path => Raw.Path;
    public DateTime? Expires => Raw.IsSession ? null : DateTimeOffset.FromUnixTimeSeconds((long)Raw.Expires).UtcDateTime;
    public long Size => Name.Length + Value.Length;
}

/// <summary>Storage of one origin (https://vk.com): how much is used and by what (IndexedDB, cache, service worker…).</summary>
public sealed class SiteStorage
{
    public required string Origin { get; init; }
    public long Usage { get; set; }
    public List<(string Type, long Usage)> Parts { get; set; } = new();
    /// <summary>There are localStorage entries (the engine does not count their size).</summary>
    public bool LocalStorage { get; set; }
}

/// <summary>A site (vk.com together with m.vk.com, api.vk.com…): its cookies and storages.</summary>
public sealed class SiteData
{
    public required string Site { get; init; }
    public List<SiteCookie> Cookies { get; } = new();
    public List<SiteStorage> Storages { get; } = new();
    public long Size => Cookies.Sum(c => c.Size) + Storages.Sum(s => s.Usage);
}

/// <summary>
/// Site data of a browser engine profile. Cookies come from the engine (CookieManager); the list of origins with storage
/// from the profile folder (IndexedDB, localStorage, service workers, quota records), sizes and deletion via DevTools Protocol
/// (Storage.getUsageAndQuota / Storage.clearDataForOrigin). Sites are not requested over the network.
/// </summary>
public static class SiteDataService
{
    public static readonly Dictionary<string, string> TypeNames = new()
    {
        ["indexeddb"] = "IndexedDB",
        ["cache_storage"] = L.T("site_storage.cache_storage"),
        ["service_workers"] = "Service Worker",
        ["file_systems"] = L.T("site_storage.file_systems"),
        ["websql"] = "WebSQL",
        ["shader_cache"] = L.T("site_storage.shader_cache"),
        ["local_storage"] = L.T("site_storage.local_storage"),
        ["shared_storage"] = L.T("site_storage.shared_storage"),
        ["storage_buckets"] = L.T("site_storage.storage_buckets"),
        ["interest_groups"] = L.T("site_storage.interest_groups"),
        ["other"] = L.T("site_storage.other"),
    };

    public static string TypeName(string type) => TypeNames.TryGetValue(type, out var n) ? n : type;

    /// <summary>Site for grouping: the last two parts of the name (three for co.uk, com.ru…); IP and localhost as is.</summary>
    public static string SiteOf(string host)
    {
        host = host.Trim().TrimStart('.').ToLowerInvariant();
        if (host.StartsWith('[') || IPAddress.TryParse(host, out _) || !host.Contains('.')) return host;
        return MainWindow.SiteKey("https://" + host + "/") ?? host;
    }

    private static readonly Regex OriginInText = new(@"(https?)://([a-z0-9][a-z0-9\-\.]*[a-z0-9](?::\d{1,5})?)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex IndexedDbDir = new(@"^(https?)_(.+)_(\d+)\.indexeddb\.(leveldb|blob)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static async Task<List<SiteData>> LoadAsync(CoreWebView2 cw)
    {
        var sites = new Dictionary<string, SiteData>(StringComparer.OrdinalIgnoreCase);
        SiteData SiteFor(string host)
        {
            var key = SiteOf(host);
            if (!sites.TryGetValue(key, out var s)) sites[key] = s = new SiteData { Site = key };
            return s;
        }

        // Cookies: all cookies of the profile.
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in await cw.CookieManager.GetCookiesAsync(""))
        {
            var host = c.Domain.TrimStart('.');
            if (host.Length == 0) continue;
            SiteFor(host).Cookies.Add(new SiteCookie { Raw = c });
            candidates.Add((c.IsSecure ? "https://" : "http://") + host);
        }

        // Origins with storage come from the profile folder (engine files are read without getting in its way).
        var localStorage = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var profileDir = cw.Profile.ProfilePath;
        await Task.Run(() => ScanProfile(profileDir, candidates, localStorage));

        // Sizes come from the engine; empty origins without localStorage are skipped.
        var tasks = candidates.Select(async origin =>
        {
            var storage = new SiteStorage { Origin = origin, LocalStorage = localStorage.Contains(origin) };
            await RefreshUsageAsync(cw, storage);
            return storage;
        }).ToList();
        foreach (var storage in await Task.WhenAll(tasks))
        {
            if (storage.Usage <= 0 && !storage.LocalStorage) continue;
            if (!Uri.TryCreate(storage.Origin, UriKind.Absolute, out var u)) continue;
            SiteFor(u.Host).Storages.Add(storage);
        }

        foreach (var s in sites.Values)
        {
            s.Cookies.Sort((a, b) => string.Compare(a.Domain + a.Name, b.Domain + b.Name, StringComparison.OrdinalIgnoreCase));
            s.Storages.Sort((a, b) => b.Usage.CompareTo(a.Usage));
        }
        return sites.Values.ToList();
    }

    private static void ScanProfile(string dir, HashSet<string> origins, HashSet<string> localStorage)
    {
        try
        {
            var idb = Path.Combine(dir, "IndexedDB");
            if (Directory.Exists(idb))
                foreach (var d in Directory.EnumerateFileSystemEntries(idb))
                    if (IndexedDbDir.Match(System.IO.Path.GetFileName(d)) is { Success: true } m)
                    {
                        var port = m.Groups[3].Value == "0" ? "" : ":" + m.Groups[3].Value;
                        origins.Add($"{m.Groups[1].Value}://{m.Groups[2].Value}{port}".ToLowerInvariant());
                    }

            var ls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            ScrapeOrigins(Path.Combine(dir, "Local Storage", "leveldb"), ls);
            localStorage.UnionWith(ls);
            origins.UnionWith(ls);
            ScrapeOrigins(Path.Combine(dir, "Service Worker", "Database"), origins);
            ScrapeOrigins(Path.Combine(dir, "WebStorage"), origins, topOnly: true);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>
    /// Looks for origin addresses right in the engine database files (keys like "_https://vk.com", "META:https://vk.com").
    /// Files are read in 1 MB chunks with overlap (an address at a chunk boundary is neither lost nor cut), not whole.
    /// </summary>
    private static void ScrapeOrigins(string dir, HashSet<string> into, bool topOnly = false)
    {
        const int Chunk = 1 << 20;
        const int Overlap = 512; // longer than any origin address (a site name is up to 253 characters)
        const long MaxBytes = 64L * 1024 * 1024;
        if (!Directory.Exists(dir)) return;
        var buffer = new byte[Chunk];
        foreach (var file in Directory.EnumerateFiles(dir, "*", topOnly ? SearchOption.TopDirectoryOnly : SearchOption.AllDirectories))
        {
            try
            {
                using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var filled = 0;
                long scanned = 0;
                while (true)
                {
                    int n;
                    while (filled < buffer.Length && (n = fs.Read(buffer, filled, buffer.Length - filled)) > 0) filled += n;
                    var last = filled < buffer.Length;
                    // In the middle of a file, addresses starting in the chunk tail are parsed with the next chunk (the tail is carried over).
                    var limit = last ? filled : filled - Overlap;
                    var text = Encoding.Latin1.GetString(buffer, 0, filled);
                    foreach (Match m in OriginInText.Matches(text))
                    {
                        if (m.Index >= limit) break;
                        var host = m.Groups[2].Value.ToLowerInvariant();
                        var bare = host.Split(':')[0];
                        if (!bare.Contains('.') && bare != "localhost") continue;
                        if (bare.EndsWith('.') || bare.Contains("..")) continue;
                        into.Add(m.Groups[1].Value.ToLowerInvariant() + "://" + host);
                    }
                    scanned += limit;
                    if (last || scanned >= MaxBytes) break;
                    Buffer.BlockCopy(buffer, limit, buffer, 0, filled - limit);
                    filled -= limit;
                }
            }
            catch { /* the file is busy or gone: skip */ }
        }
    }

    /// <summary>How much an origin takes and by what (by the engine quota records).</summary>
    public static async Task RefreshUsageAsync(CoreWebView2 cw, SiteStorage storage)
    {
        try
        {
            var json = await cw.CallDevToolsProtocolMethodAsync("Storage.getUsageAndQuota",
                JsonSerializer.Serialize(new { origin = storage.Origin }));
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            storage.Usage = (long)root.GetProperty("usage").GetDouble();
            storage.Parts = root.TryGetProperty("usageBreakdown", out var parts)
                ? parts.EnumerateArray()
                    .Select(p => (p.GetProperty("storageType").GetString() ?? "other", (long)p.GetProperty("usage").GetDouble()))
                    .Where(p => p.Item2 > 0)
                    .OrderByDescending(p => p.Item2)
                    .ToList()
                : new();
        }
        catch
        {
            storage.Usage = 0;
            storage.Parts = new();
        }
    }

    /// <summary>Deletes origin data: everything (types = "all") or one kind ("indexeddb", "local_storage"…).</summary>
    public static Task ClearOriginAsync(CoreWebView2 cw, string origin, string types) =>
        cw.CallDevToolsProtocolMethodAsync("Storage.clearDataForOrigin", JsonSerializer.Serialize(new { origin, storageTypes = types })).AsTask();

    public static void DeleteCookie(CoreWebView2 cw, SiteCookie cookie) => cw.CookieManager.DeleteCookie(cookie.Raw);

    /// <summary>Deletes everything about a site: cookies, storages of all its origins (http and https, with and without www).</summary>
    public static async Task DeleteSiteAsync(CoreWebView2 cw, SiteData site)
    {
        foreach (var c in site.Cookies) DeleteCookie(cw, c);
        var origins = new HashSet<string>(site.Storages.Select(s => s.Origin), StringComparer.OrdinalIgnoreCase);
        foreach (var host in site.Cookies.Select(c => c.Domain.TrimStart('.')).Append(site.Site).Append("www." + site.Site))
        {
            origins.Add("https://" + host);
            origins.Add("http://" + host);
        }
        foreach (var origin in origins)
        {
            try { await ClearOriginAsync(cw, origin, "all"); }
            catch { /* the origin is already empty */ }
        }
        site.Cookies.Clear();
        site.Storages.Clear();
    }

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => L.T("units.bytes", ("size", bytes)),
        < 1024 * 1024 => L.T("units.kilobytes", ("size", $"{bytes / 1024.0:0.#}")),
        < 1024L * 1024 * 1024 => L.T("units.megabytes", ("size", $"{bytes / 1024.0 / 1024:0.#}")),
        _ => L.T("units.gigabytes", ("size", $"{bytes / 1024.0 / 1024 / 1024:0.##}")),
    };
}
