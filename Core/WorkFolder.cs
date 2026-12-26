using System.Security.Cryptography;
using System.Text.Json;

namespace MyBrowser;

/// <summary>
/// Рабочая папка движка открытого профиля с паролем: от начала распаковки архива до запечатывания обратно.
/// Интерфейс профиля открывается сразу, а папка готовится в фоне (<see cref="Unpacked"/>), поэтому уйти из профиля, выйти или упасть
/// программа может и посреди распаковки. Правило одно: пока папка не распакована целиком, в ней лежит отметка
/// <see cref="ProfileVault.UnpackingMarker"/>, движок в ней не запускается и её не запечатывает никто — она просто удаляется, архив цел.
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

    /// <summary>Папка готова, движку можно в ней работать. Отменена — из профиля ушли раньше; ошибка — папки нет, архив не тронут.</summary>
    public Task Unpacked { get; private set; } = Task.CompletedTask;

    /// <summary>Сколько уже распаковано (полоска загрузки профиля).</summary>
    public UnpackProgress Progress { get; } = new();

    /// <summary>Профиль открылся с копии, спасённой после падения (сторожем или запуском).</summary>
    public bool Recovered { get; private set; }

    /// <summary>
    /// Начинает распаковку в новую папку. Ключ копируется и затирается, когда распаковка кончится, — вызвавший затирает свой сам.
    /// </summary>
    /// <param name="previous">Запечатывание прошлого сеанса: распаковка ждёт его, иначе открылась бы старая копия; false — не запечатался, открывать нельзя.</param>
    /// <param name="guard">Запуск сторожа: зовётся, когда папка с отметкой уже есть.</param>
    /// <param name="protect">Шифрование пустой папки (в тестах — без EFS).</param>
    /// <param name="leftoverWait">Сколько ждать движок, который держит папку прошлого запуска.</param>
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
            // Без отмены: кто ждёт эту папку, должен дождаться и прошлого запечатывания.
            if (previous != null && !await previous) throw new PreviousSessionException();
            // Прошлый запуск программы тоже мог не запечатать свою папку: в ней данные новее архива, и открытая с архива копия потом легла бы поверх них.
            if (!ProfileRecovery.SealLeftovers(_id, _publicKey, _stamp, leftoverWait)) throw new PreviousSessionException();
            ct.ThrowIfCancellationRequested();
            var main = ProfileStore.WebVaultPath(_id);
            var recovery = ProfileStore.RecoveryVaultPath(_id);
            var source = File.Exists(recovery) ? recovery : main;
            var marker = System.IO.Path.Combine(Path, ProfileVault.UnpackingMarker);
            Directory.CreateDirectory(Path);
            File.WriteAllText(marker, ""); // до первого файла из архива
            protect(Path);
            guard?.Invoke(Path);
            OpenTrace.Step("движок: распаковка началась");
            if (File.Exists(source))
            {
                var stats = ProfileVault.UnpackInto(source, Path, key, ct, Progress);
                OpenTrace.Step($"движок распакован: файлов {stats.Files} (до 64 КБ — {stats.Small}), {stats.Bytes / 1048576.0:0.0} МБ, потоков {stats.Threads}, "
                    + $"запись на диск во всех потоках {stats.DiskTime.TotalMilliseconds:0} мс, чтение архива ждало записи {stats.Waited.TotalMilliseconds:0} мс");
                OpenTrace.Step("в архиве: " + stats.Top());
            }
            if (source == recovery)
            {
                // Свежая копия после падения становится основной. Не вышло — открывать нельзя: при закрытии она пережила бы новую основную и вернулась поверх неё.
                File.Move(recovery, main, overwrite: true);
                ProfileVault.Restamp(main, _stamp);
                Recovered = true;
            }
            // Порядок важен: сначала «чья папка», потом снимается отметка — с этого мига папка целая и её запечатают даже после падения.
            // «Чья» — на диск сразу: выключат питание — папка без неё ничья, и сеанс пропал бы.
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

    /// <summary>Из профиля уходят: недоделанная распаковка бросается. Готовой папки это не касается.</summary>
    public void Leave() => _leave.Cancel();

    /// <summary>
    /// Запечатывает папку и удаляет её. Зовётся, когда страницы закрыты и движок завершился. Папка не готова — распаковка бросается и ничего
    /// не пишется. Движок так и держит папку дольше <paramref name="engineWait"/> или файл не прочитался — исключение: папка и прежний архив целы.
    /// </summary>
    public async Task SealAsync(TimeSpan engineWait)
    {
        Leave();
        try { await Unpacked.ConfigureAwait(false); }
        catch { return; } // папку уже удалила сама распаковка, архив не тронут
        await Task.Run(() => Seal(engineWait)).ConfigureAwait(false);
    }

    private void Seal(TimeSpan engineWait)
    {
        if (!_complete) return;
        if (!DataTransfer.WaitForBrowserExit(System.IO.Path.Combine(Path, "EBWebView", "lockfile"), engineWait))
            throw new IOException("Браузерный движок не отпустил рабочую папку профиля.");
        using var lk = ProfileRecovery.Lock(Path);
        if (Directory.Exists(Path)) ProfileVault.SealFolder(Path, ProfileStore.WebVaultPath(_id), _publicKey, _stamp);
    }
}

