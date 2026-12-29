using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace MyBrowser;

/// <summary>
/// Encryption of a password-protected profile.
///
/// Keys. A profile has an RSA-3072 key pair: the public one can only encrypt (it lies in config.json),
/// the private one decrypts; the private key is encrypted with AES-256-GCM using a key from the password (PBKDF2-SHA256, 600,000 iterations).
/// So data can be sealed without the password (on leaving the profile, at exit, after a crash) but opened only with the password.
///
/// Vault file: "MBV1", then a random AES-256 key and the nonce prefix encrypted with the public key (RSA-OAEP-SHA256),
/// then 1 MB blocks, each AES-256-GCM with its own nonce (prefix + block number) and a "last" mark (protection against truncation).
/// Inside is a compressed simple archive of files. At the end are random bytes up to a multiple size, and the file dates are set
/// to the profile creation date: size and dates do not show when the profile was used.
/// </summary>
public static class ProfileVault
{
    private const int Iterations = 600_000;
    private const int ChunkSize = 1 << 20;
    private static readonly byte[] Magic = "MBV1"u8.ToArray();
    /// <summary>The entry with the cookie encryption key of the browser engine (the key itself in the profile is bound to the Windows user).</summary>
    private const string CookieKeyEntry = "\0cookie-key";
    /// <summary>Work folder marker: the guard and startup learn from it whose profile it is.</summary>
    public const string OwnerFile = "owner.json";

    // ───────────────────────────── keys ─────────────────────────────

    /// <summary>A new key pair for a password. Returns the private key, which must be wiped after use.</summary>
    public static (ProfileCrypto Crypto, byte[] PrivateKey) Create(string password)
    {
        using var rsa = RSA.Create(3072);
        var priv = rsa.ExportPkcs8PrivateKey();
        var crypto = new ProfileCrypto { PublicKey = Convert.ToBase64String(rsa.ExportSubjectPublicKeyInfo()) };
        Rewrap(crypto, priv, password);
        return (crypto, priv);
    }

