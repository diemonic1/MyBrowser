using System.IO;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>
/// Пакет расширения: чтение манифеста (с переводом __MSG_…__), разбор CRX из Chrome Web Store и подготовка копии,
/// которую загружает браузерный движок (см. «Расширение» в словаре Models.cs).
///
/// Копия — это файлы расширения плюс папка mybrowser-shim (shim.js, bridge.html, bridge.js): shim.js подключается
/// первой в service worker и на всех страницах расширения и даёт то, чего у WebView2 нет (значок, попап, вкладки
/// окна, загрузки, уведомления). В манифест вписывается ключ, поэтому id копии совпадает с id в Web Store.
/// </summary>
public static class ExtensionPackage
{
    public const string ShimDir = "mybrowser-shim";
    public const string BridgeOrigin = "https://mybrowser-bridge.internal";
    private const string SwWrapper = "mybrowser-sw.js";
    private const string ShimTag = "<script src=\"/" + ShimDir + "/shim.js\"></script>";

    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // ───────────────────────────── id и CRX ─────────────────────────────

    /// <summary>Id расширения по открытому ключу (как в Chrome): первые 16 байт SHA-256, цифры 0–f → буквы a–p.</summary>
    public static string IdFromKey(byte[] publicKey)
    {
        var hash = SHA256.HashData(publicKey);
        var sb = new StringBuilder(32);
        for (var i = 0; i < 16; i++) { sb.Append((char)('a' + (hash[i] >> 4))); sb.Append((char)('a' + (hash[i] & 15))); }
        return sb.ToString();
    }

    public static bool IsValidId(string? id) => id is { Length: 32 } && id.All(c => c is >= 'a' and <= 'p');

    /// <summary>Новый ключ для распакованного расширения без своего: id не зависит от папки и не меняется.</summary>
    public static string NewKey()
    {
        using var rsa = RSA.Create(2048);
        return Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
    }

    /// <summary>Разбирает CRX (версии 2 и 3): открытый ключ расширения и zip с файлами.</summary>
    public static (byte[] PublicKey, byte[] Zip) ParseCrx(byte[] crx)
    {
        if (crx.Length < 16 || Encoding.ASCII.GetString(crx, 0, 4) != "Cr24") throw new InvalidDataException(L.T("extensions.package.not_crx"));
        var version = BitConverter.ToUInt32(crx, 4);
        if (version == 2)
        {
            var keyLen = (int)BitConverter.ToUInt32(crx, 8);
            var sigLen = (int)BitConverter.ToUInt32(crx, 12);
            var key = crx.AsSpan(16, keyLen).ToArray();
            return (key, crx.AsSpan(16 + keyLen + sigLen).ToArray());
        }
        if (version != 3) throw new InvalidDataException(L.T("extensions.package.unknown_crx_version", ("version", version)));
        var headerLen = (int)BitConverter.ToUInt32(crx, 8);
        var header = crx.AsSpan(12, headerLen).ToArray();
        var zip = crx.AsSpan(12 + headerLen).ToArray();

        // CrxFileHeader (protobuf): 2 — sha256_with_rsa { 1: public_key, 2: signature }, 10000 — signed_header_data { 1: crx_id }.
        var keys = new List<byte[]>();
        byte[]? crxId = null;
        foreach (var (field, data) in Proto(header))
        {
            if (field == 2) foreach (var (f, d) in Proto(data)) if (f == 1) keys.Add(d);
            if (field == 10000) foreach (var (f, d) in Proto(data)) if (f == 1) crxId = d;
        }
        if (keys.Count == 0) throw new InvalidDataException(L.T("extensions.package.no_key"));
        var match = crxId == null ? keys[0] : keys.FirstOrDefault(k => SHA256.HashData(k).AsSpan(0, 16).SequenceEqual(crxId)) ?? keys[0];
        return (match, zip);
    }

