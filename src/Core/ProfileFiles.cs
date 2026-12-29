using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Profile files: profile.json, bookmarks, history, icons, frame snapshot. For a profile without a password it is an ordinary folder,
/// for a password-protected one the files are in memory and reach the disk only encrypted (data.vault).
/// Paths are relative, with "/": "icons/abc.png".
/// </summary>
public abstract class ProfileFiles
{
    public abstract byte[]? Read(string path);
    public abstract void Write(string path, byte[] data);
    public abstract void Delete(string path);
    /// <summary>Files whose path starts with <paramref name="prefix"/>.</summary>
    public abstract IEnumerable<string> List(string prefix);
    /// <summary>Write postponed changes immediately.</summary>
    public virtual void Flush() { }

    public string? ReadText(string path) => Read(path) is { } b ? Encoding.UTF8.GetString(b) : null;
    public void WriteText(string path, string text) => Write(path, new UTF8Encoding(false).GetBytes(text));

    /// <summary>
    /// Reads a JSON file of the profile. If the main file does not parse (corrupt), the .bak backup is taken (for an ordinary folder).
    /// Nothing parsed: null; the corrupt file is then set aside so that the next write does not erase it.
    /// Bookmarks, history and downloads may read their files this way too.
    /// </summary>
    public T? ReadJson<T>(string path, JsonSerializerOptions options) where T : class
    {
        byte[]? broken = null;
        foreach (var bytes in ReadCandidates(path))
        {
            try
            {
                if (JsonSerializer.Deserialize<T>(JsonFiles.StripBom(bytes).Span, options) is { } value) return value;
            }
            catch (JsonException ex) { Journal.Log(new InvalidDataException("The profile file " + path + " is corrupt, trying the backup copy.", ex)); }
            broken ??= bytes;
        }
        if (broken != null) KeepBroken(path, broken);
        return null;
    }

    /// <summary>Content of the file and its backup copies, in order from newest to oldest.</summary>
    protected virtual IEnumerable<byte[]> ReadCandidates(string path)
    {
        if (Read(path) is { } b) yield return b;
    }

    /// <summary>Keep a copy of a corrupt file (for an ordinary folder the write itself does this, see JsonFiles.Write).</summary>
    protected virtual void KeepBroken(string path, byte[] data) { }
}

/// <summary>
/// Reliable writing of JSON files: to a temporary file and swap, the old file becomes .bak. If a corrupt file lies in place of the main one
/// (not written by us and not parsing), it is set aside as "name.broken-date", otherwise the swap
/// would push the good backup copy out with it.
/// </summary>
public static class JsonFiles
{
    /// <summary>Files we wrote ourselves: length and write time (such ones are not checked again).</summary>
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Time)> Ours = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, object> Locks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>One file is written by one thread at a time.</summary>
    internal static object LockOf(string full) => Locks.GetOrAdd(full, _ => new object());

    /// <summary>
    /// Writes a file; an error is an exception. <paramref name="durable"/>: wait until the data is on disk
    /// (for profile keys and password change); for ordinary saves the swap through a temporary file and .bak is enough.
    /// </summary>
    public static void Write(string full, byte[] data, bool durable)
    {
        lock (LockOf(full))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            var tmp = full + ".tmp";
            var bak = full + ".bak";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: durable);
            }
            if (File.Exists(full) && !IsOurs(full) && !IsValid(full)) KeepBroken(full);
            if (!File.Exists(full)) File.Move(tmp, full);
            else
            {
                try { File.Replace(tmp, full, bak, ignoreMetadataErrors: true); }
                catch (IOException ex)
                {
                    // The file could not be swapped (happens if the program is run from another application's "sandbox",
                    // where AppData is replaced with a copy), then at least overwrite it so that changes are not lost.
                    Journal.Log(ex);
                    try { File.Copy(full, bak, overwrite: true); } catch { /* without a backup copy */ }
                    File.Copy(tmp, full, overwrite: true);
                    File.Delete(tmp);
                }
            }
            try
            {
                var info = new FileInfo(full);
                Ours[full] = (info.Length, info.LastWriteTimeUtc);
            }
            catch { /* check next time */ }
        }
    }

    /// <summary>Sets a corrupt file aside: "name.broken-YYYYMMDD-HHMMSS".</summary>
    public static void KeepBroken(string full)
    {
        var aside = full + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        try
        {
            if (File.Exists(aside)) aside += "-" + Guid.NewGuid().ToString("N")[..6];
            File.Move(full, aside);
            Journal.Log(new InvalidDataException("A corrupt file was set aside: " + aside));
        }
        catch (Exception ex)
        {
            // Cannot be moved, at least a copy.
            try { File.Copy(full, aside, overwrite: true); } catch { /* nothing to be done */ }
            Journal.Log(ex);
        }
    }

    private static bool IsOurs(string full)
    {
        if (!Ours.TryGetValue(full, out var known)) return false;
        try
        {
            var info = new FileInfo(full);
            return info.Length == known.Length && info.LastWriteTimeUtc == known.Time;
        }
        catch { return false; }
    }

    /// <summary>The file parses as JSON. If it could not be read (busy), consider it intact: do not touch what we have not seen.</summary>
    public static bool IsValid(string full)
    {
        byte[] bytes;
        try { bytes = File.ReadAllBytes(full); }
        catch { return true; }
        try
        {
            using var _ = JsonDocument.Parse(StripBom(bytes));
            return true;
        }
        catch (JsonException) { return false; }
    }

    public static ReadOnlyMemory<byte> StripBom(byte[] bytes) =>
        bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF ? bytes.AsMemory(3) : bytes;

    /// <summary>Reads a file, retrying on temporary errors (held by an antivirus or indexer). No file: null.</summary>
    public static byte[]? ReadWithRetry(string full, int attempts = 5)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return File.Exists(full) ? File.ReadAllBytes(full) : null; }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < attempts)
            {
                Thread.Sleep(150 * attempt);
            }
        }
    }
}