    /// <summary>Encrypt the private key with a new password (password change: the data itself is not re-encrypted).</summary>
    public static void Rewrap(ProfileCrypto crypto, byte[] privateKey, string password)
    {
        var salt = RandomNumberGenerator.GetBytes(16);
        var key = Derive(password, salt, Iterations);
        try
        {
            var nonce = RandomNumberGenerator.GetBytes(12);
            var tag = new byte[16];
            var cipher = new byte[privateKey.Length];
            using (var gcm = new AesGcm(key, 16)) gcm.Encrypt(nonce, privateKey, cipher, tag);
            crypto.Salt = Convert.ToBase64String(salt);
            crypto.Iterations = Iterations;
            crypto.WrappedPrivateKey = Convert.ToBase64String([.. nonce, .. tag, .. cipher]);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>The private key if the password is right; otherwise null.</summary>
    public static byte[]? Unlock(ProfileCrypto crypto, string password)
    {
        var blob = Convert.FromBase64String(crypto.WrappedPrivateKey);
        if (blob.Length < 29) return null;
        var key = Derive(password, Convert.FromBase64String(crypto.Salt), crypto.Iterations);
        try
        {
            var plain = new byte[blob.Length - 28];
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(blob.AsSpan(0, 12), blob.AsSpan(28), blob.AsSpan(12, 16), plain);
            return plain;
        }
        catch (CryptographicException) { return null; }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    private static byte[] Derive(string password, byte[] salt, int iterations) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iterations, HashAlgorithmName.SHA256, 32);

    // ───────────────────────────── profile files (data.vault) ─────────────────────────────

    public static Dictionary<string, byte[]> ReadFiles(string vaultPath, byte[] privateKey)
    {
        var result = new Dictionary<string, byte[]>();
        using var fs = File.OpenRead(vaultPath);
        using var dec = new DecryptStream(fs, privateKey);
        using var inflate = new DeflateStream(dec, CompressionMode.Decompress);
        foreach (var (path, length, read) in ReadArchive(inflate))
        {
            var buffer = new byte[length];
            read(new MemoryStream(buffer));
            result[path] = buffer;
        }
        return result;
    }

    public static void WriteFiles(string vaultPath, IReadOnlyDictionary<string, byte[]> files, byte[] publicKey, DateTime stamp)
    {
        WriteVault(vaultPath, publicKey, stamp, 256 * 1024, archive =>
        {
            foreach (var (path, data) in files) WriteEntry(archive, path, data.Length, s => s.Write(data));
        });
    }

    // ───────────────────────────── browser engine (work folder) ─────────────────────────────

    /// <summary>Encrypt data with the profile's public key (sync files of a password-protected profile).</summary>
    public static byte[] SealBytes(byte[] data, byte[] publicKey)
    {
        using var ms = new MemoryStream();
        using (var enc = new EncryptStream(ms, publicKey))
        {
            enc.Write(data);
            enc.Complete();
        }
        return ms.ToArray();
    }

    public static byte[] OpenBytes(byte[] data, byte[] privateKey)
    {
        using var dec = new DecryptStream(new MemoryStream(data), privateKey);
        using var ms = new MemoryStream();
        dec.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>A folder that has been sealed and is being deleted is renamed with this prefix: such ones are not sealed again.</summary>
    public const string SealedPrefix = "x-";
    /// <summary>Mark inside a folder: "already sealed, only deletion is left" (deleted last).</summary>
    public const string SealedMarker = "sealed.flag";
    /// <summary>
    /// Mark inside a work folder: "not fully unpacked". Put before the first file, removed after the last one. Such a folder
    /// is never sealed (it has not all the data, the archive is more complete), it is deleted.
    /// </summary>
    public const string UnpackingMarker = "unpacking.flag";

    internal static bool IsMarker(string name) => name is OwnerFile or SealedMarker or UnpackingMarker;

    /// <summary>
    /// Seals the work folder of the browser engine into a vault (without caches) and deletes it (<paramref name="deleteAfter"/>).
    /// The cookie key, bound to the Windows user, is put inside in the clear, so the profile opens on another
    /// computer too (after import). If even one file cannot be read, an exception: the old vault stays and the folder is not deleted.
    /// </summary>
    public static void SealFolder(string folder, string vaultPath, byte[] publicKey, DateTime stamp, bool deleteAfter = true)
    {
        var root = Path.GetFullPath(folder);
        if (File.Exists(Path.Combine(root, UnpackingMarker)))
            throw new InvalidOperationException(L.T("profiles.vault.partly_unpacked"));
        var cookieKey = CookieKey.Read(Path.Combine(root, "EBWebView", "Local State"));
        try
        {
            WriteVault(vaultPath, publicKey, stamp, 4 * 1024 * 1024, archive =>
            {
                if (cookieKey != null) WriteEntry(archive, CookieKeyEntry, cookieKey.Length, s => s.Write(cookieKey));
                var pending = new Stack<string>();
                pending.Push(root);
                while (pending.Count > 0)
                {
                    var dir = pending.Pop();
                    foreach (var sub in Directory.GetDirectories(dir))
                        if (!DataTransfer.SkipDirs.Contains(Path.GetFileName(sub))) pending.Push(sub);
                    foreach (var file in Directory.GetFiles(dir))
                    {
                        var name = Path.GetFileName(file);
                        if (DataTransfer.SkipFiles.Contains(name)) continue;
                        if (dir == root && IsMarker(name)) continue;
                        var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
                        using var src = OpenForSeal(file);
                        if (src == null) continue; // the file disappeared while walking the folder
                        // An error in the middle of copying spoils the archive, then sealing fails as a whole (exception).
                        WriteEntry(archive, relative, src.Length, s => CopyExactly(src, s, src.Length));
                    }
                }
            });
        }
        finally
        {
            if (cookieKey != null) CryptographicOperations.ZeroMemory(cookieKey);
        }
        if (deleteAfter) DeleteSealed(root);
    }

    /// <summary>Opens a file for sealing, retrying while it is held; could not open: exception, disappeared: null.</summary>
    private static FileStream? OpenForSeal(string file)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
            catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && attempt < 6)
            {
                Thread.Sleep(300 * attempt);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new IOException(L.T("profiles.vault.seal_failed", ("file", file), ("error", ex.Message)), ex);
            }
        }
    }

