using System.Collections.Concurrent;
using System.IO;
using System.Text;
using System.Text.Json;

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

    /// <summary>
    /// Читает JSON-файл профиля. Основной файл не разбирается (испорчен) — берётся резервная копия .bak (у обычной папки).
    /// Ничего не разобралось — null; испорченный файл при этом откладывается в сторону, чтобы следующая запись его не стёрла.
    /// Закладки, история и загрузки тоже могут читать свои файлы так.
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
            catch (JsonException ex) { Journal.Log(new InvalidDataException("Файл профиля " + path + " испорчен, пробую резервную копию.", ex)); }
            broken ??= bytes;
        }
        if (broken != null) KeepBroken(path, broken);
        return null;
    }

    /// <summary>Содержимое файла и его резервных копий — по порядку, от свежего к старому.</summary>
    protected virtual IEnumerable<byte[]> ReadCandidates(string path)
    {
        if (Read(path) is { } b) yield return b;
    }

    /// <summary>Сохранить копию испорченного файла (у обычной папки это делает сама запись — см. JsonFiles.Write).</summary>
    protected virtual void KeepBroken(string path, byte[] data) { }
}

/// <summary>
/// Надёжная запись JSON-файлов: во временный файл и подмена, прежний файл становится .bak. Если на месте основного лежит
/// испорченный файл (не нами записанный и не разбирается), он откладывается в «имя.broken-дата» — иначе подмена
/// вытеснила бы им хорошую резервную копию.
/// </summary>
public static class JsonFiles
{
    /// <summary>Файлы, которые записали мы сами: длина и время записи (такие заново не проверяем).</summary>
    private static readonly ConcurrentDictionary<string, (long Length, DateTime Time)> Ours = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, object> Locks = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Один файл пишет один поток за раз.</summary>
    internal static object LockOf(string full) => Locks.GetOrAdd(full, _ => new object());

