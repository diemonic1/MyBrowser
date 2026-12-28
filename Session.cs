using System.IO;

namespace MyBrowser.Next;

/// <summary>
/// Открытые настройки и профиль: общий config.json (настройки, список профилей, место окна) и profile.json профиля
/// (приложения, вкладки, уведомления, расширения…) — те же файлы и те же классы, что у WPF-версии (ядро Core).
/// Изменения сохраняются сами: снимок — в потоке интерфейса, запись на диск — в фоне (SaveQueue).
/// </summary>
public static class Session
{
    // Частые мелкие изменения (перетаскивание окна, переходы по страницам) пишутся одним разом — не чаще двух раз в секунду.
    private static readonly UiTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    /// <summary>Настройки прочитать не дали (файл занят): работаем со стандартными, но поверх настоящих их не пишем.</summary>
    private static bool _readOnly;

    /// <summary>Файл настроек не прочитался (занят другой программой): изменения этого запуска не сохраняются, чтобы не затереть его.</summary>
    public static bool ReadOnly => _readOnly;

    public static AppConfig Config { get; private set; } = new();
    public static UiSettings Ui => Config.Ui;

    /// <summary>Открытый профиль; null — профиль закрывается или ещё не открыт (сохранять нечего).</summary>
    public static ProfileInfo? Profile { get; private set; }
    public static ProfileFiles? Files { get; private set; }
    public static ProfileData Data { get; private set; } = new();

    /// <summary>История и закладки открытого профиля (у каждого профиля свои).</summary>
    public static BrowsingHistory History { get; } = new();
    public static BookmarkStore Bookmarks { get; } = new();

    /// <summary>Открытые вкладки окна и номер открытой (-1 — стартовая страница) — спрашиваются при каждом сохранении.</summary>
    public static Func<(List<TabState> Tabs, int Active)>? Tabs { get; set; }
    /// <summary>Окна браузера со своими вкладками, первое — основное (заодно обновляет в <see cref="Config"/> то, что нужно до открытия профиля).</summary>
    public static Func<List<WindowState>>? Windows { get; set; }
    /// <summary>История уведомлений открытого профиля (окно отдаёт её при сохранении).</summary>
    public static Func<List<NotificationRecord>>? Notifications { get; set; }

    static Session() => Timer.Tick += (_, _) => Save();

    /// <summary>Самый первый запуск: данных программы ещё нет совсем (ни настроек, ни профилей) — на панели готовые приложения.</summary>
    public static bool FirstRun { get; private set; }

    /// <summary>Готовые приложения первого запуска (как DefaultConfig WPF-версии).</summary>
    private static string[] DefaultApps => ["ChatGPT", "Telegram", Languages.Base(L.Code) == "ru" ? "VK" : "WhatsApp", "Discord", "Gmail"];

    public static void Load()
    {
        FirstRun = !Store.Exists && !Directory.Exists(Path.Combine(Store.Dir, "profiles"));
        try { Config = Store.Load(); }
        catch (StoreUnreadableException ex)
        {
            _readOnly = true;
            Journal.Log(ex);
        }
        // Перенос в профиль «Основной» берёт приложения из Config.Sites — туда и кладутся готовые.
        if (FirstRun && !_readOnly && Config.Profiles.Count == 0 && Config.Sites is not { Count: > 0 })
            Config.Sites = DefaultApps.Select(name => Catalog.All.FirstOrDefault(e => e.Name == name)).OfType<CatalogEntry>()
                .Select(e => new SiteConfig { Id = Guid.NewGuid().ToString("N"), Url = e.Url, Name = e.Name, IconUrl = e.IconUrl }).ToList();
        else FirstRun = false;
        if (!_readOnly && ProfileStore.Migrate(Config)) Store.SaveLater(Config);
        if (FirstRun) TabloPage.Start(Config.Profiles[0]);
    }

    /// <summary>Профиль, с которого стартуем: последний открытый без пароля, иначе основной.</summary>
    public static ProfileInfo? StartProfile() =>
        Config.Profiles.FirstOrDefault(p => p.Id == Config.LastPlainProfileId && !p.HasPassword)
        ?? Config.Profiles.FirstOrDefault(p => p.IsDefault)
        ?? Config.Profiles.FirstOrDefault(p => !p.HasPassword);

    /// <summary>Прочитанное заранее, в фоне (<see cref="PrepareAsync"/>): открывая профиль, поток интерфейса не ждёт диска.</summary>
    public sealed record Prepared(ProfileFiles Files, ProfileData? Data, List<HistoryEntry>? History, List<BookmarkNode>? Bookmarks, SavedFrames Frames);

