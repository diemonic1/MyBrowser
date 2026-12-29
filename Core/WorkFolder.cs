using System.Security.Cryptography;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Work folder of the engine of an open password-protected profile: from the start of unpacking the archive to sealing it back.
/// The profile's UI opens at once while the folder is prepared in the background (<see cref="Unpacked"/>), so the profile may be left, the program may exit or crash
/// in the middle of unpacking. There is one rule: until the folder is fully unpacked, it holds the mark
/// <see cref="ProfileVault.UnpackingMarker"/>, the engine does not start in it and nobody seals it: it is simply deleted, the archive is intact.
/// </summary>
public sealed class WorkFolder
{
    private readonly string _id;
    private readonly byte[] _publicKey;
    private readonly DateTime _stamp;
    private readonly CancellationTokenSource _leave = new();
    private volatile bool _complete;

    private WorkFolder(ProfileInfo p, string path)
    {
        _id = p.Id;
        _publicKey = Convert.FromBase64String(p.Crypto!.PublicKey);
        _stamp = p.CreatedUtc;
        Path = path;
    }

    public string Path { get; }

    /// <summary>The folder is ready, the engine may work in it. Canceled: the profile was left earlier; error: there is no folder, the archive is untouched.</summary>
    public Task Unpacked { get; private set; } = Task.CompletedTask;

    /// <summary>How much is already unpacked (the profile loading bar).</summary>
    public UnpackProgress Progress { get; } = new();

    /// <summary>The profile opened from a copy rescued after a crash (by the guard or startup).</summary>
    public bool Recovered { get; private set; }

    /// <summary>
    /// Starts unpacking into a new folder. The key is copied and wiped when unpacking ends; the caller wipes its own itself.
    /// </summary>
    /// <param name="previous">Sealing of the previous session: unpacking waits for it, otherwise the old copy would open; false: not sealed, must not be opened.</param>
    /// <param name="guard">Starting the guard: called when the folder with the mark already exists.</param>
    /// <param name="protect">Encrypting the empty folder (in tests without EFS).</param>
    /// <param name="leftoverWait">How long to wait for an engine holding the folder of the previous run.</param>
    public static WorkFolder Open(ProfileInfo p, byte[] privateKey, Task<bool>? previous = null, Action<string>? guard = null, Action<string>? protect = null,
        TimeSpan? leftoverWait = null)
    {
        var name = ProfileStore.WorkPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant();
        var work = new WorkFolder(p, System.IO.Path.Combine(ProfileStore.WebRoot, name));
        var key = privateKey.ToArray();
        work.Unpacked = Task.Run(() => work.UnpackAsync(key, previous, guard, protect ?? ProfileVault.PrepareWorkFolder, leftoverWait ?? TimeSpan.FromSeconds(10)));
        return work;
    }

