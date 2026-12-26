using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Xml.Linq;

namespace MyBrowser;

/// <summary>Откуда расширение: Chrome Web Store (обновляется оттуда), распакованная папка (dev) или копия из другого браузера.</summary>
public enum ExtensionSource { Store, Unpacked, Imported }

/// <summary>Расширение в общей библиотеке (одно на все профили; включено ли оно — у каждого профиля своё).</summary>
public sealed class ExtensionEntry
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string Version { get; set; } = "";
    public ExtensionSource Source { get; set; }
    /// <summary>Распакованное: папка, откуда его загрузили (её правки подхватываются).</summary>
    public string? SourcePath { get; set; }
    /// <summary>Отпечаток папки распакованного расширения на момент последней копии.</summary>
    public string? SourceStamp { get; set; }
    /// <summary>Открытый ключ (base64): по нему id расширения одинаковый везде.</summary>
    public string? Key { get; set; }
    /// <summary>Подпапка с подготовленной копией (меняется при каждом обновлении).</summary>
    public string Folder { get; set; } = "";
    public DateTime InstalledUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

    [JsonIgnore] public bool IsDev => Source == ExtensionSource.Unpacked;
    [JsonIgnore] public bool FromStore => Source == ExtensionSource.Store;
}

/// <summary>
/// Общая библиотека расширений: %APPDATA%\MyBrowser\extensions (попадает в экспорт данных).
/// В library.json — список; у каждого расширения папка &lt;id&gt;\&lt;версия&gt; с подготовленной копией (ExtensionPackage).
/// Какие расширения включены, закреплены и их данные — у каждого профиля свои (ProfileData, папка движка).
/// </summary>
public static class ExtensionLibrary
{
    /// <summary>D!EMONIC | Extension Manager встроен в MyBrowser — как расширение он не ставится.</summary>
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

    /// <summary>Библиотека изменилась (установка, удаление, обновление).</summary>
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
        // Манифест читается с диска без замка: установка в фоне не держит интерфейс, а интерфейс — установку.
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

    // ───────────────────────────── установка ─────────────────────────────

