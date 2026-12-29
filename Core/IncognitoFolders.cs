using System.Security.Cryptography;

namespace MyBrowser;

/// <summary>How the engine stores incognito pages. Chosen at the start of a session and unchanged until its end.</summary>
public enum IncognitoStorage
{
    /// <summary>WebView2 private mode: pages are only in the engine's memory. Extensions do not work in it.</summary>
    Private,
    /// <summary>An ordinary engine profile in a temporary folder under EFS: needed when an extension is allowed in incognito. The folder is deleted after the session.</summary>
    TempFolder,
}

/// <summary>
/// Incognito engine folders: each session has its own, <c>Store.WebDataDir\Incognito\i-…</c>, with templates next to them (<see cref="IncognitoTemplate"/>). Deleted after the engine closes, those left over
/// (the program closed before the engine finished) at the next start. Not included in export (<see cref="DataTransfer"/>).
/// </summary>
public static class IncognitoFolders
{
    public const string RootName = "Incognito";
    private const string Prefix = "i-";

    public static string Root => Path.Combine(Store.WebDataDir, RootName);

    /// <summary>Private mode is more reliable (pages never reach the disk), but extensions do not run in it.</summary>
    public static IncognitoStorage Choose(bool anyExtensionAllowed) => anyExtensionAllowed ? IncognitoStorage.TempFolder : IncognitoStorage.Private;

    /// <summary>A place for a new session's folder; it does not exist on disk yet.</summary>
    public static string NewPath() => Path.Combine(Root, Prefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());

    /// <summary>Creates the session folder. A temporary one is covered by EFS before the engine's first file, like profile work folders.</summary>
    public static void Create(string folder, IncognitoStorage storage, Action<string>? protect = null)
    {
        if (storage == IncognitoStorage.TempFolder)
        {
            (protect ?? ProfileVault.PrepareWorkFolder)(folder);
            EngineSettings.StayOutOfBackground(folder);
        }
        else Directory.CreateDirectory(folder);
    }

    /// <summary>An incognito session folder: both the name and the place are ours; the cleanup does not touch anything else.</summary>
    public static bool IsOurs(string folder)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        var name = Path.GetFileName(full);
        return name.Length == Prefix.Length + 16 && name.StartsWith(Prefix, StringComparison.Ordinal)
            && name.AsSpan(Prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0
            && string.Equals(Path.GetDirectoryName(full), Path.GetFullPath(Root), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Deletes the session folder if the engine has released it (waits up to <paramref name="wait"/>). Not from the UI thread.</summary>
    /// <returns>The folder is gone.</returns>
    public static bool Remove(string folder, TimeSpan wait)
    {
        if (!IsOurs(folder)) return false;
        if (!Directory.Exists(folder)) return true;
        // A link to another place instead of a folder: we would delete someone else's data.
        if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)) return false;
        if (!EngineFolders.WaitReleased(folder, wait)) return false;
        ProfileVault.DeleteFolder(folder);
        return !Directory.Exists(folder);
    }

    /// <summary>Folders left from previous runs: the engine might still have been exiting when the program quit.</summary>
    /// <param name="keep">Folders of this run: incognito may have been opened before the cleanup got here.</param>
    public static void CleanUp(Func<string, bool>? keep = null, TimeSpan? wait = null)
    {
        try
        {
            if (!Directory.Exists(Root)) return;
            foreach (var folder in Directory.GetDirectories(Root))
                if (keep?.Invoke(folder) != true) Remove(folder, wait ?? TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Journal.Log(ex); }
    }
}
