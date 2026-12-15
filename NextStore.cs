using System.IO;

namespace MyBrowser.Next;

/// <summary>
/// Переезд с WPF-версии (этап 17 плана): новая версия работает на тех же данных (<c>%APPDATA%\MyBrowser</c>,
/// <c>%LOCALAPPDATA%\MyBrowser</c>). Перед первым запуском один раз делается резервная копия рядом —
/// <c>MyBrowser.backup-wpf</c> в обеих папках (без кэшей движка), чтобы можно было вернуться.
/// </summary>
public static class NextStore
{
    private static string Marker => Path.Combine(Store.Dir, "winui3-backup.txt");

    private static string BackupOf(string dir) => dir.TrimEnd('\\', '/') + ".backup-wpf";

    /// <summary>Резервная копия уже сделана (или данных ещё нет — делать нечего).</summary>
    public static bool IsBackedUp => File.Exists(Marker) || !Directory.Exists(Store.Dir);

    /// <summary>Один раз копирует данные в резервные папки. Идёт в фоне; запускается раньше, чем программа что-то прочитает.</summary>
    public static Task EnsureBackupAsync() => IsBackedUp ? Task.CompletedTask : Task.Run(Backup);

    private static void Backup()
    {
        var skipped = new List<string>();
        CopyTree(Store.Dir, BackupOf(Store.Dir), browser: false, skipped);
        CopyTree(Store.WebDataDir, BackupOf(Store.WebDataDir), browser: true, skipped);
        File.WriteAllText(Marker,
            $"Резервная копия данных WPF-версии сделана {DateTime.Now:yyyy-MM-dd HH:mm:ss}: {BackupOf(Store.Dir)} и {BackupOf(Store.WebDataDir)}. " +
            $"Не удалось прочитать файлов: {skipped.Count}.\r\n" +
            "Удалите этот файл, чтобы при следующем запуске скопировать данные заново (прежняя копия будет перезаписана).\r\n" +
            string.Concat(skipped.Select(f => f + "\r\n")));
    }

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
                if (name.Contains(".before-import-") || name.EndsWith(".backup-wpf", StringComparison.OrdinalIgnoreCase)) continue;
                pending.Push((sub, Path.Combine(dst, name)));
            }
            foreach (var file in Directory.GetFiles(src))
            {
                var name = Path.GetFileName(file);
                if (SkipFiles.Contains(name) || name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase)) continue;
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
