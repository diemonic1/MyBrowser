using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace MyBrowser.Next;

/// <summary>
/// Links to computer applications: videoplayer://…, tg://…, mailto:… No tab is opened for them: if allowed, the application
/// just starts, otherwise a question appears over the open page ("Always open" remembers the "site, link kind" pair,
/// <see cref="UiSettings.AppLinks"/>). We launch them ourselves: the engine would show its own system window, and window.open with such a link
/// would leave an empty tab.
/// </summary>
public static class AppLinks
{
    private static readonly Regex SchemeOf = new(@"^\s*([a-z][a-z0-9+.\-]+):", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Addresses the browser opens itself.</summary>
    private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "ws", "wss", "file", "about", "data", "blob", "filesystem", "javascript", "view-source", "chrome", "chrome-extension",
        "chrome-untrusted", "chrome-search", "devtools", "edge", "extension", "mybrowser", "browser",
    };

    /// <summary>Link kinds that are never launched: they open files or system tools with foreign parameters (mostly from Chromium's list).</summary>
    private static readonly HashSet<string> Denied = new(StringComparer.OrdinalIgnoreCase)
    {
        "afp", "disk", "disks", "hcp", "ie.http", "mk", "ms-help", "ms-its", "its", "nntp", "res", "shell", "vbscript", "vnd.ms.radio",
        "ms-msdt", "ms-officecmd", "ms-cxh", "ms-cxh-full", "search", "search-ms", "ldap",
    };

    private static string Scheme(string url) => SchemeOf.Match(url) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : "";

    /// <summary>A link to an application, not a page address.</summary>
    public static bool Is(string? url) => url != null && Scheme(url) is { Length: > 0 } s && !Own.Contains(s);

    /// <summary>Text typed in the address bar is a link to an installed application ("word: text" and "site:port" are not).</summary>
    public static bool IsTyped(string text) => text.Contains("://") && !text.Trim().Contains(' ') && Is(text) && AppName(Scheme(text)) != null;

    /// <summary>A page tries to start an application by navigating a link: the engine's own window is not shown. <paramref name="open"/> is (link, page, click).</summary>
    public static void Attach(CoreWebView2 cw, Action<string, string, bool> open) =>
        cw.LaunchingExternalUriScheme += (_, e) =>
        {
            e.Cancel = true;
            var (url, from, byUser) = (e.Uri, e.InitiatingOrigin ?? "", e.IsUserInitiated);
            UiThread.Post(() => open(url, from, byUser));
        };

    /// <summary>A page that opens a new window (an embedded frame counts itself, not the page around it).</summary>
    public static string OpenerOf(CoreWebView2 cw, CoreWebView2NewWindowRequestedEventArgs e)
    {
        try { if (e.OriginalSourceFrameInfo?.Source is { Length: > 0 } frame) return frame; }
        catch { /* the frame is already closed */ }
        return cw.Source ?? "";
    }

    private static bool _asking;
    private static DateTime _lastOwn;
    /// <summary>
    /// After a refusal: for half a minute a site without a click is not asked again. No longer: for a link in an embedded frame or an empty window
    /// the engine says "no click" even when there was one.
    /// </summary>
    private static readonly Dictionary<string, DateTime> Refused = new();