    /// <summary>
    /// Записывает файл; ошибка — исключение. <paramref name="durable"/> — дождаться, пока данные лягут на диск
    /// (для ключей профилей и смены пароля); обычным сохранениям хватает подмены через временный файл и .bak.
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
                    // Подменить файл не дали (бывает, если программа запущена из «песочницы» другого приложения,
                    // где AppData подменена копией) — тогда хотя бы перезаписываем его, чтобы изменения не терялись.
                    Journal.Log(ex);
                    try { File.Copy(full, bak, overwrite: true); } catch { /* без резервной копии */ }
                    File.Copy(tmp, full, overwrite: true);
                    File.Delete(tmp);
                }
            }
            try
            {
                var info = new FileInfo(full);
                Ours[full] = (info.Length, info.LastWriteTimeUtc);
            }
            catch { /* проверим в следующий раз */ }
        }
    }

    /// <summary>Откладывает испорченный файл в сторону: «имя.broken-ГГГГММДД-ЧЧММСС».</summary>
    public static void KeepBroken(string full)
    {
        var aside = full + ".broken-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
        try
        {
            if (File.Exists(aside)) aside += "-" + Guid.NewGuid().ToString("N")[..6];
            File.Move(full, aside);
            Journal.Log(new InvalidDataException("Испорченный файл отложен: " + aside));
        }
        catch (Exception ex)
        {
            // Не переносится — хотя бы копия.
            try { File.Copy(full, aside, overwrite: true); } catch { /* ничего не сделать */ }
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

    /// <summary>Файл разбирается как JSON. Прочитать не удалось (занят) — считаем целым: не трогаем то, чего не видели.</summary>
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

    /// <summary>Читает файл, повторяя при временных ошибках (файл держит антивирус или индексатор). Нет файла — null.</summary>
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

/// <summary>Файлы профиля без пароля — обычная папка. JSON-файлы пишутся надёжно (JsonFiles): через временный файл и .bak.</summary>
public sealed class FolderFiles : ProfileFiles
{
    public string Root { get; }

    public FolderFiles(string root) => Root = root;

    /// <summary>Полный путь файла профиля.</summary>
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

    /// <summary>Обычная запись: ошибка уходит в журнал.</summary>
    public override void Write(string path, byte[] data)
    {
        try { WriteChecked(path, data); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Запись, которая сообщает об ошибке исключением (для мест, где потеря записи недопустима).</summary>
    public void WriteChecked(string path, byte[] data, bool durable = false)
    {
        var full = PathOf(path);
        if (path.EndsWith(".json")) { JsonFiles.Write(full, data, durable); return; }
        lock (JsonFiles.LockOf(full)) // значок сайта пишут несколько вкладок сразу
        {
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            using var fs = OpenForWriting(full);
            fs.Write(data);
            fs.Flush(flushToDisk: durable);
        }
    }

    /// <summary>Файл как раз читают (мы сами, антивирус, индексатор) — это доли секунды: ещё несколько попыток.</summary>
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
        try { File.Delete(PathOf(path)); } catch { /* не важно */ }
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
/// Файлы профиля с паролем: живут в памяти, на диск — только зашифрованным файлом data.vault (открытым ключом профиля,
/// поэтому для записи пароль не нужен). Запись откладывается на пару секунд, чтобы не шифровать всё на каждый щелчок:
/// отсчёт идёт от первого изменения (новые изменения его не откладывают), после ошибки записи — с нарастающей паузой.
/// </summary>
public sealed class VaultFiles : ProfileFiles
{
    private readonly Dictionary<string, byte[]> _files;
    private readonly string _vaultPath;
    private readonly byte[] _publicKey;
    private readonly DateTime _stamp;
    private readonly object _lock = new();
    /// <summary>Одна запись на диск за раз (таймер, Flush и Close не пишут одновременно).</summary>
    private readonly object _flushLock = new();
    private readonly Timer _timer;
    private bool _dirty;
    /// <summary>Номер изменения: запись снимка снимает «грязный» флаг, только если за время записи ничего не менялось.</summary>
    private long _generation;
    /// <summary>Таймер записи уже заведён — новые изменения его не переводят.</summary>
    private bool _armed;
    private int _failures;
    private bool _closed;
    /// <summary>Содержимое забыто, таймер остановлен — этот объект больше нельзя открывать заново.</summary>
    private bool _disposed;

    // Порядок замков везде один: сначала Pending, потом _lock — иначе Open и Close могут ждать друг друга вечно.

    /// <summary>
    /// Закрытые профили, чьи изменения не удалось записать: данные остаются в памяти, запись повторяется по таймеру,
    /// при выходе (FlushPending) и при новом открытии профиля (берутся эти, свежие данные, а не старый файл).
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

    /// <summary>Открывает data.vault закрытым ключом (его нет — пустые файлы).</summary>
    public static VaultFiles Open(ProfileInfo p, byte[] privateKey)
    {
        var path = ProfileStore.DataVaultPath(p.Id);
        lock (Pending)
        {
            // Прошлый сеанс не записался — его данные свежее файла на диске.
            var waiting = Pending.FirstOrDefault(v => string.Equals(v._vaultPath, path, StringComparison.OrdinalIgnoreCase));
            if (waiting != null)
            {
                Pending.Remove(waiting);
                bool alive;
                lock (waiting._lock)
                {
                    // Мог успеть записаться и забыть содержимое — тогда читаем файл заново.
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
    /// Дописывает текст в журнал внутри профиля (errors.log): чтение-дописывание под замком, размер ограничен —
    /// старые записи отрезаются.
    /// </summary>
    public void AppendLog(string path, string text, int maxBytes = 256 * 1024)
    {
        lock (_lock)
        {
            if (_disposed) return; // профиль закрыт и забыт
            var add = Encoding.UTF8.GetBytes(text);
            _files.TryGetValue(path, out var old);
            old ??= [];
            var start = 0;
            if (old.Length + add.Length > maxBytes)
            {
                // Оставляем последние ~3/4 лимита, с начала строки.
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

    /// <summary>Заводит запись: через 2 с после первого изменения, после ошибок — позже (до минуты).</summary>
    private void Arm()
    {
        int delay;
        lock (_lock)
        {
            if (_armed || !_dirty) return;
            _armed = true;
            delay = (int)Math.Min(60_000, 2000 * Math.Pow(2, Math.Min(_failures, 5)));
        }
        try { _timer.Change(delay, Timeout.Infinite); } catch (ObjectDisposedException) { /* профиль закрыт */ }
    }

    public override void Flush()
    {
        try { FlushCore(); }
        catch { return; /* ошибка уже в журнале, запись повторится */ }
        bool finish;
        lock (_lock) finish = _closed && !_dirty && _files.Count > 0;
        if (finish) Close(); // закрытый профиль наконец записался — забыть содержимое
    }

    /// <summary>
    /// Шифрует снимок файлов и пишет его на диск. Снимок берётся под замком, а долгое шифрование и запись идут без него —
    /// страницы и журнал в это время не ждут. Ошибка — исключение (и новая попытка позже).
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
                // Массивы не меняются на месте (запись заменяет их новыми), поэтому хватает копии словаря.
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
            Arm(); // за время записи что-то поменялось — запишем и это
        }
    }

    /// <summary>Все файлы (для снятия пароля).</summary>
    public Dictionary<string, byte[]> Snapshot()
    {
        lock (_lock) return new Dictionary<string, byte[]>(_files);
    }

    /// <summary>
    /// Профиль закрыт: записать изменения и забыть содержимое. Не записалось (после нескольких попыток) — данные
    /// не выбрасываются: остаются в памяти, запись повторяется в фоне и при выходе. Возвращает, записалось ли.
    /// Вызывать не из потока интерфейса: шифрование и повторы занимают время.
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
                if (!_closed) return true; // профиль успели открыть снова — данные живут дальше
                if (_dirty)
                {
                    Journal.Log(new IOException("Данные профиля с паролем не записались в " + _vaultPath + " — остаются в памяти, запись повторится."));
                    if (!Pending.Contains(this)) Pending.Add(this);
                    return false;
                }
                ForgetLocked();
                Pending.Remove(this);
            }
        _timer.Dispose();
        return true;
    }

    /// <summary>Забыть содержимое (под обоими замками).</summary>
    private void ForgetLocked()
    {
        foreach (var b in _files.Values) Array.Clear(b);
        _files.Clear();
        _dirty = false;
        _closed = true;
        _disposed = true;
    }

    /// <summary>
    /// Выбросить без записи: данные уже перенесены в другое место (пароль снят). Иначе отложенная запись могла бы
    /// позже воскресить удалённый data.vault старым ключом.
    /// </summary>
    public void Discard()
    {
        lock (Pending)
            lock (_lock)
            {
                ForgetLocked();
                Pending.Remove(this);
            }
        lock (_flushLock) { } // дождаться записи, если она как раз идёт
        _timer.Dispose();
    }

    /// <summary>Выбросить незаписанный сеанс профиля (если есть) — перед установкой нового пароля.</summary>
    public static void DiscardPending(string profileId)
    {
        var path = ProfileStore.DataVaultPath(profileId);
        List<VaultFiles> stale;
        lock (Pending) stale = Pending.Where(v => string.Equals(v._vaultPath, path, StringComparison.OrdinalIgnoreCase)).ToList();
        foreach (var v in stale) v.Discard();
    }

    /// <summary>Есть закрытые профили, чьи данные только в памяти: на диск они не записались.</summary>
    public static bool HasPending
    {
        get { lock (Pending) return Pending.Count > 0; }
    }

    /// <summary>Выход из программы: ещё раз записать то, что не записалось при закрытии профилей. Осталось ли что-то — <see cref="HasPending"/>.</summary>
    public static void FlushPending()
    {
        List<VaultFiles> list;
        lock (Pending) list = Pending.ToList();
        foreach (var v in list) v.Close();
    }
}
