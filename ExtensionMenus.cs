using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// chrome.contextMenus items of extensions (shim.js sends them through a service page, see ExtensionRuntime):
/// in the extension icon menu (contexts "action") and in the page context menu, as in Chrome.
/// </summary>
public static class ExtensionMenus
{
    private static readonly string[] ActionContexts = ["action", "browser_action", "page_action", "all"];

    private static IEnumerable<string> Contexts(JsonObject item) =>
        item["contexts"] is JsonArray a ? a.Select(x => x?.ToString() ?? "") : item["contexts"]?.ToString() is { } one ? [one] : ["page"];

    private static bool Visible(JsonObject item) => item["visible"]?.GetValueKind() != JsonValueKind.False;
    private static bool Enabled(JsonObject item) => item["enabled"]?.GetValueKind() != JsonValueKind.False;

    private static List<JsonObject> Children(JsonArray all, JsonObject? parent) =>
        all.OfType<JsonObject>()
            .Where(x => parent == null ? x["parentId"] == null : x["parentId"]?.ToString() == parent["id"]?.ToString())
            .ToList();

    // ───────────────────────────── icon menu ─────────────────────────────

    /// <summary>
    /// Extension items for its icon menu (contexts "action"); nested ones are submenus, as in Chrome.
    /// <paramref name="tabWindow"/> and <paramref name="pageUrl"/> are the open tab.
    /// </summary>
    public static List<Look.MenuItem> ActionItems(ExtensionRuntime? rt, string ext, int? tabWindow, string? pageUrl)
    {
        if (rt == null || !rt.IsEnabled(ext)) return new List<Look.MenuItem>();
        var all = rt.Action(ext).Menus;
        bool Match(JsonObject x) => Visible(x) && Contexts(x).Any(c => ActionContexts.Contains(c)) && UrlAllowed(x["documentUrlPatterns"], pageUrl);
        List<Look.MenuItem> Fill(JsonObject? parent, int limit)
        {
            var result = new List<Look.MenuItem>();
            var count = 0;
            foreach (var item in Children(all, parent).Where(Match))
            {
                if (count++ >= limit) break;
                if (item["type"]?.ToString() == "separator") { result.Add(Look.MenuItem.Separator); continue; }
                var title = item["title"]?.ToString() ?? "";
                var kids = Fill(item, int.MaxValue);
                if (kids.Count > 0)
                {
                    result.Add(new Look.MenuItem(title, false, () => { }) { Sub = kids, Enabled = Enabled(item) });
                    continue;
                }
                var clicked = item;
                var isChecked = item["type"]?.ToString() is "checkbox" or "radio" && item["checked"]?.GetValueKind() == JsonValueKind.True;
                result.Add(new Look.MenuItem(title, isChecked, () => rt.MenuClicked(ext, clicked, tabWindow, new JsonObject
                {
                    ["editable"] = false, ["pageUrl"] = pageUrl ?? "",
                })) { Enabled = Enabled(item) });
            }
            return result;
        }
        return Fill(null, 6); // as in Chrome: no more than 6 top-level items in the icon menu
    }

    // ───────────────────────────── page menu ─────────────────────────────

    /// <summary>
    /// Menu target property. The engine throws InvalidOperationException if there is no value, even when Has…Uri = true
    /// (a picture without an address and the like): then null, not a crash of the whole menu.
    /// </summary>
    internal static string? Safe(Func<string?> get)
    {
        try { var v = get(); return string.IsNullOrEmpty(v) ? null : v; }
        catch { return null; }
    }