    /// <summary>Launches the application or asks. UI thread only.</summary>
    /// <param name="from">Address of the requesting page; null if the person opened a bookmark or typed the link.</param>
    /// <param name="byUser">There was a click. Without it a page may launch at most once every 3 seconds.</param>
    /// <param name="remember">Offer "Always open": the answer is stored with the site address, so incognito does not offer it.</param>
    public static async Task OpenAsync(string url, string? from, bool byUser, DialogHost? dialogs, Action? reveal = null, bool remember = true)
    {
        try
        {
            url = Escape(url.Trim());
            var scheme = Scheme(url);
            if (Denied.Contains(scheme) || !Is(url)) return;
            if (!byUser)
            {
                if (DateTime.UtcNow - _lastOwn < TimeSpan.FromSeconds(3)) return;
                _lastOwn = DateTime.UtcNow;
            }
            var app = AppName(scheme);
            var (site, name, keep) = Site(from);
            var key = site + "|" + scheme;
            if (app != null && keep && Session.Ui.AppLinks.Contains(key)) { Network.OpenExternally(url); return; }
            if (_asking || dialogs == null || !byUser && (app == null || Refused.TryGetValue(key, out var at) && DateTime.UtcNow - at < TimeSpan.FromSeconds(30))) return;
            _asking = true;
            try
            {
                reveal?.Invoke();
                if (app == null)
                {
                    await dialogs.ForPage().Info(L.T("app_links.no_app_title"), L.T("app_links.no_app_text", ("scheme", scheme)));
                    return;
                }
                var text = (from == null ? L.T("app_links.opens_with_text", ("scheme", scheme)) : L.T("app_links.asks_text", ("site", name), ("scheme", scheme)))
                    + "\n\n" + (url.Length > 200 ? url[..200] + "…" : url);
                var answer = await dialogs.ForPage().Choose(L.T("app_links.open_title", ("app", app)), text, keep && remember ? [L.T("common.open"), L.T("app_links.always_open_button")] : [L.T("common.open")]);
                if (answer < 0) { Refused[key] = DateTime.UtcNow; return; }
                if (answer == 1)
                {
                    Session.Ui.AppLinks.Add(key);
                    Session.SaveSoon();
                    MainWindow.RefreshSettingsPages();
                }
                Network.OpenExternally(url);
            }
            finally { _asking = false; }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Whose link it is: permission key, name for the question and whether it can be remembered (over insecure http anyone could have spoofed the site).</summary>
    private static (string Key, string Name, bool Keep) Site(string? from)
    {
        if (from == null) return ("", "", true);
        if (from == "chrome-extension://") return ("?", L.T("app_links.source_extension"), false);
        if (!Uri.TryCreate(from, UriKind.Absolute, out var u) || u.Host.Length == 0) return ("?", L.T("app_links.source_page"), false);
        if (u.Scheme == "chrome-extension") return (u.Host, L.T("app_links.source_extension"), true);
        var host = UrlUtil.HostOf(from);
        return (host, L.T("app_links.source_site", ("host", host)), u.Scheme == "https" || u.IsLoopback);
    }

    /// <summary>A permission as shown in settings: "youtube.com" and "videoplayer:".</summary>
    public static (string Site, string Scheme) Describe(string key)
    {
        var i = key.LastIndexOf('|');
        var site = i > 0 ? key[..i] : L.T("app_links.source_address_bar");
        if (site.Length == 32 && !site.Contains('.')) site = L.T("app_links.source_extension_named", ("name", (ExtensionLibrary.Entries.FirstOrDefault(e => e.Id == site)?.Name ?? site)));
        return (site, key[(i + 1)..] + ":");
    }

    /// <summary>The link goes into the application's command line: quotes and spaces only as escapes (Chromium does the same).</summary>
    private static string Escape(string url)
    {
        var sb = new StringBuilder(url.Length);
        Span<byte> bytes = stackalloc byte[4];
        foreach (var rune in url.EnumerateRunes())
        {
            if (rune.IsAscii && rune.Value > 32 && rune.Value != 127 && !"\"<>\\^`{|}".Contains((char)rune.Value)) { sb.Append((char)rune.Value); continue; }
            var n = rune.EncodeToUtf8(bytes);
            foreach (var b in bytes[..n]) sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }

    /// <summary>Name of the application that opens such links; null if there is none.</summary>
    private static string? AppName(string scheme)
    {
        try
        {
            using var key = Registry.ClassesRoot.OpenSubKey(scheme);
            if (key?.GetValue("URL Protocol") == null) return null;
            uint length = 512;
            var name = new StringBuilder((int)length);
            return AssocQueryStringW(0x1000 /* ASSOCF_IS_PROTOCOL */, 4 /* ASSOCSTR_FRIENDLYAPPNAME */, scheme, null, name, ref length) == 0 && name.Length > 0
                ? name.ToString() : scheme;
        }
        catch { return null; }
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(uint flags, int what, string assoc, string? extra, StringBuilder result, ref uint length);
}