/// <summary>Прошлый сеанс профиля не запечатался: открывать его копию нельзя — она старее.</summary>
public sealed class PreviousSessionException() : Exception("Данные прошлого сеанса профиля ещё не запечатаны.");

/// <summary>
/// Куда идут ошибки, пока программа имеет дело с профилем с паролем. Такой профиль открыт — в его зашифрованные файлы. Из него ушли, но движок
/// ещё завершается (следующий профиль уже открыт) — тоже в них: чьё это сообщение, не узнать, а в общий журнал чужое попасть не должно.
/// Такой профиль открыт вкладками в окне другого — тоже в его файлы, а не в общий журнал.
/// Пока такой профиль открыт или закрывается, отчёты об ошибках не отправляются; пока открыто инкогнито — тоже (<see cref="Incognito"/>).
/// </summary>
public static class PrivateJournal
{
    private static readonly object Lock = new();
    private static VaultFiles? _open;
    /// <summary>Профили с паролем, чьи вкладки открыты в окнах другого профиля.</summary>
    private static readonly List<VaultFiles> Tabs = new();
    private static readonly List<VaultFiles> Leaving = new();

    /// <summary>Открыли профиль (<paramref name="files"/> — null у профиля без пароля).</summary>
    public static void Opened(VaultFiles? files)
    {
        lock (Lock)
        {
            _open = files;
            if (files != null) Tabs.Remove(files); // был открыт вкладками, стал основным
            Apply();
        }
    }

    /// <summary>Профиль с паролем открыли вкладкой в окне другого профиля.</summary>
    public static void OpenedInTab(VaultFiles files)
    {
        lock (Lock)
        {
            if (!Tabs.Contains(files)) Tabs.Add(files);
            Apply();
        }
    }

    /// <summary>Из профиля уходят: страницы ещё закрываются, их ошибки остаются в нём.</summary>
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

    /// <summary>Движок завершился — больше писать в этот профиль нечего. Звать до <see cref="VaultFiles.Close"/>.</summary>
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

    /// <summary>Идёт сессия инкогнито (или её движок ещё завершается): отчёты об ошибках не отправляются, в журнале нет адресов и имён.</summary>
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
            if (all.Count == 0) return; // закрылся как раз сейчас
            var to = all[0];
            // Профилей с паролем сейчас несколько, и чьё это сообщение, не узнать: подробности одного в другой не пишем.
            if (all.Count > 1) text = text.Split([':', '\r', '\n'], 4) is { Length: 4 } p ? $"{p[0]}:{p[1]}:{p[2]} (подробности скрыты: открыт или закрывался другой профиль)\n\n" : "";
            to.AppendLog("errors.log", text);
        }
        catch { /* журнал не критичен */ }
    }

    /// <summary>Ошибка о профиле с паролем — в общий журнал: без путей и имён (в именах файлов движка бывают адреса сайтов).</summary>
    public static void LogGeneral(string what, Exception ex)
    {
        while (ex is AggregateException { InnerExceptions.Count: 1 } a) ex = a.InnerExceptions[0];
        var root = ex;
        while (root.InnerException != null) root = root.InnerException;
        Journal.LogGeneral($"{what}: {ex.GetType().Name}, {root.GetType().Name} 0x{root.HResult:X8}");
    }
}
