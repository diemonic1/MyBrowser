using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace MyBrowser;

/// <summary>Where the extension comes from: Chrome Web Store (updated from there), an unpacked folder (dev) or a copy from another browser.</summary>
public enum ExtensionSource { Store, Unpacked, Imported }

/// <summary>An extension in the shared library (one for all profiles; whether it is enabled is per profile).</summary>
public sealed class ExtensionEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public ExtensionSource Source { get; set; }
    /// <summary>Unpacked: the folder it was loaded from (changes in it are picked up).</summary>
    public string? SourcePath { get; set; }
    /// <summary>Fingerprint of the unpacked extension's folder at the time of the last copy.</summary>
    public string? SourceStamp { get; set; }
    /// <summary>Public key (base64): thanks to it the extension id is the same everywhere.</summary>
    public string? Key { get; set; }
    /// <summary>Subfolder with the prepared copy (changes on every update).</summary>
    public string Folder { get; set; } = "";
    public DateTime InstalledUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore] public bool IsDev => Source == ExtensionSource.Unpacked;
    [JsonIgnore] public bool FromStore => Source == ExtensionSource.Store;
}

/// <summary>
/// Shared extension library: %APPDATA%\MyBrowser\extensions (included in data export).
/// library.json holds the list; each extension has a folder &lt;id&gt;\&lt;version&gt; with the prepared copy (ExtensionPackage).
/// Which extensions are enabled and pinned, and their data, are per profile (ProfileData, the engine folder).
/// </summary>
public static class ExtensionLibrary
{
    /// <summary>D!EMONIC | Extension Manager is built into MyBrowser, it is not installed as an extension.</summary>
    public const string ManagerExtensionId = "aiigdeipfoicbcjnnofgnhdbpibgnhgh";

    public static string Dir => Path.Combine(Store.Dir, "extensions");
    private static string ListPath => Path.Combine(Dir, "library.json");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static List<ExtensionEntry>? _entries;
    private static readonly Dictionary<string, ManifestInfo> _info = new();
    private static readonly object Gate = new();

    /// <summary>The library changed (install, removal, update).</summary>
    public static event Action? Changed;

    public static IReadOnlyList<ExtensionEntry> Entries
    {
        get { lock (Gate) return (_entries ??= Load()).ToList(); }
    }

    public static ExtensionEntry? Find(string id)
    {
        lock (Gate) return (_entries ??= Load()).FirstOrDefault(e => e.Id == id);
    }

    public static string PathOf(ExtensionEntry e) => Path.Combine(Dir, e.Id, e.Folder);

    public static ManifestInfo Info(ExtensionEntry e)
    {
        var key = e.Id + "/" + e.Folder;
        lock (Gate)
            if (_info.TryGetValue(key, out var cached)) return cached;
        // The manifest is read from disk without a lock: a background install does not block the UI, and the UI does not block the install.
        ManifestInfo info;
        try { info = ExtensionPackage.ReadInfo(PathOf(e)); }
        catch { info = new ManifestInfo { Name = e.Name, Version = e.Version }; }
        lock (Gate) return _info.TryAdd(key, info) ? info : _info[key];
    }

    private static List<ExtensionEntry> Load()
    {
        try
        {
            if (File.Exists(ListPath) && JsonSerializer.Deserialize<List<ExtensionEntry>>(File.ReadAllText(ListPath), Json) is { } list)
                return list.Where(e => ExtensionPackage.IsValidId(e.Id) && Directory.Exists(PathOf(e))).ToList();
        }
        catch (Exception ex) { Journal.Log(ex); }
        return new();
    }