    /// <summary>Поля protobuf с данными (wire type 2); остальные пропускаются.</summary>
    private static IEnumerable<(int Field, byte[] Data)> Proto(byte[] buf)
    {
        var i = 0;
        ulong Varint()
        {
            ulong v = 0; var shift = 0;
            while (i < buf.Length) { var b = buf[i++]; v |= (ulong)(b & 0x7F) << shift; if (b < 0x80) break; shift += 7; }
            return v;
        }
        while (i < buf.Length)
        {
            var tag = Varint();
            var field = (int)(tag >> 3);
            switch ((int)(tag & 7))
            {
                case 0: Varint(); break;
                case 1: i += 8; break;
                case 5: i += 4; break;
                case 2:
                    var len = (int)Varint();
                    if (len < 0 || i + len > buf.Length) yield break;
                    yield return (field, buf.AsSpan(i, len).ToArray());
                    i += len;
                    break;
                default: yield break;
            }
        }
    }

    /// <summary>Распаковывает zip расширения в папку (только внутрь неё).</summary>
    public static void ExtractZip(byte[] zip, string target)
    {
        Directory.CreateDirectory(target);
        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        // Иногда всё лежит в одной папке внутри архива — тогда берём её содержимое.
        var prefix = "";
        if (!archive.Entries.Any(e => e.FullName.Equals("manifest.json", StringComparison.OrdinalIgnoreCase)))
        {
            var m = archive.Entries.FirstOrDefault(e => e.FullName.EndsWith("/manifest.json", StringComparison.OrdinalIgnoreCase)
                                                     && e.FullName.Count(c => c == '/') == 1);
            if (m != null) prefix = m.FullName[..(m.FullName.Length - "manifest.json".Length)];
        }
        foreach (var e in archive.Entries)
        {
            if (!e.FullName.StartsWith(prefix, StringComparison.Ordinal)) continue;
            var rel = e.FullName[prefix.Length..];
            if (rel.Length == 0) continue;
            var path = Path.GetFullPath(Path.Combine(target, rel));
            if (!path.StartsWith(root, StringComparison.OrdinalIgnoreCase)) continue;
            if (rel.EndsWith('/')) { Directory.CreateDirectory(path); continue; }
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            e.ExtractToFile(path, overwrite: true);
        }
    }

    // ───────────────────────────── манифест ─────────────────────────────

    public static JsonObject ReadManifestJson(string folder)
    {
        var path = Path.Combine(folder, "manifest.json");
        if (!File.Exists(path)) throw new FileNotFoundException(L.T("extensions.package.no_manifest"), path);
        var text = File.ReadAllText(path);
        return JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject
            ?? throw new InvalidDataException(L.T("extensions.package.bad_manifest"));
    }

    /// <summary>Сведения из манифеста для списка и значка, с переводом на русский (или язык по умолчанию).</summary>
    public static ManifestInfo ReadInfo(string folder)
    {
        var m = ReadManifestJson(folder);
        var messages = LoadMessages(folder, Str(m, "default_locale"));
        string L(string? s) => Localize(s, messages);

        var action = (m["action"] ?? m["browser_action"]) as JsonObject;
        var info = new ManifestInfo
        {
            ManifestVersion = m["manifest_version"]?.GetValue<int>() ?? 3,
            Name = L(Str(m, "name")).Trim(),
            ShortName = L(Str(m, "short_name")).Trim(),
            Description = L(Str(m, "description")).Trim(),
            Version = Str(m, "version") ?? "0",
            Key = Str(m, "key"),
            HasAction = action != null,
            ActionPopup = action != null ? Str(action, "default_popup") : null,
            ActionTitle = action != null ? L(Str(action, "default_title")) : "",
            Homepage = Str(m, "homepage_url"),
            UpdateUrl = Str(m, "update_url"),
            SidePanelPath = (m["side_panel"] as JsonObject) is { } sp ? Str(sp, "default_path") : null,
            ForbidsIncognito = Str(m, "incognito") == "not_allowed",
            Permissions = (m["permissions"] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() ?? new(),
        };
        if (string.IsNullOrEmpty(info.Name)) info.Name = Path.GetFileName(folder);

        if (m["options_ui"] is JsonObject ou && Str(ou, "page") is { } page)
        {
            info.OptionsPage = page;
            info.OptionsInTab = ou["open_in_tab"]?.GetValue<bool>() == true;
        }
        else if (Str(m, "options_page") is { } op)
        {
            info.OptionsPage = op;
            info.OptionsInTab = true;
        }

        void Icons(JsonNode? node, Dictionary<int, string> into)
        {
            if (node is JsonValue v && v.TryGetValue<string>(out var single)) into[32] = single;
            else if (node is JsonObject o)
                foreach (var (k, val) in o)
                    if (int.TryParse(k, out var size) && val?.ToString() is { Length: > 0 } p) into[size] = p;
        }
        Icons(m["icons"], info.Icons);
        if (action != null) Icons(action["default_icon"], info.ActionIcons);
        return info;
    }

    private static string? Str(JsonObject o, string key) =>
        o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    private static Dictionary<string, string> LoadMessages(string folder, string? defaultLocale)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var locales = Path.Combine(folder, "_locales");
        if (!Directory.Exists(locales)) return result;
        // Сначала язык по умолчанию, поверх него — русский (как у Chrome с русским интерфейсом).
        foreach (var lang in new[] { "en", defaultLocale, "ru" }.Where(l => !string.IsNullOrEmpty(l)).Distinct())
        {
            var file = Path.Combine(locales, lang!, "messages.json");
            if (!File.Exists(file)) continue;
            try
            {
                if (JsonNode.Parse(File.ReadAllText(file), documentOptions: ReadOptions) is not JsonObject o) continue;
                foreach (var (k, v) in o)
                    if (v is JsonObject entry && Str(entry, "message") is { } msg) result[k] = msg;
            }
            catch { /* битый перевод — пропускаем */ }
        }
        return result;
    }

