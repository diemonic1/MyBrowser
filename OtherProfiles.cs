using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Профили, чьи вкладки или собственные окна открыты рядом с окнами основного (docs/ARCHITECTURE.md, п. 72 и 77). Профиль здесь — пока есть хоть одно
/// его окно или вкладка.
/// Все вызовы — из потока интерфейса.
/// </summary>
internal static class OtherProfiles
{
    private static readonly Dictionary<string, OtherProfile> Live = new();
    private static readonly Dictionary<string, List<DateTime>> Deaths = new();

    public static OtherProfile? Find(string id) => Live.GetValueOrDefault(id);

    /// <summary>
    /// Владелец вкладок этого профиля; каждый <paramref name="user"/> потом уходит (<see cref="OtherProfile.Leave"/>). null — открыть нельзя: профиль
    /// удалён, он и есть открытый или его пароль ещё не ввели (<see cref="UnlockAsync"/>).
    /// </summary>
    /// <param name="restoring">Возвращаются вкладки открываемого профиля. В остальное время, пока профиль меняют, вкладок не открывать.</param>
    public static TabContext? Enter(ProfileInfo profile, object user, bool restoring = false)
    {
        if (App.IsExiting || App.IsSwitching && !restoring || Session.Profile is not { } opened) return null;
        if (!Session.Config.Profiles.Contains(profile) || !OtherProfileTabs.CanOpen(profile, opened, IsUnlocked(profile.Id))) return null;
        if (!Live.TryGetValue(profile.Id, out var other)) Live[profile.Id] = other = new OtherProfile(profile);
        other.Enter(user);
        return other.Context;
    }

    /// <summary>Профиль с паролем расшифрован: открыта хоть одна его вкладка, пароль больше не нужен.</summary>
    public static bool IsUnlocked(string id) => Find(id)?.Vault != null;

    /// <summary>Копия ключа профиля, открытого вкладками (затереть после использования); null — не открыт.</summary>
    public static byte[]? CopyKey(string id) => Find(id)?.Vault?.CopyKey();

