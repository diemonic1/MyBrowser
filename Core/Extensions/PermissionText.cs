using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Что расширение сможет делать — простыми словами, для вопроса перед установкой из Chrome Web Store.
/// Необязательные права считаются наравне с обычными: в копии расширения они выдаются сразу (см. ExtensionPackage).
/// </summary>
public static class PermissionText
{
    private static readonly Dictionary<string, string> Known = new()
    {
        ["tabs"] = "Видеть адреса открытых вкладок", ["webNavigation"] = "Видеть адреса открытых вкладок",
        ["history"] = "Читать и изменять историю посещений", ["topSites"] = "Видеть часто посещаемые сайты",
        ["bookmarks"] = "Читать и изменять закладки", ["downloads"] = "Управлять загрузками",
        ["cookies"] = "Читать и изменять cookie сайтов", ["clipboardRead"] = "Читать буфер обмена",
        ["clipboardWrite"] = "Изменять буфер обмена", ["notifications"] = "Показывать уведомления",
        ["geolocation"] = "Определять местоположение", ["management"] = "Управлять другими расширениями",
        ["proxy"] = "Менять настройки прокси", ["privacy"] = "Менять настройки конфиденциальности",
        ["nativeMessaging"] = "Обмениваться данными с программами на компьютере", ["debugger"] = "Полностью управлять страницами (отладчик)",
        ["desktopCapture"] = "Записывать экран", ["tabCapture"] = "Записывать содержимое вкладок",
        ["declarativeNetRequest"] = "Блокировать содержимое страниц", ["identity"] = "Узнавать ваш аккаунт",
    };

    /// <summary>Строки для вопроса; пусто — особых прав не просит.</summary>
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
        if (m == null) return ["Не удалось прочитать список прав"];

        static IEnumerable<string> Texts(JsonNode? n) => (n as JsonArray)?.OfType<JsonValue>().Select(x => x.ToString()) ?? [];
        var all = new[] { "permissions", "optional_permissions", "host_permissions", "optional_host_permissions" }.SelectMany(k => Texts(m[k]))
            .Concat((m["content_scripts"] as JsonArray)?.OfType<JsonObject>().SelectMany(s => Texts(s["matches"])) ?? []).Distinct().ToList();

        var result = new List<string>();
        var hosts = all.Where(p => p == "<all_urls>" || p.Contains("://")).Select(HostOf).Distinct().ToList();
        if (hosts.Contains("*")) result.Add("Читать и изменять данные на всех сайтах");
        else if (hosts.Count > 0)
            result.Add("Читать и изменять данные на сайтах: " + string.Join(", ", hosts.Take(5)) + (hosts.Count > 5 ? " и ещё " + (hosts.Count - 5) : ""));
        result.AddRange(all.Where(Known.ContainsKey).Select(p => Known[p]).Distinct());
        return result;
    }

    /// <summary>Сайт из шаблона адреса: «*://*.example.com/*» → «example.com», любой сайт → «*».</summary>
    private static string HostOf(string pattern)
    {
        if (pattern == "<all_urls>") return "*";
        var host = pattern[(pattern.IndexOf("://", StringComparison.Ordinal) + 3)..].Split('/')[0];
        return host.StartsWith("*.") ? host[2..] : host.Length == 0 ? "файлы на компьютере" : host;
    }
}
