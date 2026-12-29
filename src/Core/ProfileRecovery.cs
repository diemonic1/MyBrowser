using System.Diagnostics;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Protection of password-protected profile data when the program crashes. While the profile is open, its browser engine works in a work
/// folder. If the program ended abnormally, the folder is sealed into recovery.vault by the guard (a separate process
/// "MyBrowser.exe --guard"), and if it did not manage to (power off), by the next start, before everything else.
/// At the next login into the profile recovery.vault becomes the main copy, the session data is not lost.
/// </summary>
public static class ProfileRecovery
{
    /// <summary>Only one process (guard or startup) may seal one folder.</summary>
    public static IDisposable Lock(string work)
    {
        var m = new Mutex(false, @"Local\MyBrowser.Seal." + Path.GetFileName(work));
        try { m.WaitOne(); } catch (AbandonedMutexException) { /* the previous owner crashed, the mutex is ours */ }
        return new Releaser(m);
    }

    private sealed class Releaser(Mutex m) : IDisposable
    {
        public void Dispose() { try { m.ReleaseMutex(); } catch { /* not ours */ } m.Dispose(); }
    }

    public static void StartGuard(string work)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            Process.Start(new ProcessStartInfo(exe)
            {
                ArgumentList = { "--guard", Environment.ProcessId.ToString(), work },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Guard: waits for the program to end; if a work folder remains, seals it.</summary>
    public static void RunGuard(int pid, string work)
    {
        Process? main = null;
        try { main = Process.GetProcessById(pid); } catch { /* already ended */ }
        while (Directory.Exists(work))
        {
            if (main == null || main.WaitForExit(1000)) break;
        }
        if (!Directory.Exists(work)) return;
        // The program ended but the folder remained: a normal exit would have sealed it. Wait for the engine to release the files.
        if (main != null)
        {
            // A normal exit might just have been sealing it, let it finish.
            Thread.Sleep(1500);
            if (!Directory.Exists(work)) return;
        }
        SealOrphan(work, EngineWait, [], guard: true);
    }

    /// <summary>
    /// Program start: seal work folders left after a crash and finish deleting already sealed ones
    /// (with the ProfileVault.SealedPrefix prefix, they are not sealed again). May wait up to a minute per profile for the engine.
    /// </summary>
    public static void SealOrphans() => SealOrphans(EngineWait);

    private static readonly TimeSpan EngineWait = TimeSpan.FromSeconds(60);

    internal static void SealOrphans(TimeSpan engineWait)
    {
        try
        {
            if (!Directory.Exists(ProfileStore.WebRoot)) return;
            var held = new HashSet<string>(); // profiles whose folder the engine did not release: do not wait that long a second time
            foreach (var dir in Directory.GetDirectories(ProfileStore.WebRoot, ProfileStore.WorkPrefix + "*")) SealOrphan(dir, engineWait, held);
            foreach (var dir in Directory.GetDirectories(ProfileStore.WebRoot, ProfileVault.SealedPrefix + "*")) ProfileVault.DeleteFolder(dir);
            foreach (var f in Directory.GetFiles(ProfileStore.WebRoot, "*.vault.tmp"))
                try { File.Delete(f); } catch (Exception ex) { Journal.Log(ex); }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>The same in the background, so as not to hold the UI thread.</summary>
    public static Task SealOrphansAsync() => Task.Run(SealOrphans);

    /// <param name="guard">Called by the guard: the program may have been started again, so it touches only the session of its own folder, if there is no newer one.</param>
    private static void SealOrphan(string work, TimeSpan engineWait, HashSet<string> held, bool guard = false)
    {
        try
        {
            using (Lock(work))
            {
                if (!Directory.Exists(work)) return;
                // The folder was sealed but not yet deleted: it is a leftover, sealing it would overwrite the real data.
                if (File.Exists(Path.Combine(work, ProfileVault.SealedMarker))) { ProfileVault.DeleteFolder(work); return; }
                // The program crashed in the middle of unpacking: the folder has not all the data and there is no new data, the engine has not run in it yet. The archive is intact.
                if (File.Exists(Path.Combine(work, ProfileVault.UnpackingMarker))) { ProfileVault.DeleteSealed(work); return; }
            }
            var id = OwnerOf(work);
            // The settings were not read completely (corrupt or gone): we do not know whose profile this is, the folder is left alone.
            var config = Store.Load(out var state);
            var profile = config.Profiles.FirstOrDefault(p => p.Id == id && p.HasPassword);
            if (profile == null)
            {
                if (state is (StoreState.Ok or StoreState.FromBackup) && id != null && config.Profiles.Count > 0)
                    using (Lock(work)) ProfileVault.DeleteFolder(work); // the profile was deleted or its password removed
                else Journal.Log(new InvalidOperationException("The profile work folder is left as is (unclear whose): " + work));
                return;
            }
            if (guard)
            {
                // The folder list is taken once and before waiting: later the work folder of a just started program would be in it. Older
                // sessions are taken together with their folder: left alone, another time they would land on top of it.
                var left = Leftovers(profile.Id);
                if (left.Count > 0 && SamePath(left[0], work)) SealThese(left, profile.Id, Convert.FromBase64String(profile.Crypto!.PublicKey), profile.CreatedUtc, engineWait);
                return;
            }
            if (held.Contains(profile.Id)) return;
            if (!SealLeftovers(profile.Id, Convert.FromBase64String(profile.Crypto!.PublicKey), profile.CreatedUtc, engineWait)) held.Add(profile.Id);
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("A profile work folder was not sealed", ex); }
    }

    private static bool SamePath(string a, string b) => string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);

    private static string? OwnerOf(string work)
    {
        try
        {
            var owner = Path.Combine(work, ProfileVault.OwnerFile);
            return File.Exists(owner) ? JsonDocument.Parse(File.ReadAllText(owner)).RootElement.GetProperty("Id").GetString() : null;
        }
        catch { return null; /* the mark is corrupt */ }
    }

    /// <summary>Unsealed work folders of the profile, whole ones (without the "sealed" and "not fully unpacked" marks), newest first.</summary>
    internal static List<string> Leftovers(string id)
    {
        if (!Directory.Exists(ProfileStore.WebRoot)) return [];
        return Directory.GetDirectories(ProfileStore.WebRoot, ProfileStore.WorkPrefix + "*")
            .Where(IsWhole).Where(d => OwnerOf(d) == id)
            .OrderByDescending(Directory.GetCreationTimeUtc).ThenByDescending(LastWrite).ToList();
    }

    private static bool IsWhole(string dir) => Directory.Exists(dir)
        && !File.Exists(Path.Combine(dir, ProfileVault.SealedMarker)) && !File.Exists(Path.Combine(dir, ProfileVault.UnpackingMarker));

    /// <summary>The profile has data of a session that never got sealed: it must not be opened, the copy in the archive is older.</summary>
    public static bool HasLeftovers(string id)
    {
        try { return Leftovers(id).Count > 0; }
        catch (Exception ex) { PrivateJournal.LogGeneral("Profile work folders", ex); return false; }
    }

    /// <summary>
    /// Seals into recovery.vault what is left from previous sessions of the profile (it is closed). With several folders the newest is taken: a folder is created
    /// when the profile is opened, so the one created later is newer. Older ones are deleted after that with a log entry; and if time does not tell
    /// which is newer, they are sealed alongside as separate files (<see cref="ProfileStore.OldCopyPath"/>), so that nothing disappears silently.
    /// </summary>
    /// <returns>false: the engine still holds the newest folder, nothing is touched, the profile must not be opened. If it could not be read, an exception.</returns>
    public static bool SealLeftovers(string id, byte[] publicKey, DateTime stamp, TimeSpan engineWait)
    {
        while (Leftovers(id) is { Count: > 0 } left)
            if (SealThese(left, id, publicKey, stamp, engineWait) is { } done) return done;
        return true;
    }

    /// <summary>The same for already known folders, newest first: looks for and touches no others.</summary>
    /// <returns>null: while we waited, another one (guard or startup) sealed the newest, nothing was done.</returns>
    internal static bool? SealThese(List<string> left, string id, byte[] publicKey, DateTime stamp, TimeSpan engineWait)
    {
        var newest = left[0];
        using var lk = Lock(newest);
        if (!IsWhole(newest)) return null;
        if (!Released(newest)) return false;
        // The newest goes last: if interrupted at any step, next time everything repeats from the start, and an old one does not land on top of it.
        foreach (var dir in left.Skip(1).Where(d => !IsClearlyOlder(d, newest)))
        {
            using var other = Lock(dir);
            if (!IsWhole(dir)) continue;
            if (!Released(dir)) return false;
            Journal.LogGeneral("Two work folders of a password-protected profile, time does not tell which is newer: the second is saved as a separate *.old.vault file");
            ProfileVault.SealFolder(dir, ProfileStore.OldCopyPath(id, Path.GetFileName(dir)), publicKey, stamp);
        }
        ProfileVault.SealFolder(newest, ProfileStore.RecoveryVaultPath(id), publicKey, stamp, deleteAfter: false);
        foreach (var dir in left.Skip(1))
        {
            using var other = Lock(dir);
            if (!IsWhole(dir)) continue;
            Journal.LogGeneral("The work folder of an older session of a password-protected profile was deleted: there is a newer one");
            ProfileVault.DeleteSealed(dir);
            if (IsWhole(dir)) return false; // cannot even put the mark, try another time
        }
        ProfileVault.DeleteSealed(newest);
        return true;

        bool Released(string dir)
        {
            if (EngineFolders.WaitReleased(dir, engineWait)) return true;
            Journal.LogGeneral("The work folder of a password-protected profile was not sealed: the engine did not release it. The folder is left until next time");
            return false;
        }
    }

    /// <summary>Created earlier, and its last write is earlier too. If the two disagree (the clock was changed), the order is unclear.</summary>
    private static bool IsClearlyOlder(string dir, string newest)
    {
        var margin = TimeSpan.FromSeconds(2);
        return Directory.GetCreationTimeUtc(newest) - Directory.GetCreationTimeUtc(dir) > margin && LastWrite(newest) - LastWrite(dir) > margin;
    }

    private static DateTime LastWrite(string dir)
    {
        try
        {
            return new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
                .Select(f => f.LastWriteTimeUtc).DefaultIfEmpty().Max();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return default; } // could not find out, the order will be "unclear"
    }
}