    /// <summary>
    /// Читает в фоне то, что нужно для открытия профиля, ничего в открытом не меняя. Профиль сейчас не открыт и не работает в фоне, иначе
    /// прочитанное успело бы устареть. Не вышло — null: <see cref="Open"/> прочитает сам.
    /// </summary>
    public static Task<Prepared?> PrepareAsync(ProfileInfo profile, ProfileFiles? files = null) => Task.Run(async () =>
    {
        try
        {
            SaveQueue.Flush(); // из профиля могли только что уйти: сначала дописать то, что из него ещё пишется
            _ = ExtensionLibrary.Entries; // список расширений нужен первому же кадру
            // У профиля с паролем файлы уже расшифрованы и лежат в памяти, а подробности ошибок не должны попасть в общий журнал: их читает Open.
            if (files != null) return new Prepared(files, null, null, null, await SavedFrames.ReadAsync(files));
            var own = Folder(profile);
            return new Prepared(own, ProfileStore.LoadData(own), BrowsingHistory.Load(own), BookmarkStore.Load(own), await SavedFrames.ReadAsync(own));
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Данные профиля не прочитались заранее", ex);
            return (Prepared?)null;
        }
    });

    private static FolderFiles Folder(ProfileInfo profile)
    {
        var dir = ProfileStore.ProfileDir(profile.Id);
        Directory.CreateDirectory(dir);
        return new FolderFiles(dir);
    }

    /// <summary>Открывает данные профиля: из его папки, а у профиля с паролем — из зашифрованного хранилища (<paramref name="files"/>).</summary>
    /// <param name="ready">Прочитанное заранее; null — прочитать сейчас.</param>
    public static void Open(ProfileInfo profile, ProfileFiles? files = null, Prepared? ready = null)
    {
        files ??= ready?.Files ?? Folder(profile);
        SaveQueue.Flush(); // в профиль вернулись сразу: сначала дописать то, что из него ещё пишется
        files.Delete("bookmark-sync.json"); // осталось от прежней синхронизации закладок через расширение
        Data = ready?.Data ?? ProfileStore.LoadData(files);
        Files = files;
        // Автоимпорт закладок (срок, браузер, время импорта) — свой у каждого профиля, как в WPF-версии: в настройках видны
        // значения открытого. Основной профиль, у которого своих ещё нет, берёт выбранное в общих настройках (было общим до этапа 13).
        var own = Data.BookmarkSync != BookmarkSyncInterval.Off || Data.BookmarkSyncFile != null || Data.BookmarkLastImportUtc != null;
        if (own || !profile.IsDefault)
        {
            Ui.BookmarkSync = Data.BookmarkSync;
            Ui.BookmarkSyncFile = Data.BookmarkSyncFile;
            Ui.BookmarkLastImportUtc = Data.BookmarkLastImportUtc;
        }
        Profile = profile;
        History.Reload(files, ready?.History);
        Bookmarks.Reload(files, ready?.Bookmarks);
        Downloads.Open.Reload(files);
        if (!profile.HasPassword) Config.LastPlainProfileId = profile.Id;
    }

    /// <summary>Сохраняет и закрывает профиль. Вызывать, пока его вкладки ещё открыты, — они запоминаются.</summary>
    public static void Close()
    {
        Save();
        History.Reload(null); // дописывает историю и отпускает файлы профиля
        Bookmarks.Reload(null);
        Downloads.Open.Reload(null); // идущие загрузки отменяются, список сохраняется
        Profile = null;
        Files = null;
        Data = new();
    }

    /// <summary>Сохранить чуть позже (изменения за полсекунды — одной записью).</summary>
    public static void SaveSoon()
    {
        if (!Timer.IsEnabled) Timer.Start();
    }

    /// <summary>Настройки или данные профиля сохраняются — что-то могло измениться (синхронизация).</summary>
    public static event Action? Saved;

    /// <summary>Снимок — сейчас, запись — в фоне.</summary>
    public static void Save()
    {
        Timer.Stop();
        if (_readOnly) return;
        if (Files != null && Profile != null && Windows?.Invoke() is { } windows) Data.Windows = windows;
        Store.SaveLater(Config);
        if (Files == null || Profile == null) return;
        if (Tabs?.Invoke() is { } t)
        {
            Data.Tabs = t.Tabs;
            Data.ActiveTab = t.Active;
        }
        if (Notifications?.Invoke() is { } n) Data.Notifications = n;
        Data.BookmarkSync = Ui.BookmarkSync;
        Data.BookmarkSyncFile = Ui.BookmarkSyncFile;
        Data.BookmarkLastImportUtc = Ui.BookmarkLastImportUtc;
        ProfileStore.SaveDataLater(Files, Data);
        Saved?.Invoke();
    }
}
