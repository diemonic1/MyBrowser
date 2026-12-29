using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Template of an incognito engine folder: the allowed extensions are already installed in it, and no site has ever been opened in it. A session takes a
/// copy of it (<see cref="Take"/>) and is then deleted entirely: nothing goes back into the template, so there is nothing to scrub out of it.
/// Without a template the extensions would be installed anew every session: with an ad blocker that is 15 seconds and welcome pages.
/// <para>
/// Each profile without a password has its own; a password-protected profile has none: it would reveal which extensions it has. A spare copy lies next to it, a
/// session takes it at once, without copying. Both are prepared in an ordinary incognito folder (<c>i-…</c>) and put in place as a whole: there are no
/// half-made ones. The methods are not for the UI thread.
/// </para>
/// </summary>
public static class IncognitoTemplate
{
    /// <summary>What is in the template: extensions (id → loaded copy, <see cref="ExtensionProfileState.Folder"/>) and the version of the engine that made it.</summary>
    public sealed record Contents(Dictionary<string, string> Extensions, string Engine)
    {
        /// <summary>Made by this engine and with exactly these extensions: nothing to update.</summary>
        public bool Matches(IReadOnlyDictionary<string, string> extensions, string engine) =>
            Engine == engine && Extensions.Count == extensions.Count && Extensions.All(x => extensions.TryGetValue(x.Key, out var folder) && folder == x.Value);
    }

    private const string Prefix = "t-", SparePrefix = "s-";
    private const string ContentsFile = "template.json", EngineDir = "EBWebView";

    /// <summary>The template is not replaced or deleted while a copy is being taken from it.</summary>
    private static readonly object Gate = new();

    /// <summary>The engine creates caches by itself, and every extra file in an EFS folder costs opening time. ScriptCache holds the extensions' service workers themselves, it is needed.</summary>
    private static readonly HashSet<string> Caches = new(DataTransfer.SkipDirs.Where(d => d != "ScriptCache"), StringComparer.OrdinalIgnoreCase);

    internal static string PathOf(string profileId) => Path.Combine(IncognitoFolders.Root, Prefix + profileId);
    internal static string SparePathOf(string profileId) => Path.Combine(IncognitoFolders.Root, SparePrefix + profileId);

    /// <summary>What is in the profile's template; null: there is none.</summary>
    public static Contents? Read(string profileId) => ReadFrom(PathOf(profileId));

    private static Contents? ReadFrom(string folder)
    {
        try
        {
            var file = Path.Combine(folder, ContentsFile);
            return File.Exists(file) && Directory.Exists(Path.Combine(folder, EngineDir))
                && JsonSerializer.Deserialize<Contents>(File.ReadAllText(file)) is { Extensions: not null, Engine: not null } c ? c : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { Journal.Log(ex); return null; }
    }

    /// <summary>
    /// Puts a copy of the template into a new session folder (<see cref="IncognitoFolders.Create"/>, the engine has not been started in it yet). On failure the folder
    /// stays like new: the session installs the extensions itself.
    /// </summary>
    /// <param name="allowed">Allowed extensions (ids). If the template has another one, it is not taken: otherwise that one would get to run.</param>
    /// <param name="useSpare">Take the spare copy if there is one; false: it stays.</param>
    /// <returns>What is in the folder now; null: there is no suitable template.</returns>
    public static Contents? Take(string profileId, string folder, IReadOnlyCollection<string>? allowed, bool useSpare = true)
    {
        if (!IncognitoFolders.IsOurs(folder)) return null;
        lock (Gate)
        {
            if (Read(profileId) is not { } contents || allowed != null && contents.Extensions.Keys.Except(allowed).Any()) return null;
            var target = Path.Combine(folder, EngineDir);
            try
            {
                if (Directory.Exists(target)) Directory.Delete(target, true);
                var spare = SparePathOf(profileId);
                if (useSpare && ReadFrom(spare) != null)
                {
                    Directory.Move(Path.Combine(spare, EngineDir), target); // from this moment there is no spare: two sessions will not get the same one
                    ProfileVault.DeleteFolder(spare);
                }
                else Copy(Path.Combine(PathOf(profileId), EngineDir), target);
                return contents;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or AggregateException)
            {
                Journal.Log(ex);
                ProfileVault.DeleteFolder(target);
                EngineSettings.StayOutOfBackground(folder);
                return null;
            }
        }
    }

    private static void Copy(string from, string to)
    {
        Directory.CreateDirectory(to);
        foreach (var dir in Directory.GetDirectories(from, "*", SearchOption.AllDirectories)) Directory.CreateDirectory(Path.Combine(to, Path.GetRelativePath(from, dir)));
        // In an EFS folder creating a file is expensive, not writing it, hence many threads (docs/ARCHITECTURE.md, item 60). File.Copy copies such files twice as slowly again.
        Parallel.ForEach(Directory.GetFiles(from, "*", SearchOption.AllDirectories), new ParallelOptions { MaxDegreeOfParallelism = 16 }, file =>
        {
            using var input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 1);
            using var output = new FileStream(Path.Combine(to, Path.GetRelativePath(from, file)), FileMode.CreateNew, FileAccess.Write, FileShare.None, 1);
            input.CopyTo(output, 1 << 20);
        });
    }

