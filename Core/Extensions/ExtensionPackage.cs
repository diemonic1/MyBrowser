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
/// Extension package: reading the manifest (with __MSG_…__ translation), parsing CRX from the Chrome Web Store and preparing the copy
/// that the browser engine loads (see "Extension" in the glossary of Models.cs).
///
/// The copy is the extension files plus the mybrowser-shim folder (shim.js, bridge.html, bridge.js): shim.js is loaded
/// first in the service worker and on all extension pages and provides what WebView2 lacks (toolbar icon, popup, window
/// tabs, downloads, notifications). A key is written into the manifest, so the id of the copy matches the id in the Web Store.
/// </summary>
public static class ExtensionPackage
{
    public const string ShimDir = "mybrowser-shim";
    public const string BridgeOrigin = "https://mybrowser-bridge.internal";
    private const string SwWrapper = "mybrowser-sw.js";
    private const string ShimTag = "<script src=\"/" + ShimDir + "/shim.js\"></script>";

    private static readonly JsonDocumentOptions ReadOptions = new() { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };

    // ───────────────────────────── id and CRX ─────────────────────────────

    /// <summary>Extension id from the public key (as in Chrome): the first 16 bytes of SHA-256, digits 0–f → letters a–p.</summary>
    public static string IdFromKey(byte[] publicKey)
    {
        var hash = SHA256.HashData(publicKey);
        var sb = new StringBuilder(32);
        for (var i = 0; i < 16; i++) { sb.Append((char)('a' + (hash[i] >> 4))); sb.Append((char)('a' + (hash[i] & 15))); }
        return sb.ToString();
    }

    public static bool IsValidId(string? id) => id is { Length: 32 } && id.All(c => c is >= 'a' and <= 'p');

