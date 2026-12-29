using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Setting and removing a profile password on disk: exit, crash or power loss at any step loses no data.
///
/// config.json decides: if it has the profile's keys, the encrypted copies are in force, if not, the open ones. Next to them lies the mark
/// <c>Profiles\&lt;id&gt;.change.json</c>: it appears before the first file of the change and goes last. By it <see cref="Settle"/> (right after the change,
/// after an error and at startup) removes the copies that are no longer in force. Open ones are deleted only when the encrypted ones are provably intact
/// (the fingerprint is the same as after verification with the key) and not older; on any doubt delete nothing and write to the log.
/// </summary>
public static class PasswordChange
{
    private const string Suffix = ".change.json";

    private sealed class Mark
    {
        /// <summary>true: the password is being set, false: removed.</summary>
        public bool Sets { get; set; }
        /// <summary>Which key the encrypted copies are closed with.</summary>
        public string PublicKey { get; set; } = "";
        /// <summary>Fingerprints of data.vault and of the engine archive: the one verified with the key and those written after it (the last two).</summary>
        public List<string> Data { get; set; } = new();
        public List<string> Web { get; set; } = new();
        /// <summary>When the encrypted copies were verified; null: not yet.</summary>
        public DateTime? VerifiedUtc { get; set; }
        /// <summary>The decision is written into config.json.</summary>
        public bool Committed { get; set; }
        /// <summary>The encrypted copies have been rewritten since: the profile was used with a password.</summary>
        public bool Rewritten { get; set; }
        /// <summary>What was in the profile: without this the open copy in force is not complete.</summary>
        public bool HasData { get; set; }
        public bool HasWeb { get; set; }
        /// <summary>Fingerprints of the names of files that password removal decrypts (the names themselves do not lie in the clear).</summary>
        public List<string> Written { get; set; } = new();
    }

    /// <summary>For tests only: called between steps, an exception imitates a crash.</summary>
    internal static Action<string>? Checkpoint { get; set; }

    private static readonly object Gate = new();

    private static string PathOf(string id) => Path.Combine(ProfileStore.WebRoot, id + Suffix);

    /// <summary>A password change is not finished or not everything after it is cleaned up.</summary>
    public static bool IsUnfinished(string id) => File.Exists(PathOf(id));

    // ───────────────────────────── steps ─────────────────────────────

    /// <summary>
    /// Setting a password, step 1: encrypt the data of a closed profile and check that it reads back. The open data is untouched. Then the caller
    /// writes the keys into config.json and calls <see cref="Finish"/>; if it did not write them, <see cref="Settle"/>.
    /// </summary>
    public static void Seal(ProfileInfo p, ProfileCrypto crypto, byte[] privateKey, TimeSpan? engineWait = null)
    {
        SaveQueue.Flush();
        Settle(p);
        SetAside(p.Id);
        var dir = ProfileStore.ProfileDir(p.Id);
        var web = ProfileStore.PlainWebDir(p);
        if (!EngineFolders.WaitReleased(web, engineWait ?? TimeSpan.FromSeconds(15)))
            throw new IOException(L.T("password.change.engine_busy"));
        var publicKey = Convert.FromBase64String(crypto.PublicKey);
        var mark = new Mark { Sets = true, PublicKey = crypto.PublicKey, HasData = HasData(dir), HasWeb = Directory.Exists(web) };
        Write(p, mark);
        Checkpoint?.Invoke("mark");

        var plain = new FolderFiles(dir);
        var files = new Dictionary<string, byte[]>();
        foreach (var f in OpenFiles(dir))
            if (!f.EndsWith(".tmp") && !f.EndsWith(".bak")) files[f] = File.ReadAllBytes(plain.PathOf(f)); // a read failure is an exception, not a silent skip
        var dataVault = ProfileStore.DataVaultPath(p.Id);
        ProfileVault.WriteFiles(dataVault, files, publicKey, p.CreatedUtc);
        Checkpoint?.Invoke("data.vault");
        if (!Same(files, ProfileVault.ReadFiles(dataVault, privateKey))) throw new InvalidDataException(L.T("password.change.copy_mismatch"));
        mark.Data.Add(HashOf(dataVault));
        if (mark.HasWeb)
        {
            var webVault = ProfileStore.WebVaultPath(p.Id);
            ProfileVault.SealFolder(web, webVault, publicKey, p.CreatedUtc, deleteAfter: false);
            Checkpoint?.Invoke("engine archive");
            ProfileVault.Verify(webVault, privateKey);
            mark.Web.Add(HashOf(webVault));
        }
        mark.VerifiedUtc = DateTime.UtcNow;
        Write(p, mark);
        Checkpoint?.Invoke("verified");
    }

