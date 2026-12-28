using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace MyBrowser.Next;

/// <summary>
/// Ссылки на приложения компьютера: videoplayer://…, tg://…, mailto:… Вкладку для них не открываем: разрешено — приложение
/// просто запускается, нет — вопрос поверх открытой страницы («Всегда открывать» запоминает пару «сайт — вид ссылки»,
/// <see cref="UiSettings.AppLinks"/>). Запускаем сами: движок показал бы своё системное окно, а window.open с такой ссылкой
/// оставил бы пустую вкладку.
/// </summary>
public static class AppLinks
{
    private static readonly Regex SchemeOf = new(@"^\s*([a-z][a-z0-9+.\-]+):", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>Адреса, которые открывает сам браузер.</summary>
    private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase)
    {
        "http", "https", "ws", "wss", "file", "about", "data", "blob", "filesystem", "javascript", "view-source", "chrome", "chrome-extension",
        "chrome-untrusted", "chrome-search", "devtools", "edge", "extension", "mybrowser", "browser",
    };

    /// <summary>Виды ссылок, которые не запускаются никогда: они открывают файлы или системные средства с чужими параметрами (большинство — из списка Chromium).</summary>
    private static readonly HashSet<string> Denied = new(StringComparer.OrdinalIgnoreCase)
    {
        "afp", "disk", "disks", "hcp", "ie.http", "mk", "ms-help", "ms-its", "its", "nntp", "res", "shell", "vbscript", "vnd.ms.radio",
        "ms-msdt", "ms-officecmd", "ms-cxh", "ms-cxh-full", "search", "search-ms", "ldap",
    };

    private static string Scheme(string url) => SchemeOf.Match(url) is { Success: true } m ? m.Groups[1].Value.ToLowerInvariant() : "";

    /// <summary>Ссылка на приложение, а не адрес страницы.</summary>
    public static bool Is(string? url) => url != null && Scheme(url) is { Length: > 0 } s && !Own.Contains(s);

    /// <summary>Набранное в строке адреса — ссылка на установленное приложение («слово: текст» и «сайт:порт» — нет).</summary>
    public static bool IsTyped(string text) => text.Contains("://") && !text.Trim().Contains(' ') && Is(text) && AppName(Scheme(text)) != null;

    /// <summary>Страница пытается запустить приложение переходом по ссылке: своё окно движка не показывается. <paramref name="open"/> — (ссылка, страница, щелчок).</summary>
    public static void Attach(CoreWebView2 cw, Action<string, string, bool> open) =>
        cw.LaunchingExternalUriScheme += (_, e) =>
        {
            e.Cancel = true;
            var (url, from, byUser) = (e.Uri, e.InitiatingOrigin ?? "", e.IsUserInitiated);
            UiThread.Post(() => open(url, from, byUser));
        };

    /// <summary>Страница, которая открывает новое окно (встроенный кадр — он сам, а не страница вокруг).</summary>
    public static string OpenerOf(CoreWebView2 cw, CoreWebView2NewWindowRequestedEventArgs e)
    {
        try { if (e.OriginalSourceFrameInfo?.Source is { Length: > 0 } frame) return frame; }
        catch { /* кадр уже закрыт */ }
        return cw.Source ?? "";
    }

    private static bool _asking;
    private static DateTime _lastOwn;
    /// <summary>
    /// Когда отказались: полминуты без щелчка сайт не переспрашивает. Не дольше: для ссылки во встроенном кадре и в пустом окне
    /// движок говорит «без щелчка», даже когда он был.
    /// </summary>
    private static readonly Dictionary<string, DateTime> Refused = new();

    /// <summary>Запускает приложение или спрашивает. Только в потоке интерфейса.</summary>
    /// <param name="from">Адрес страницы, которая просит; null — человек сам открыл закладку или набрал ссылку.</param>
    /// <param name="byUser">Был щелчок. Без него страница может запускать не чаще раза в 3 секунды.</param>
    /// <param name="remember">Предлагать «Всегда открывать»: ответ хранится с адресом сайта, поэтому инкогнито его не предлагает.</param>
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

    /// <summary>Чья ссылка: ключ разрешения, название для вопроса и можно ли запомнить (по незащищённому http сайт мог подменить кто угодно).</summary>
    private static (string Key, string Name, bool Keep) Site(string? from)
    {
        if (from == null) return ("", "", true);
        if (from == "chrome-extension://") return ("?", L.T("app_links.source_extension"), false);
        if (!Uri.TryCreate(from, UriKind.Absolute, out var u) || u.Host.Length == 0) return ("?", L.T("app_links.source_page"), false);
        if (u.Scheme == "chrome-extension") return (u.Host, L.T("app_links.source_extension"), true);
        var host = UrlUtil.HostOf(from);
        return (host, L.T("app_links.source_site", ("host", host)), u.Scheme == "https" || u.IsLoopback);
    }

    /// <summary>Разрешение для показа в настройках: «youtube.com» и «videoplayer:».</summary>
    public static (string Site, string Scheme) Describe(string key)
    {
        var i = key.LastIndexOf('|');
        var site = i > 0 ? key[..i] : L.T("app_links.source_address_bar");
        if (site.Length == 32 && !site.Contains('.')) site = L.T("app_links.source_extension_named", ("name", (ExtensionLibrary.Entries.FirstOrDefault(e => e.Id == site)?.Name ?? site)));
        return (site, key[(i + 1)..] + ":");
    }

    /// <summary>Ссылка уходит в командную строку приложения: кавычки и пробелы — только кодом (Chromium делает так же).</summary>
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

    /// <summary>Название приложения, которое открывает такие ссылки; null — такого нет.</summary>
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