    /// <summary>A new key for an unpacked extension without its own: the id does not depend on the folder and does not change.</summary>
    public static string NewKey()
    {
        using var rsa = RSA.Create(2048);
        return Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo());
    }

    /// <summary>Parses CRX (versions 2 and 3): the extension's public key and the zip with files.</summary>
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

    /// <summary>protobuf fields with data (wire type 2); the rest are skipped.</summary>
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

    /// <summary>Unpacks an extension zip into a folder (only inside it).</summary>
    public static void ExtractZip(byte[] zip, string target)
    {
        Directory.CreateDirectory(target);
        var root = Path.GetFullPath(target) + Path.DirectorySeparatorChar;
        using var archive = new ZipArchive(new MemoryStream(zip), ZipArchiveMode.Read);
        // Sometimes everything is in one folder inside the archive, then we take its content.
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

    // ───────────────────────────── manifest ─────────────────────────────

    public static JsonObject ReadManifestJson(string folder)
    {
        var path = Path.Combine(folder, "manifest.json");
        if (!File.Exists(path)) throw new FileNotFoundException(L.T("extensions.package.no_manifest"), path);
        var text = File.ReadAllText(path);
        return JsonNode.Parse(text, documentOptions: ReadOptions) as JsonObject
            ?? throw new InvalidDataException(L.T("extensions.package.bad_manifest"));
    }

    /// <summary>Data from the manifest for the list and the icon, translated to Russian (or the default language).</summary>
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
        // First the default language, Russian on top of it (as Chrome with a Russian UI does).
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
            catch { /* broken translation, skip */ }
        }
        return result;
    }

    private static string Localize(string? s, Dictionary<string, string> messages)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return Regex.Replace(s, "__MSG_(\\w+)__", m => messages.TryGetValue(m.Groups[1].Value, out var t) ? t : "");
    }

    // ───────────────────────────── preparing the copy ─────────────────────────────

    /// <summary>
    /// Copies an extension from <paramref name="source"/> to <paramref name="target"/> and attaches the MyBrowser bridge.
    /// <paramref name="keyBase64"/>: the key for the id (if the manifest has none of its own).
    /// </summary>
    public static void Prepare(string source, string target, string? keyBase64)
    {
        if (Directory.Exists(target)) Directory.Delete(target, true);
        CopyTree(source, target, root: true);

        var m = ReadManifestJson(target);
        if (!m.ContainsKey("key") && !string.IsNullOrEmpty(keyBase64)) m["key"] = keyBase64;
        m.Remove("update_url"); // MyBrowser installs updates
        GrantOptional(m);
        DropBackground(m);
        var mv = m["manifest_version"]?.GetValue<int>() ?? 3;

        // Service worker: a wrapper next to it (so that relative importScripts work as before) loads the shim first.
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
                // Without its own service worker: an empty one with the shim, the icon and events work through it.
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

        // The service page is available only to MyBrowser's hidden page.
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

        // Extension pages: shim as the first script.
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

    /// <summary>Bridge files that live in every copy of an extension.</summary>
    public static readonly string[] ShimFiles = ["shim.js", "bridge.html", "bridge.js", "media.js"];

    /// <summary>
    /// The extension attaches its actions to media keys (navigator.mediaSession) from a script on the page: media.js is loaded
    /// before that script, because without it the browser's media bar does not see such handlers. true: the manifest changed.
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
    /// Optional permissions become ordinary ones at once: WebView2 has no permission request windows for extensions (the request is silently
    /// denied, and the extension popup closes). true: the manifest changed.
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
        // In MV2 the addresses are among the ordinary permissions.
        Move("optional_host_permissions", mv >= 3 ? "host_permissions" : "permissions");
        return changed;
    }

    /// <summary>
    /// The "background" permission is removed: with it the engine does not exit after the browser is closed, and Windows announces that the extension will run
    /// in the background and start with the system. There are no APIs of its own behind it, the extension works as before. true: the manifest changed.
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
            // Chrome does not load "_metadata" and other "_" entries for unpacked ones; .git and our folder are not needed.
            if (root && name.StartsWith('_') && !name.Equals("_locales", StringComparison.OrdinalIgnoreCase)) continue;
            if (name is ".git" or ShimDir) continue;
            CopyTree(dir, Path.Combine(to, name), false);
        }
    }

    private static readonly Regex HeadTag = new("<head(\\s[^>]*)?>", RegexOptions.IgnoreCase);
    private static readonly Regex HtmlTag = new("<html(\\s[^>]*)?>", RegexOptions.IgnoreCase);
    private static readonly Regex Doctype = new("<!doctype[^>]*>", RegexOptions.IgnoreCase);

    /// <summary>Inserts the shim as the first script of a page. Latin1, so that bytes of any encoding stay as they were.</summary>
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

    /// <summary>Bridge files (shim.js, bridge.html, bridge.js, host.html) are inside the program.</summary>
    public static string Asset(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("ext-bridge/" + name)
            ?? throw new FileNotFoundException("Embedded file is missing: " + name);
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }

    /// <summary>Folder fingerprint (time, size and number of files): whether the files of an unpacked extension changed.
    /// The .git and node_modules folders are not walked: they hold thousands of files and do not affect the extension.</summary>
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

    /// <summary>Development service folders, changes in which do not change the extension.</summary>
    public static bool IsSkippedDir(string name) =>
        name.Equals(".git", StringComparison.OrdinalIgnoreCase) || name.Equals("node_modules", StringComparison.OrdinalIgnoreCase);

    /// <summary>The path lies inside .git or node_modules (as a whole path segment, not ".github" or ".gitignore").</summary>
    public static bool InSkippedDir(string path)
    {
        var sep = Path.DirectorySeparatorChar;
        var p = path + sep;
        return p.Contains(sep + ".git" + sep, StringComparison.OrdinalIgnoreCase)
            || p.Contains(sep + "node_modules" + sep, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>What to show about an extension: name, description, icons, popup, options, sidebar.</summary>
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
    /// <summary>The extension author forbade incognito for it (manifest: "incognito": "not_allowed").</summary>
    public bool ForbidsIncognito { get; set; }
    public List<string> Permissions { get; set; } = new();
    public Dictionary<int, string> Icons { get; } = new();
    public Dictionary<int, string> ActionIcons { get; } = new();

    /// <summary>Path to the icon inside the extension: the closest to the wanted size (not smaller, if there is one).</summary>
    public string? IconPath(int size, bool action = false)
    {
        var src = action && ActionIcons.Count > 0 ? ActionIcons : Icons.Count > 0 ? Icons : ActionIcons;
        if (src.Count == 0) return null;
        var best = src.Keys.Where(k => k >= size).DefaultIfEmpty(src.Keys.Max()).Min();
        return src[best];
    }
}
