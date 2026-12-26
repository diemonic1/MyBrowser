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
    private const int Format = 2;

    /// <summary>Папки и файлы браузера, которые не нужны в архиве: кэши, отчёты о сбоях, служебные блокировки.</summary>
    internal static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "GraphiteDawnCache", "DawnCache",
        "DawnGraphiteCache", "DawnWebGPUCache", "GPUPersistentCache", "Crashpad", "component_crx_cache",
        "extensions_crx_cache", "Local Traces", "Safe Browsing", "optimization_guide_model_store",
        "ErrorReports", // неотправленные отчёты об ошибках этого компьютера
        "Shared Dictionary", // словари сжатия страниц — часть кэша, без него бесполезны
        "ScriptCache", // скомпилированный код сервис-воркеров — пересобирается сам
    };

    internal static readonly HashSet<string> SkipFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "lockfile", "BrowserMetrics-spare.pma",
        OpenTrace.FileName, // замеры этого компьютера
        "debug-input.log", // временный журнал мыши (DebugLog)
    };

    private sealed class Manifest
    {
        public int Format { get; set; }
        public string App { get; set; } = "MyBrowser";
        public DateTime ExportedUtc { get; set; }
        /// <summary>Ключ шифрования cookie (base64), уже расшифрованный из DPAPI.</summary>
        public string? CookieKey { get; set; }
        /// <summary>Формат 2: ключи cookie профилей без пароля — «папка движка относительно Store.WebDataDir» → ключ.
        /// У профилей с паролем ключ лежит внутри их зашифрованного файла.</summary>
        public Dictionary<string, string>? CookieKeys { get; set; }
    }

    /// <summary>Папки браузерного движка профилей без пароля (относительно Store.WebDataDir).</summary>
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

    /// <summary>Ждёт, пока браузерные движки всех профилей прежнего запуска отпустят свои папки (до <paramref name="timeout"/>).</summary>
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

    /// <summary>Ждёт, пока браузерный движок отпустит файл блокировки своей папки.</summary>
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

    /// <summary>Сохраняет всё в архив. <paramref name="progress"/> получает (сколько байт уже сохранено, сколько всего).</summary>
    public static void Export(string zipPath, Action<long, long>? progress = null)
    {
        var tmp = zipPath + ".part";
        if (File.Exists(tmp)) File.Delete(tmp);
        // Сначала список файлов — чтобы показывать, сколько осталось.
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
                    // «Быстрое» сжатие: в разы быстрее «оптимального», а данные сайтов и так в основном уже сжаты.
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
                catch (IOException ex) { Journal.Log(ex); }   // занятый файл пропускаем, остальное сохраняем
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
        // Что было до импорта: папки, которых не было, после неудачи просто убираются; отложенные — возвращаются.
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
            // Возвращаем всё как было. Папку удаляем, только если её содержимое — от импорта: она была отложена или её не было.
            var problems = new List<string>();
            var dirs = new[] { Store.Dir, Store.WebDataDir };
            for (var i = 0; i < dirs.Length; i++)
            {
                var backup = moved.FirstOrDefault(m => m.Dir == dirs[i]).Backup;
                if (backup == null && existed[i]) continue; // не отложена — это прежние данные, не трогаем
                if (!Retry(() => { if (Directory.Exists(dirs[i])) Directory.Delete(dirs[i], recursive: true); }))
                {
                    problems.Add(dirs[i]);
                    continue;
                }
                if (backup != null && !Retry(() => Directory.Move(backup, dirs[i]))) problems.Add(backup);
            }
            if (problems.Count > 0)
                throw new IOException("Импорт не удался, и прежние данные не вернулись на место сами. Они целы и лежат в: " +
                                      string.Join("; ", moved.Select(m => m.Backup)) + ". Ошибка импорта: " + ex.Message, ex);
            throw;
        }
        return moved.Count > 0 && moved[0].Dir == Store.Dir ? roamingBackup : localBackup;
    }

    /// <summary>Повторяет действие с файлами, пока его не перестанут блокировать (до ~5 с). false — так и не вышло.</summary>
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

    // ───────────────────────────── внутреннее ─────────────────────────────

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
                // Профили старых версий (у каждого приложения был свой) больше не используются.
                if (browser && name.StartsWith("WV2Profile_s_", StringComparison.OrdinalIgnoreCase)) continue;
                // Копии данных, отложенные прошлым импортом.
                if (name.Contains(".before-import-")) continue;
                // Рабочие папки открытых профилей с паролем: при экспорте программа закрыта, и они уже запечатаны.
                if (browser && name.StartsWith(ProfileStore.WorkPrefix) && Path.GetFileName(dir) == "Profiles") continue;
                // Папки инкогнито: если остались после сбоя, их данных нет ни в одном профиле.
                if (browser && dir == rootFull && name.Equals(IncognitoFolders.RootName, StringComparison.OrdinalIgnoreCase)) continue;
                // Уже запечатанные папки, которые не успели удалиться.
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
