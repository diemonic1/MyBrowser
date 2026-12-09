using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Экспорт и импорт ВСЕХ данных пользователя одним zip-файлом: настройки, приложения, иконки, история уведомлений
/// (папка Store.Dir) и профиль браузера — входы в аккаунты, cookie, данные сайтов (папка Store.WebDataDir).
///
/// Всё, что программа хранит о пользователе, должно лежать в одной из этих двух папок — тогда оно само попадёт
/// в экспорт. Кэши браузера не сохраняются: они большие и восстанавливаются сами.
///
/// Профиль браузера нельзя копировать, пока браузер работает (файлы заняты, часть данных ещё в памяти),
/// поэтому экспорт и импорт делает отдельный запуск программы (<c>--export</c> / <c>--import</c>) после того,
/// как прежний штатно закрылся. Cookie в профиле зашифрованы ключом, привязанным к учётной записи Windows;
/// чтобы входы работали на другом компьютере, ключ кладётся в архив в открытом виде и при импорте
/// снова шифруется для нового пользователя. Поэтому архив надо беречь как пароль.
/// </summary>
public static class DataTransfer
{
    private const string RoamingPrefix = "roaming/";
    private const string LocalPrefix = "local/";
    private const string ManifestName = "manifest.json";
    private const int Format = 1;