    /// <summary>
    /// Профиль с паролем: спрашивает пароль, расшифровывает данные и начинает распаковку движка. <paramref name="seat"/> держит профиль открытым,
    /// пока у него нет вкладок. null — не открыт (отмена, выход или ошибка — о ней уже сказано).
    /// </summary>
    /// <param name="forWindow">Открывают окно, а не вкладку: так и сказать.</param>
    public static async Task<TabContext?> UnlockAsync(ProfileInfo profile, object seat, bool forWindow = false)
    {
        if (Enter(profile, seat) is { } already) return already;
        if (await App.AskKeyAsync(profile, L.T("profiles.named_title", ("name", profile.Name)), (ProfileSealing.IsBusy(profile), forWindow) switch
            {
                (true, false) => L.T("profiles.unlock_tab_busy_text"),
                (false, false) => L.T("profiles.unlock_tab_text"),
                (true, true) => L.T("profiles.unlock_window_busy_text"),
                (false, true) => L.T("profiles.unlock_window_text"),
            }) is not { } key) return null;
        try
        {
            TabContext? context = null;
            var failed = false;
            // Пока данные расшифровываются, профиль никто другой не откроет, не удалит и не сменит ему пароль, а выход дождётся.
            var ran = await App.RunAloneAsync(async () =>
            {
                if (profile == Session.Profile || !profile.HasPassword || !Session.Config.Profiles.Contains(profile)) return; // изменилось, пока вводили пароль
                if (Find(profile.Id) == null)
                {
                    var files = await ProfileSealing.OpenFilesAsync(profile, key);
                    if (files == null) { failed = true; return; }
                    OpenedVault vault;
                    try
                    {
                        if (App.IsExiting) throw new OperationCanceledException();
                        vault = OpenedVault.Open(profile, files, key);
                    }
                    catch (Exception ex)
                    {
                        failed = ex is not OperationCanceledException;
                        if (failed) PrivateJournal.LogGeneral("Профиль с паролем не открылся вкладкой", ex);
                        await Task.Run(files.Close);
                        return;
                    }
                    PrivateJournal.OpenedInTab(files);
                    try { Live[profile.Id] = new OtherProfile(profile, vault); }
                    catch
                    {
                        ProfileSealing.Start(vault, EngineHosts.ExitedAsync(vault.Work.Path, 30)); // без владельца расшифрованным не остаётся
                        failed = true;
                        throw;
                    }
                }
                var other = Live[profile.Id];
                other.Enter(seat);
                context = other.Context;
            });
            BackgroundProfiles.Refresh(); // пока расшифровывали, их запуск мог быть пропущен
            if (!ran && !App.IsExiting)
                await (forWindow ? Notice.Info(L.T("profiles.window_failed_title"), L.T("profiles.window_failed_busy"))
                    : Notice.Info(L.T("tabs.open_failed_title"), L.T("tabs.open_failed_busy")));
            if (failed && !App.IsExiting) await App.SayNotOpened(profile);
            return context;
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>
    /// Профиль сейчас сделают основным: как <see cref="Release"/>, но расшифрованный профиль с паролем отдаётся целиком — рабочая папка и ключ
    /// остаются те же. Дальше за него отвечает вызвавший; null — его вкладок нет.
    /// </summary>
    public static (OpenedVault? Vault, TabContext? Tabs) Take(string id)
    {
        var other = Find(id);
        var vault = other?.TakeVault();
        Release(id);
        return (vault, other?.Context);
    }

    internal static void Remove(OtherProfile other)
    {
        if (Live.GetValueOrDefault(other.Profile.Id) == other) Live.Remove(other.Profile.Id);
    }

    /// <summary>
    /// Профиль сейчас сделают основным: всё, что его вкладки держали в памяти, — на диске, и больше они туда не пишут. Сами вкладки остаются
    /// на экране и закроются вместе с прежним профилем — в нём они и запомнятся.
    /// </summary>
    public static void Release(string id)
    {
        Find(id)?.CloseData();
        ClosedNotifications.Flush(id);
    }

    /// <summary>
    /// Профиль удаляют, задают или снимают ему пароль: его вкладки закрываются во всех окнах, движок завершается и отпускает папку, а рабочая папка
    /// профиля с паролем запечатана (не вышло — это скажет <see cref="ProfileSealing.EnsureAsync"/>).
    /// </summary>
    public static async Task CloseAsync(ProfileInfo profile, bool forEdit = false)
    {
        if (Find(profile.Id) is { } other)
        {
            other.CloseData(forEdit);
            MainWindow.CloseTabsOf(other.Context);
        }
        await EngineHosts.ExitedAsync(ProfileStore.PlainWebDir(profile), 30);
        await ProfileSealing.WaitAsync(profile.Id);
    }

    /// <summary>Выход из программы: история и загрузки — на диск. Страницы закрывают окна.</summary>
    public static void CloseAll()
    {
        foreach (var other in Live.Values.ToList())
            try { other.CloseData(); } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Перед записью состояния синхронизации: история живых профилей — на диск.</summary>
    public static void FlushHistory()
    {
        foreach (var other in Live.Values) other.LiveHistory?.Flush();
    }

    /// <summary>
    /// Движок упал: мертвы только вкладки этого профиля — они открываются заново, входы на диске целы. Падает раз за разом — остаётся как есть.
    /// </summary>
    internal static void OnDied(OtherProfile dead)
    {
        if (App.IsExiting || Find(dead.Profile.Id) != dead) return; // профиль как раз меняют: вкладки и так закроются
        var id = dead.Profile.Id;
        if (!Deaths.TryGetValue(id, out var deaths)) Deaths[id] = deaths = new();
        deaths.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(5));
        deaths.Add(DateTime.UtcNow);
        dead.CloseData(); // дописать историю раньше, чем её прочитает следующий
        if (dead.Profile.HasPassword && dead.Vault == null) return; // вкладок не было, только загрузка: он уже запечатывается
        if (deaths.Count > 3)
        {
            var locked = dead.Vault != null;
            // Профиль с паролем расшифрованным не остаётся: вкладки мертвы, а новую открыть он бы не дал. Без пароля — закрываются только его окна.
            if (locked) MainWindow.CloseTabsOf(dead.Context);
            else MainWindow.CloseBrokenWindows(dead.Context);
            MainWindow.SayOtherBroken(dead.Context, locked); // после: вопрос в закрытом окне пропал бы
        }
        else
        {
            var next = Live[id] = new OtherProfile(dead.Profile, dead.TakeVault()); // та же рабочая папка
            MainWindow.MoveOther(dead.Context, next.Context);
            next.EndIfUnused(); // все вкладки были пустыми
        }
        BackgroundProfiles.Restart(id); // его приложения жили в том же движке
    }
}

/// <summary>
/// Один такой профиль: движок, история и загрузки, общие для всех его окон и вкладок. Движок запускается с первой показанной вкладкой; тогда же
/// читаются история и загрузки — и с этой минуты до <see cref="CloseData"/> их файлы пишет только он (синхронизация — через <see cref="LiveHistory"/>).
/// Остальное (profile.json, закладки) он в памяти не держит: там каждый, кто пишет, читает и записывает разом.
/// Профиль с паролем живёт в своём <see cref="OpenedVault"/>: ушла последняя вкладка — он запечатывается.
/// </summary>
internal sealed class OtherProfile
{
    private readonly ProfileFiles _files;
    private readonly BrowsingHistory _history = new();
    private readonly DownloadList _downloads = new();
    private readonly SessionUsers _tabs = new();
    private EngineHost? _engine;
    private Task? _ready;
    private bool _loaded, _closed, _ended, _keeping;
    /// <summary>Невидимая страница: пока файл качается, движок не завершается, хотя вкладок уже нет.</summary>
    private CoreWebView2Controller? _keeper;

    public ProfileInfo Profile { get; }
    public TabContext Context { get; }
    /// <summary>Профиль с паролем, пока за него отвечает этот объект; null — без пароля или уже отдан (<see cref="TakeVault"/>).</summary>
    public OpenedVault? Vault { get; private set; }
    /// <summary>Файлы профиля с паролем: всё, что его касается, пишется только сюда.</summary>
    public VaultFiles? PrivateFiles => _files as VaultFiles;
    /// <summary>Данные профиля с паролем распаковываются: ход — на месте его первой страницы; null — показывать нечего.</summary>
    public OpenProgress? Opening { get; set; }

    public OtherProfile(ProfileInfo profile, OpenedVault? vault = null)
    {
        if (profile.HasPassword != (vault != null)) throw new InvalidOperationException("Профиль с паролем открывают только расшифрованным.");
        Profile = profile;
        Vault = vault;
        _files = vault != null ? vault.Files : new FolderFiles(ProfileStore.ProfileDir(profile.Id));
        _downloads.Owner = Context = new TabContext(
            new ProfilePageStore(PageOwnerKind.OtherProfile, profile, _files, _history, null, () => Session.Ui.MutedSites, Session.SaveSoon),
            EngineHost.None, _downloads, profile) { Other = this };
        if (vault == null) _history.Changed += () => SyncHub.OtherChanged(profile.Id); // с паролем — уйдёт в облако, когда его сделают основным
        _downloads.Changed += OnDownloads;
        if (vault == null) return;
        if (!vault.Work.Unpacked.IsCompleted) Opening = new OpenProgress(unpack: vault.Work.Progress);
        _ = Engine; // ждёт распаковки
        _ = WatchUnpackAsync(vault);
    }

    /// <summary>Отдаёт расшифрованный профиль: запечатает его уже получивший. Движок и вкладки этого объекта закрываются как обычно.</summary>
    public OpenedVault? TakeVault()
    {
        var vault = Vault;
        Vault = null;
        return vault;
    }

    private async Task WatchUnpackAsync(OpenedVault vault)
    {
        try
        {
            await Task.Yield(); // не внутри конструктора: профиля ещё нет в списке открытых
            try { await vault.Work.Unpacked; }
            catch (OperationCanceledException) { return; } // уже закрыт
            catch (Exception ex)
            {
                PrivateJournal.LogGeneral("Данные сайтов профиля с паролем не распаковались", ex);
                if (Vault != vault || App.IsExiting) return; // отдан основному — там своя проверка
                CloseData();
                MainWindow.CloseTabsOf(Context); // закрылась последняя — рабочая папка удаляется, архив прежний
                await App.SayNotOpened(Profile);
                return;
            }
            Opening?.Done(OpenStage.Data);
            MainWindow.UpdateLoadingOf(Context);
            if (Vault == vault && !App.IsExiting && vault.TellRecovered()) await App.SayRecovered(Profile);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>История, пока файл ведёт этот объект; null — читать и писать файл можно самим.</summary>
    public BrowsingHistory? LiveHistory => _loaded && !_closed ? _history : null;

    /// <summary>История для панели в окне этого профиля; до чтения и после закрытия она пустая.</summary>
    public BrowsingHistory History => _history;

    /// <summary>Файлы как раз читаются: до конца чтения менять их нельзя.</summary>
    public bool IsLoading => _ready != null && !_loaded && !_closed;

    /// <summary>Движок; первое обращение его запускает, поэтому спрашивать — только когда страница нужна сейчас.</summary>
    public EngineHost Engine
    {
        get
        {
            if (_engine != null) return _engine;
            if (_closed || App.IsExiting) return EngineHost.None;
            if (Vault is { } vault) _engine = EngineHosts.Open(vault.Work.Path, isPrivate: true, vault.Work.Unpacked, vault.Work.Progress);
            else if (PrivateFiles != null) return EngineHost.None;
            else _engine = EngineHosts.Open(ProfileStore.PlainWebDir(Profile), isPrivate: false);
            _engine.Died += OnDied;
            _ = ReadyAsync(); // читается, пока движок запускается
            return _engine;
        }
    }

    /// <summary>История и загрузки прочитаны: раньше первой страницы, иначе её посещение некуда записать.</summary>
    public Task ReadyAsync() => _ready ??= LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            var (history, downloads) = await Task.Run(() =>
            {
                SaveQueue.Flush(); // из профиля могли только что уйти
                return (BrowsingHistory.Load(_files), DownloadList.Load(_files));
            });
            if (_closed) return;
            _history.Reload(_files, history);
            _loaded = true;
            _downloads.Reload(_files, downloads);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── вкладки ─────────────────────────────

    /// <param name="tab">Вкладка, окно этого профиля или временное место, пока их ещё нет.</param>
    public void Enter(object tab)
    {
        if (!_ended) _tabs.Enter(tab);
    }

    /// <summary>Вкладку закрыли (её страницы уже нет). Последнюю — профиль отпускается, а если качается файл — когда он скачается.</summary>
    public void Leave(object tab)
    {
        if (!_tabs.Leave(tab)) return;
        try { PageWindow.CloseAll(Context); }
        catch (Exception ex) { Journal.Log(ex); }
        // Приостановленное докачивается: вкладок больше нет, продолжить его было бы негде, а отменять молча нельзя.
        if (!_closed && _tabs.IsEmpty)
            foreach (var d in _downloads.Items.Where(d => d.State == DownloadState.Paused && d.Operation is { CanResume: true }).ToList())
                Steps.Each(() => Downloads.Resume(d));
        EndIfUnused();
    }

    internal void EndIfUnused()
    {
        if (_ended || !_tabs.IsEmpty || !_closed && _downloads.ActiveCount > 0) return;
        _ended = true;
        CloseData();
        if (_engine is { } engine)
        {
            engine.Died -= OnDied;
            Steps.Each(engine.Release); // работают его фоновые приложения — движок остаётся. Ошибка здесь не оставит профиль расшифрованным
        }
        if (TakeVault() is { } vault)
        {
            OpenTrace.Step("закрыта последняя вкладка профиля с паролем: запечатываю в фоне");
            ProfileSealing.Start(vault, EngineHosts.ExitedAsync(vault.Work.Path, 30));
        }
        ImageDrag.Forget(Context);
    }

    /// <summary>Файлы профиля больше не этого объекта: всё дописано, загрузки прерваны, страницы никуда не пишут.</summary>
    /// <param name="forEdit">Задают пароль: и запоздавшие значки в папку не пишутся.</param>
    public void CloseData(bool forEdit = false)
    {
        if (_closed) return;
        _closed = true;
        void Do(Action step) { try { step(); } catch (Exception ex) { Journal.Log(ex); } }
        if (forEdit) ((ProfilePageStore)Context.Store).CloseForEdit();
        else Context.Store.Close();
        Do(() => _history.Reload(null));
        Do(() => _downloads.Reload(null));
        Do(() => ClosedNotifications.Flush(Profile.Id));
        Do(CloseKeeper);
        OtherProfiles.Remove(this);
        if (PrivateFiles == null) SyncHub.OtherChanged(Profile.Id);
        EndIfUnused();
    }

    private void OnDied() => OtherProfiles.OnDied(this);

    // ───────────────────────────── загрузки ─────────────────────────────

    private void OnDownloads()
    {
        if (_closed) return;
        if (_downloads.HasUnfinished) _ = KeepAsync();
        else UiThread.Post(() => // не изнутри события загрузки: список сейчас закроется
        {
            if (_closed || _downloads.HasUnfinished) return;
            CloseKeeper();
            EndIfUnused();
        });
    }

    private async Task KeepAsync()
    {
        if (_keeping || _keeper != null || _engine is not { } engine || MainWindow.Primary?.WindowHandle is not { } parent) return;
        _keeping = true;
        try
        {
            var page = await engine.CreatePageAsync(parent);
            page.IsVisible = false;
            _keeper = page;
            if (_closed || !_downloads.HasUnfinished) CloseKeeper();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _keeping = false; }
    }

    private void CloseKeeper()
    {
        var page = _keeper;
        _keeper = null;
        try { page?.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }
}

/// <summary>
/// Уведомления профилей, которые сейчас не открыты, — в их историю. Пишут сюда и вкладки профиля, и его фоновые приложения: у profile.json
/// один писатель. На диск — пачкой, через секунду после первого.
/// </summary>
internal static class ClosedNotifications
{
    private static readonly Dictionary<string, List<NotificationRecord>> Pending = new();
    private static DispatcherQueueTimer? _timer;

    public static void Add(string profileId, NotificationRecord record)
    {
        record.ShrinkAvatar();
        if (!Pending.TryGetValue(profileId, out var list)) Pending[profileId] = list = new();
        list.Insert(0, record);
        if (_timer == null)
        {
            _timer = DispatcherQueue.GetForCurrentThread().CreateTimer();
            _timer.Interval = TimeSpan.FromSeconds(1);
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) => { foreach (var id in Pending.Keys.ToList()) Flush(id); };
        }
        if (!_timer.IsRunning) _timer.Start();
    }

    /// <summary>Записать сейчас: профиль откроют, удалят или зашифруют.</summary>
    public static void Flush(string profileId)
    {
        if (!Pending.Remove(profileId, out var list)) return;
        try
        {
            // С паролем — только в его зашифрованные файлы; уже запечатан — уведомление не запоминается вовсе.
            ProfileFiles? files = OtherProfiles.Find(profileId)?.PrivateFiles;
            if (files == null)
            {
                if (Session.Config.Profiles.FirstOrDefault(p => p.Id == profileId) is not { HasPassword: false }) return;
                files = new FolderFiles(ProfileStore.ProfileDir(profileId));
            }
            ProfileStore.AddNotifications(files, list, Notifier.HistorySize);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