    /// <summary>
    /// Removing a password, step 1: check the encrypted data, decrypt into open folders and compare. The encrypted data is untouched. Then the same as in
    /// <see cref="Seal"/>. The previous session is already sealed (<see cref="ProfileRecovery.SealLeftovers"/>).
    /// </summary>
    public static void Unseal(ProfileInfo p, byte[] privateKey)
    {
        Settle(p); // open data not deleted by a previous setting must not mix with the decrypted data
        var dir = ProfileStore.ProfileDir(p.Id);
        var web = ProfileStore.PlainWebDir(p);
        var dataVault = ProfileStore.DataVaultPath(p.Id);
        var webVault = CurrentWebVault(p.Id);
        var vault = VaultFiles.Open(p, privateKey);
        try
        {
            vault.Flush();
            var files = vault.Snapshot();
            if (!Same(files, File.Exists(dataVault) ? ProfileVault.ReadFiles(dataVault, privateKey) : new()))
                throw new IOException(L.T("password.change.data_not_written"));
            var mark = new Mark
            {
                PublicKey = p.Crypto!.PublicKey, HasData = files.ContainsKey(ProfileStore.DataFile), HasWeb = File.Exists(webVault),
                Written = files.Keys.Select(NameHash).ToList(),
            };
            if (File.Exists(dataVault)) mark.Data.Add(HashOf(dataVault));
            if (mark.HasWeb)
            {
                ProfileVault.Verify(webVault, privateKey);
                mark.Web.Add(HashOf(webVault));
            }
            mark.VerifiedUtc = DateTime.UtcNow;
            Write(p, mark);
            Checkpoint?.Invoke("mark");

            var plain = new FolderFiles(dir);
            foreach (var (path, data) in files)
            {
                plain.WriteChecked(path, data, durable: true);
                if (!File.ReadAllBytes(plain.PathOf(path)).AsSpan().SequenceEqual(data)) throw new InvalidDataException(L.T("password.change.decrypted_mismatch"));
                Checkpoint?.Invoke("file");
            }
            // A leftover of a previous attempt is not mixed with data from the archive.
            ProfileVault.DeleteFolder(web);
            if (Directory.Exists(web)) throw new IOException(L.T("password.change.old_folder_busy"));
            if (mark.HasWeb)
            {
                ProfileVault.UnsealFolder(webVault, web, privateKey);
                // The engine folder without a password is ordinary: remove the hidden attribute that unpacking sets.
                try { new DirectoryInfo(web).Attributes &= ~FileAttributes.Hidden; } catch { /* not important */ }
            }
            Checkpoint?.Invoke("engine");
        }
        catch
        {
            vault.Close(); // unwritten data is not lost: VaultFiles retries the write
            throw;
        }
        // Everything is transferred and verified, the vault is discarded without writing (a delayed write will not resurrect data.vault).
        vault.Discard();
    }

    /// <summary>
    /// The decision is written into config.json: remember it and delete the copies no longer in force. false: not everything was deleted, startup will finish it.
    /// </summary>
    public static bool Finish(ProfileInfo p)
    {
        if (p.HasPassword) IncognitoTemplate.Remove(p.Id); // it reveals which extensions the profile has
        try
        {
            if (Read(p.Id) is not { } mark) return true;
            mark.Committed = true;
            Write(p, mark);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrivateJournal.LogGeneral("Profile password change mark", ex);
            return false; // without the mark nothing is deleted: the next start will finish
        }
        Checkpoint?.Invoke("decided");
        return Settle(p);
    }

    // ───────────────────────────── cleanup ─────────────────────────────

    /// <summary>
    /// Completes the password change or rolls it back, depending on whether the profile has keys (<paramref name="p"/> as in config.json).
    /// The profile is closed. true: nothing more to clean up.
    /// </summary>
    public static bool Settle(ProfileInfo p)
    {
        try
        {
            if (Read(p.Id) is not { } mark) return !IsUnfinished(p.Id) || Doubt("the mark cannot be read");
            bool clean;
            if (p.Crypto is { } crypto)
            {
                if (crypto.PublicKey != mark.PublicKey) return Doubt("the profile keys are different");
                if (!mark.Sets && mark.Committed) return Doubt("the password was removed, but the settings have it");
                clean = DropOpen(p, mark);
            }
            else
            {
                if (mark.Rewritten || mark.Sets && mark.Committed) return Doubt("the password was set, but the settings do not have it");
                clean = DropSealed(p, mark);
            }
            if (!clean) return false;
            Checkpoint?.Invoke("cleaned");
            File.Delete(PathOf(p.Id));
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrivateJournal.LogGeneral("Cleanup after a profile password change", ex);
            return false;
        }
    }

    private static bool Doubt(string why)
    {
        Journal.LogGeneral("The profile password change is not finished, extra copies are left: " + why);
        return false;
    }