    private static void Save()
    {
        Directory.CreateDirectory(Dir);
        var tmp = ListPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(_entries, Json));
        File.Move(tmp, ListPath, true);
    }

    private static void RaiseChanged()
    {
        try { Changed?.Invoke(); } catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── installation ─────────────────────────────

    /// <summary>Installs (or updates) an extension from an unpacked folder. Returns the library entry.</summary>
    public static ExtensionEntry InstallFolder(string folder, ExtensionSource source, string? sourcePath = null, string? key = null)
    {
        var json = ExtensionPackage.ReadManifestJson(folder);
        var manifestKey = json["key"]?.ToString();
        string id;
        lock (Gate)
        {
            _entries ??= Load();
            // Unpacked from the same folder means the same extension (the key is kept, the id does not change).
            var same = sourcePath != null
                ? _entries.FirstOrDefault(e => e.IsDev && string.Equals(Path.GetFullPath(e.SourcePath ?? ""), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
                : null;
            key = manifestKey ?? key ?? same?.Key ?? ExtensionPackage.NewKey();
            id = ExtensionPackage.IdFromKey(Convert.FromBase64String(key));
        }
        if (id == ManagerExtensionId) throw new InvalidOperationException(L.T("extensions.manager_built_in"));

        var info = ExtensionPackage.ReadInfo(folder);
        if (info.Name.Contains("Extension Manager", StringComparison.OrdinalIgnoreCase) && info.Name.Contains("EMONIC"))
            throw new InvalidOperationException(L.T("extensions.manager_built_in"));
        var sub = Sanitize(info.Version) + "_" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var target = Path.Combine(Dir, id, sub);
        ExtensionPackage.Prepare(folder, target, key);

        ExtensionEntry entry;
        lock (Gate)
        {
            _entries ??= Load();
            entry = _entries.FirstOrDefault(e => e.Id == id) ?? new ExtensionEntry { Id = id, InstalledUtc = DateTime.UtcNow };
            if (!_entries.Contains(entry)) _entries.Add(entry);
            entry.Name = info.Name;
            entry.Version = info.Version;
            entry.Source = source;
            entry.SourcePath = sourcePath;
            entry.SourceStamp = sourcePath != null ? ExtensionPackage.Stamp(sourcePath) : null;
            entry.Key = key;
            entry.Folder = sub;
            entry.UpdatedUtc = DateTime.UtcNow;
            Save();
        }
        CleanupFolders(id);
        RaiseChanged();
        return entry;
    }

    /// <summary>Installs an extension from a CRX package (Chrome Web Store).</summary>
    public static ExtensionEntry InstallCrx(byte[] crx, ExtensionSource source = ExtensionSource.Store)
    {
        var (publicKey, zip) = ExtensionPackage.ParseCrx(crx);
        var temp = Path.Combine(Path.GetTempPath(), "MyBrowser-ext-" + Guid.NewGuid().ToString("N"));
        try
        {
            ExtensionPackage.ExtractZip(zip, temp);
            return InstallFolder(temp, source, key: Convert.ToBase64String(publicKey));
        }
        finally
        {
            try { Directory.Delete(temp, true); } catch { /* temporary folder */ }
        }
    }

    /// <summary>Unpacked extension: copies the folder again if its files changed. true: updated.</summary>
    public static bool RefreshUnpacked(ExtensionEntry e)
    {
        if (!e.IsDev || e.SourcePath == null || !Directory.Exists(e.SourcePath)) return false;
        if (ExtensionPackage.Stamp(e.SourcePath) == e.SourceStamp) return false;
        InstallFolder(e.SourcePath, ExtensionSource.Unpacked, e.SourcePath, e.Key);
        return true;
    }

    /// <summary>Removes the extension from the library (in all profiles; from profile engines when they are opened).</summary>
    public static void Remove(string id)
    {
        lock (Gate)
        {
            _entries ??= Load();
            _entries.RemoveAll(e => e.Id == id);
            Save();
        }
        try { Directory.Delete(Path.Combine(Dir, id), true); } catch { /* the engine holds a file, removed next time */ }
        RaiseChanged();
    }

    /// <summary>
    /// The program was updated and its bridge (shim.js etc.) is newer than in the extension copies: each such copy
    /// is rewritten into a new folder with the fresh bridge (a new folder makes the engine reload the extension). true: something was updated.
    /// </summary>
    public static bool UpgradeShims()
    {
        var files = ExtensionPackage.ShimFiles;
        var assets = files.ToDictionary(f => f, ExtensionPackage.Asset);
        var changed = false;
        foreach (var e in Entries)
        {
            try
            {
                var path = PathOf(e);
                if (!Directory.Exists(path)) continue;
                var shim = Path.Combine(path, ExtensionPackage.ShimDir);
                var manifestPath = Path.Combine(path, "manifest.json");
                var manifest = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(manifestPath)) as System.Text.Json.Nodes.JsonObject;
                var needsGrant = manifest != null && (manifest.ContainsKey("optional_permissions") || manifest.ContainsKey("optional_host_permissions"));
                var background = manifest != null && ExtensionPackage.DropBackground(manifest);
                if (!needsGrant && !background && files.All(f => File.Exists(Path.Combine(shim, f)) && File.ReadAllText(Path.Combine(shim, f)) == assets[f])) continue;
                var sub = Sanitize(e.Version) + "_" + DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
                var target = Path.Combine(Dir, e.Id, sub);
                CopyAll(path, target);
                Directory.CreateDirectory(Path.Combine(target, ExtensionPackage.ShimDir));
                foreach (var f in files) File.WriteAllText(Path.Combine(target, ExtensionPackage.ShimDir, f), assets[f]);
                var edited = background;
                if (needsGrant) edited |= ExtensionPackage.GrantOptional(manifest!);
                if (manifest != null) edited |= ExtensionPackage.HookMedia(manifest, target);
                if (edited)
                    File.WriteAllText(Path.Combine(target, "manifest.json"), manifest!.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
                lock (Gate)
                {
                    if ((_entries ??= Load()).FirstOrDefault(x => x.Id == e.Id) is { } live) live.Folder = sub;
                    Save();
                }
                changed = true;
            }
            catch (Exception ex) { Journal.Log(new Exception("The extension bridge of \"" + e.Name + "\" was not updated: " + ex.Message, ex)); }
        }
        if (changed)
        {
            CleanupFolders();
            RaiseChanged();
        }
        return changed;
    }

    private static void CopyAll(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var file in Directory.EnumerateFiles(from)) File.Copy(file, Path.Combine(to, Path.GetFileName(file)), true);
        foreach (var dir in Directory.EnumerateDirectories(from)) CopyAll(dir, Path.Combine(to, Path.GetFileName(dir)));
    }

    /// <summary>Deletes old copies of the extension (all but the current one).</summary>
    public static void CleanupFolders(string? onlyId = null)
    {
        foreach (var e in Entries)
        {
            if (onlyId != null && e.Id != onlyId) continue;
            var root = Path.Combine(Dir, e.Id);
            if (!Directory.Exists(root)) continue;
            foreach (var d in Directory.EnumerateDirectories(root))
                if (!Path.GetFileName(d).Equals(e.Folder, StringComparison.OrdinalIgnoreCase))
                    try { Directory.Delete(d, true); } catch { /* busy */ }
        }
        if (onlyId == null && Directory.Exists(Dir))
        {
            var known = Entries.Select(e => e.Id).ToHashSet();
            foreach (var d in Directory.EnumerateDirectories(Dir))
                if (!known.Contains(Path.GetFileName(d)))
                    try { Directory.Delete(d, true); } catch { /* busy */ }
        }
    }

    private static string Sanitize(string s)
    {
        var bad = Path.GetInvalidFileNameChars();
        var r = new string(s.Select(c => bad.Contains(c) ? '_' : c).ToArray());
        return r.Length == 0 ? "0" : r.Length > 40 ? r[..40] : r;
    }

    // ───────────────────────────── Chrome Web Store ─────────────────────────────

    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true }) { Timeout = TimeSpan.FromMinutes(5) };

    /// <summary>Engine version for requests to the update server (it picks a suitable package by it).</summary>
    public static string ProdVersion { get; set; } = "149.0.0.0";

    public static string StoreUrl(string id) => "https://chromewebstore.google.com/detail/" + id;

    public static async Task<byte[]> DownloadCrxAsync(string id)
    {
        var x = Uri.EscapeDataString("id=" + id + "&installsource=ondemand&uc");
        var url = $"https://clients2.google.com/service/update2/crx?response=redirect&prodversion={ProdVersion}&acceptformat=crx2,crx3&x={x}";
        var bytes = await Http.GetByteArrayAsync(url);
        if (bytes.Length < 4 || bytes[0] != 'C' || bytes[1] != 'r') throw new InvalidDataException(L.T("extensions.store_no_package"));
        return bytes;
    }

    /// <summary>Installs an extension from the Web Store by id.</summary>
    public static async Task<ExtensionEntry> InstallFromStoreAsync(string id)
    {
        var crx = await DownloadCrxAsync(id);
        return await Task.Run(() => InstallCrx(crx));
    }

    /// <summary>
    /// Checks for updates of Web Store extensions with one request and installs new versions.
    /// The request goes only to Google's update server (clients2.google.com). Returns the updated ones.
    /// </summary>
    public static async Task<List<ExtensionEntry>> UpdateFromStoreAsync()
    {
        var updated = new List<ExtensionEntry>();
        var store = Entries.Where(e => e.FromStore).ToList();
        if (store.Count == 0) return updated;
        foreach (var chunk in store.Chunk(25))
        {
            List<(string Id, string Version, string Codebase)> offered;
            try { offered = await StoreVersionsAsync(chunk.Select(e => (e.Id, e.Version))); }
            catch (Exception ex) { Journal.Log(ex); continue; }
            foreach (var (id, version, codebase) in offered)
            {
                var entry = chunk.FirstOrDefault(e => e.Id == id);
                if (entry == null || CompareVersions(version, entry.Version) <= 0) continue;
                try
                {
                    var crx = await Http.GetByteArrayAsync(codebase);
                    updated.Add(await Task.Run(() => InstallCrx(crx)));
                }
                catch (Exception ex) { Journal.Log(ex); }
            }
        }
        return updated;
    }

    /// <summary>What the update server offers for these extensions: version and package address. A failure is an exception.</summary>
    internal static async Task<List<(string Id, string Version, string Codebase)>> StoreVersionsAsync(IEnumerable<(string Id, string Version)> installed)
    {
        var query = string.Join("&", installed.Select(e => "x=" + Uri.EscapeDataString($"id={e.Id}&v={e.Version}&uc")));
        var url = $"https://clients2.google.com/service/update2/crx?response=updatecheck&prodversion={ProdVersion}&acceptformat=crx3&{query}";
        var doc = XDocument.Parse(await Http.GetStringAsync(url));
        var found = new List<(string, string, string)>();
        foreach (var app in doc.Descendants().Where(d => d.Name.LocalName == "app"))
        {
            var check = app.Elements().FirstOrDefault(d => d.Name.LocalName == "updatecheck");
            if (check == null || (string?)check.Attribute("status") != "ok") continue;
            if ((string?)app.Attribute("appid") is { } id && (string?)check.Attribute("version") is { } version && (string?)check.Attribute("codebase") is { } codebase)
                found.Add((id, version, codebase));
        }
        return found;
    }

    public static int CompareVersions(string a, string b)
    {
        var pa = a.Split('.'); var pb = b.Split('.');
        for (var i = 0; i < Math.Max(pa.Length, pb.Length); i++)
        {
            long.TryParse(i < pa.Length ? pa[i] : "0", out var x);
            long.TryParse(i < pb.Length ? pb[i] : "0", out var y);
            if (x != y) return x.CompareTo(y);
        }
        return 0;
    }

    /// <summary>Extension package for the "download" button: CRX from the Web Store or a zip of the prepared copy (without the bridge).</summary>
    public static async Task<byte[]> PackageAsync(ExtensionEntry e, bool crx)
    {
        if (e.FromStore)
        {
            var bytes = await DownloadCrxAsync(e.Id);
            return crx ? bytes : ExtensionPackage.ParseCrx(bytes).Zip;
        }
        return await Task.Run(() =>
        {
            var root = e.IsDev && e.SourcePath != null && Directory.Exists(e.SourcePath) ? e.SourcePath : PathOf(e);
            using var ms = new MemoryStream();
            using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            {
                foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
                {
                    var rel = Path.GetRelativePath(root, f).Replace('\\', '/');
                    if (rel.StartsWith(ExtensionPackage.ShimDir + "/") || rel.StartsWith(".git/") || rel.EndsWith("/mybrowser-sw.js") || rel == "mybrowser-sw.js") continue;
                    zip.CreateEntryFromFile(f, rel);
                }
            }
            return ms.ToArray();
        });
    }
}