    /// <summary>
    /// Deletes an already sealed folder so that its remainder (if something was not deleted) is never sealed again over
    /// the real data: first the "sealed" mark, then renaming with the <see cref="SealedPrefix"/> prefix,
    /// then deletion, the mark goes last.
    /// </summary>
    public static void DeleteSealed(string folder)
    {
        if (!Directory.Exists(folder)) return;
        try { File.WriteAllText(Path.Combine(folder, SealedMarker), ""); } catch (Exception ex) { PrivateJournal.LogGeneral("Work folder mark", ex); }
        var target = folder;
        try
        {
            var parent = Path.GetDirectoryName(Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar))!;
            var renamed = Path.Combine(parent, SealedPrefix + Path.GetFileName(folder.TrimEnd(Path.DirectorySeparatorChar)));
            if (Directory.Exists(renamed)) renamed += "-" + Guid.NewGuid().ToString("N")[..6];
            Directory.Move(folder, renamed);
            target = renamed;
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("The work folder was not renamed", ex); } // not renamed (something is busy): delete as is, the mark goes last
        DeleteFolder(target);
    }

    /// <summary>Checks that the whole vault reads with this key (all blocks and entries in place), without unpacking to disk.</summary>
    public static void Verify(string vaultPath, byte[] privateKey)
    {
        using var fs = File.OpenRead(vaultPath);
        using var dec = new DecryptStream(fs, privateKey);
        using var inflate = new DeflateStream(dec, CompressionMode.Decompress);
        foreach (var (_, _, read) in ReadArchive(inflate)) read(Stream.Null);
    }

    /// <summary>Unpacks a browser engine vault into a new work folder (EFS-encrypted, hidden).</summary>
    public static UnsealStats UnsealFolder(string vaultPath, string folder, byte[] privateKey)
    {
        PrepareWorkFolder(folder);
        return UnpackInto(vaultPath, folder, privateKey);
    }

    /// <summary>
    /// Unpacks a vault into an already created folder. One thread reads the archive, several create files: in an EFS folder it is creating a file that is expensive
    /// (~8 ms at any size, docs/ARCHITECTURE.md, item 60). Returns only when all threads have finished, on error and on cancel too:
    /// after that the folder may be deleted. A truncated or corrupt archive is an exception.
    /// Files are flushed all the way to disk: if power were lost right after, a folder that looks whole but has empty files would be sealed at the next
    /// start in place of the real data.
    /// </summary>
    public static UnsealStats UnpackInto(string vaultPath, string folder, byte[] privateKey, CancellationToken ct = default,
        UnpackProgress? progress = null)
    {
        progress ??= new();
        var stats = new UnsealStats();
        var root = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        byte[]? cookieKey = null;
        try
        {
            using (var fs = File.OpenRead(vaultPath))
            using (var dec = new DecryptStream(fs, privateKey))
            using (var inflate = new DeflateStream(dec, CompressionMode.Decompress))
            using (var writer = new ParallelFiles(stats, progress, () => fs.Position, ct))
            {
                progress.Start(DataEnd(fs));
                foreach (var (path, length, read) in ReadArchive(inflate))
                {
                    ct.ThrowIfCancellationRequested();
                    progress.ReadTo(fs.Position);
                    if (path == CookieKeyEntry)
                    {
                        cookieKey = new byte[length];
                        read(new MemoryStream(cookieKey));
                        continue;
                    }
                    var target = Path.GetFullPath(Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar)));
                    if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase) || IsMarker(path)) { read(Stream.Null); continue; }
                    stats.Add(path, length);
                    writer.Write(target, length, read);
                }
                progress.ReadTo(long.MaxValue);
                writer.Complete();
                progress.Finish();
            }
            // On another computer (or for another Windows user) the cookie key from the profile does not open: encrypt it anew.
            var localState = Path.Combine(root, "EBWebView", "Local State");
            if (cookieKey != null && !CookieKey.CanRead(localState)) CookieKey.Write(localState, cookieKey);
        }
        finally
        {
            if (cookieKey != null) CryptographicOperations.ZeroMemory(cookieKey);
        }
        return stats;
    }

    /// <summary>
    /// Where in the open archive the data blocks end and the random tail begins: from block headers only, decrypting nothing.
    /// Needed only for the loading bar, a corrupt archive will be detected by reading itself.
    /// </summary>
    private static long DataEnd(FileStream fs)
    {
        var start = fs.Position;
        try
        {
            Span<byte> head = stackalloc byte[4];
            while (fs.Position < fs.Length)
            {
                fs.ReadExactly(head);
                var raw = BitConverter.ToInt32(head);
                var next = fs.Position + (raw & int.MaxValue) + 16;
                if ((raw & int.MaxValue) > ChunkSize || next > fs.Length) break;
                if (raw < 0) return next;
                fs.Position = next;
            }
        }
        catch (EndOfStreamException) { /* truncated */ }
        finally { fs.Position = start; }
        return fs.Length;
    }

    /// <summary>
    /// Writing files in several threads. Data ready to be written takes no more than <see cref="MemoryLimit"/> in memory: beyond that, reading the archive waits.
    /// A large file is written by the reading thread itself, without collecting it in memory. Dispose waits for all threads.
    /// </summary>
    private sealed class ParallelFiles : IDisposable
    {
        private const long MemoryLimit = 64L << 20;
        private const long BigFile = 16L << 20;

        private readonly object _lock = new();
        private readonly Queue<(string Target, byte[] Data)> _queue = new();
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _folders = new(StringComparer.OrdinalIgnoreCase);
        private readonly UnsealStats _stats;
        private readonly UnpackProgress _progress;
        private readonly Func<long> _position;
        private readonly CancellationToken _ct;
        private readonly CancellationTokenRegistration _wake;
        private readonly Thread[] _threads;
        private long _inMemory;
        private bool _finished;
        private Exception? _error;

        /// <param name="position">Up to what point the archive file has been read.</param>
        public ParallelFiles(UnsealStats stats, UnpackProgress progress, Func<long> position, CancellationToken ct)
        {
            (_stats, _progress, _position, _ct) = (stats, progress, position, ct);
            // Half of the cores: the rest are needed by the UI, which is opening at this time.
            _threads = new Thread[Math.Clamp(Environment.ProcessorCount / 2, 2, 8)];
            stats.Threads = _threads.Length;
            for (var i = 0; i < _threads.Length; i++)
                (_threads[i] = new Thread(Work) { IsBackground = true, Name = "Profile unpacking" }).Start();
            _wake = ct.Register(() => { lock (_lock) Monitor.PulseAll(_lock); });
        }

        public void Write(string target, long length, Action<Stream> read)
        {
            _progress.Take(length);
            if (length > BigFile)
            {
                ThrowIfStopped();
                var from = Stopwatch.GetTimestamp();
                EnsureFolder(target);
                using (var file = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    read(new Cancellable(file, _ct, n =>
                    {
                        _progress.ReadTo(_position());
                        _progress.Wrote(n);
                    }));
                    file.Flush(flushToDisk: true);
                }
                _progress.FileDone();
                _stats.AddDisk(Stopwatch.GetElapsedTime(from));
                return;
            }
            lock (_lock)
            {
                var from = Stopwatch.GetTimestamp();
                while (_inMemory > 0 && _inMemory + length > MemoryLimit && _error == null && !_ct.IsCancellationRequested) Monitor.Wait(_lock);
                _stats.Waited += Stopwatch.GetElapsedTime(from);
                _inMemory += length;
            }
            ThrowIfStopped();
            var data = new byte[length];
            read(new MemoryStream(data));
            lock (_lock)
            {
                _queue.Enqueue((target, data));
                Monitor.PulseAll(_lock);
            }
        }

        /// <summary>The archive is read to the end: wait for everything to be written. A write failure is an exception.</summary>
        public void Complete()
        {
            var from = Stopwatch.GetTimestamp();
            Join();
            _stats.Waited += Stopwatch.GetElapsedTime(from);
            ThrowIfStopped();
        }

        private void ThrowIfStopped()
        {
            lock (_lock)
                if (_error != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(_error).Throw();
            _ct.ThrowIfCancellationRequested();
        }

        private void Work()
        {
            while (true)
            {
                (string Target, byte[] Data) job;
                lock (_lock)
                {
                    while (_queue.Count == 0 && !_finished && _error == null && !_ct.IsCancellationRequested) Monitor.Wait(_lock);
                    if (_error != null || _ct.IsCancellationRequested || _queue.Count == 0) return;
                    job = _queue.Dequeue();
                }
                var from = Stopwatch.GetTimestamp();
                try
                {
                    EnsureFolder(job.Target);
                    using var file = File.OpenHandle(job.Target, FileMode.Create, FileAccess.Write, FileShare.None);
                    RandomAccess.Write(file, job.Data, 0);
                    RandomAccess.FlushToDisk(file); // see UnpackInto
                }
                catch (Exception ex)
                {
                    lock (_lock) { _error ??= ex; Monitor.PulseAll(_lock); }
                    return;
                }
                finally
                {
                    Array.Clear(job.Data);
                    _stats.AddDisk(Stopwatch.GetElapsedTime(from));
                }
                _progress.Wrote(job.Data.Length);
                _progress.FileDone();
                lock (_lock) { _inMemory -= job.Data.Length; Monitor.PulseAll(_lock); }
            }
        }

        /// <summary>Folders are created by the writing threads too: in EFS it takes as long as a file.</summary>
        private void EnsureFolder(string target)
        {
            var dir = Path.GetDirectoryName(target)!;
            if (_folders.ContainsKey(dir)) return;
            Directory.CreateDirectory(dir);
            _folders[dir] = true;
        }

        private void Join()
        {
            lock (_lock) { _finished = true; Monitor.PulseAll(_lock); }
            foreach (var t in _threads) t.Join();
        }

        public void Dispose()
        {
            // Reading the archive failed, the unwritten is no longer needed.
            lock (_lock) if (!_finished) _error ??= new OperationCanceledException();
            Join();
            _wake.Dispose();
            foreach (var (_, data) in _queue) Array.Clear(data);
            _queue.Clear();
        }

        /// <summary>A large file takes long to write, cancellation does not wait for its end.</summary>
        private sealed class Cancellable(Stream to, CancellationToken ct, Action<int> wrote) : Stream
        {
            public override void Write(byte[] buffer, int offset, int count)
            {
                ct.ThrowIfCancellationRequested();
                to.Write(buffer, offset, count);
                wrote(count);
            }

            public override bool CanRead => false;
            public override bool CanSeek => false;
            public override bool CanWrite => true;
            public override long Length => throw new NotSupportedException();
            public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
            public override void Flush() { }
            public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
            public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
            public override void SetLength(long value) => throw new NotSupportedException();
        }
    }

    /// <summary>Work folder: created, encrypted with EFS (new files in it are encrypted by Windows) and hidden.</summary>
    public static void PrepareWorkFolder(string folder)
    {
        var info = Directory.CreateDirectory(folder);
        try { File.Encrypt(folder); } catch (Exception ex) { Journal.Log(ex); } // EFS is not in all editions of Windows
        try { info.Attributes |= FileAttributes.Hidden | FileAttributes.NotContentIndexed; } catch { /* not important */ }
    }

    /// <summary>
    /// Deletes a folder, retrying while files are busy (up to 5 seconds, with pauses, do not call from the UI thread).
    /// The "sealed" mark (<see cref="SealedMarker"/>) is deleted last.
    /// </summary>
    public static void DeleteFolder(string folder)
    {
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                if (!Directory.Exists(folder)) return;
                var marker = Path.Combine(folder, SealedMarker);
                var failed = 0;
                foreach (var f in Directory.GetFiles(folder, "*", SearchOption.AllDirectories))
                {
                    if (string.Equals(f, marker, StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        File.SetAttributes(f, FileAttributes.Normal);
                        File.Delete(f);
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { failed++; }
                }
                if (failed > 0) throw new IOException(L.T("profiles.vault.files_not_deleted", ("count", failed), ("folder", folder)));
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (attempt == 9) PrivateJournal.LogGeneral("The profile folder was not deleted", ex);
                else Thread.Sleep(500);
            }
        }
    }

    /// <summary>The same in the background, for calling from the UI thread.</summary>
    public static Task DeleteFolderAsync(string folder) => Task.Run(() => DeleteFolder(folder));

    /// <summary>Sets the profile creation dates on a file and folder: they do not show when the file was rewritten.</summary>
    public static void Restamp(string path, DateTime stamp)
    {
        try
        {
            File.SetCreationTimeUtc(path, stamp);
            File.SetLastWriteTimeUtc(path, stamp);
            File.SetLastAccessTimeUtc(path, stamp);
            if (Path.GetDirectoryName(path) is { } dir)
            {
                Directory.SetLastWriteTimeUtc(dir, stamp);
                Directory.SetLastAccessTimeUtc(dir, stamp);
            }
        }
        catch { /* not important */ }
    }

    // ───────────────────────────── internal ─────────────────────────────

    private static void WriteVault(string vaultPath, byte[] publicKey, DateTime stamp, int padUnit, Action<Stream> writeArchive)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(vaultPath)!);
        var tmp = vaultPath + ".tmp";
        try
        {
            WriteVaultTmp(tmp, publicKey, padUnit, writeArchive);
        }
        catch
        {
            try { File.Delete(tmp); } catch { /* startup will remove it (SealOrphans) */ }
            throw; // the old vault is untouched
        }
        PasswordChange.Replacing(vaultPath, tmp);
        File.Move(tmp, vaultPath, overwrite: true);
        Restamp(vaultPath, stamp);
    }

    private static void WriteVaultTmp(string tmp, byte[] publicKey, int padUnit, Action<Stream> writeArchive)
    {
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            using (var enc = new EncryptStream(fs, publicKey))
            {
                using (var deflate = new DeflateStream(enc, CompressionLevel.Fastest, leaveOpen: true))
                {
                    writeArchive(deflate);
                    deflate.WriteByte(0); // end of archive
                }
                enc.Complete();
            }
            // Random "tail" up to a multiple size: the file size does not show how much data is in it.
            var pad = (int)((padUnit - fs.Length % padUnit) % padUnit);
            if (pad > 0) fs.Write(RandomNumberGenerator.GetBytes(pad));
            fs.Flush(flushToDisk: true);
        }
    }

    private static void WriteEntry(Stream archive, string path, long length, Action<Stream> writeData)
    {
        var name = Encoding.UTF8.GetBytes(path);
        var head = new byte[1 + 2 + name.Length + 8];
        head[0] = 1;
        BitConverter.TryWriteBytes(head.AsSpan(1, 2), (ushort)name.Length);
        name.CopyTo(head, 3);
        BitConverter.TryWriteBytes(head.AsSpan(3 + name.Length, 8), length);
        archive.Write(head);
        writeData(archive);
    }

    /// <summary>Archive entries one by one: path, length and a function that moves the entry's data into a stream.</summary>
    private static IEnumerable<(string Path, long Length, Action<Stream> Read)> ReadArchive(Stream s)
    {
        while (true)
        {
            var type = s.ReadByte();
            if (type < 0) throw new EndOfStreamException(L.T("profiles.vault.truncated")); // the end of the archive is always a zero byte
            if (type == 0) yield break;
            var lenBuf = new byte[2];
            s.ReadExactly(lenBuf);
            var name = new byte[BitConverter.ToUInt16(lenBuf)];
            s.ReadExactly(name);
            var sizeBuf = new byte[8];
            s.ReadExactly(sizeBuf);
            var size = BitConverter.ToInt64(sizeBuf);
            var consumed = false;
            yield return (Encoding.UTF8.GetString(name), size, target => { CopyExactly(s, target, size); consumed = true; });
            if (!consumed) CopyExactly(s, Stream.Null, size);
        }
    }

    private static void CopyExactly(Stream from, Stream to, long count)
    {
        var buffer = new byte[81920];
        while (count > 0)
        {
            var n = from.Read(buffer, 0, (int)Math.Min(buffer.Length, count));
            if (n <= 0) throw new EndOfStreamException();
            to.Write(buffer, 0, n);
            count -= n;
        }
    }

    /// <summary>Writes encrypted blocks. Complete() is mandatory: it writes the last block.</summary>
    private sealed class EncryptStream : Stream
    {
        private readonly Stream _out;
        private readonly AesGcm _gcm;
        private readonly byte[] _key;
        private readonly byte[] _prefix;
        private readonly byte[] _buffer = new byte[ChunkSize];
        private int _count;
        private long _counter;
        private bool _completed;

        public EncryptStream(Stream output, byte[] publicKey)
        {
            _out = output;
            _key = RandomNumberGenerator.GetBytes(32);
            _prefix = RandomNumberGenerator.GetBytes(4);
            using var rsa = RSA.Create();
            rsa.ImportSubjectPublicKeyInfo(publicKey, out _);
            var wrapped = rsa.Encrypt([.. _key, .. _prefix], RSAEncryptionPadding.OaepSHA256);
            _out.Write(Magic);
            _out.Write(BitConverter.GetBytes((ushort)wrapped.Length));
            _out.Write(wrapped);
            _gcm = new AesGcm(_key, 16);
        }

        public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

        public override void Write(ReadOnlySpan<byte> data)
        {
            while (data.Length > 0)
            {
                var n = Math.Min(data.Length, ChunkSize - _count);
                data[..n].CopyTo(_buffer.AsSpan(_count));
                _count += n;
                data = data[n..];
                if (_count == ChunkSize) WriteChunk(last: false);
            }
        }

        public void Complete()
        {
            if (_completed) return;
            WriteChunk(last: true);
            _completed = true;
        }

        private void WriteChunk(bool last)
        {
            var nonce = Nonce(_prefix, _counter++);
            var cipher = new byte[_count];
            var tag = new byte[16];
            _gcm.Encrypt(nonce, _buffer.AsSpan(0, _count), cipher, tag, [last ? (byte)1 : (byte)0]);
            _out.Write(BitConverter.GetBytes(_count | (last ? int.MinValue : 0)));
            _out.Write(cipher);
            _out.Write(tag);
            Array.Clear(_buffer);
            _count = 0;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _gcm.Dispose();
                CryptographicOperations.ZeroMemory(_key);
            }
            base.Dispose(disposing);
        }

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => true;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
    }

    /// <summary>Reads and checks encrypted blocks; a truncated or corrupt file is an error.</summary>
    private sealed class DecryptStream : Stream
    {
        private readonly Stream _in;
        private readonly AesGcm _gcm;
        private readonly byte[] _prefix;
        private byte[] _plain = [];
        private int _pos;
        private long _counter;
        private bool _done;

        public DecryptStream(Stream input, byte[] privateKey)
        {
            _in = input;
            var magic = new byte[4];
            input.ReadExactly(magic);
            if (!magic.AsSpan().SequenceEqual(Magic)) throw new InvalidDataException(L.T("profiles.vault.not_profile_file"));
            var lenBuf = new byte[2];
            input.ReadExactly(lenBuf);
            var wrapped = new byte[BitConverter.ToUInt16(lenBuf)];
            input.ReadExactly(wrapped);
            using var rsa = RSA.Create();
            rsa.ImportPkcs8PrivateKey(privateKey, out _);
            var keyAndPrefix = rsa.Decrypt(wrapped, RSAEncryptionPadding.OaepSHA256);
            _prefix = keyAndPrefix[32..36];
            _gcm = new AesGcm(keyAndPrefix.AsSpan(0, 32), 16);
            CryptographicOperations.ZeroMemory(keyAndPrefix);
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            while (_pos >= _plain.Length)
            {
                if (_done) return 0;
                NextChunk();
            }
            var n = Math.Min(buffer.Length, _plain.Length - _pos);
            _plain.AsSpan(_pos, n).CopyTo(buffer);
            _pos += n;
            return n;
        }

        private void NextChunk()
        {
            var head = new byte[4];
            _in.ReadExactly(head);
            var raw = BitConverter.ToInt32(head);
            var last = raw < 0;
            var len = raw & int.MaxValue;
            if (len > ChunkSize) throw new InvalidDataException(L.T("profiles.vault.damaged"));
            var cipher = new byte[len];
            _in.ReadExactly(cipher);
            var tag = new byte[16];
            _in.ReadExactly(tag);
            var plain = new byte[len];
            _gcm.Decrypt(Nonce(_prefix, _counter++), cipher, tag, plain, new byte[] { last ? (byte)1 : (byte)0 });
            Array.Clear(_plain);
            _plain = plain;
            _pos = 0;
            _done = last;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) { _gcm.Dispose(); Array.Clear(_plain); }
            base.Dispose(disposing);
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private static byte[] Nonce(byte[] prefix, long counter)
    {
        var nonce = new byte[12];
        prefix.CopyTo(nonce, 0);
        BitConverter.TryWriteBytes(nonce.AsSpan(4), counter);
        return nonce;
    }
}

