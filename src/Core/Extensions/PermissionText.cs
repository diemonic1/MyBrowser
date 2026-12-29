using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// What the extension will be able to do, in plain words, for the question before installing from the Chrome Web Store.
/// Optional permissions count the same as ordinary ones: in the extension copy they are granted at once (see ExtensionPackage).
/// </summary>
public static class PermissionText
{
    private static readonly Dictionary<string, string> Known = new()
    {
        ["tabs"] = L.T("extensions.permissions.tabs"), ["webNavigation"] = L.T("extensions.permissions.tabs"),
        ["history"] = L.T("extensions.permissions.history"), ["topSites"] = L.T("extensions.permissions.top_sites"),
        ["bookmarks"] = L.T("extensions.permissions.bookmarks"), ["downloads"] = L.T("extensions.permissions.downloads"),
        ["cookies"] = L.T("extensions.permissions.cookies"), ["clipboardRead"] = L.T("extensions.permissions.clipboard_read"),
        ["clipboardWrite"] = L.T("extensions.permissions.clipboard_write"), ["notifications"] = L.T("extensions.permissions.notifications"),
        ["geolocation"] = L.T("extensions.permissions.geolocation"), ["management"] = L.T("extensions.permissions.management"),
        ["proxy"] = L.T("extensions.permissions.proxy"), ["privacy"] = L.T("extensions.permissions.privacy"),
        ["nativeMessaging"] = L.T("extensions.permissions.native_messaging"), ["debugger"] = L.T("extensions.permissions.debugger"),
        ["desktopCapture"] = L.T("extensions.permissions.desktop_capture"), ["tabCapture"] = L.T("extensions.permissions.tab_capture"),
        ["declarativeNetRequest"] = L.T("extensions.permissions.block_content"), ["identity"] = L.T("extensions.permissions.identity"),
    };

    /// <summary>Lines for the question; empty: asks for no special permissions.</summary>
    public static List<string> Describe(string manifestJson)
    {
        JsonObject? m;
        try
        {
            m = JsonNode.Parse(manifestJson, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true,
            }) as JsonObject;
        }
        catch (JsonException) { m = null; }
        if (m == null) return [L.T("extensions.permissions.unreadable")];

        static IEnumerable<string> Texts(JsonNode? n) => (n as JsonArray)?.OfType<JsonValue>().Select(x => x.ToString()) ?? [];
        var all = new[] { "permissions", "optional_permissions", "host_permissions", "optional_host_permissions" }.SelectMany(k => Texts(m[k]))
            .Concat((m["content_scripts"] as JsonArray)?.OfType<JsonObject>().SelectMany(s => Texts(s["matches"])) ?? []).Distinct().ToList();

        var result = new List<string>();
        var hosts = all.Where(p => p == "<all_urls>" || p.Contains("://")).Select(HostOf).Distinct().ToList();
        if (hosts.Contains("*")) result.Add(L.T("extensions.permissions.all_sites"));
        else if (hosts.Count > 0)
            result.Add(hosts.Count > 5
                ? L.T("extensions.permissions.sites_more", ("sites", string.Join(", ", hosts.Take(5))), ("count", hosts.Count - 5))
                : L.T("extensions.permissions.sites", ("sites", string.Join(", ", hosts))));
        result.AddRange(all.Where(Known.ContainsKey).Select(p => Known[p]).Distinct());
        return result;
    }

    /// <summary>Site from an address pattern: "*://*.example.com/*" → "example.com", any site → "*".</summary>
    private static string HostOf(string pattern)
    {
        if (pattern == "<all_urls>") return "*";
        var host = pattern[(pattern.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/')[0];
        return host.StartsWith("*.") ? host[2..] : host.Length == 0 ? L.T("extensions.permissions.local_files") : host;
    }
}
