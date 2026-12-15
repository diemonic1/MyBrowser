using System.IO;

namespace MyBrowser.Next;

/// <summary>
/// Данные новой версии, пока она витрина (этапы 0–2 плана). Настоящие папки MyBrowser не трогаются:
/// при первом запуске настройки и профиль браузера (входы в аккаунты) копируются в свои папки
/// <c>%APPDATA%\MyBrowser.Next</c> и <c>%LOCALAPPDATA%\MyBrowser.Next</c>, дальше работа идёт с копией.
/// Старая версия при этом работает как раньше.
/// </summary>
public static class NextStore
{
    public static string OldDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyBrowser");

    public static string OldWebDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyBrowser");

    public static string Dir => Store.Dir;

    public static string WebDataDir => Store.WebDataDir;

    /// <summary>
    /// Общее ядро (Store) работает с папками MyBrowser.Next, а не MyBrowser: срабатывает при загрузке сборки —
    /// раньше любого обращения к данным, поэтому настоящие данные задеть нельзя.
    /// </summary>
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void UseOwnFolder() => Store.FolderName = "MyBrowser.Next";

    private static string SeedMarker => Path.Combine(Dir, "copied-from-MyBrowser.txt");

    public static bool IsSeeded => File.Exists(SeedMarker);

    /// <summary>Кэши и служебные файлы движка — не копируются (тот же список, что у экспорта DataTransfer).</summary>
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "GraphiteDawnCache", "DawnCache",
        "DawnGraphiteCache", "DawnWebGPUCache", "GPUPersistentCache", "Crashpad", "component_crx_cache",
        "extensions_crx_cache", "Local Traces", "Safe Browsing", "optimization_guide_model_store", "ScriptCache",
    };

    private static readonly HashSet<string> SkipFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "lockfile", "BrowserMetrics-spare.pma",
    };

    /// <summary>Один раз копирует настройки и профиль браузера из старой версии. Идёт в фоне, интерфейс не ждёт.</summary>
    public static Task EnsureSeededAsync() => IsSeeded ? Task.CompletedTask : Task.Run(Seed);

    /// <summary>
    /// Входы и данные сайтов дополнительного профиля (его папка движка) копируются при первом открытии этого профиля:
    /// папки большие, а нужны не все.
    /// </summary>
    public static Task EnsureProfileSeededAsync(ProfileInfo p)
    {
        var to = ProfileStore.PlainWebDir(p);
        if (p.IsDefault || Directory.Exists(to)) return Task.CompletedTask;
        var from = Path.Combine(OldWebDataDir, Path.GetRelativePath(WebDataDir, to));
        return Directory.Exists(from) ? Task.Run(() => CopyTree(from, to, browser: true, new List<string>())) : Task.CompletedTask;
    }

    private static void Seed()
    {
        Directory.CreateDirectory(Dir);
        Directory.CreateDirectory(WebDataDir);
        var skipped = new List<string>();
        CopyTree(OldDir, Dir, browser: false, skipped);
        CopyTree(Path.Combine(OldWebDataDir, "WebView2"), Path.Combine(WebDataDir, "WebView2"), browser: true, skipped);
        File.WriteAllText(SeedMarker,
            $"Скопировано из MyBrowser {DateTime.Now:yyyy-MM-dd HH:mm:ss}. Не удалось прочитать файлов: {skipped.Count}.\r\n" +
            "Удалите этот файл, чтобы при следующем запуске скопировать данные заново.\r\n" +
            string.Concat(skipped.Select(f => f + "\r\n")));
    }

    /// <param name="skipped">Сюда — файлы, которые прочитать не удалось.</param>
    private static void CopyTree(string from, string to, bool browser, List<string> skipped)
    {
        if (!Directory.Exists(from)) return;
        var pending = new Stack<(string From, string To)>();
        pending.Push((from, to));
        while (pending.Count > 0)
        {
            var (src, dst) = pending.Pop();
            Directory.CreateDirectory(dst);
            foreach (var sub in Directory.GetDirectories(src))
            {
                var name = Path.GetFileName(sub);
                if (browser && SkipDirs.Contains(name)) continue;
                if (name.Contains(".before-import-")) continue;
                pending.Push((sub, Path.Combine(dst, name)));
            }
            foreach (var file in Directory.GetFiles(src))
            {
                var name = Path.GetFileName(file);
                if (SkipFiles.Contains(name) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
                // Журналы старой версии (errors.log и т. п.) не переносятся: у новой свои.
                if (!browser && name.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    // Старая версия может быть запущена: её движок держит файлы открытыми, читаем не мешая ему.
                    using var input = new FileStream(file, FileMode.Open, FileAccess.Read,
                        FileShare.ReadWrite | FileShare.Delete);
                    using var output = new FileStream(Path.Combine(dst, name), FileMode.Create, FileAccess.Write);
                    input.CopyTo(output);
                }
                catch (IOException) { skipped.Add(file); }
                catch (UnauthorizedAccessException) { skipped.Add(file); }
            }
        }
    }
}