/// <summary>What was in the engine archive and how long writing the files took (the <see cref="OpenTrace"/> log).</summary>
public sealed class UnsealStats
{
    private readonly Dictionary<string, (int Files, long Bytes)> _groups = new();

    public int Files { get; private set; }
    public long Bytes { get; private set; }
    /// <summary>Of them small ones, up to 64 KB.</summary>
    public int Small { get; private set; }
    /// <summary>How many threads wrote files.</summary>
    public int Threads { get; internal set; }
    /// <summary>Creating, writing and closing files, the sum over all threads.</summary>
    public TimeSpan DiskTime => TimeSpan.FromTicks(Interlocked.Read(ref _disk));
    /// <summary>How long reading the archive stood waiting for writes.</summary>
    public TimeSpan Waited { get; internal set; }

    private long _disk;
    internal void AddDisk(TimeSpan took) => Interlocked.Add(ref _disk, took.Ticks);

    internal void Add(string path, long length)
    {
        Files++;
        Bytes += length;
        if (length <= 64 * 1024) Small++;
        // Only the engine profile section (EBWebView/WV2Profile_main/<section>/…): deeper folder names may contain site addresses.
        var parts = path.Split('/');
        var group = parts.Length > 3 && parts[1].StartsWith("WV2Profile_") ? parts[2] : "other";
        var g = _groups.GetValueOrDefault(group);
        _groups[group] = (g.Files + 1, g.Bytes + length);
    }

