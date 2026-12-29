using System.IO;

namespace MyBrowser;

/// <summary>
/// Engine folders that WebView2 is opening right now. A page is connecting, but there is no engine process or its <c>lockfile</c> yet: judging by the disk the folder
/// looks free, and it would be sealed or deleted a moment before the engine starts writing into it. So "is the folder free" is asked
/// here, not only of the lockfile. May be called from any thread.
/// </summary>
public static class EngineFolders
{
    private static readonly Dictionary<string, int> Opening = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>WebView2 started opening the folder; when done (however it ended), release what was returned.</summary>
    public static IDisposable Open(string folder)
    {
        folder = Normal(folder);
        lock (Opening) Opening[folder] = Opening.GetValueOrDefault(folder) + 1;
        return new Use(folder);
    }

    public static bool IsOpening(string folder)
    {
        folder = Normal(folder);
        lock (Opening) return Opening.ContainsKey(folder);
    }

    /// <summary>
    /// Waits until the folder is no longer being opened and the engine releases it, no longer than <paramref name="timeout"/>. false: busy or unknown,
    /// it must not be sealed, encrypted or deleted.
    /// </summary>
    public static bool WaitReleased(string folder, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (IsOpening(folder))
        {
            if (DateTime.UtcNow > until) return false;
            Thread.Sleep(50);
        }
        return DataTransfer.WaitForBrowserExit(Path.Combine(folder, "EBWebView", "lockfile"), until - DateTime.UtcNow) && !IsOpening(folder);
    }

    /// <summary>Nobody is opening the folder any more. No limit: only for work that is finished in the background.</summary>
    public static async Task OpenedAsync(string folder)
    {
        while (IsOpening(folder)) await Task.Delay(200).ConfigureAwait(false);
    }

    private static string Normal(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private sealed class Use(string folder) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Opening)
                if (--Opening[folder] == 0) Opening.Remove(folder);
        }
    }
}

/// <summary>Cleanup that must not be abandoned halfway.</summary>
public static class Steps
{
    /// <summary>All steps in order: an error in one goes to the log, the rest are run.</summary>
    public static void Each(params Action[] steps)
    {
        foreach (var step in steps)
            try { step(); }
            catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Waits no longer than <paramref name="limit"/>; false: gave up waiting. An error of the work itself does not come out here: whoever started the work logs it.</summary>
    public static async Task<bool> WithinAsync(Task work, TimeSpan limit) => await Task.WhenAny(work, Task.Delay(limit)) == work;
}
