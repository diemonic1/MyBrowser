using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyBrowser;

/// <summary>
/// Профиль браузера — свой набор приложений, вкладок, закладок, истории, уведомлений и свой браузерный движок
/// (входы в аккаунты одного профиля не видны другим). Настройки интерфейса и панелей общие.
/// Имя, цвет и аватарка публичны (лежат открыто), всё остальное у профиля с паролем хранится только зашифрованным (ProfileVault).
/// </summary>
public sealed class ProfileInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>Записанное имя: лежит в настройках и синхронизируется. На экран — <see cref="Name"/>.</summary>
    [JsonPropertyName("Name")] public string StoredName { get; set; } = "";
    /// <summary>Как показывать: у основного профиля, который не переименовывали, — имя по умолчанию на языке интерфейса (<see cref="MainName"/>). Набранное пользователем — через <see cref="MainName.Rename"/>.</summary>
    [JsonIgnore] public string Name { get => MainName.Shown(this); init => StoredName = value; }
    /// <summary>Имя основного профиля набрали руками, хотя оно совпало с именем по умолчанию; null — такого не было.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TypedName { get; set; }
    /// <summary>Основной профиль: его нельзя удалить и защитить паролем; на него переключает горячая клавиша.</summary>
    public bool IsDefault { get; set; }
    /// <summary>Получать уведомления этого профиля, пока открыт другой (только у профиля без пароля).</summary>
    public bool NotifyInBackground { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Выбранный руками цвет («#RRGGBB»), лежит открыто, как и имя; null — не выбран, тогда он вычисляется (<see cref="ProfileColor.Of"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; set; }
    /// <summary>Ключи профиля с паролем; null — пароля нет.</summary>
    public ProfileCrypto? Crypto { get; set; }

    [JsonIgnore] public bool HasPassword => Crypto != null;
}

/// <summary>
/// Ключи профиля с паролем. Открытый ключ лежит открыто: им можно только зашифровать (запечатать данные без пароля).
/// Закрытый ключ, которым расшифровывают, сам зашифрован ключом из пароля.
/// </summary>
public sealed class ProfileCrypto
{
    public string Salt { get; set; } = "";
    public int Iterations { get; set; }
    /// <summary>base64: nonce(12) + tag(16) + зашифрованный закрытый ключ (PKCS#8).</summary>
    public string WrappedPrivateKey { get; set; } = "";
    /// <summary>base64: открытый ключ (SubjectPublicKeyInfo).</summary>
    public string PublicKey { get; set; } = "";
}

/// <summary>Открытая вкладка, которая вернётся, когда переключатся обратно на профиль.</summary>
public sealed class TabState
{
    /// <summary>Постоянный, пока вкладка открыта (переживает перезапуск): по нему её закрывают с другого устройства. null — данные прежней версии.</summary>
    public string? Id { get; set; }
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Смайлик-реакция на вкладке. Только в <see cref="WindowState.Tabs"/>: на другие устройства не отправляется.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reaction { get; set; }
    /// <summary>Вкладка другого профиля (<see cref="OtherProfileTabs"/>): его id, а <see cref="Url"/> тогда пуст. Только в <see cref="WindowState.Tabs"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileId { get; set; }
    /// <summary>Адрес вкладки другого профиля.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OtherUrl { get; set; }
}

/// <summary>Окно браузера, которое вернётся после перезапуска: где стояло и какие в нём были вкладки (по порядку).</summary>
public sealed class WindowState
{
    public WindowPlace? Place { get; set; }
    public List<TabState> Tabs { get; set; } = new();
    /// <summary>Номер открытой вкладки в <see cref="Tabs"/>; -1 — стартовая страница.</summary>
    public int Active { get; set; } = -1;
    public bool Minimized { get; set; }
    public bool InTray { get; set; }
    /// <summary>С этим окном работали последним — оно вернётся поверх остальных.</summary>
    public bool Front { get; set; }
}

/// <summary>Расширение в профиле: включено ли, какая копия загружена, скрыто ли («удалено из этого профиля»).</summary>
public sealed class ExtensionProfileState
{
    public bool Enabled { get; set; }
    /// <summary>Папка копии, загруженной в движок профиля (сменилась — расширение перезагружается).</summary>
    public string? Folder { get; set; }
    /// <summary>Удалено из этого профиля: в списке не видно, в движке нет.</summary>
    public bool Hidden { get; set; }
    /// <summary>«Разрешить в режиме инкогнито» (<see cref="IncognitoExtensions"/>). Как и <see cref="Enabled"/>, не синхронизируется.</summary>
    public bool Incognito { get; set; }
}

/// <summary>Данные профиля (файл profile.json в файлах профиля).</summary>
public sealed class ProfileData
{
    public List<SiteConfig> Sites { get; set; } = new();
    public List<NotificationRecord> Notifications { get; set; } = new();
    public List<TabState> Tabs { get; set; } = new();
    public int ActiveTab { get; set; } = -1;
    /// <summary>Окна со своими вкладками, первое — основное. <see cref="Tabs"/> — те же вкладки одним списком (синхронизация, данные прежних версий).</summary>
    public List<WindowState> Windows { get; set; } = new();
    public BookmarkSyncInterval BookmarkSync { get; set; } = BookmarkSyncInterval.Off;
    public string? BookmarkSyncFile { get; set; }
    public DateTime? BookmarkLastImportUtc { get; set; }
    /// <summary>Расширения в этом профиле: включено ли, какая копия загружена, удалено ли отсюда.</summary>
    public Dictionary<string, ExtensionProfileState> Extensions { get; set; } = new();
    /// <summary>Все расширения временно отключены переключателем менеджера; какие включены (Extensions) — помнится и вернётся.</summary>
    public bool ExtensionsPaused { get; set; }
    /// <summary>Закреплённые расширения у строки адреса, по порядку (до 10).</summary>
    public List<string> PinnedExtensions { get; set; } = new();
}

/// <summary>Где лежат данные профилей и как старые данные (до профилей) переезжают в основной профиль.</summary>
public static class ProfileStore
{
    public const string DefaultId = "default";
    public const string DataFile = "profile.json";

    /// <summary>Id профиля приходит и из облака, а попадает в пути.</summary>
    public static bool IsSafeId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>%APPDATA%\MyBrowser\profiles\&lt;id&gt; — аватарка (публично) и данные профиля (у профиля с паролем — data.vault).</summary>
    public static string ProfileDir(string id) => Path.Combine(Store.Dir, "profiles", id);
    public static string AvatarPath(string id) => Path.Combine(ProfileDir(id), "avatar.png");
    public static string DataVaultPath(string id) => Path.Combine(ProfileDir(id), "data.vault");

    /// <summary>%LOCALAPPDATA%\MyBrowser\Profiles — браузерные движки профилей (кроме основного) и их запечатанные копии.</summary>
    public static string WebRoot => Path.Combine(Store.WebDataDir, "Profiles");
    public static string WebVaultPath(string id) => Path.Combine(WebRoot, id + ".vault");
    public static string RecoveryVaultPath(string id) => Path.Combine(WebRoot, id + ".recovery.vault");
    /// <summary>Копия сеанса, про который не ясно, старее ли он спасённого (<see cref="ProfileRecovery.SealLeftovers"/>). Сама не открывается.</summary>
    public static string OldCopyPath(string id, string work) => Path.Combine(WebRoot, id + "." + work + ".old.vault");
    /// <summary>Рабочая папка открытого профиля с паролем начинается с этого (дальше — случайное имя).</summary>
    public const string WorkPrefix = "w-";

    /// <summary>Папка браузерного движка профиля без пароля. Основной остаётся там, где был всегда.</summary>
    public static string PlainWebDir(ProfileInfo p) =>
        p.IsDefault ? Path.Combine(Store.WebDataDir, "WebView2") : Path.Combine(WebRoot, p.Id, "WebView2");

    /// <summary>Данные профиля; profile.json испорчен — из его резервной копии (.bak), нет ничего — пустые.</summary>
    public static ProfileData LoadData(ProfileFiles files)
    {
        try
        {
            if (files.ReadJson<ProfileData>(DataFile, Json) is { } data) return data;
        }
        catch (Exception ex) { Journal.Log(ex); }
        return new ProfileData();
    }

    /// <summary>Снимок данных для записи (сериализуется сразу) — через общую очередь записи, чтобы записи не обгоняли друг друга.</summary>
    private static SaveQueue.Snapshot? Snapshot(ProfileFiles files, ProfileData data)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
        if (files is FolderFiles folder) return SaveQueue.Take(folder.PathOf(DataFile), () => folder.WriteChecked(DataFile, bytes));
        files.Write(DataFile, bytes); // профиль с паролем: файлы в памяти, на диск их пишет сам VaultFiles
        return null;
    }

    /// <summary>Сохраняет данные профиля сразу (ошибка — в журнал).</summary>
    public static void SaveData(ProfileFiles files, ProfileData data)
    {
        try { if (Snapshot(files, data) is { } s) SaveQueue.WriteNow(s); }
        catch { /* уже в журнале */ }
    }

    /// <summary>
    /// Дописывает уведомления (новые — первыми) в историю профиля, который сейчас не открыт; остальное в файле не меняется. Читает и пишет
    /// разом, поэтому пишущих может быть несколько: вкладки этого профиля, его фоновые приложения, синхронизация. Все — в потоке интерфейса.
    /// </summary>
    public static void AddNotifications(ProfileFiles files, IReadOnlyList<NotificationRecord> added, int max)
    {
        if (added.Count == 0) return;
        SaveQueue.Flush(); // из профиля могли только что уйти: сначала дописать то, что из него ещё пишется
        var data = LoadData(files);
        data.Notifications = added.Concat(data.Notifications).Take(max).ToList();
        SaveData(files, data);
    }

    /// <summary>Сохраняет данные профиля в фоне: снимок — сейчас, запись на диск — в очереди (SaveQueue).</summary>
    public static void SaveDataLater(ProfileFiles files, ProfileData data)
    {
        if (Snapshot(files, data) is { } s) SaveQueue.Enqueue(s);
    }

    /// <summary>
    /// Первый запуск версии с профилями: приложения, уведомления, закладки, иконки и снимок рамки переезжают
    /// в профиль «Основной». Можно повторять: уже перенесённое не трогается. Если profile.json основного профиля уже
    /// есть (настройки испортились и сброшены), он не перезаписывается, а профили без пароля, чьи папки остались,
    /// возвращаются в список.
    /// </summary>
    public static bool Migrate(AppConfig config)
    {
        if (config.Profiles.Count > 0) return false;
        var def = new ProfileInfo { Id = DefaultId, Name = MainName.First(L.T("profiles.default_name")), IsDefault = true, CreatedUtc = DateTime.UtcNow };
        var dir = ProfileDir(DefaultId);
        Directory.CreateDirectory(dir);
        var files = new FolderFiles(dir);
        var dataFile = Path.Combine(dir, DataFile);
        if (File.Exists(dataFile) || File.Exists(dataFile + ".bak"))
            Journal.Log(new InvalidOperationException("profile.json основного профиля уже есть — перенос данных его не трогает."));
        else
        {
            var data = new ProfileData
            {
                Sites = config.Sites ?? new(),
                Notifications = config.Notifications ?? new(),
                BookmarkSync = config.Ui.BookmarkSync,
                BookmarkSyncFile = config.Ui.BookmarkSyncFile,
                BookmarkLastImportUtc = config.Ui.BookmarkLastImportUtc,
            };
            SaveData(files, data);
        }

        void MoveFile(string from, string to)
        {
            try { if (File.Exists(from) && !File.Exists(to)) File.Move(from, to); }
            catch (Exception ex) { Journal.Log(ex); }
        }

        MoveFile(Path.Combine(Store.Dir, "bookmarks.json"), Path.Combine(dir, "bookmarks.json"));
        MoveFile(Path.Combine(Store.Dir, "bookmarks.json.bak"), Path.Combine(dir, "bookmarks.json.bak"));
        MoveFile(Path.Combine(Store.Dir, "frame.png"), Path.Combine(dir, "frame.png"));
        var icons = Path.Combine(Store.Dir, "icons");
        if (Directory.Exists(icons))
        {
            Directory.CreateDirectory(Path.Combine(dir, "icons"));
            foreach (var f in Directory.GetFiles(icons, "*.png")) MoveFile(f, Path.Combine(dir, "icons", Path.GetFileName(f)));
        }
        var bookmarkIcons = Path.Combine(Store.Dir, "bookmark-icons");
        if (Directory.Exists(bookmarkIcons))
        {
            Directory.CreateDirectory(Path.Combine(dir, "bookmark-icons"));
            foreach (var f in Directory.GetFiles(bookmarkIcons)) MoveFile(f, Path.Combine(dir, "bookmark-icons", Path.GetFileName(f)));
            try { if (Directory.GetFileSystemEntries(bookmarkIcons).Length == 0) Directory.Delete(bookmarkIcons); } catch { /* не важно */ }
        }

        config.Profiles.Add(def);
        // Папки профилей без пароля, которых нет в списке (список пропал вместе с испорченными настройками), — обратно в список.
        // Профили с паролем так не вернуть: их ключи были только в настройках (испорченный файл отложен рядом).
        try
        {
            var root = Path.Combine(Store.Dir, "profiles");
            var n = 0;
            foreach (var d in Directory.Exists(root) ? Directory.GetDirectories(root) : [])
            {
                var id = Path.GetFileName(d);
                if (id == DefaultId || File.Exists(Path.Combine(d, "data.vault"))) continue;
                if (!File.Exists(Path.Combine(d, DataFile)) && !File.Exists(Path.Combine(d, DataFile + ".bak"))) continue;
                config.Profiles.Add(new ProfileInfo { Id = id, Name = L.T("profiles.recovered_name", ("number", ++n)), CreatedUtc = Directory.GetCreationTimeUtc(d) });
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
        config.Sites = null;
        config.Notifications = null;
        config.LastPlainProfileId = DefaultId;
        return true;
    }

    private const string DeletedSuffix = ".deleted";
    private static string DeletedMark(string id) => Path.Combine(WebRoot, id + DeletedSuffix);

    /// <summary>
    /// Удаляет все данные профиля (обе папки, запечатанные копии); занятые файлы пробует до 5 секунд. Удалилось не всё — остаётся отметка,
    /// и остальное уберёт следующий запуск (<see cref="FinishDeleted"/>). Папку движка в это время ещё открывает WebView2 (зависший при подключении) —
    /// отметка тоже остаётся: он может создать папку заново уже после удаления.
    /// </summary>
    public static void DeleteAll(ProfileInfo p)
    {
        var opening = IsOpening(p.Id);
        try
        {
            Directory.CreateDirectory(WebRoot);
            File.WriteAllText(DeletedMark(p.Id), "");
        }
        catch (Exception ex) { Journal.Log(ex); }
        foreach (var d in FoldersOf(p.Id)) ProfileVault.DeleteFolder(d);
        IncognitoTemplate.Remove(p.Id);
        DeleteLeft(p.Id, keepMark: opening);
    }

    /// <summary>
    /// Запуск программы: доудалить профили, которые удалил пользователь, а файлы были заняты. Только по отметке: папка профиля, которого просто
    /// нет в списке, может быть единственной копией данных (список пропадал вместе с испорченными настройками).
    /// </summary>
    /// <param name="config">Настройки, точно прочитанные из основного файла.</param>
    internal static void FinishDeleted(AppConfig config)
    {
        foreach (var mark in Directory.GetFiles(WebRoot, "*" + DeletedSuffix))
        {
            var id = Path.GetFileName(mark)[..^DeletedSuffix.Length];
            // Профиль снова есть (вернулся с другого устройства) — его данные не трогать.
            if (!IsSafeId(id) || id == DefaultId || config.Profiles.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))) TryDelete(mark);
            else DeleteLeft(id);
        }
    }

    private static string[] FoldersOf(string id) => [ProfileDir(id), Path.Combine(WebRoot, id)];

    private static bool IsOpening(string id) => EngineFolders.IsOpening(Path.Combine(WebRoot, id, "WebView2"));

    /// <summary>Одна попытка, без ожиданий; удалено всё, и папку никто не открывает — уходит и отметка.</summary>
    private static void DeleteLeft(string id, bool keepMark = false)
    {
        foreach (var d in FoldersOf(id))
            try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch (Exception ex) { Journal.Log(ex); }
        var old = Directory.Exists(WebRoot) ? Directory.GetFiles(WebRoot, OldCopyPath(id, "*").Split(Path.DirectorySeparatorChar)[^1]) : [];
        var clean = true;
        foreach (var f in old.Concat([WebVaultPath(id), RecoveryVaultPath(id)])) clean &= TryDelete(f);
        PasswordChange.Forget(id);
        if (clean && !keepMark && !IsOpening(id) && !FoldersOf(id).Any(Directory.Exists)) TryDelete(DeletedMark(id));
    }

    private static bool TryDelete(string file)
    {
        try { File.Delete(file); return true; } // файла нет — не ошибка
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) { Journal.Log(ex); return false; }
    }
}