    /// <summary>The encrypted copies are in force: delete the open ones.</summary>
    private static bool DropOpen(ProfileInfo p, Mark mark)
    {
        if (mark.VerifiedUtc is not { } verified) return Doubt("the encrypted copies are not verified");
        var dir = ProfileStore.ProfileDir(p.Id);
        var clean = true;
        // Password removal deletes after itself only what it decrypted itself.
        var files = OpenFiles(dir).Where(f => mark.Sets || mark.Written.Contains(NameHash(WithoutTail(f)))).Select(f => Path.Combine(dir, f)).ToList();
        if (files.Count > 0)
        {
            if (!IsProven(ProfileStore.DataVaultPath(p.Id), mark.Data)) clean = Doubt("data.vault is not the verified one");
            else if (mark.Sets && files.Any(f => File.GetLastWriteTimeUtc(f) > verified)) clean = Doubt("the open files are newer than the encrypted ones");
            else
            {
                foreach (var f in files)
                {
                    clean &= TryDelete(f);
                    Checkpoint?.Invoke("deletion");
                }
                foreach (var d in Directory.GetDirectories(dir, "*", SearchOption.AllDirectories).OrderByDescending(d => d.Length))
                    try { Directory.Delete(d); } catch { /* something else is left in it */ }
            }
        }
        var root = Path.Combine(ProfileStore.WebRoot, p.Id);
        if (Directory.Exists(root))
        {
            var engine = Directory.GetFiles(root, "*", SearchOption.AllDirectories).Where(f => !ProfileVault.IsMarker(Path.GetFileName(f))).ToList();
            if (engine.Count > 0 && !IsProven(CurrentWebVault(p.Id), mark.Web)) return Doubt("the engine archive is not the verified one");
            if (mark.Sets && engine.Any(f => File.GetLastWriteTimeUtc(f) > verified)) return Doubt("the open engine folder is newer than the archive");
            ProfileVault.DeleteSealed(ProfileStore.PlainWebDir(p));
            Checkpoint?.Invoke("deletion");
            ProfileVault.DeleteFolder(root);
            clean &= !Directory.Exists(root);
        }
        return clean;
    }

    /// <summary>The open copies are in force: delete the encrypted ones.</summary>
    private static bool DropSealed(ProfileInfo p, Mark mark)
    {
        if (mark.HasData && !HasData(ProfileStore.ProfileDir(p.Id)) || mark.HasWeb && !Directory.Exists(ProfileStore.PlainWebDir(p)))
            return Doubt("the open profile data is not in place");
        var clean = true;
        foreach (var vault in new[] { ProfileStore.RecoveryVaultPath(p.Id), ProfileStore.WebVaultPath(p.Id), ProfileStore.DataVaultPath(p.Id) })
        {
            clean &= TryDelete(vault) & TryDelete(vault + ".tmp");
            Checkpoint?.Invoke("deletion");
        }
        return clean;
    }

    /// <summary>
    /// Program start, before profiles are opened: finish interrupted password changes and profile deletions. If the settings could not be read or come from the backup,
    /// it is unclear what to trust, so nothing is touched.
    /// </summary>
    public static void SettleAll()
    {
        try
        {
            var root = ProfileStore.WebRoot;
            if (!Directory.Exists(root) || !Store.Exists) return;
            foreach (var f in Directory.GetFiles(root, "*" + Suffix + ".tmp")) TryDelete(f);
            var ids = Directory.GetFiles(root, "*" + Suffix).Select(f => Path.GetFileName(f)[..^Suffix.Length]).ToList();
            var config = Store.Load(out var state);
            if (state != StoreState.Ok || Store.LoadProblem != null || !File.Exists(Path.Combine(Store.Dir, "config.json")))
            {
                if (ids.Count > 0) Doubt("the settings were not taken from the main file");
                return;
            }
            ProfileStore.FinishDeleted(config);
            foreach (var id in ids)
                if (config.Profiles.FirstOrDefault(p => p.Id == id) is { } p) Settle(p);
                else TryDelete(PathOf(id)); // the profile no longer exists
            foreach (var p in config.Profiles.Where(p => p.HasPassword && !ids.Contains(p.Id)))
                if (OpenFiles(ProfileStore.ProfileDir(p.Id)).Count > 0 || Directory.Exists(Path.Combine(root, p.Id)))
                    Journal.LogGeneral("A password-protected profile has open files without a mark, whether they are older than the encrypted ones is unknown: left in place");
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("Cleanup after a password change", ex); }
    }

    /// <summary>The profile is being deleted with all data.</summary>
    internal static void Forget(string id) => TryDelete(PathOf(id));

    // ───────────────────────────── mark ─────────────────────────────