    /// <summary>
    /// The folder <paramref name="folder"/>, where extensions were installed and no site was opened, becomes the profile's template; the previous one
    /// is deleted together with the spare copy. The engine has already released the folder.
    /// </summary>
    /// <param name="allowed">The profile still exists and has no password. Asked under the lock: a removal (<see cref="Remove"/>) cannot slip past.</param>
    /// <returns>It was put in place. If not, the folder must be deleted.</returns>
    public static bool Publish(string folder, string profileId, Contents contents, Func<bool> allowed)
    {
        if (!IncognitoFolders.IsOurs(folder)) return false;
        foreach (var dir in Directory.GetDirectories(folder, "*", SearchOption.AllDirectories))
            if (Caches.Contains(Path.GetFileName(dir)) && Directory.Exists(dir)) Directory.Delete(dir, true);
        foreach (var file in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
            if (Path.GetFileName(file) is "LOG" or "LOG.old" || DataTransfer.SkipFiles.Contains(Path.GetFileName(file))) File.Delete(file);
        lock (Gate)
        {
            if (!allowed()) return false;
            Remove(profileId);
            return Place(folder, PathOf(profileId), contents);
        }
    }

    /// <summary>Prepares the spare copy through the folder <paramref name="folder"/>. If there already is one or there is nothing to copy from, does nothing.</summary>
    /// <returns>The folder was put in place. If not, it must be deleted.</returns>
    public static bool Refill(string profileId, string folder, Func<bool> allowed)
    {
        lock (Gate)
        {
            if (!allowed() || Read(profileId) == null || ReadFrom(SparePathOf(profileId)) != null) return false;
            ProfileVault.DeleteFolder(SparePathOf(profileId)); // a leftover, if any
            IncognitoFolders.Create(folder, IncognitoStorage.TempFolder);
            return Take(profileId, folder, allowed: null, useSpare: false) is { } contents && Place(folder, SparePathOf(profileId), contents);
        }
    }

    private static bool Place(string folder, string target, Contents contents)
    {
        if (Directory.Exists(target)) return false; // the previous one was not deleted
        using (var stream = File.Create(Path.Combine(folder, ContentsFile)))
        {
            JsonSerializer.Serialize(stream, contents);
            stream.Flush(flushToDisk: true);
        }
        Directory.Move(folder, target);
        return true;
    }

    /// <summary>The profile is being deleted, is given a password, or no extension is allowed in incognito any more.</summary>
    public static void Remove(string profileId)
    {
        lock (Gate)
            foreach (var folder in new[] { PathOf(profileId), SparePathOf(profileId) })
            {
                if (!Directory.Exists(folder)) continue;
                // Not everything may get deleted: the leftover will no longer be considered a template.
                try { File.Delete(Path.Combine(folder, ContentsFile)); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Journal.Log(ex); }
                ProfileVault.DeleteFolder(folder);
            }
    }

    /// <summary>At startup: remove templates of profiles that no longer exist or now have a password.</summary>
    /// <param name="keep">Ids of profiles without a password.</param>
    public static void CleanUp(IReadOnlyCollection<string> keep)
    {
        try
        {
            if (!Directory.Exists(IncognitoFolders.Root)) return;
            foreach (var folder in Directory.GetDirectories(IncognitoFolders.Root))
            {
                var name = Path.GetFileName(folder);
                if (!name.StartsWith(Prefix, StringComparison.Ordinal) && !name.StartsWith(SparePrefix, StringComparison.Ordinal)) continue;
                if (new DirectoryInfo(folder).Attributes.HasFlag(FileAttributes.ReparsePoint)) continue; // a link to someone else's place
                if (!keep.Contains(name[Prefix.Length..])) Remove(name[Prefix.Length..]);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Journal.Log(ex); }
    }
}