    private static string Localize(string? s, Dictionary<string, string> messages)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return Regex.Replace(s, "__MSG_(\\w+)__", m => messages.TryGetValue(m.Groups[1].Value, out var t) ? t : "");
    }

    // ───────────────────────────── подготовка копии ─────────────────────────────

    /// <summary>
    /// Копирует расширение из <paramref name="source"/> в <paramref name="target"/> и подключает мост MyBrowser.
    /// <paramref name="keyBase64"/> — ключ для id (если в манифесте своего нет).
    /// </summary>
    public static void Prepare(string source, string target, string? keyBase64)
    {
        if (Directory.Exists(target)) Directory.Delete(target, true);
        CopyTree(source, target, root: true);

        var m = ReadManifestJson(target);
        if (!m.ContainsKey("key") && !string.IsNullOrEmpty(keyBase64)) m["key"] = keyBase64;
        m.Remove("update_url"); // обновления ставит MyBrowser
        GrantOptional(m);
        DropBackground(m);
        var mv = m["manifest_version"]?.GetValue<int>() ?? 3;

        // Service worker: обёртка рядом с ним (чтобы относительные importScripts работали как раньше) подключает shim первым.
        if (mv >= 3)
        {
            var bg = m["background"] as JsonObject;
            var sw = bg != null ? Str(bg, "service_worker") : null;
            if (!string.IsNullOrWhiteSpace(sw))
            {
                var rel = sw.Replace('\\', '/').TrimStart('.', '/');
                var dir = rel.Contains('/') ? rel[..rel.LastIndexOf('/')] : "";
                var name = rel[(rel.LastIndexOf('/') + 1)..];
                var isModule = Str(bg!, "type") == "module";
                var wrapper = isModule
                    ? $"import '/{ShimDir}/shim.js';\nimport './{name}';\n"
                    : $"importScripts('/{ShimDir}/shim.js', './{name}');\n";
                var wrapperRel = (dir.Length > 0 ? dir + "/" : "") + SwWrapper;
                File.WriteAllText(Path.Combine(target, wrapperRel.Replace('/', Path.DirectorySeparatorChar)), wrapper);
                bg!["service_worker"] = wrapperRel;
            }
            else
            {
                // Без своего service worker — пустой с shim: через него работают значок и события.
                bg ??= new JsonObject();
                bg["service_worker"] = ShimDir + "/sw.js";
                bg.Remove("type");
                m["background"] = bg;
            }
        }
        else if (m["background"] is JsonObject bg2 && bg2["scripts"] is JsonArray scripts)
        {
            scripts.Insert(0, ShimDir + "/shim.js");
        }

        // Служебная страница доступна только скрытой странице MyBrowser.
        var war = m["web_accessible_resources"] as JsonArray ?? new JsonArray();
        if (mv >= 3)
            war.Add(new JsonObject
            {
                ["resources"] = new JsonArray(ShimDir + "/bridge.html"),
                ["matches"] = new JsonArray(BridgeOrigin + "/*"),
            });
        else war.Add(ShimDir + "/bridge.html");
        m["web_accessible_resources"] = war;
        HookMedia(m, target);

        File.WriteAllText(Path.Combine(target, "manifest.json"), m.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));

        // Страницы расширения: shim первым скриптом.
        foreach (var html in Directory.EnumerateFiles(target, "*.htm*", SearchOption.AllDirectories))
        {
            if (html.Contains(Path.DirectorySeparatorChar + ShimDir + Path.DirectorySeparatorChar)) continue;
            InjectShim(html);
        }

        var shim = Path.Combine(target, ShimDir);
        Directory.CreateDirectory(shim);
        foreach (var file in ShimFiles)
            File.WriteAllText(Path.Combine(shim, file), Asset(file));
        File.WriteAllText(Path.Combine(shim, "sw.js"), "importScripts('/" + ShimDir + "/shim.js');\n");
    }

    /// <summary>Файлы моста, которые лежат в каждой копии расширения.</summary>
    public static readonly string[] ShimFiles = ["shim.js", "bridge.html", "bridge.js", "media.js"];

    /// <summary>
    /// Расширение вешает свои действия на медиаклавиши (navigator.mediaSession) из скрипта на странице — перед этим скриптом
    /// подключается media.js: без него медиапанель браузера таких обработчиков не видит. true — манифест изменился.
    /// </summary>
    public static bool HookMedia(JsonObject m, string folder)
    {
        const string hook = ShimDir + "/media.js";
        var changed = false;
        foreach (var entry in (m["content_scripts"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
        {
            if (Str(entry, "world") == "MAIN" || entry["js"] is not JsonArray js) continue;
            var files = js.Select(x => x?.ToString() ?? "").ToList();
            if (files.Contains(hook)) continue;
            if (!files.Select(f => Path.Combine(folder, f.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)))
                    .Any(f => File.Exists(f) && File.ReadAllText(f).Contains("mediaSession", StringComparison.Ordinal))) continue;
            js.Insert(0, hook);
            changed = true;
        }
        return changed;
    }

    /// <summary>
    /// Необязательные разрешения — сразу обычными: окна запроса разрешения у расширений в WebView2 нет (запрос молча
    /// отклоняется, а попап расширения закрывается). true — манифест изменился.
    /// </summary>
    public static bool GrantOptional(JsonObject m)
    {
        var changed = false;
        void Move(string from, string to)
        {
            if (m[from] is not JsonArray optional) return;
            var target = m[to] as JsonArray ?? new JsonArray();
            var have = target.Select(x => x?.ToString()).ToHashSet();
            foreach (var p in optional)
                if (p?.ToString() is { } s && have.Add(s)) target.Add(s);
            m[to] = target;
            m.Remove(from);
            changed = true;
        }
        var mv = m["manifest_version"]?.GetValue<int>() ?? 3;
        Move("optional_permissions", "permissions");
        // В MV2 адреса — среди обычных разрешений.
        Move("optional_host_permissions", mv >= 3 ? "host_permissions" : "permissions");
        return changed;
    }

    /// <summary>
    /// Разрешение «background» убирается: с ним движок не завершается после закрытия браузера, а Windows сообщает, что расширение будет работать
    /// в фоне и запускаться вместе с системой. Своих API за ним нет — расширение работает как прежде. true — манифест изменился.
    /// </summary>
    public static bool DropBackground(JsonObject m)
    {
        var changed = false;
        foreach (var list in new[] { m["permissions"], m["optional_permissions"] }.OfType<JsonArray>())
            for (var i = list.Count - 1; i >= 0; i--)
                if (list[i] is JsonValue v && v.TryGetValue<string>(out var name) && name == "background") { list.RemoveAt(i); changed = true; }
        return changed;
    }

    private static void CopyTree(string from, string to, bool root)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from))
        {
            var name = Path.GetFileName(file);
            if (root && name.StartsWith('_')) continue;
            File.Copy(file, Path.Combine(to, name), true);
        }
        foreach (var dir in Directory.EnumerateDirectories(from))
        {
            var name = Path.GetFileName(dir);
            // «_metadata» и прочее с «_» Chrome не загружает у распакованных; .git и наша папка не нужны.
            if (root && name.StartsWith('_') && !name.Equals("_locales", StringComparison.OrdinalIgnoreCase)) continue;
            if (name is ".git" or ShimDir) continue;
            CopyTree(dir, Path.Combine(to, name), false);
        }
    }

    private static readonly Regex HeadTag = new("<head(\\s[^>]*)?>", RegexOptions.IgnoreCase);
    private static readonly Regex HtmlTag = new("<html(\\s[^>]*)?>", RegexOptions.IgnoreCase);
    private static readonly Regex Doctype = new("<!doctype[^>]*>", RegexOptions.IgnoreCase);

    /// <summary>Вставляет shim первым скриптом страницы. Latin1 — чтобы байты любой кодировки остались как были.</summary>
    private static void InjectShim(string path)
    {
        var text = File.ReadAllText(path, Encoding.Latin1);
        if (text.Contains(ShimTag)) return;
        Match m;
        if ((m = HeadTag.Match(text)).Success || (m = HtmlTag.Match(text)).Success || (m = Doctype.Match(text)).Success)
            text = text.Insert(m.Index + m.Length, ShimTag);
        else
        {
            var bom = text.StartsWith("ï»¿") ? 3 : 0;
            text = text.Insert(bom, ShimTag);
        }
        File.WriteAllText(path, text, Encoding.Latin1);
    }

    /// <summary>Файлы моста (shim.js, bridge.html, bridge.js, host.html) — внутри программы.</summary>
    public static string Asset(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ext-bridge/" + name)
            ?? throw new FileNotFoundException("Нет встроенного файла " + name);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>Отпечаток папки (время, размер и число файлов): изменились ли файлы распакованного расширения.
    /// Папки .git и node_modules не обходятся: в них тысячи файлов, а на расширение они не влияют.</summary>
    public static string Stamp(string folder)
    {
        long ticks = 0, size = 0; var count = 0;
        var stack = new Stack<DirectoryInfo>();
        stack.Push(new DirectoryInfo(folder));
        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            foreach (var f in dir.EnumerateFiles())
            {
                ticks = Math.Max(ticks, f.LastWriteTimeUtc.Ticks);
                size += f.Length;
                count++;
            }
            foreach (var d in dir.EnumerateDirectories())
                if (!IsSkippedDir(d.Name)) stack.Push(d);
        }
        return $"{ticks:x}-{size:x}-{count:x}";
    }

    /// <summary>Служебные папки разработки, правки в которых не меняют расширение.</summary>
    public static bool IsSkippedDir(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase);

    /// <summary>Путь лежит внутри .git или node_modules (целым сегментом пути, а не «.github» или «.gitignore»).</summary>
    public static bool InSkippedDir(string path)
    {
        var sep = Path.DirectorySeparatorChar;
        var p = path + sep;
        return p.Contains(sep + ".git" + sep, StringComparison.OrdinalIgnoreCase)
            || p.Contains(sep + "node_modules" + sep, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Что показывать о расширении: имя, описание, значки, попап, настройки, боковая панель.</summary>
public sealed class ManifestInfo
{
    public int ManifestVersion { get; set; } = 3;
    public string Name { get; set; } = "";
    public string ShortName { get; set; } = "";
    public string Description { get; set; } = "";
    public string Version { get; set; } = "";
    public string? Key { get; set; }
    public bool HasAction { get; set; }
    public string? ActionPopup { get; set; }
    public string ActionTitle { get; set; } = "";
    public string? OptionsPage { get; set; }
    public bool OptionsInTab { get; set; }
    public string? SidePanelPath { get; set; }
    public string? Homepage { get; set; }
    public string? UpdateUrl { get; set; }
    /// <summary>Автор расширения запретил ему инкогнито (manifest: "incognito": "not_allowed").</summary>
    public bool ForbidsIncognito { get; set; }
    public List<string> Permissions { get; set; } = new();
    public Dictionary<int, string> Icons { get; } = new();
    public Dictionary<int, string> ActionIcons { get; } = new();

    /// <summary>Путь к значку внутри расширения: ближайший к нужному размеру (не меньше, если есть).</summary>
    public string? IconPath(int size, bool action = false)
    {
        var src = action && ActionIcons.Count > 0 ? ActionIcons : Icons.Count > 0 ? Icons : ActionIcons;
        if (src.Count == 0) return null;
        var best = src.Keys.Where(k => k >= size).DefaultIfEmpty(src.Keys.Max()).Min();
        return src[best];
    }
}
