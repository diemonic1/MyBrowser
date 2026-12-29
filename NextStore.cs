using System.IO;

namespace MyBrowser.Next;

/// <summary>
/// Moving from the WPF version (stage 17 of the plan): the new version works on the same data (<c>%APPDATA%\MyBrowser</c>,
/// <c>%LOCALAPPDATA%\MyBrowser</c>). Before the first launch a backup is made once next to them:
/// <c>MyBrowser.backup-wpf</c> in both folders (without engine caches), so that one can go back.
/// </summary>
public static class NextStore
{
    private static string Marker => Path.Combine(Store.Dir, "winui3-backup.txt");

    private static string BackupOf(string dir) => dir.TrimEnd('\\', '/') + ".backup-wpf";

    /// <summary>The backup is already made (or there is no data yet, nothing to do).</summary>
    public static bool IsBackedUp => File.Exists(Marker) || !Directory.Exists(Store.Dir);

    /// <summary>Copies the data into the backup folders once. Runs in the background; started before the program reads anything.</summary>
    public static Task EnsureBackupAsync() => IsBackedUp ? Task.CompletedTask : Task.Run(Backup);

    private static void Backup()
    {
        var skipped = new List<string>();
        CopyTree(Store.Dir, BackupOf(Store.Dir), browser: false, skipped);
        CopyTree(Store.WebDataDir, BackupOf(Store.WebDataDir), browser: true, skipped);
        File.WriteAllText(Marker,
            $"Backup of the WPF version data made {DateTime.Now:yyyy-MM-dd HH:mm:ss}: {BackupOf(Store.Dir)} and {BackupOf(Store.WebDataDir)}. " +
            $"Files that could not be read: {skipped.Count}.\r\n" +
            "Delete this file to copy the data again on the next launch (the previous copy will be overwritten).\r\n" +
            string.Concat(skipped.Select(f => f + "\r\n")));
    }

    /// <summary>Engine caches and service files are not copied (the same list as in the DataTransfer export).</summary>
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

    /// <param name="skipped">Receives the files that could not be read.</param>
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
                    // The old version may be running: its engine holds files open, we read without getting in its way.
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