    /// <summary>
    /// The profile archive is about to be replaced with a new one (<paramref name="tmp"/>). If not everything is cleaned up after a password change, remember the fingerprint of the new one, otherwise the cleanup
    /// would consider it unknown. Called before the replacement: after an interruption either is fine.
    /// </summary>
    internal static void Replacing(string vaultPath, string tmp)
    {
        try
        {
            if (Owner(vaultPath) is not { } vault || !File.Exists(PathOf(vault.Id))) return;
            lock (Gate)
            {
                if (Read(vault.Id) is not { VerifiedUtc: not null } mark) return; // this is written by the password setting itself
                var list = vault.IsData ? mark.Data : mark.Web;
                list.Add(HashOf(tmp));
                if (list.Count > 2) list.RemoveRange(0, list.Count - 2);
                mark.Rewritten = true;
                WriteFile(PathOf(vault.Id), mark, File.GetLastWriteTimeUtc(PathOf(vault.Id)));
            }
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("Profile password change mark", ex); } // the fingerprint will not match, the cleanup deletes nothing
    }

    private static (string Id, bool IsData)? Owner(string vaultPath)
    {
        bool Is(string path) => string.Equals(path, vaultPath, StringComparison.OrdinalIgnoreCase);
        var id = Path.GetFileName(Path.GetDirectoryName(vaultPath)!);
        if (Is(ProfileStore.DataVaultPath(id))) return (id, true);
        id = Path.GetFileName(vaultPath).Split('.')[0];
        return Is(ProfileStore.WebVaultPath(id)) || Is(ProfileStore.RecoveryVaultPath(id)) ? (id, false) : null;
    }

    private static Mark? Read(string id)
    {
        if (JsonFiles.ReadWithRetry(PathOf(id)) is not { } bytes) return null;
        try { return JsonSerializer.Deserialize<Mark>(bytes); }
        catch (JsonException) { return null; }
    }

    private static void Write(ProfileInfo p, Mark mark)
    {
        lock (Gate) WriteFile(PathOf(p.Id), mark, p.CreatedUtc);
    }

    private static void WriteFile(string path, Mark mark, DateTime stamp)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using (var fs = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None))
        {
            JsonSerializer.Serialize(fs, mark);
            fs.Flush(flushToDisk: true);
        }
        File.Move(path + ".tmp", path, overwrite: true);
        ProfileVault.Restamp(path, stamp);
    }

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>The engine archive that will be opened: the one rescued after a crash is newer than the main one.</summary>
    private static string CurrentWebVault(string id) =>
        File.Exists(ProfileStore.RecoveryVaultPath(id)) ? ProfileStore.RecoveryVaultPath(id) : ProfileStore.WebVaultPath(id);

    private static bool HasData(string dir) =>
        File.Exists(Path.Combine(dir, ProfileStore.DataFile)) || File.Exists(Path.Combine(dir, ProfileStore.DataFile + ".bak"));

    /// <summary>Open profile files, except the avatar: it is always open.</summary>
    private static List<string> OpenFiles(string dir) =>
        new FolderFiles(dir).List("").Where(f => f != "avatar.png" && !f.StartsWith("data.vault", StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Next to a file a write leaves its previous copy and a temporary file.</summary>
    private static string WithoutTail(string file) => file.EndsWith(".bak") || file.EndsWith(".tmp") ? file[..^4] : file;

    private static bool IsProven(string vault, List<string> hashes) => File.Exists(vault) && hashes.Contains(HashOf(vault));

    private static string HashOf(string file)
    {
        using var fs = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(fs));
    }

    private static string NameHash(string name) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(name.ToLowerInvariant())));

    private static bool Same(Dictionary<string, byte[]> a, Dictionary<string, byte[]> b) =>
        a.Count == b.Count && a.All(f => b.TryGetValue(f.Key, out var data) && data.AsSpan().SequenceEqual(f.Value));

    /// <summary>A profile without a password with encrypted copies of unknown origin: set them aside, otherwise after a password is set they would be opened.</summary>
    private static void SetAside(string id)
    {
        foreach (var vault in new[] { ProfileStore.RecoveryVaultPath(id), ProfileStore.WebVaultPath(id), ProfileStore.DataVaultPath(id) })
        {
            if (!File.Exists(vault)) continue;
            Directory.CreateDirectory(ProfileStore.WebRoot);
            File.Move(vault, ProfileStore.OldCopyPath(id, Guid.NewGuid().ToString("N")[..8]));
        }
    }

    private static bool TryDelete(string file)
    {
        try
        {
            if (!File.Exists(file)) return true;
            File.SetAttributes(file, FileAttributes.Normal);
            File.Delete(file);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            PrivateJournal.LogGeneral("An extra copy of profile data was not deleted, will retry at the next start", ex);
            return false;
        }
    }
}