    private async Task UnpackAsync(byte[] key, Task<bool>? previous, Action<string>? guard, Action<string> protect, TimeSpan leftoverWait)
    {
        var ct = _leave.Token;
        try
        {
            // Without cancellation: whoever waits for this folder must also wait for the previous sealing.
            if (previous != null && !await previous) throw new PreviousSessionException();
            // The previous run of the program might also not have sealed its folder: it holds data newer than the archive, and the copy opened from the archive would later land on top of it.
            if (!ProfileRecovery.SealLeftovers(_id, _publicKey, _stamp, leftoverWait)) throw new PreviousSessionException();
            ct.ThrowIfCancellationRequested();
            var main = ProfileStore.WebVaultPath(_id);
            var recovery = ProfileStore.RecoveryVaultPath(_id);
            var source = File.Exists(recovery) ? recovery : main;
            var marker = System.IO.Path.Combine(Path, ProfileVault.UnpackingMarker);
            Directory.CreateDirectory(Path);
            File.WriteAllText(marker, ""); // before the first file from the archive
            protect(Path);
            guard?.Invoke(Path);
            OpenTrace.Step("engine: unpacking started");
            if (File.Exists(source))
            {
                var stats = ProfileVault.UnpackInto(source, Path, key, ct, Progress);
                OpenTrace.Step($"engine unpacked: {stats.Files} files (up to 64 KB: {stats.Small}), {stats.Bytes / 1048576.0:0.0} MB, {stats.Threads} threads, "
                    + $"disk writes across all threads {stats.DiskTime.TotalMilliseconds:0} ms, archive reading waited for writes {stats.Waited.TotalMilliseconds:0} ms");
                OpenTrace.Step("in the archive: " + stats.Top());
            }
            if (source == recovery)
            {
                // A fresh copy after a crash becomes the main one. If that failed, the profile must not be opened: on close it would outlive the new main one and return on top of it.
                File.Move(recovery, main, overwrite: true);
                ProfileVault.Restamp(main, _stamp);
                Recovered = true;
            }
            // The order matters: first "whose folder", then the mark is removed: from this moment the folder is whole and will be sealed even after a crash.
            // "Whose" goes to disk at once: if power is lost, a folder without it belongs to nobody, and the session would be lost.
            using (var owner = new FileStream(System.IO.Path.Combine(Path, ProfileVault.OwnerFile), FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(owner, new { Id = _id });
                owner.Flush(flushToDisk: true);
            }
            File.Delete(marker);
            _complete = true;
        }
        catch
        {
            ProfileVault.DeleteSealed(Path);
            throw;
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>The profile is being left: unfinished unpacking is abandoned. This does not concern a ready folder.</summary>
    public void Leave() => _leave.Cancel();

    /// <summary>
    /// Seals the folder and deletes it. Called when the pages are closed and the engine has exited. If the folder is not ready, unpacking is abandoned and nothing
    /// is written. If the engine keeps holding the folder longer than <paramref name="engineWait"/> or a file could not be read, an exception: the folder and the old archive are intact.
    /// </summary>
    public async Task SealAsync(TimeSpan engineWait)
    {
        Leave();
        try { await Unpacked.ConfigureAwait(false); }
        catch { return; } // the folder was already deleted by unpacking itself, the archive is untouched
        await Task.Run(() => Seal(engineWait)).ConfigureAwait(false);
    }

    private void Seal(TimeSpan engineWait)
    {
        if (!_complete) return;
        if (!EngineFolders.WaitReleased(Path, engineWait))
            throw new IOException(L.T("profiles.engine_holds_folder"));
        using var lk = ProfileRecovery.Lock(Path);
        if (Directory.Exists(Path)) ProfileVault.SealFolder(Path, ProfileStore.WebVaultPath(_id), _publicKey, _stamp);
    }
}

/// <summary>The previous session of the profile was not sealed: its copy must not be opened, it is older.</summary>
public sealed class PreviousSessionException() : Exception(L.T("profiles.previous_session_not_sealed"));

/// <summary>
/// Where errors go while the program deals with a password-protected profile. Such a profile is open: into its encrypted files. It was left but the engine
/// is still finishing (the next profile is already open): into them too, because there is no telling whose message it is, and another's must not get into the common log.
/// Such a profile is open as tabs in another's window: also into its files, not into the common log.
/// While such a profile is open or closing, error reports are not sent; while incognito is open, neither (<see cref="Incognito"/>).
/// </summary>
public static class PrivateJournal
{
    private static readonly object Lock = new();
    private static VaultFiles? _open;
    /// <summary>Password-protected profiles whose tabs are open in another profile's windows.</summary>
    private static readonly List<VaultFiles> Tabs = new();
    private static readonly List<VaultFiles> Leaving = new();

    /// <summary>A profile was opened (<paramref name="files"/> is null for a profile without a password).</summary>
    public static void Opened(VaultFiles? files)
    {
        lock (Lock)
        {
            _open = files;
            if (files != null) Tabs.Remove(files); // was open as tabs, became the main one
            Apply();
        }
    }

    /// <summary>A password-protected profile was opened as a tab in another profile's window.</summary>
    public static void OpenedInTab(VaultFiles files)
    {
        lock (Lock)
        {
            if (!Tabs.Contains(files)) Tabs.Add(files);
            Apply();
        }
    }

    /// <summary>The profile is being left: pages are still closing, their errors stay in it.</summary>
    public static void Closing(VaultFiles files)
    {
        lock (Lock)
        {
            if (_open == files) _open = null;
            Tabs.Remove(files);
            if (!Leaving.Contains(files)) Leaving.Add(files);
            Apply();
        }
    }

    /// <summary>The engine has exited, there is nothing more to write into this profile. Call before <see cref="VaultFiles.Close"/>.</summary>
    public static void Closed(VaultFiles files)
    {
        lock (Lock)
        {
            if (_open == files) _open = null;
            Tabs.Remove(files);
            Leaving.Remove(files);
            Apply();
        }
    }

    private static bool _incognito;

    /// <summary>An incognito session is running (or its engine is still finishing): error reports are not sent, the log has no addresses or names.</summary>
    public static bool Incognito
    {
        get { lock (Lock) return _incognito; }
        set
        {
            lock (Lock)
            {
                Journal.HideDetails = _incognito = value;
                Apply();
            }
        }
    }

    private static void Apply()
    {
        var on = _open != null || Tabs.Count > 0 || Leaving.Count > 0;
        Journal.Sink = on ? Write : null;
        var paused = on || _incognito;
        if (ErrorReports.Paused != paused) ErrorReports.Paused = paused;
    }

    private static void Write(string text)
    {
        List<VaultFiles> all;
        lock (Lock) all = [.. _open is { } open ? [open] : Array.Empty<VaultFiles>(), .. Tabs, .. Leaving];
        try
        {
            if (all.Count == 0) return; // closed just now
            var to = all[0];
            // There are several password-protected profiles now, and there is no telling whose message it is: details of one are not written into another.
            if (all.Count > 1) text = text.Split([':', '\r', '\n'], 4) is { Length: 4 } p ? $"{p[0]}:{p[1]}:{p[2]} (details hidden: another profile is open or was closing)\n\n" : "";
            to.AppendLog("errors.log", text);
        }
        catch { /* the log is not critical */ }
    }

    /// <summary>An error about a password-protected profile goes to the common log without paths and names (engine file names may contain site addresses).</summary>
    public static void LogGeneral(string what, Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: 1 } a) ex = a.InnerExceptions[0];
        var root = ex;
        while (root.InnerException != null) root = root.InnerException;
        Journal.LogGeneral($"{what}: {ex.GetType().Name}, {root.GetType().Name} 0x{root.HResult:X8}");
    }
}
