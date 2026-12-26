using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Профили, чьи вкладки открыты в окнах другого профиля (docs/ARCHITECTURE.md, п. 72). Профиль здесь — пока есть хоть одна его вкладка.
/// Все вызовы — из потока интерфейса.
/// </summary>
internal static class OtherProfiles
{
    private static readonly Dictionary<string, OtherProfile> Live = new();
    private static readonly Dictionary<string, List<DateTime>> Deaths = new();

    public static OtherProfile? Find(string id) => Live.GetValueOrDefault(id);

    /// <summary>
    /// Владелец вкладок этого профиля; каждый <paramref name="user"/> потом уходит (<see cref="OtherProfile.Leave"/>). null — открыть нельзя: профиль
    /// удалён, с паролем или он и есть открытый.
    /// </summary>
    /// <param name="restoring">Возвращаются вкладки открываемого профиля. В остальное время, пока профиль меняют, вкладок не открывать.</param>
    public static TabContext? Enter(ProfileInfo profile, object user, bool restoring = false)
    {
        if (App.IsExiting || App.IsSwitching && !restoring || Session.Profile is not { } opened) return null;
        if (!Session.Config.Profiles.Contains(profile) || !OtherProfileTabs.CanOpen(profile, opened)) return null;
        if (!Live.TryGetValue(profile.Id, out var other)) Live[profile.Id] = other = new OtherProfile(profile);
        other.Enter(user);
        return other.Context;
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

    /// <summary>Профиль удаляют или задают ему пароль: его вкладки закрываются во всех окнах, движок завершается и отпускает папку.</summary>
    public static async Task CloseAsync(ProfileInfo profile, bool forEdit = false)
    {
        if (Find(profile.Id) is { } other)
        {
            other.CloseData(forEdit);
            MainWindow.CloseTabsOf(other.Context);
        }
        await EngineHosts.ExitedAsync(ProfileStore.PlainWebDir(profile), 30);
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
        if (deaths.Count > 3) MainWindow.SayOtherBroken(dead.Context);
        else
        {
            var next = Live[id] = new OtherProfile(dead.Profile);
            MainWindow.MoveOther(dead.Context, next.Context);
            next.EndIfUnused(); // все вкладки были пустыми
        }
        BackgroundProfiles.Restart(id); // его приложения жили в том же движке
    }
}

/// <summary>
/// Один такой профиль: движок, история и загрузки, общие для всех его вкладок. Движок запускается с первой показанной вкладкой; тогда же
/// читаются история и загрузки — и с этой минуты до <see cref="CloseData"/> их файлы пишет только он (синхронизация — через <see cref="LiveHistory"/>).
/// Остальное (profile.json, закладки) он в памяти не держит: там каждый, кто пишет, читает и записывает разом.
/// </summary>
internal sealed class OtherProfile
{
    private readonly FolderFiles _files;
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

    public OtherProfile(ProfileInfo profile)
    {
        Profile = profile;
        _files = new FolderFiles(ProfileStore.ProfileDir(profile.Id));
        _downloads.Owner = Context = new TabContext(
            new ProfilePageStore(PageOwnerKind.OtherProfile, profile, _files, _history, null, () => Session.Ui.MutedSites, Session.SaveSoon),
            EngineHost.None, _downloads, profile) { Other = this };
        _history.Changed += () => SyncHub.OtherChanged(profile.Id);
        _downloads.Changed += OnDownloads;
    }

    /// <summary>История, пока файл ведёт этот объект; null — читать и писать файл можно самим.</summary>
    public BrowsingHistory? LiveHistory => _loaded && !_closed ? _history : null;

    /// <summary>Файлы как раз читаются: до конца чтения менять их нельзя.</summary>
    public bool IsLoading => _ready != null && !_loaded && !_closed;

    /// <summary>Движок; первое обращение его запускает, поэтому спрашивать — только когда страница нужна сейчас.</summary>
    public EngineHost Engine
    {
        get
        {
            if (_engine != null) return _engine;
            if (_closed || App.IsExiting) return EngineHost.None;
            _engine = EngineHosts.Open(ProfileStore.PlainWebDir(Profile), isPrivate: false);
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
            engine.Release(); // работают его фоновые приложения — движок остаётся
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
        SyncHub.OtherChanged(Profile.Id);
        EndIfUnused();
    }

    private void OnDied() => OtherProfiles.OnDied(this);

    // ───────────────────────────── загрузки ─────────────────────────────

    private void OnDownloads()
    {
        if (_closed) return;
        if (_downloads.ActiveCount > 0) _ = KeepAsync();
        else UiThread.Post(() => // не изнутри события загрузки: список сейчас закроется
        {
            if (_closed || _downloads.ActiveCount > 0) return;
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
            if (_closed || _downloads.ActiveCount == 0) CloseKeeper();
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
        try { ProfileStore.AddNotifications(new FolderFiles(ProfileStore.ProfileDir(profileId)), list, Notifier.HistorySize); }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