    /// <summary>Items of all enabled extensions for the page context menu (before "Inspect", if present).</summary>
    public static void AddPageItems(ExtensionRuntime? rt, CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, int? tabWindow)
    {
        if (rt == null) return;
        var t = e.ContextMenuTarget;
        var kinds = new HashSet<string> { "all" };
        if (t.HasLinkUri) kinds.Add("link");
        if (t.HasSelection) kinds.Add("selection");
        if (t.IsEditable) kinds.Add("editable");
        switch (t.Kind)
        {
            case CoreWebView2ContextMenuTargetKind.Image: kinds.Add("image"); break;
            case CoreWebView2ContextMenuTargetKind.Video: kinds.Add("video"); break;
            case CoreWebView2ContextMenuTargetKind.Audio: kinds.Add("audio"); break;
        }
        if (!t.IsRequestedForMainFrame) kinds.Add("frame");
        if (kinds.Count == 1 || (kinds.Count == 2 && kinds.Contains("frame"))) kinds.Add("page");
        var pageUrl = Safe(() => t.PageUri) ?? "";
        var frameUrl = t.IsRequestedForMainFrame ? null : Safe(() => t.FrameUri);
        var linkUrl = t.HasLinkUri ? Safe(() => t.LinkUri) : null;
        var srcUrl = t.HasSourceUri ? Safe(() => t.SourceUri) : null;
        var targetUrl = linkUrl ?? srcUrl;
        var selection = t.HasSelection ? Regex.Replace(Safe(() => t.SelectionText) ?? "", @"\s+", " ").Trim() : "";

        bool Match(JsonObject x) =>
            Visible(x) && Contexts(x).Any(kinds.Contains)
            && UrlAllowed(x["documentUrlPatterns"], frameUrl ?? pageUrl)
            && (x["targetUrlPatterns"] == null || (targetUrl != null && UrlAllowed(x["targetUrlPatterns"], targetUrl)));

        var blocks = new List<CoreWebView2ContextMenuItem>();
        foreach (var e2 in ExtensionLibrary.Entries)
        {
            if (!rt.IsEnabled(e2.Id)) continue;
            var ext = e2.Id;
            var all = rt.Action(ext).Menus;
            if (all.Count == 0) continue;
            var info = new JsonObject
            {
                ["editable"] = t.IsEditable, ["pageUrl"] = pageUrl,
            };
            if (frameUrl != null) info["frameUrl"] = frameUrl;
            if (linkUrl != null) info["linkUrl"] = linkUrl;
            if (srcUrl != null) info["srcUrl"] = srcUrl;
            if (selection.Length > 0) info["selectionText"] = selection;
            if (kinds.Contains("image")) info["mediaType"] = "image";
            else if (kinds.Contains("video")) info["mediaType"] = "video";
            else if (kinds.Contains("audio")) info["mediaType"] = "audio";

            List<CoreWebView2ContextMenuItem> Build(JsonObject? parent, bool icons = false)
            {
                var list = new List<CoreWebView2ContextMenuItem>();
                foreach (var item in Children(all, parent).Where(Match))
                {
                    var type = item["type"]?.ToString();
                    if (type == "separator")
                    {
                        list.Add(PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
                        continue;
                    }
                    var title = (item["title"]?.ToString() ?? "").Replace("%s", selection.Length > 32 ? selection[..32] + "…" : selection).Replace("&", "&&");
                    var kids = Build(item);
                    var kind = kids.Count > 0 ? CoreWebView2ContextMenuItemKind.Submenu
                        : type == "checkbox" ? CoreWebView2ContextMenuItemKind.CheckBox
                        : type == "radio" ? CoreWebView2ContextMenuItemKind.Radio
                        : CoreWebView2ContextMenuItemKind.Command;
                    var m = PageMenu.Item(cw, title, kind, icons ? Icon : null);
                    m.IsEnabled = Enabled(item);
                    if (kind is CoreWebView2ContextMenuItemKind.CheckBox or CoreWebView2ContextMenuItemKind.Radio)
                        m.IsChecked = item["checked"]?.GetValueKind() == JsonValueKind.True;
                    foreach (var k in kids) m.Children.Add(k);
                    if (kids.Count == 0)
                    {
                        var clicked = item;
                        var clickInfo = (JsonObject)info.DeepClone();
                        m.CustomItemSelected += (_, _) => UiThread.Post(() =>
                            rt.MenuClicked(ext, clicked, tabWindow, clickInfo));
                    }
                    list.Add(m);
                }
                return list;
            }

            FrameworkElement Icon() => PageMenu.ExtensionIcon(e2);

            // The extension icon is on its single item or on the submenu with its name; inside a submenu there are no icons, as in Chrome.
            var single = Children(all, null).Count(Match) == 1;
            var top = Build(null, icons: single);
            if (top.Count == 0) continue;
            if (top.Count == 1) { blocks.Add(top[0]); continue; }
            // Several items of one extension: a submenu with its name, as in Chrome.
            var group = PageMenu.Item(cw, ExtensionsHub.DisplayName(e2).Replace("&", "&&"), CoreWebView2ContextMenuItemKind.Submenu, Icon);
            foreach (var x in top) group.Children.Add(x);
            blocks.Add(group);
        }
        if (blocks.Count == 0) return;

        var items = e.MenuItems;
        var at = items.Count;
        for (var i = 0; i < items.Count; i++)
            if (items[i].Name == "inspectElement") { at = i; break; }
        // A separator before extension items (if there is something before them and it is not a separator).
        if (at > 0 && items[at - 1].Kind != CoreWebView2ContextMenuItemKind.Separator)
            items.Insert(at++, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
        foreach (var b in blocks) items.Insert(at++, b);
        if (at < items.Count && items[at].Kind != CoreWebView2ContextMenuItemKind.Separator)
            items.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
    }

    // ───────────────────────────── address patterns ─────────────────────────────

    /// <summary>documentUrlPatterns / targetUrlPatterns: without patterns any address fits.</summary>
    private static bool UrlAllowed(JsonNode? patterns, string? url)
    {
        if (patterns is not JsonArray list) return true;
        if (string.IsNullOrEmpty(url)) return false;
        return list.Any(p => p?.ToString() is { } s && MatchPattern(s, url));
    }

    private static readonly Dictionary<string, Regex?> PatternCache = new();

    /// <summary>Chrome extension address pattern: &lt;all_urls&gt; or scheme://host/path with asterisks.</summary>
    public static bool MatchPattern(string pattern, string url)
    {
        if (!PatternCache.TryGetValue(pattern, out var re))
        {
            re = null;
            if (pattern == "<all_urls>") re = new Regex(@"^(https?|file|ftp|wss?)://", RegexOptions.IgnoreCase);
            else if (Regex.Match(pattern, @"^(\*|[a-z][a-z0-9+.-]*)://([^/]*)(/.*)?$", RegexOptions.IgnoreCase) is { Success: true } m)
            {
                var scheme = m.Groups[1].Value == "*" ? "(https?|wss?)" : Regex.Escape(m.Groups[1].Value);
                var host = m.Groups[2].Value;
                var hostRe = host == "*" ? "[^/]*"
                    : host.StartsWith("*.") ? @"([^/]*\.)?" + Regex.Escape(host[2..])
                    : Regex.Escape(host);
                var path = m.Groups[3].Success ? m.Groups[3].Value : "/*";
                var pathRe = string.Join(".*", path.Split('*').Select(Regex.Escape));
                re = new Regex("^" + scheme + "://" + hostRe + "(:\\d+)?" + pathRe + "$", RegexOptions.IgnoreCase);
            }
            PatternCache[pattern] = re;
        }
        return re?.IsMatch(url) == true;
    }
}
