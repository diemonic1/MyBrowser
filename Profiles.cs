using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Input;

namespace MyBrowser;

/// <summary>
/// Профиль браузера — свой набор приложений, вкладок, закладок, истории, уведомлений и свой браузерный движок
/// (входы в аккаунты одного профиля не видны другим). Настройки интерфейса и панелей общие.
/// Имя и аватарка публичны (лежат открыто), всё остальное у профиля с паролем хранится только зашифрованным (ProfileVault).
/// </summary>
public sealed class ProfileInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    /// <summary>Основной профиль: его нельзя удалить и защитить паролем; на него переключает горячая клавиша.</summary>
    public bool IsDefault { get; set; }
    /// <summary>Получать уведомления этого профиля, пока открыт другой (только у профиля без пароля).</summary>
    public bool NotifyInBackground { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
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
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
}

/// <summary>Данные профиля (файл profile.json в файлах профиля).</summary>
public sealed class ProfileData
{
    public List<SiteConfig> Sites { get; set; } = new();
    public List<NotificationRecord> Notifications { get; set; } = new();
    public List<TabState> Tabs { get; set; } = new();
    public int ActiveTab { get; set; } = -1;
    public BookmarkSyncInterval BookmarkSync { get; set; } = BookmarkSyncInterval.Off;
    public string? BookmarkSyncFile { get; set; }
    public DateTime? BookmarkLastImportUtc { get; set; }
    /// <summary>Расширения в этом профиле: включено ли, какая копия загружена, удалено ли отсюда.</summary>
    public Dictionary<string, ExtensionProfileState> Extensions { get; set; } = new();
    /// <summary>Закреплённые расширения у строки адреса, по порядку (до 10).</summary>
    public List<string> PinnedExtensions { get; set; } = new();
}

/// <summary>Где лежат данные профилей и как старые данные (до профилей) переезжают в основной профиль.</summary>
public static class ProfileStore
{
    public const string DefaultId = "default";
    public const string DataFile = "profile.json";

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
        catch (Exception ex) { App.Log(ex); }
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
        var def = new ProfileInfo { Id = DefaultId, Name = "Основной", IsDefault = true, CreatedUtc = DateTime.UtcNow };
        var dir = ProfileDir(DefaultId);
        Directory.CreateDirectory(dir);
        var files = new FolderFiles(dir);
        var dataFile = Path.Combine(dir, DataFile);
        if (File.Exists(dataFile) || File.Exists(dataFile + ".bak"))
            App.Log(new InvalidOperationException("profile.json основного профиля уже есть — перенос данных его не трогает."));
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
            catch (Exception ex) { App.Log(ex); }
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
                config.Profiles.Add(new ProfileInfo { Id = id, Name = "Восстановленный профиль " + ++n, CreatedUtc = Directory.GetCreationTimeUtc(d) });
            }
        }
        catch (Exception ex) { App.Log(ex); }
        config.Sites = null;
        config.Notifications = null;
        config.LastPlainProfileId = DefaultId;
        return true;
    }

    /// <summary>Удаляет все данные профиля (обе папки, запечатанные копии).</summary>
    public static void DeleteAll(ProfileInfo p)
    {
        foreach (var d in new[] { ProfileDir(p.Id), Path.Combine(WebRoot, p.Id) })
            try { if (Directory.Exists(d)) Directory.Delete(d, recursive: true); } catch (Exception ex) { App.Log(ex); }
        foreach (var f in new[] { WebVaultPath(p.Id), RecoveryVaultPath(p.Id) })
            try { if (File.Exists(f)) File.Delete(f); } catch (Exception ex) { App.Log(ex); }
    }
}

/// <summary>Сочетание клавиш из настроек, например «Alt+S».</summary>
public readonly record struct Hotkey(ModifierKeys Modifiers, Key Key)
{
    public const string DefaultProfileSwitch = "Alt+S";

    public static Hotkey? Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var mods = ModifierKeys.None;
        Key? key = null;
        foreach (var part in text.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": mods |= ModifierKeys.Control; break;
                case "alt": mods |= ModifierKeys.Alt; break;
                case "shift": mods |= ModifierKeys.Shift; break;
                case "win": mods |= ModifierKeys.Windows; break;
                default:
                    if (Enum.TryParse<Key>(part.Length == 1 && char.IsDigit(part[0]) ? "D" + part : part, true, out var k)) key = k;
                    break;
            }
        }
        return key is { } kk && mods != ModifierKeys.None ? new Hotkey(mods, kk) : null;
    }

    public override string ToString()
    {
        var parts = new List<string>();
        if (Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(KeyName(Key));
        return string.Join("+", parts);
    }

    public static string KeyName(Key key) => key switch
    {
        >= Key.D0 and <= Key.D9 => ((int)(key - Key.D0)).ToString(),
        _ => key.ToString(),
    };

    /// <summary>Сочетание из нажатия клавиши в WPF (Alt+буква приходит как Key.System).</summary>
    public static Hotkey? FromEvent(KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftAlt or Key.RightAlt or Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LWin or Key.RWin or Key.None or Key.ImeProcessed) return null;
        var mods = Keyboard.Modifiers;
        return mods == ModifierKeys.None ? null : new Hotkey(mods, key);
    }

    /// <summary>Сочетание из сообщения страницы: «модификаторы|код клавиши» (KeyboardEvent.code, например KeyS).</summary>
    public static Hotkey? FromPage(bool ctrl, bool alt, bool shift, string code)
    {
        var mods = (ctrl ? ModifierKeys.Control : 0) | (alt ? ModifierKeys.Alt : 0) | (shift ? ModifierKeys.Shift : 0);
        Key? key = null;
        if (code.StartsWith("Key") && code.Length == 4 && Enum.TryParse<Key>(code[3..], out var k)) key = k;
        else if (code.StartsWith("Digit") && code.Length == 6) key = Key.D0 + (code[5] - '0');
        else if (code.StartsWith('F') && int.TryParse(code[1..], out var f) && f is >= 1 and <= 12) key = Key.F1 + (f - 1);
        return key is { } kk && mods != ModifierKeys.None ? new Hotkey(mods, kk) : null;
    }
}
