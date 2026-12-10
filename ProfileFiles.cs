using System.IO;
using System.Text;

namespace MyBrowser;

/// <summary>
/// Файлы профиля: profile.json, закладки, история, иконки, снимок рамки. У профиля без пароля это обычная папка,
/// у профиля с паролем — файлы в памяти, которые на диск попадают только зашифрованными (data.vault).
/// Пути относительные, с «/»: «icons/abc.png».
/// </summary>
public abstract class ProfileFiles
{
    public abstract byte[]? Read(string path);
    public abstract void Write(string path, byte[] data);
    public abstract void Delete(string path);
    /// <summary>Файлы, путь которых начинается с <paramref name="prefix"/>.</summary>
    public abstract IEnumerable<string> List(string prefix);
    /// <summary>Немедленно записать отложенные изменения.</summary>
    public virtual void Flush() { }

    public string? ReadText(string path) => Read(path) is { } b ? Encoding.UTF8.GetString(b) : null;
    public void WriteText(string path, string text) => Write(path, new UTF8Encoding(false).GetBytes(text));
}

/// <summary>Файлы профиля без пароля — обычная папка. JSON-файлы пишутся надёжно: через временный файл и .bak.</summary>
public sealed class FolderFiles : ProfileFiles
{
    public string Root { get; }

    public FolderFiles(string root) => Root = root;

    private string Full(string path) => Path.Combine(Root, path.Replace('/', Path.DirectorySeparatorChar));

    public override byte[]? Read(string path)
    {
        var full = Full(path);
        foreach (var p in path.EndsWith(".json") ? new[] { full, full + ".bak" } : new[] { full })
        {
            try { if (File.Exists(p)) return File.ReadAllBytes(p); }
            catch (Exception ex) { App.Log(ex); }
        }
        return null;
    }

    public override void Write(string path, byte[] data)
    {
        try
        {
            var full = Full(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            if (!path.EndsWith(".json")) { File.WriteAllBytes(full, data); return; }
            var tmp = full + ".tmp";
            using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(data);
                fs.Flush(flushToDisk: true);
            }
            if (!File.Exists(full)) File.Move(tmp, full);
            else
            {
                try { File.Replace(tmp, full, full + ".bak", ignoreMetadataErrors: true); }
                catch (IOException)
                {
                    File.Copy(tmp, full, overwrite: true);
                    File.Delete(tmp);
                }
            }
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public override void Delete(string path)
    {
        try { File.Delete(Full(path)); } catch { /* не важно */ }
    }

    public override IEnumerable<string> List(string prefix)
    {
        var dir = Path.GetDirectoryName(Full(prefix + "x"))!;
        if (!Directory.Exists(dir)) return [];
        return Directory.GetFiles(dir, "*", SearchOption.AllDirectories)
            .Select(f => Path.GetRelativePath(Root, f).Replace('\\', '/'))
            .Where(f => f.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Файлы профиля с паролем: живут в памяти, на диск — только зашифрованным файлом data.vault (открытым ключом профиля,
/// поэтому для записи пароль не нужен). Запись откладывается на пару секунд, чтобы не шифровать всё на каждый щелчок.
/// </summary>
public sealed class VaultFiles : ProfileFiles
{
    private readonly Dictionary<string, byte[]> _files;
    private readonly string _vaultPath;
    private readonly byte[] _publicKey;
    private readonly DateTime _stamp;
    private readonly object _lock = new();
    private readonly Timer _timer;
    private bool _dirty;

    private VaultFiles(Dictionary<string, byte[]> files, string vaultPath, byte[] publicKey, DateTime stamp)
    {
        _files = files;
        _vaultPath = vaultPath;
        _publicKey = publicKey;
        _stamp = stamp;
        _timer = new Timer(_ => Flush());
    }

    /// <summary>Открывает data.vault закрытым ключом (его нет — пустые файлы).</summary>
    public static VaultFiles Open(ProfileInfo p, byte[] privateKey)
    {
        var path = ProfileStore.DataVaultPath(p.Id);
        var files = File.Exists(path) ? ProfileVault.ReadFiles(path, privateKey) : new Dictionary<string, byte[]>();
        return new VaultFiles(files, path, Convert.FromBase64String(p.Crypto!.PublicKey), p.CreatedUtc);
    }

    /// <summary>Новые файлы (при установке пароля) — сразу записываются шифром.</summary>
    public static VaultFiles Create(ProfileInfo p, Dictionary<string, byte[]> files)
    {
        var v = new VaultFiles(files, ProfileStore.DataVaultPath(p.Id), Convert.FromBase64String(p.Crypto!.PublicKey), p.CreatedUtc);
        v._dirty = true;
        v.Flush();
        return v;
    }

    public override byte[]? Read(string path)
    {
        lock (_lock) return _files.TryGetValue(path, out var b) ? b : null;
    }

    public override void Write(string path, byte[] data)
    {
        lock (_lock) { _files[path] = data; _dirty = true; }
        _timer.Change(2000, Timeout.Infinite);
    }

    public override void Delete(string path)
    {
        lock (_lock) { if (_files.Remove(path)) _dirty = true; }
        _timer.Change(2000, Timeout.Infinite);
    }

    public override IEnumerable<string> List(string prefix)
    {
        lock (_lock) return _files.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList();
    }

    public override void Flush()
    {
        lock (_lock)
        {
            if (!_dirty) return;
            try
            {
                ProfileVault.WriteFiles(_vaultPath, _files, _publicKey, _stamp);
                _dirty = false;
            }
            catch (Exception ex) { App.Log(ex); }
        }
    }

    /// <summary>Все файлы (для снятия пароля).</summary>
    public Dictionary<string, byte[]> Snapshot()
    {
        lock (_lock) return new Dictionary<string, byte[]>(_files);
    }

    /// <summary>Профиль закрыт: записать изменения и забыть содержимое.</summary>
    public void Close()
    {
        _timer.Dispose();
        Flush();
        lock (_lock)
        {
            foreach (var b in _files.Values) Array.Clear(b);
            _files.Clear();
        }
    }
}