    /// <summary>Папки и файлы браузера, которые не нужны в архиве: кэши, отчёты о сбоях, служебные блокировки.</summary>
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "GraphiteDawnCache", "DawnCache",
        "DawnGraphiteCache", "DawnWebGPUCache", "GPUPersistentCache", "Crashpad", "component_crx_cache",
        "extensions_crx_cache", "Local Traces", "Safe Browsing", "optimization_guide_model_store",
    };

    private static readonly HashSet<string> SkipFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "lockfile", "BrowserMetrics-spare.pma",
    };

    private sealed class Manifest
    {
        public int Format { get; set; }
        public string App { get; set; } = "MyBrowser";
        public DateTime ExportedUtc { get; set; }
        /// <summary>Ключ шифрования cookie (base64), уже расшифрованный из DPAPI.</summary>
        public string? CookieKey { get; set; }
    }

    /// <summary>Ждёт, пока браузерный движок прежнего запуска отпустит профиль (до <paramref name="timeout"/>).</summary>
    public static bool WaitForBrowserExit(TimeSpan timeout)
    {
        var lockFile = Path.Combine(Store.WebDataDir, "WebView2", "EBWebView", "lockfile");
        var until = DateTime.UtcNow + timeout;
        while (true)
        {
            try
            {
                if (!File.Exists(lockFile)) return true;
                using (new FileStream(lockFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return true;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            if (DateTime.UtcNow > until) return false;
            Thread.Sleep(300);
        }
    }

    public static void Export(string zipPath)
    {
        var tmp = zipPath + ".part";
        if (File.Exists(tmp)) File.Delete(tmp);
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            AddFolder(zip, Store.Dir, RoamingPrefix, browser: false);
            AddFolder(zip, Store.WebDataDir, LocalPrefix, browser: true);
            var manifest = new Manifest { Format = Format, ExportedUtc = DateTime.UtcNow, CookieKey = ReadCookieKey() };
            var entry = zip.CreateEntry(ManifestName);
            using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            w.Write(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        }
        if (File.Exists(zipPath)) File.Delete(zipPath);
        File.Move(tmp, zipPath);
    }

    /// <summary>
    /// Заменяет все данные содержимым архива. Прежние данные не удаляются, а переносятся в папки
    /// «…before-import-дата» рядом; если импорт сорвался — возвращаются на место. Возвращает путь к копии прежних данных.
    /// </summary>
    public static string Import(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var manifestEntry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException("Это не архив данных MyBrowser.");
        Manifest manifest;
        using (var r = new StreamReader(manifestEntry.Open()))
            manifest = JsonSerializer.Deserialize<Manifest>(r.ReadToEnd()) ?? throw new InvalidDataException("Архив повреждён.");
        if (manifest.Format > Format) throw new InvalidDataException("Архив сделан более новой версией MyBrowser.");

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var roamingBackup = Store.Dir + ".before-import-" + stamp;
        var localBackup = Store.WebDataDir + ".before-import-" + stamp;
        var movedRoaming = MoveAside(Store.Dir, roamingBackup);
        var movedLocal = MoveAside(Store.WebDataDir, localBackup);
        try
        {
            Directory.CreateDirectory(Store.Dir);
            Directory.CreateDirectory(Store.WebDataDir);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.EndsWith('/')) continue;
                string? target = null;
                if (entry.FullName.StartsWith(RoamingPrefix)) target = SafeCombine(Store.Dir, entry.FullName[RoamingPrefix.Length..]);
                else if (entry.FullName.StartsWith(LocalPrefix)) target = SafeCombine(Store.WebDataDir, entry.FullName[LocalPrefix.Length..]);
                if (target == null) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, overwrite: true);
            }
            if (manifest.CookieKey is { Length: > 0 } key) WriteCookieKey(Convert.FromBase64String(key));
        }
        catch
        {
            // Возвращаем всё как было.
            TryDelete(Store.Dir);
            TryDelete(Store.WebDataDir);
            if (movedRoaming) Directory.Move(roamingBackup, Store.Dir);
            if (movedLocal) Directory.Move(localBackup, Store.WebDataDir);
            throw;
        }
        return movedRoaming ? roamingBackup : localBackup;
    }

    // ───────────────────────────── внутреннее ─────────────────────────────

    private static void AddFolder(ZipArchive zip, string root, string prefix, bool browser)
    {
        if (!Directory.Exists(root)) return;
        var rootFull = Path.GetFullPath(root);
        var pending = new Stack<string>();
        pending.Push(rootFull);
        while (pending.Count > 0)
        {
            var dir = pending.Pop();
            foreach (var sub in Directory.GetDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (browser && SkipDirs.Contains(name)) continue;
                // Профили старых версий (у каждого приложения был свой) больше не используются.
                if (browser && name.StartsWith("WV2Profile_s_", StringComparison.OrdinalIgnoreCase)) continue;
                // Копии данных, отложенные прошлым импортом.
                if (name.Contains(".before-import-")) continue;
                pending.Push(sub);
            }
            foreach (var file in Directory.GetFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (SkipFiles.Contains(name) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                var relative = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                try
                {
                    using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    var entry = zip.CreateEntry(prefix + relative, CompressionLevel.Optimal);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using var dst = entry.Open();
                    src.CopyTo(dst);
                }
                catch (IOException ex) { App.Log(ex); }   // занятый файл пропускаем, остальное сохраняем
            }
        }
    }

    private static string LocalStatePath => Path.Combine(Store.WebDataDir, "WebView2", "EBWebView", "Local State");

    /// <summary>Ключ шифрования cookie из «Local State»: base64("DPAPI" + зашифрованный для пользователя Windows ключ).</summary>
    private static string? ReadCookieKey()
    {
        try
        {
            if (!File.Exists(LocalStatePath)) return null;
            var root = JsonNode.Parse(File.ReadAllText(LocalStatePath));
            var encoded = root?["os_crypt"]?["encrypted_key"]?.GetValue<string>();
            if (string.IsNullOrEmpty(encoded)) return null;
            var blob = Convert.FromBase64String(encoded);
            if (blob.Length < 5 || Encoding.ASCII.GetString(blob, 0, 5) != "DPAPI") return null;
            var key = ProtectedData.Unprotect(blob[5..], null, DataProtectionScope.CurrentUser);
            return Convert.ToBase64String(key);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
    }

    private static void WriteCookieKey(byte[] key)
    {
        if (!File.Exists(LocalStatePath)) return;
        var root = JsonNode.Parse(File.ReadAllText(LocalStatePath)) as JsonObject ?? new JsonObject();
        var protectedKey = ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser);
        var os = root["os_crypt"] as JsonObject ?? new JsonObject();
        os["encrypted_key"] = Convert.ToBase64String([.. "DPAPI"u8, .. protectedKey]);
        root["os_crypt"] = os;
        File.WriteAllText(LocalStatePath, root.ToJsonString());
    }

    private static string? SafeCombine(string root, string relative)
    {
        var rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(rootFull, relative.Replace('/', Path.DirectorySeparatorChar)));
        return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ? full : null;
    }

    private static bool MoveAside(string dir, string backup)
    {
        if (!Directory.Exists(dir)) return false;
        Directory.Move(dir, backup);
        return true;
    }

    private static void TryDelete(string dir)
    {
        try { if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true); } catch { /* уберём в следующий раз */ }
    }
}