    /// <summary>The most numerous sections: "Service Worker 120 files 15.2 MB; …".</summary>
    public string Top(int count = 8) => string.Join("; ", _groups.OrderByDescending(g => g.Value.Files).Take(count)
        .Select(g => $"{g.Key} {g.Value.Files} files {g.Value.Bytes / 1048576.0:0.0} MB"));
}

/// <summary>
/// The key the browser engine encrypts cookies with: in "Local State" as base64("DPAPI" + key encrypted
/// for the Windows user). On another computer it must be encrypted anew.
/// </summary>
public static class CookieKey
{
    public static byte[]? Read(string localStatePath)
    {
        try
        {
            if (Blob(localStatePath) is not { } blob) return null;
            return ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return null;
        }
    }

    public static bool CanRead(string localStatePath)
    {
        try
        {
            if (Blob(localStatePath) is not { } blob) return false;
            ProtectedData.Unprotect(blob, null, DataProtectionScope.CurrentUser);
            return true;
        }
        catch { return false; }
    }

    private static byte[]? Blob(string localStatePath)
    {
        if (!File.Exists(localStatePath)) return null;
        var root = JsonNode.Parse(File.ReadAllText(localStatePath));
        var encoded = root?["os_crypt"]?["encrypted_key"]?.GetValue<string>();
        if (string.IsNullOrEmpty(encoded)) return null;
        var blob = Convert.FromBase64String(encoded);
        return blob.Length < 5 || Encoding.ASCII.GetString(blob, 0, 5) != "DPAPI" ? null : blob[5..];
    }

    public static void Write(string localStatePath, byte[] key)
    {
        if (!File.Exists(localStatePath)) return;
        var root = JsonNode.Parse(File.ReadAllText(localStatePath)) as JsonObject ?? new JsonObject();
        var protectedKey = ProtectedData.Protect(key, null, DataProtectionScope.CurrentUser);
        var os = root["os_crypt"] as JsonObject ?? new JsonObject();
        os["encrypted_key"] = Convert.ToBase64String([.. "DPAPI"u8, .. protectedKey]);
        root["os_crypt"] = os;
        File.WriteAllText(localStatePath, root.ToJsonString());
    }
}
