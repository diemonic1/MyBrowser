using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Export and import of ALL user data as a single zip file: settings, apps, icons, notification history
/// (the Store.Dir folder) and the browser profile: account logins, cookies, site data (the Store.WebDataDir folder).
///
/// Everything the program keeps about the user must live in one of these two folders, then it gets into
/// the export by itself. Browser caches are not saved: they are large and restore themselves.
///
/// The browser profile cannot be copied while the browser is running (files are busy, some data is still in memory),
/// so export and import are done by a separate run of the program (<c>--export</c> / <c>--import</c>) after
/// the previous one has closed properly. Cookies in the profile are encrypted with a key bound to the Windows account;
/// for logins to work on another computer, the key is put into the archive in clear form and on import
/// is encrypted again for the new user. So the archive must be guarded like a password.
/// </summary>
public static class DataTransfer
{
    private const string RoamingPrefix = "roaming/";
    private const string LocalPrefix = "local/";
    private const string ManifestName = "manifest.json";
    private const int Format = 2;

    /// <summary>Browser folders and files not needed in the archive: caches, crash reports, service locks.</summary>
    internal static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "GraphiteDawnCache", "DawnCache",
        "DawnGraphiteCache", "DawnWebGPUCache", "GPUPersistentCache", "Crashpad", "component_crx_cache",
        "extensions_crx_cache", "Local Traces", "Safe Browsing", "optimization_guide_model_store",
        "ErrorReports", // unsent error reports of this computer
        "Shared Dictionary", // page compression dictionaries: part of the cache, useless without it
        "ScriptCache", // compiled service worker code, rebuilt by itself
    };

    internal static readonly HashSet<string> SkipFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "lockfile", "BrowserMetrics-spare.pma",
        OpenTrace.FileName, // measurements of this computer
        "debug-input.log", // mouse log of earlier versions: no longer written, but the file may remain
    };

    private sealed class Manifest
    {
        public int Format { get; set; }
        public string App { get; set; } = "MyBrowser";
        public DateTime ExportedUtc { get; set; }
        /// <summary>Cookie encryption key (base64), already decrypted from DPAPI.</summary>
        public string? CookieKey { get; set; }
        /// <summary>Format 2: cookie keys of profiles without a password: "engine folder relative to Store.WebDataDir" → key.
        /// For password-protected profiles the key lies inside their encrypted file.</summary>
        public Dictionary<string, string>? CookieKeys { get; set; }
    }

    /// <summary>Browser engine folders of profiles without a password (relative to Store.WebDataDir).</summary>
    private static IEnumerable<string> PlainWebDirs()
    {
        yield return "WebView2";
        var root = Path.Combine(Store.WebDataDir, "Profiles");
        if (!Directory.Exists(root)) yield break;
        foreach (var d in Directory.GetDirectories(root))
            if (Directory.Exists(Path.Combine(d, "WebView2"))) yield return "Profiles/" + Path.GetFileName(d) + "/WebView2";
    }

    private static string LocalStateOf(string relativeDir) =>
        Path.Combine(Store.WebDataDir, relativeDir.Replace('/', Path.DirectorySeparatorChar), "EBWebView", "Local State");

    /// <summary>Waits until the browser engines of all profiles of the previous run release their folders (up to <paramref name="timeout"/>).</summary>
    public static bool WaitForBrowserExit(TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        var locks = PlainWebDirs().Select(d => Path.Combine(Store.WebDataDir, d.Replace('/', Path.DirectorySeparatorChar), "EBWebView", "lockfile")).ToList();
        var root = Path.Combine(Store.WebDataDir, "Profiles");
        if (Directory.Exists(root))
            locks.AddRange(Directory.GetDirectories(root, ProfileStore.WorkPrefix + "*").Select(d => Path.Combine(d, "EBWebView", "lockfile")));
        foreach (var l in locks)
            if (!WaitForBrowserExit(l, until - DateTime.UtcNow)) return false;
        return true;
    }

    /// <summary>Waits until the browser engine releases the lock file of its folder.</summary>
    public static bool WaitForBrowserExit(string lockFile, TimeSpan timeout)
    {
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

    /// <summary>Saves everything into the archive. <paramref name="progress"/> receives (bytes saved so far, total bytes).</summary>
    public static void Export(string zipPath, Action<long, long>? progress = null)
    {
        var tmp = zipPath + ".part";
        if (File.Exists(tmp)) File.Delete(tmp);
        // The file list comes first, to show how much is left.
        var files = new List<(string File, string Entry, long Size)>();
        CollectFiles(files, Store.Dir, RoamingPrefix, browser: false);
        CollectFiles(files, Store.WebDataDir, LocalPrefix, browser: true);
        var total = files.Sum(f => f.Size);
        long done = 0;
        progress?.Invoke(0, total);
        using (var zip = ZipFile.Open(tmp, ZipArchiveMode.Create))
        {
            var buffer = new byte[1 << 20];
            var lastReport = DateTime.UtcNow;
            foreach (var (file, entryName, size) in files)
            {
                try
                {
                    using var src = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    // "Fastest" compression: several times faster than "optimal", and site data is mostly compressed already.
                    var fileEntry = zip.CreateEntry(entryName, CompressionLevel.Fastest);
                    fileEntry.LastWriteTime = File.GetLastWriteTime(file);
                    using var dst = fileEntry.Open();
                    int read;
                    while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        dst.Write(buffer, 0, read);
                        done += read;
                        if (progress != null && (DateTime.UtcNow - lastReport).TotalMilliseconds > 200)
                        {
                            lastReport = DateTime.UtcNow;
                            progress(Math.Min(done, total), total);
                        }
                    }
                }
                catch (IOException ex) { Journal.Log(ex); }   // a busy file is skipped, the rest is saved
            }
            progress?.Invoke(total, total);
            var keys = new Dictionary<string, string>();
            foreach (var d in PlainWebDirs())
                if (CookieKey.Read(LocalStateOf(d)) is { } k) keys[d] = Convert.ToBase64String(k);
            var manifest = new Manifest { Format = Format, ExportedUtc = DateTime.UtcNow, CookieKeys = keys };
            var entry = zip.CreateEntry(ManifestName);
            using var w = new StreamWriter(entry.Open(), new UTF8Encoding(false));
            w.Write(JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }));
        }
        if (File.Exists(zipPath)) File.Delete(zipPath);
        File.Move(tmp, zipPath);
    }

    /// <summary>
    /// Replaces all data with the content of the archive. The old data is not deleted but moved to folders
    /// "…before-import-date" alongside; if the import fails, it is put back. Returns the path to the copy of the old data.
    /// </summary>
    public static string Import(string zipPath)
    {
        using var zip = ZipFile.OpenRead(zipPath);
        var manifestEntry = zip.GetEntry(ManifestName) ?? throw new InvalidDataException(L.T("transfer.not_archive"));
        Manifest manifest;
        using (var r = new StreamReader(manifestEntry.Open()))
            manifest = JsonSerializer.Deserialize<Manifest>(r.ReadToEnd()) ?? throw new InvalidDataException(L.T("transfer.archive_damaged"));
        if (manifest.Format > Format) throw new InvalidDataException(L.T("transfer.archive_newer"));

        var stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
        var roamingBackup = Store.Dir + ".before-import-" + stamp;
        var localBackup = Store.WebDataDir + ".before-import-" + stamp;
        // What existed before the import: folders that did not exist are simply removed after a failure; set-aside ones are returned.
        var existed = new[] { Directory.Exists(Store.Dir), Directory.Exists(Store.WebDataDir) };
        var moved = new List<(string Dir, string Backup)>();
        try
        {
            if (MoveAside(Store.Dir, roamingBackup)) moved.Add((Store.Dir, roamingBackup));
            if (MoveAside(Store.WebDataDir, localBackup)) moved.Add((Store.WebDataDir, localBackup));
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
            if (manifest.CookieKey is { Length: > 0 } key) CookieKey.Write(LocalStateOf("WebView2"), Convert.FromBase64String(key));
            foreach (var (dir, k) in manifest.CookieKeys ?? new())
                if (!dir.Contains("..")) CookieKey.Write(LocalStateOf(dir), Convert.FromBase64String(k));
        }
        catch (Exception ex)
        {
            // Put everything back as it was. A folder is deleted only if its content comes from the import: it was set aside or did not exist.
            var problems = new List<string>();
            var dirs = new[] { Store.Dir, Store.WebDataDir };
            for (var i = 0; i < dirs.Length; i++)
            {
                var backup = moved.FirstOrDefault(m => m.Dir == dirs[i]).Backup;
                if (backup == null && existed[i]) continue; // not set aside, so this is the old data, leave it alone
                if (!Retry(() => { if (Directory.Exists(dirs[i])) Directory.Delete(dirs[i], recursive: true); }))
                {
                    problems.Add(dirs[i]);
                    continue;
                }
                if (backup != null && !Retry(() => Directory.Move(backup, dirs[i]))) problems.Add(backup);
            }
            if (problems.Count > 0)
                throw new IOException(L.T("transfer.import_failed_backup", ("folders", string.Join("; ", moved.Select(m => m.Backup))), ("error", ex.Message)), ex);
            throw;
        }
        return moved.Count > 0 && moved[0].Dir == Store.Dir ? roamingBackup : localBackup;
    }

    /// <summary>Repeats a file operation until it stops being blocked (up to ~5 s). false: never succeeded.</summary>
    private static bool Retry(Action action)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { action(); return true; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt >= 10) { Journal.Log(ex); return false; }
                Thread.Sleep(500);
            }
        }
    }

    // ───────────────────────────── internal ─────────────────────────────

    private static void CollectFiles(List<(string File, string Entry, long Size)> files, string root, string prefix, bool browser)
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
                // Profiles of old versions (each app had its own) are no longer used.
                if (browser && name.StartsWith("WV2Profile_s_", StringComparison.OrdinalIgnoreCase)) continue;
                // Data copies set aside by a previous import.
                if (name.Contains(".before-import-")) continue;
                // Work folders of opened password-protected profiles: during export the program is closed and they are already sealed.
                if (browser && name.StartsWith(ProfileStore.WorkPrefix) && Path.GetFileName(dir) == "Profiles") continue;
                // Incognito folders: if left over after a crash, their data belongs to no profile.
                if (browser && dir == rootFull && name.Equals(IncognitoFolders.RootName, StringComparison.OrdinalIgnoreCase)) continue;
                // Already sealed folders that were not deleted in time.
                if (browser && name.StartsWith(ProfileVault.SealedPrefix) && Path.GetFileName(dir) == "Profiles") continue;
                pending.Push(sub);
            }
            foreach (var file in Directory.GetFiles(dir))
            {
                var name = Path.GetFileName(file);
                if (SkipFiles.Contains(name) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                var relative = Path.GetRelativePath(rootFull, file).Replace('\\', '/');
                long size;
                try { size = new FileInfo(file).Length; } catch (IOException) { continue; }
                files.Add((file, prefix + relative, size));
            }
        }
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

}