    /// <summary>Ставит (или обновляет) расширение из распакованной папки. Возвращает запись библиотеки.</summary>
    public static ExtensionEntry InstallFolder(string folder, ExtensionSource source, string? sourcePath = null, string? key = null)
    {
        var json = ExtensionPackage.ReadManifestJson(folder);
        var manifestKey = json["key"]?.ToString();
        string id;
        lock (Gate)
        {
            _entries ??= Load();
            // Распакованное из той же папки — то же расширение (ключ сохраняется, id не меняется).
            var same = sourcePath != null
                ? _entries.FirstOrDefault(e => e.IsDev && string.Equals(Path.GetFullPath(e.SourcePath ?? ""), Path.GetFullPath(sourcePath), StringComparison.OrdinalIgnoreCase))
                : null;
            key = manifestKey ?? key ?? same?.Key ?? ExtensionPackage.NewKey();
            id = ExtensionPackage.IdFromKey(Convert.FromBase64String(key));
        }
        if (id == ManagerExtensionId) throw new InvalidOperationException("D!EMONIC | Extension Manager уже встроен в MyBrowser — его не нужно ставить как расширение.");

        var info = ExtensionPackage.ReadInfo(folder);
        if (info.Name.Contains("Extension Manager", StringComparison.OrdinalIgnoreCase) && info.Name.Contains("EMONIC"))
            throw new InvalidOperationException("D!EMONIC | Extension Manager уже встроен в MyBrowser — его не нужно ставить как расширение.");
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

    /// <summary>Ставит расширение из пакета CRX (Chrome Web Store).</summary>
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
            try { Directory.Delete(temp, true); } catch { /* временная папка */ }
        }
    }

    /// <summary>Распакованное расширение: заново копирует папку, если её файлы изменились. true — обновилось.</summary>
    public static bool RefreshUnpacked(ExtensionEntry e)
    {
        if (!e.IsDev || e.SourcePath == null || !Directory.Exists(e.SourcePath)) return false;
        if (ExtensionPackage.Stamp(e.SourcePath) == e.SourceStamp) return false;
        InstallFolder(e.SourcePath, ExtensionSource.Unpacked, e.SourcePath, e.Key);
        return true;
    }

    /// <summary>Убирает расширение из библиотеки (во всех профилях; из движков профилей — при их открытии).</summary>
    public static void Remove(string id)
    {
        lock (Gate)
        {
            _entries ??= Load();
            _entries.RemoveAll(e => e.Id == id);
            Save();
        }
        try { Directory.Delete(Path.Combine(Dir, id), true); } catch { /* движок держит файл — уберём в следующий раз */ }
        RaiseChanged();
    }

    /// <summary>
    /// Программа обновилась и мост (shim.js и др.) в ней новее, чем в копиях расширений: каждая такая копия
    /// переписывается в новую папку со свежим мостом (новая папка — движок перезагрузит расширение). true — что-то обновилось.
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
            catch (Exception ex) { Journal.Log(new Exception("Мост расширения «" + e.Name + "» не обновился: " + ex.Message, ex)); }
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

    /// <summary>Удаляет старые копии расширения (кроме текущей).</summary>
    public static void CleanupFolders(string? onlyId = null)
    {
        foreach (var e in Entries)
        {
            if (onlyId != null && e.Id != onlyId) continue;
            var root = Path.Combine(Dir, e.Id);
            if (!Directory.Exists(root)) continue;
            foreach (var d in Directory.EnumerateDirectories(root))
                if (!Path.GetFileName(d).Equals(e.Folder, StringComparison.OrdinalIgnoreCase))
                    try { Directory.Delete(d, true); } catch { /* занято */ }
        }
        if (onlyId == null && Directory.Exists(Dir))
        {
            var known = Entries.Select(e => e.Id).ToHashSet();
            foreach (var d in Directory.EnumerateDirectories(Dir))
                if (!known.Contains(Path.GetFileName(d)))
                    try { Directory.Delete(d, true); } catch { /* занято */ }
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

    /// <summary>Версия движка для запросов к серверу обновлений (по ней он выбирает подходящий пакет).</summary>
    public static string ProdVersion { get; set; } = "149.0.0.0";

    public static string StoreUrl(string id) => "https://chromewebstore.google.com/detail/" + id;

    public static async Task<byte[]> DownloadCrxAsync(string id)
    {
        var x = Uri.EscapeDataString("id=" + id + "&installsource=ondemand&uc");
        var url = $"https://clients2.google.com/service/update2/crx?response=redirect&prodversion={ProdVersion}&acceptformat=crx2,crx3&x={x}";
        var bytes = await Http.GetByteArrayAsync(url);
        if (bytes.Length < 4 || bytes[0] != 'C' || bytes[1] != 'r') throw new InvalidDataException("Web Store не отдал пакет расширения.");
        return bytes;
    }

    /// <summary>Ставит расширение из Web Store по id.</summary>
    public static async Task<ExtensionEntry> InstallFromStoreAsync(string id)
    {
        var crx = await DownloadCrxAsync(id);
        return await Task.Run(() => InstallCrx(crx));
    }

    /// <summary>
    /// Проверяет обновления расширений из Web Store одним запросом и ставит новые версии.
    /// Запрос — только на сервер обновлений Google (clients2.google.com). Возвращает обновлённые.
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

    /// <summary>Что сервер обновлений отдаёт для этих расширений: версия и адрес пакета. Сбой — исключение.</summary>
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

    /// <summary>Пакет расширения для кнопки «скачать»: CRX из Web Store или zip подготовленной копии (без моста).</summary>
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

/// <summary>Импорт расширений из Яндекс Браузера и Google Chrome (их профили на этом компьютере).</summary>
public static class ExtensionImport
{
    public sealed record Source(string Browser, string ProfileDir, string ProfileName)
    {
        public string Title => Browser + (ProfileName.Length > 0 ? " — " + ProfileName : "");
    }

    // ───────── настройки и данные расширений (chrome.storage) ─────────

    /// <summary>Где у Chromium лежат chrome.storage.local и chrome.storage.sync расширения (папка на расширение).</summary>
    private static readonly string[] DataKinds = ["Local Extension Settings", "Sync Extension Settings"];

    /// <summary>Скопированные из другого браузера данные расширений, которые ждут следующего открытия профиля.</summary>
    private static string PendingDir(string profileId) => Path.Combine(Store.Dir, "extension-data-import", profileId);

    /// <summary>
    /// Копирует настройки расширений из профиля другого браузера в очередь: в папку движка их можно положить, только
    /// пока он не запущен (при следующем открытии профиля — ApplyPendingData). Возвращает, у скольких расширений они есть.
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
                    // Браузер может быть открыт: его файлы читаем, не мешая ему писать.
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

    /// <summary>Данные расширения из папки движка одним архивом (для синхронизации); null — их нет или их слишком много.</summary>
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
                    // Движок может работать: читаем, не мешая ему писать.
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

    /// <summary>Архив данных расширения — в очередь на место: ляжет при следующем открытии профиля.</summary>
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
    /// Копия chrome.storage расширения из папки движка профиля (<paramref name="from"/>, WV2Profile_main) — в другой движок, пока расширения
    /// в нём нет. Профиль только читается, и он может работать: если файлы за время копирования поменялись, копия делается заново. Не вышло —
    /// половины не остаётся, расширение начнёт с пустых данных. Не из потока интерфейса.
    /// </summary>
    /// <returns>Данные скопированы.</returns>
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
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* движок как раз переписывает файлы — ещё раз */ }
                try { if (Directory.Exists(target)) Directory.Delete(target, true); } catch (Exception ex) { Journal.Log(ex); return any; }
            }
        }
        return any;
    }

    /// <summary>
    /// Убирает данные расширения из папки движка, в котором его нет. Только что удалённое движок стирает сам, но чуть позже: ждём его, чтобы
    /// он не стёр следом новую копию.
    /// </summary>
    public static void DropData(string engineProfileDir, string id)
    {
        if (!ExtensionPackage.IsValidId(id)) return;
        var folders = DataKinds.Select(kind => Path.Combine(engineProfileDir, kind, id)).ToList();
        for (var i = 0; i < 20 && folders.Any(Directory.Exists); i++) Thread.Sleep(50);
        foreach (var folder in folders.Where(Directory.Exists)) Directory.Delete(folder, true);
    }

    /// <summary>Файлы хранилища (LevelDB только дописывает их или заводит новые, поэтому имён и размеров довольно). Время не годится: NTFS обновляет его с опозданием.</summary>
    private static List<(string Name, long Size)> DataFiles(string folder) =>
        new DirectoryInfo(folder).EnumerateFiles()
            .Where(f => !f.Name.Equals("LOCK", StringComparison.OrdinalIgnoreCase) && !f.Name.StartsWith("LOG", StringComparison.OrdinalIgnoreCase))
            .OrderBy(f => f.Name, StringComparer.Ordinal).Select(f => (f.Name, SizeOf(f))).ToList();

    /// <summary>Размер открытого файла: в списке папки у файла, в который пишут, он бывает прежним.</summary>
    private static long SizeOf(FileInfo f)
    {
        using var file = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return file.Length;
    }

    /// <summary>У расширения в этом движке уже есть свои данные.</summary>
    public static bool HasData(string engineProfileDir, string id) => DataKinds.Any(k => Directory.Exists(Path.Combine(engineProfileDir, k, id)));

    /// <summary>Есть данные расширений, которые лягут в профиль при следующем открытии.</summary>
    public static bool HasPendingData(string profileId) => Directory.Exists(PendingDir(profileId));

    /// <summary>Перед запуском движка профиля: кладёт скопированные данные расширений на место (заменяя прежние).</summary>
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
        catch (Exception ex) { Journal.Log(new Exception("Данные расширений не перенеслись: " + ex.Message, ex)); }
    }

    /// <summary>Расширение в чужом браузере.</summary>
    public sealed record Item(string Id, string Name, string Version, string Folder, bool Enabled, bool FromStore, string? UnpackedPath);

    private static IEnumerable<(string Browser, string UserData)> Browsers()
    {
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        yield return ("Яндекс Браузер", Path.Combine(local, "Yandex", "YandexBrowser", "User Data"));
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
        // Если у браузера один профиль — без его имени.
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
        catch { /* без имён */ }
        return map;
    }

    /// <summary>Расширения профиля чужого браузера (без встроенных и тем).</summary>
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
            catch { /* файла нет или занят */ }
        }

        var items = new List<Item>();
        var extRoot = Path.Combine(src.ProfileDir, "Extensions");
        foreach (var (id, node) in settings)
        {
            if (node is not JsonObject s || id == ExtensionLibrary.ManagerExtensionId || !ExtensionPackage.IsValidId(id)) continue;
            var location = s["location"]?.GetValue<int>() ?? 0;
            if (location is 5 or 10) continue; // встроенные в браузер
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
            catch { continue; } // встроенные Яндекса закрыты для чтения
            if (info.Name.Contains("Extension Manager", StringComparison.OrdinalIgnoreCase) && info.Name.Contains("EMONIC")) continue;
            var fromStore = unpacked == null && (info.UpdateUrl == null || info.UpdateUrl.Contains("clients2.google.com"));
            items.Add(new Item(id, info.Name, info.Version, folder, enabled, fromStore, unpacked));
        }
        return items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    /// <summary>
    /// Ставит расширение из чужого браузера: из Web Store свежей версией (дальше обновляется), иначе — копией папки;
    /// распакованное — как dev из той же папки.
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