/// <summary>Import of extensions from Yandex Browser and Google Chrome (their profiles on this computer).</summary>
public static class ExtensionImport
{
    public sealed record Source(string Browser, string ProfileDir, string ProfileName)
    {
        public string Title => Browser + (ProfileName.Length > 0 ? " — " + ProfileName : "");
    }

    // ───────── extension settings and data (chrome.storage) ─────────

    /// <summary>Where Chromium keeps an extension's chrome.storage.local and chrome.storage.sync (a folder per extension).</summary>
    private static readonly string[] DataKinds = ["Local Extension Settings", "Sync Extension Settings"];

    /// <summary>Extension data copied from another browser, waiting for the next opening of the profile.</summary>
    private static string PendingDir(string profileId) => Path.Combine(Store.Dir, "extension-data-import", profileId);

    /// <summary>
    /// Copies extension settings from another browser's profile into a queue: they can be put into the engine folder only
    /// while it is not running (at the next profile opening, ApplyPendingData). Returns how many extensions have them.
    /// </summary>
    public static int StageData(Source src, IEnumerable<string> ids, string profileId)
    {
        var count = 0;
        foreach (var id in ids)
        {
            var any = false;
            foreach (var kind in DataKinds)
            {
                var from = Path.Combine(src.ProfileDir, kind, id);
                if (!Directory.Exists(from)) continue;
                var to = Path.Combine(PendingDir(profileId), kind, id);
                if (Directory.Exists(to)) Directory.Delete(to, true);
                Directory.CreateDirectory(to);
                foreach (var file in Directory.EnumerateFiles(from))
                {
                    if (Path.GetFileName(file).Equals("LOCK", StringComparison.OrdinalIgnoreCase)) continue;
                    // The browser may be open: we read its files without preventing it from writing.
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    using var output = File.Create(Path.Combine(to, Path.GetFileName(file)));
                    input.CopyTo(output);
                }
                any = true;
            }
            if (any) count++;
        }
        return count;
    }