/// <summary>Files of a profile without a password: an ordinary folder. JSON files are written reliably (JsonFiles): through a temporary file and .bak.</summary>
public sealed class FolderFiles : ProfileFiles
{
    public string Root { get; }

    public FolderFiles(string root) => Root = root;

    /// <summary>Full path of a profile file.</summary>
    public string PathOf(string path) => Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));

    public override byte[]? Read(string path)
    {
        var full = PathOf(path);
        foreach (var p in path.EndsWith(".json") ? new[] { full, full + ".bak" } : new[] { full })
        {
            try { if (JsonFiles.ReadWithRetry(p) is { } b) return b; }
            catch (Exception ex) { Journal.Log(ex); }
        }
        return null;
    }

    protected override IEnumerable<byte[]> ReadCandidates(string path)
    {
        var full = PathOf(path);
        foreach (var p in path.EndsWith(".json") ? new[] { full, full + ".bak" } : new[] { full })
        {
            byte[]? b = null;
            try { b = JsonFiles.ReadWithRetry(p); }
            catch (Exception ex) { Journal.Log(ex); }
            if (b != null) yield return b;
        }
    }

    /// <summary>Ordinary write: an error goes to the log.</summary>
    public override void Write(string path, byte[] data)
    {
        try { WriteChecked(path, data); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>A write that reports an error with an exception (for places where losing the write is unacceptable).</summary>
    public void WriteChecked(string path, byte[] data, bool durable = false)
    {
        var full = PathOf(path);
        if (path.EndsWith(".json")) { JsonFiles.Write(full, data, durable); return; }
        lock (JsonFiles.LockOf(full)) // several tabs write a site icon at once
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using var fs = OpenForWriting(full);
            fs.Write(data);
            fs.Flush(flushToDisk: durable);
        }
    }

    /// <summary>The file is just being read (by us, an antivirus, the indexer): fractions of a second, a few more attempts.</summary>
    private static FileStream OpenForWriting(string full)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return new FileStream(full, FileMode.Create, FileAccess.Write, FileShare.None); }
            catch (IOException ex) when (attempt < 5 && (ex.HResult & 0xFFFF) is SharingViolation or LockViolation) { Thread.Sleep(20 * attempt); }
        }
    }

    private const int SharingViolation = 32, LockViolation = 33;

    public override void Delete(string path)
    {
        try { File.Delete(PathOf(path)); } catch { /* not important */ }
    }

    public override IEnumerable<string> List(string prefix)
    {
        var dir = Path.GetDirectoryName(PathOf(prefix + "x"))!;
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/'))
            .Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Files of a password-protected profile: they live in memory and go to disk only as the encrypted data.vault (with the profile's public key,
/// so no password is needed for writing). The write is delayed by a couple of seconds so as not to encrypt everything on every click:
/// the countdown starts at the first change (new changes do not postpone it), after a write error with a growing pause.
/// </summary>
public sealed class VaultFiles : ProfileFiles
{
    private readonly Dictionary<string, byte[]> _files;
    private readonly string _vaultPath;
    private readonly byte[] _publicKey;
    private readonly DateTime _stamp;
    private readonly object _lock = new();
    /// <summary>One write to disk at a time (the timer, Flush and Close do not write simultaneously).</summary>
    private readonly object _flushLock = new();
    private readonly Timer _timer;
    private bool _dirty;
    /// <summary>Change number: writing a snapshot clears the "dirty" flag only if nothing changed during the write.</summary>
    private long _generation;
    /// <summary>The write timer is already set, new changes do not reset it.</summary>
    private bool _armed;
    private int _failures;
    private bool _closed;
    /// <summary>Content is forgotten and the timer stopped: this object can no longer be reopened.</summary>
    private bool _disposed;

    // The lock order is the same everywhere: Pending first, then _lock, otherwise Open and Close may wait for each other forever.

    /// <summary>
    /// Closed profiles whose changes could not be written: the data stays in memory, the write is retried by timer,
    /// at exit (FlushPending) and when the profile is opened again (this fresh data is taken, not the old file).
    /// </summary>
    private static readonly List<VaultFiles> Pending = new();

    private VaultFiles(Dictionary<string, byte[]> files, string vaultPath, byte[] publicKey, DateTime stamp)
    {
        _files = files;
        _vaultPath = vaultPath;
        _publicKey = publicKey;
        _stamp = stamp;
        _timer = new Timer(_ => Flush());
    }

    /// <summary>Opens data.vault with the private key (if there is none, empty files).</summary>
    public static VaultFiles Open(ProfileInfo p, byte[] privateKey)
    {
        var path = ProfileStore.DataVaultPath(p.Id);
        lock (Pending)
        {
            // The previous session was not written: its data is newer than the file on disk.
            var waiting = Pending.FirstOrDefault(v => string.Equals(v._vaultPath, path, StringComparison.OrdinalIgnoreCase));
            if (waiting != null)
            {
                Pending.Remove(waiting);
                bool alive;
                lock (waiting._lock)
                {
                    // It may have been written and the content forgotten meanwhile, then read the file anew.
                    alive = !waiting._disposed;
                    if (alive) waiting._closed = false;
                }
                if (alive)
                {
                    waiting.Arm();
                    return waiting;
                }
            }
        }
        var files = File.Exists(path) ? ProfileVault.ReadFiles(path, privateKey) : new Dictionary<string, byte[]>();
        return new VaultFiles(files, path, Convert.FromBase64String(p.Crypto!.PublicKey), p.CreatedUtc);
    }

    public override byte[]? Read(string path)
    {
        lock (_lock) return _files.TryGetValue(path, out var b) ? b : null;
    }

    public override void Write(string path, byte[] data)
    {
        lock (_lock) { _files[path] = data; Touch(); }
        Arm();
    }

    public override void Delete(string path)
    {
        bool removed;
        lock (_lock) { removed = _files.Remove(path); if (removed) Touch(); }
        if (removed) Arm();
    }

    /// <summary>
    /// Appends text to the log inside the profile (errors.log): read and append under a lock, size is limited,
    /// old entries are cut off.
    /// </summary>
    public void AppendLog(string path, string text, int maxBytes = 256 * 1024)
    {
        lock (_lock)
        {
            if (_disposed) return; // the profile is closed and forgotten
            var add = Encoding.UTF8.GetBytes(text);
            _files.TryGetValue(path, out var old);
            old ??= [];
            var start = 0;
            if (old.Length + add.Length > maxBytes)
            {
                // Keep the last ~3/4 of the limit, from the start of a line.
                start = Math.Min(old.Length, old.Length + add.Length - maxBytes * 3 / 4);
                while (start > 0 && start < old.Length && old[start - 1] != (byte)'\n') start++;
            }
            var combined = new byte[old.Length - start + add.Length];
            old.AsSpan(start).CopyTo(combined);
            add.CopyTo(combined, old.Length - start);
            _files[path] = combined;
            Touch();
        }
        Arm();
    }

    protected override void KeepBroken(string path, byte[] data)
    {
        lock (_lock) { _files[path + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss")] = data; Touch(); }
        Arm();
    }

    public override IEnumerable<string> List(string prefix)
    {
        lock (_lock) return _files.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    private void Touch()
    {
        _dirty = true;
        _generation++;
    }

    /// <summary>Schedules a write: 2 s after the first change, after errors later (up to a minute).</summary>
    private void Arm()
    {
        int delay;
        lock (_lock)
        {
            if (_armed || !_dirty) return;
            _armed = true;
            delay = (int)Math.Min(60_000, 2000 * Math.Pow(2, Math.Min(_failures, 5)));
        }
        try { _timer.Change(delay, Timeout.Infinite); } catch (ObjectDisposedException) { /* the profile is closed */ }
    }

    public override void Flush()
    {
        try { FlushCore(); }
        catch { return; /* the error is already in the log, the write will be retried */ }
        bool finish;
        lock (_lock) finish = _closed && !_dirty && _files.Count > 0;
        if (finish) Close(); // a closed profile has finally been written, forget the content
    }

    /// <summary>
    /// Encrypts a snapshot of the files and writes it to disk. The snapshot is taken under the lock, while the long encryption and writing go without it:
    /// pages and the log do not wait meanwhile. An error is an exception (and a new attempt later).
    /// </summary>
    private void FlushCore()
    {
        lock (_flushLock)
        {
            Dictionary<string, byte[]> snapshot;
            long generation;
            lock (_lock)
            {
                _armed = false;
                if (!_dirty || _disposed) return;
                // Arrays are not changed in place (a write replaces them with new ones), so a copy of the dictionary is enough.
                snapshot = new Dictionary<string, byte[]>(_files);
                generation = _generation;
            }
            try
            {
                ProfileVault.WriteFiles(_vaultPath, snapshot, _publicKey, _stamp);
                lock (_lock)
                {
                    if (_generation == generation) _dirty = false;
                    _failures = 0;
                }
            }
            catch (Exception ex)
            {
                lock (_lock) _failures++;
                Journal.Log(ex);
                Arm();
                throw;
            }
            Arm(); // something changed during the write, write that too
        }
    }

    /// <summary>All files (for password removal).</summary>
    public Dictionary<string, byte[]> Snapshot()
    {
        lock (_lock) return new Dictionary<string, byte[]>(_files);
    }

    /// <summary>
    /// The profile is closed: write the changes and forget the content. If not written (after several attempts), the data
    /// is not thrown away: it stays in memory, the write is retried in the background and at exit. Returns whether it was written.
    /// Do not call from the UI thread: encryption and retries take time.
    /// </summary>
    public bool Close()
    {
        lock (_lock) _closed = true;
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            try
            {
                FlushCore();
                lock (_lock) if (!_dirty) break;
            }
            catch { if (attempt < 4) Thread.Sleep(500 * attempt); }
        }
        lock (Pending)
            lock (_lock)
            {
                if (_disposed) return true;
                if (!_closed) return true; // the profile was opened again in time, the data lives on
                if (_dirty)
                {
                    Journal.Log(new IOException("Data of a password-protected profile was not written to " + _vaultPath + ", it stays in memory and the write will be retried."));
                    if (!Pending.Contains(this)) Pending.Add(this);
                    return false;
                }
                ForgetLocked();
                Pending.Remove(this);
            }
        _timer.Dispose();
        return true;
    }

    /// <summary>Forget the content (under both locks).</summary>
    private void ForgetLocked()
    {
        foreach (var b in _files.Values) Array.Clear(b);
        _files.Clear();
        _dirty = false;
        _closed = true;
        _disposed = true;
    }

    /// <summary>
    /// Discard without writing: the data has already been moved elsewhere (the password was removed). Otherwise a delayed write could
    /// later resurrect the deleted data.vault with the old key.
    /// </summary>
    public void Discard()
    {
        lock (Pending)
            lock (_lock)
            {
                ForgetLocked();
                Pending.Remove(this);
            }
        lock (_flushLock) { } // wait for a write, if one is going on
        _timer.Dispose();
    }

    /// <summary>Discard an unwritten profile session (if any), before setting a new password.</summary>
    public static void DiscardPending(string profileId)
    {
        var path = ProfileStore.DataVaultPath(profileId);
        List<VaultFiles> stale;
        lock (Pending) stale = Pending.Where(v => string.Equals(v._vaultPath, path, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var v in stale) v.Discard();
    }

    /// <summary>There are closed profiles whose data is only in memory: it was not written to disk.</summary>
    public static bool HasPending
    {
        get { lock (Pending) return Pending.Count > 0; }
    }

    /// <summary>Program exit: write once more what was not written when profiles were closed. Whether anything remains is <see cref="HasPending"/>.</summary>
    public static void FlushPending()
    {
        List<VaultFiles> list;
        lock (Pending) list = Pending.ToList();
        foreach (var v in list) v.Close();
    }
}
