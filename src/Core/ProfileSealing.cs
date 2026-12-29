namespace MyBrowser;

/// <summary>
/// Password-protected profiles: while a profile is open (<see cref="OpenedVault"/>), its engine works in the work folder <c>Profiles\w-*</c> (<see cref="WorkFolder"/>); when the profile
/// is left, the folder is sealed into an encrypted file, when entered, unpacked. Both happen in the background, the UI does not wait.
/// A program crash is covered by the guard (<see cref="ProfileRecovery"/>). Called from the UI thread.
/// </summary>
public static class ProfileSealing
{
    /// <summary>A closing profile: its data is written; its engine has exited and the folder is sealed.</summary>
    private sealed record Leaving(Task Saved, Task Sealed);

    /// <summary>Profiles that were left (id → what is still being done).</summary>
    private static readonly Dictionary<string, Leaving> Sealing = new();

    /// <summary>Folders that could not be sealed (id → folder): they hold fresh data, sealing is repeated before the next opening.</summary>
    private static readonly Dictionary<string, WorkFolder> Failed = new();

    public static bool IsBusy(ProfileInfo p) => Sealing.TryGetValue(p.Id, out var t) && !t.Sealed.IsCompleted;

    public static bool SealFailed(string id)
    {
        lock (Failed) return Failed.ContainsKey(id);
    }

    public static IEnumerable<string> PendingIds => Sealing.Keys.ToList();

    /// <summary>A password-protected profile has already been closed in this run: exit waits for sealing and writes what was not written.</summary>
    public static bool Used { get; private set; }

    /// <summary>
    /// The profile was left and its pages closed: in the background wait for the engine, write the vault and seal the work folder (with the public key, no
    /// password needed). If the folder was still being unpacked, unpacking is abandoned and the archive stays as before.
    /// </summary>
    /// <param name="engineGone">The engine has exited (or never started).</param>
    public static void Start(OpenedVault vault, Task engineGone)
    {
        if (!vault.End()) return;
        var (p, files, work) = (vault.Profile, vault.Files, vault.Work);
        PrivateJournal.Closing(files);
        Used = true;
        work.Leave();
        var saved = Task.Run(async () =>
        {
            files.Flush(); // tabs and bookmarks go to disk at once, without waiting for the engine
            try { await engineGone; } catch (Exception ex) { PrivateJournal.LogGeneral("Waiting for the engine of a closed profile", ex); }
            OpenTrace.Step("previous profile: engine exited (in background)");
            PrivateJournal.Closed(files);
            files.Close(); // if not written, the data is not lost: VaultFiles keeps it and retries the write
        });
        var done = Task.Run(async () =>
        {
            try
            {
                await saved;
                await work.SealAsync(EngineWait);
                OpenTrace.Step("previous profile sealed (in background)");
            }
            catch (Exception ex)
            {
                PrivateJournal.LogGeneral("A password-protected profile was not sealed", ex);
                lock (Failed) Failed[p.Id] = work;
                if (EngineFolders.IsOpening(work.Path)) _ = SealLaterAsync(p.Id, work);
                throw;
            }
        });
        _ = done.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // the error is already in the log
        Sealing[p.Id] = new(saved, done);
    }

    /// <summary>
    /// The page took longer to connect than sealing waited: whether the engine would start was unknown. Once it is known, the folder is sealed by itself and does not
    /// lie decrypted until the next opening. If the program closes earlier, the guard seals it.
    /// </summary>
    private static async Task SealLaterAsync(string id, WorkFolder work)
    {
        try
        {
            await EngineFolders.OpenedAsync(work.Path).ConfigureAwait(false);
            await work.SealAsync(EngineWait).ConfigureAwait(false);
            lock (Failed) if (Failed.GetValueOrDefault(id) == work) Failed.Remove(id);
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("A password-protected profile was not sealed even after waiting for the page", ex); }
    }

    /// <summary>Waits for the profile to be sealed; false: not sealed (the work folder remains).</summary>
    public static async Task<bool> WaitAsync(string id)
    {
        if (Sealing.TryGetValue(id, out var leaving))
        {
            try { await leaving.Sealed; } catch { /* the error is already in the log, the folder is in Failed */ }
            // While we waited, the profile might have been opened and closed once more, that record is left alone.
            if (Sealing.TryGetValue(id, out var now) && now == leaving) Sealing.Remove(id);
        }
        return !SealFailed(id); // failed at once but sealed since then (SealLaterAsync), all is well
    }

    /// <summary>Waits for sealing; if the previous one failed, tries again. false: the profile must not be opened or modified now.</summary>
    public static async Task<bool> EnsureAsync(ProfileInfo p)
    {
        if (await WaitAsync(p.Id)) return true;
        WorkFolder? work;
        lock (Failed) Failed.TryGetValue(p.Id, out work);
        if (work == null) return true; // sealed just now
        // A file is usually held by an engine process that has not closed yet: several attempts with a pause.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await work.SealAsync(TimeSpan.FromSeconds(Math.Min(5, EngineWait.TotalSeconds)));
                lock (Failed) Failed.Remove(p.Id);
                return true;
            }
            catch (Exception ex)
            {
                if (attempt == 3) { PrivateJournal.LogGeneral("A password-protected profile was not sealed on retry", ex); return false; }
                await Task.Delay(2000 * attempt);
            }
        }
        return false;
    }

    /// <summary>
    /// Opens the encrypted files of the profile (settings, bookmarks, tabs, history); null: failed. If the profile was just left,
    /// waits for its data to be written, but not for the engine or for sealing.
    /// </summary>
    public static async Task<VaultFiles?> OpenFilesAsync(ProfileInfo p, byte[] key)
    {
        try
        {
            // It is still decrypted: a second set of files of the same profile would be written in a race with the first.
            if (OpenedVault.IsOpen(p.Id)) throw new InvalidOperationException(L.T("profiles.already_open"));
            if (Sealing.TryGetValue(p.Id, out var leaving))
                try { await leaving.Saved; } catch { /* what was not written stayed in memory, VaultFiles.Open will take it */ }
            return await Task.Run(() => VaultFiles.Open(p, key));
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Data of a password-protected profile could not be opened", ex);
            return null;
        }
    }

    /// <summary>Starts unpacking the profile engine into a new work folder, after the previous session is sealed.</summary>
    internal static WorkFolder Unpack(ProfileInfo p, byte[] key) => WorkFolder.Open(p, key, EnsureAsync(p), StartGuard, Protect);

    /// <summary>In tests: without the guard, without EFS and with a short wait for the engine.</summary>
    internal static Action<string>? StartGuard { get; set; } = ProfileRecovery.StartGuard;
    internal static Action<string>? Protect { get; set; }
    internal static TimeSpan EngineWait { get; set; } = TimeSpan.FromSeconds(30);
}