    /// <summary>Extension data from the engine folder as one archive (for sync); null: there is none or there is too much.</summary>
    public static byte[]? PackData(string engineProfileDir, string id, long maxBytes)
    {
        using var ms = new MemoryStream();
        long total = 0;
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
            foreach (var kind in DataKinds)
            {
                var from = Path.Combine(engineProfileDir, kind, id);
                if (!Directory.Exists(from)) continue;
                foreach (var file in Directory.EnumerateFiles(from))
                {
                    var name = Path.GetFileName(file);
                    if (name.Equals("LOCK", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LOG", StringComparison.OrdinalIgnoreCase)) continue;
                    // The engine may be running: read without preventing it from writing.
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    if ((total += input.Length) > maxBytes) return null;
                    var entry = zip.CreateEntry(kind + "/" + name);
                    entry.LastWriteTime = File.GetLastWriteTime(file);
                    using var output = entry.Open();
                    input.CopyTo(output);
                }
            }
        return total == 0 ? null : ms.ToArray();
    }

    /// <summary>An extension data archive goes into the queue for its place: it lands at the next profile opening.</summary>
    public static void StagePackedData(byte[] archive, string id, string profileId)
    {
        using var zip = new ZipArchive(new MemoryStream(archive), ZipArchiveMode.Read);
        foreach (var e in zip.Entries)
        {
            var parts = e.FullName.Split('/');
            if (parts.Length != 2 || !DataKinds.Contains(parts[0]) || parts[1].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || parts[1] is "" or "." or "..") continue;
            var dir = Path.Combine(PendingDir(profileId), parts[0], id);
            Directory.CreateDirectory(dir);
            e.ExtractToFile(Path.Combine(dir, parts[1]), overwrite: true);
        }
    }

    /// <summary>
    /// Copy of an extension's chrome.storage from the profile's engine folder (<paramref name="from"/>, WV2Profile_main) into another engine while
    /// the extension is not in it. The profile is only read and may be running: if files changed during copying, the copy is made again. On failure
    /// no half is left, the extension starts with empty data. Not from the UI thread.
    /// </summary>
    /// <returns>The data was copied.</returns>
    public static bool CopyData(string from, string id, string to, long maxBytes = 100L * 1024 * 1024)
    {
        if (!ExtensionPackage.IsValidId(id)) return false;
        var any = false;
        foreach (var kind in DataKinds)
        {
            var source = Path.Combine(from, kind, id);
            var target = Path.Combine(to, kind, id);
            for (var attempt = 0; attempt < 4; attempt++)
            {
                if (attempt > 0) Thread.Sleep(50 * attempt);
                try
                {
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    if (!Directory.Exists(source)) break;
                    var before = DataFiles(source);
                    if (before.Count == 0 || before.Sum(f => f.Size) > maxBytes) break;
                    Directory.CreateDirectory(target);
                    foreach (var (name, _) in before)
                    {
                        using var input = new FileStream(Path.Combine(source, name), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                        using var output = File.Create(Path.Combine(target, name));
                        input.CopyTo(output);
                    }
                    if (before.SequenceEqual(DataFiles(source))) { any = true; break; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* the engine is just rewriting files, try again */ }
                try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch (Exception ex) { Journal.Log(ex); return any; }
            }
        }
        return any;
    }

    /// <summary>
    /// Removes extension data from an engine folder that does not contain the extension. A just-removed one the engine erases itself, but a bit later: wait for it so that
    /// it does not erase the new copy afterwards.
    /// </summary>
    public static void DropData(string engineProfileDir, string id)
    {
        if (!ExtensionPackage.IsValidId(id)) return;
        var folders = DataKinds.Select(kind => Path.Combine(engineProfileDir, kind, id)).ToList();
        for (var i = 0; i < 20 && folders.Any(Directory.Exists); i++) Thread.Sleep(50);
        foreach (var folder in folders.Where(Directory.Exists)) Directory.Delete(folder, true);
    }

    /// <summary>Storage files (LevelDB only appends to them or creates new ones, so names and sizes suffice). Time is no good: NTFS updates it late.</summary>
    private static List<(string Name, long Size)> DataFiles(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles()
            .Where(f => !f.Name.Equals("LOCK", StringComparison.OrdinalIgnoreCase) && !f.Name.StartsWith("LOG", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => (f.Name, SizeOf(f))).ToList();

    /// <summary>Size of an open file: in the folder listing a file being written may show the old one.</summary>
    private static long SizeOf(FileInfo f)
    {
        using var file = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return file.Length;
    }

    /// <summary>The extension already has its own data in this engine.</summary>
    public static bool HasData(string engineProfileDir, string id) => DataKinds.Any(k => Directory.Exists(Path.Combine(engineProfileDir, k, id)));

    /// <summary>There is extension data that will go into the profile at its next opening.</summary>
    public static bool HasPendingData(string profileId) => Directory.Exists(PendingDir(profileId));

    /// <summary>Before the profile engine starts: puts the copied extension data in place (replacing the old).</summary>
    public static void ApplyPendingData(string profileId, string engineProfileDir)
    {
        var pending = PendingDir(profileId);
        if (!Directory.Exists(pending)) return;
        try
        {
            foreach (var kind in DataKinds)
            {
                var dir = Path.Combine(pending, kind);
                if (!Directory.Exists(dir)) continue;
                foreach (var ext in Directory.EnumerateDirectories(dir))
                {
                    var target = Path.Combine(engineProfileDir, kind, Path.GetFileName(ext));
                    if (Directory.Exists(target)) Directory.Delete(target, true);
                    Directory.CreateDirectory(target);
                    foreach (var file in Directory.EnumerateFiles(ext)) File.Copy(file, Path.Combine(target, Path.GetFileName(file)), true);
                }
            }
            Directory.Delete(pending, true);
        }
        catch (Exception ex) { Journal.Log(new Exception("Extension data was not transferred: " + ex.Message, ex)); }
    }

    /// <summary>An extension in another browser.</summary>
    public sealed record Item(string Id, string Name, string Version, string Folder, bool Enabled, bool FromStore, string? UnpackedPath);

    private static IEnumerable<(string Browser, string UserData)> Browsers()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return (L.T("import_browsers.yandex"), Path.Combine(local, "Yandex", "YandexBrowser", "User Data"));
        yield return ("Google Chrome", Path.Combine(local, "Google", "Chrome", "User Data"));
    }

    public static List<Source> FindSources()
    {
        var result = new List<Source>();
        foreach (var (browser, userData) in Browsers())
        {
            if (!Directory.Exists(userData)) continue;
            var names = ProfileNames(userData);
            foreach (var dir in Directory.EnumerateDirectories(userData))
            {
                var name = Path.GetFileName(dir);
                if (!Directory.Exists(Path.Combine(dir, "Extensions")) || !File.Exists(Path.Combine(dir, "Preferences"))) continue;
                result.Add(new Source(browser, dir, names.TryGetValue(name, out var n) ? n : name == "Default" ? "" : name));
            }
        }
        // A browser with a single profile: without its name.
        return result.GroupBy(s => s.Browser)
            .SelectMany(g => g.Count() == 1 ? g.Select(s => s with { ProfileName = "" }) : g)
            .ToList();
    }

    private static Dictionary<string, string> ProfileNames(string userData)
    {
        var map = new Dictionary<string, string>();
        try
        {
            var state = JsonNode.Parse(File.ReadAllText(Path.Combine(userData, "Local State")));
            if (state?["profile"]?["info_cache"] is JsonObject cache)
                foreach (var (k, v) in cache)
                    if (v?["name"]?.ToString() is { Length: > 0 } n) map[k] = n;
        }
        catch { /* without names */ }
        return map;
    }

    /// <summary>Extensions of another browser's profile (without built-in ones and themes).</summary>
    public static List<Item> ReadItems(Source src)
    {
        var settings = new JsonObject();
        foreach (var file in new[] { "Preferences", "Secure Preferences" })
        {
            try
            {
                using var fs = new FileStream(Path.Combine(src.ProfileDir, file), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                var node = JsonNode.Parse(fs);
                if (node?["extensions"]?["settings"] is JsonObject s)
                    foreach (var (id, v) in s)
                    {
                        if (v is not JsonObject o) continue;
                        if (settings[id] is JsonObject existing) foreach (var (k, val) in o) existing[k] = val?.DeepClone();
                        else settings[id] = o.DeepClone();
                    }
            }
            catch { /* no file or it is busy */ }
        }

        var items = new List<Item>();
        var extRoot = Path.Combine(src.ProfileDir, "Extensions");
        foreach (var (id, node) in settings)
        {
            if (node is not JsonObject s || id == ExtensionLibrary.ManagerExtensionId || !ExtensionPackage.IsValidId(id)) continue;
            var location = s["location"]?.GetValue<int>() ?? 0;
            if (location is 5 or 10) continue; // built into the browser
            var manifest = s["manifest"] as JsonObject;
            if (manifest?["theme"] != null || manifest?["app"] != null) continue;
            var enabled = s["state"] is { } st ? st.GetValue<int>() == 1 : !(s["disable_reasons"] is JsonArray { Count: > 0 } || s["disable_reasons"] is JsonValue dv && dv.TryGetValue<int>(out var r) && r != 0);

            string? folder = null;
            string? unpacked = null;
            if (location == 4)
            {
                unpacked = s["path"]?.ToString();
                if (unpacked == null || !Directory.Exists(unpacked)) continue;
                folder = unpacked;
            }
            else
            {
                var dir = Path.Combine(extRoot, id);
                if (!Directory.Exists(dir)) continue;
                folder = Directory.EnumerateDirectories(dir).OrderByDescending(d => d, StringComparer.Ordinal)
                    .FirstOrDefault(d => File.Exists(Path.Combine(d, "manifest.json")));
                if (folder == null) continue;
            }
            ManifestInfo info;
            try { info = ExtensionPackage.ReadInfo(folder); }
            catch { continue; } // Yandex's built-in ones are closed for reading
            if (info.Name.Contains("Extension Manager", StringComparison.OrdinalIgnoreCase) && info.Name.Contains("EMONIC")) continue;
            var fromStore = unpacked == null && (info.UpdateUrl == null || info.UpdateUrl.Contains("clients2.google.com"));
            items.Add(new Item(id, info.Name, info.Version, folder, enabled, fromStore, unpacked));
        }
        return items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Installs an extension from another browser: from the Web Store as a fresh version (updated from then on), otherwise as a copy of the folder;
    /// an unpacked one as dev from the same folder.
    /// </summary>
    public static async Task<ExtensionEntry> ImportAsync(Item item)
    {
        if (item.UnpackedPath != null)
            return await Task.Run(() => ExtensionLibrary.InstallFolder(item.UnpackedPath, ExtensionSource.Unpacked, item.UnpackedPath));
        if (item.FromStore)
        {
            try { return await ExtensionLibrary.InstallFromStoreAsync(item.Id); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        return await Task.Run(() => ExtensionLibrary.InstallFolder(item.Folder, ExtensionSource.Imported));
    }
}
