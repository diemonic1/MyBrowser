namespace MyBrowser;

/// <summary>
/// Профили с паролем: пока профиль открыт (<see cref="OpenedVault"/>), его движок работает в рабочей папке <c>Profiles\w-*</c> (<see cref="WorkFolder"/>); из профиля
/// ушли — папка запечатывается в зашифрованный файл, вошли — распаковывается. И то и другое идёт в фоне, интерфейс не ждёт.
/// Падение программы закрывает сторож (<see cref="ProfileRecovery"/>). Зовётся из потока интерфейса.
/// </summary>
public static class ProfileSealing
{
    /// <summary>Закрывающийся профиль: его данные записаны; его движок завершился и папка запечатана.</summary>
    private sealed record Leaving(Task Saved, Task Sealed);

    /// <summary>Профили, из которых ушли (id → что ещё делается).</summary>
    private static readonly Dictionary<string, Leaving> Sealing = new();

    /// <summary>Папки, которые не удалось запечатать (id → папка): в них свежие данные, перед новым открытием запечатывание повторяется.</summary>
    private static readonly Dictionary<string, WorkFolder> Failed = new();

    public static bool IsBusy(ProfileInfo p) => Sealing.TryGetValue(p.Id, out var t) && !t.Sealed.IsCompleted;

    public static bool SealFailed(string id)
    {
        lock (Failed) return Failed.ContainsKey(id);
    }

    public static IEnumerable<string> PendingIds => Sealing.Keys.ToList();

    /// <summary>За этот запуск уже закрывали профиль с паролем: выход ждёт запечатывания и дописывает то, что не записалось.</summary>
    public static bool Used { get; private set; }

    /// <summary>
    /// Из профиля ушли, страницы закрыты: в фоне дождаться движка, записать хранилище и запечатать рабочую папку (открытым ключом — пароль
    /// не нужен). Папка ещё распаковывалась — распаковка бросается, архив остаётся прежним.
    /// </summary>
    /// <param name="engineGone">Движок завершился (или так и не запускался).</param>
    public static void Start(OpenedVault vault, Task engineGone)
    {
        if (!vault.End()) return;
        var (p, files, work) = (vault.Profile, vault.Files, vault.Work);
        PrivateJournal.Closing(files);
        Used = true;
        work.Leave();
        var saved = Task.Run(async () =>
        {
            files.Flush(); // вкладки и закладки — на диск сразу, не дожидаясь движка
            try { await engineGone; } catch (Exception ex) { PrivateJournal.LogGeneral("Ожидание движка закрытого профиля", ex); }
            OpenTrace.Step("прежний профиль: движок завершился (в фоне)");
            PrivateJournal.Closed(files);
            files.Close(); // не записалось — данные не теряются: VaultFiles держит их и повторяет запись
        });
        var done = Task.Run(async () =>
        {
            try
            {
                await saved;
                await work.SealAsync(EngineWait);
                OpenTrace.Step("прежний профиль запечатан (в фоне)");
            }
            catch (Exception ex)
            {
                PrivateJournal.LogGeneral("Профиль с паролем не запечатался", ex);
                lock (Failed) Failed[p.Id] = work;
                if (EngineFolders.IsOpening(work.Path)) _ = SealLaterAsync(p.Id, work);
                throw;
            }
        });
        _ = done.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // ошибка уже в журнале
        Sealing[p.Id] = new(saved, done);
    }

    /// <summary>
    /// Страница подключалась дольше, чем ждало запечатывание: запустится ли движок, было не известно. Выяснилось — папка запечатывается сама, а не
    /// лежит расшифрованной до следующего открытия. Программа закроется раньше — запечатает сторож.
    /// </summary>
    private static async Task SealLaterAsync(string id, WorkFolder work)
    {
        try
        {
            await EngineFolders.OpenedAsync(work.Path).ConfigureAwait(false);
            await work.SealAsync(EngineWait).ConfigureAwait(false);
            lock (Failed) if (Failed.GetValueOrDefault(id) == work) Failed.Remove(id);
        }
        catch (Exception ex) { PrivateJournal.LogGeneral("Профиль с паролем не запечатался и после ожидания страницы", ex); }
    }

    /// <summary>Ждёт запечатывания профиля; false — не запечаталось (рабочая папка осталась).</summary>
    public static async Task<bool> WaitAsync(string id)
    {
        if (Sealing.TryGetValue(id, out var leaving))
        {
            try { await leaving.Sealed; } catch { /* ошибка уже в журнале, папка — в Failed */ }
            // Пока ждали, профиль могли открыть и закрыть ещё раз — ту запись не трогаем.
            if (Sealing.TryGetValue(id, out var now) && now == leaving) Sealing.Remove(id);
        }
        return !SealFailed(id); // не вышло сразу, но с тех пор запечаталась (SealLaterAsync) — всё в порядке
    }

    /// <summary>Ждёт запечатывания; если прошлое не удалось — пробует ещё раз. false — открывать или переделывать профиль сейчас нельзя.</summary>
    public static async Task<bool> EnsureAsync(ProfileInfo p)
    {
        if (await WaitAsync(p.Id)) return true;
        WorkFolder? work;
        lock (Failed) Failed.TryGetValue(p.Id, out work);
        if (work == null) return true; // запечаталась только что
        // Файл обычно держит ещё не закрывшийся процесс движка — несколько попыток с паузой.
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
                if (attempt == 3) { PrivateJournal.LogGeneral("Профиль с паролем не запечатался повторно", ex); return false; }
                await Task.Delay(2000 * attempt);
            }
        }
        return false;
    }

    /// <summary>
    /// Открывает зашифрованные файлы профиля (настройки, закладки, вкладки, история); null — не получилось. Из профиля только что ушли —
    /// ждёт записи его данных, но не движка и не запечатывания.
    /// </summary>
    public static async Task<VaultFiles?> OpenFilesAsync(ProfileInfo p, byte[] key)
    {
        try
        {
            // Он ещё расшифрован: вторые файлы того же профиля писались бы наперегонки с первыми.
            if (OpenedVault.IsOpen(p.Id)) throw new InvalidOperationException(L.T("profiles.already_open"));
            if (Sealing.TryGetValue(p.Id, out var leaving))
                try { await leaving.Saved; } catch { /* незаписанное осталось в памяти, VaultFiles.Open возьмёт его */ }
            return await Task.Run(() => VaultFiles.Open(p, key));
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Данные профиля с паролем не открылись", ex);
            return null;
        }
    }

    /// <summary>Начинает распаковку движка профиля в новую рабочую папку — после запечатывания прошлого сеанса.</summary>
    internal static WorkFolder Unpack(ProfileInfo p, byte[] key) => WorkFolder.Open(p, key, EnsureAsync(p), StartGuard, Protect);

    /// <summary>В тестах — без сторожа, без EFS и с коротким ожиданием движка.</summary>
    internal static Action<string>? StartGuard { get; set; } = ProfileRecovery.StartGuard;
    internal static Action<string>? Protect { get; set; }
    internal static TimeSpan EngineWait { get; set; } = TimeSpan.FromSeconds(30);
}
