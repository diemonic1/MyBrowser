using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MyBrowser;

/// <summary>
/// A browser profile: its own set of apps, tabs, bookmarks, history, notifications and its own browser engine
/// (account logins of one profile are not visible to others). Interface and panel settings are shared.
/// Name, color and avatar are public (lie in the clear), everything else in a password-protected profile is stored only encrypted (ProfileVault).
/// </summary>
public sealed class ProfileInfo
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    /// <summary>The recorded name: lies in settings and is synced. For the screen use <see cref="Name"/>.</summary>
    [JsonPropertyName("Name")] public string StoredName { get; set; } = "";
    /// <summary>How to show it: for a main profile that was not renamed, the default name in the interface language (<see cref="MainName"/>). What the user typed goes through <see cref="MainName.Rename"/>.</summary>
    [JsonIgnore] public string Name { get => MainName.Shown(this); init => StoredName = value; }
    /// <summary>The main profile's name was typed by hand although it matched the default name; null: it was not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TypedName { get; set; }
    /// <summary>The main profile: it cannot be deleted or password-protected; the hotkey switches to it.</summary>
    public bool IsDefault { get; set; }
    /// <summary>Receive this profile's notifications while another is open (only for a profile without a password).</summary>
    public bool NotifyInBackground { get; set; }
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Hand-picked color ("#RRGGBB"), lies in the clear like the name; null: not picked, then it is computed (<see cref="ProfileColor.Of"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Color { get; set; }
    /// <summary>Keys of a password-protected profile; null: no password.</summary>
    public ProfileCrypto? Crypto { get; set; }

    [JsonIgnore] public bool HasPassword => Crypto != null;
}

/// <summary>
/// Keys of a password-protected profile. The public key lies in the clear: it can only encrypt (seal data without the password).
/// The private key, which decrypts, is itself encrypted with a key from the password.
/// </summary>
public sealed class ProfileCrypto
{
    public string Salt { get; set; } = "";
    public int Iterations { get; set; }
    /// <summary>base64: nonce(12) + tag(16) + the encrypted private key (PKCS#8).</summary>
    public string WrappedPrivateKey { get; set; } = "";
    /// <summary>base64: the public key (SubjectPublicKeyInfo).</summary>
    public string PublicKey { get; set; } = "";
}

/// <summary>An open tab that will return when switching back to the profile.</summary>
public sealed class TabState
{
    /// <summary>Permanent while the tab is open (survives restart): it is closed by it from another device. null: data of an earlier version.</summary>
    public string? Id { get; set; }
    public string Url { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>Emoji reaction on the tab. Only in <see cref="WindowState.Tabs"/>: not sent to other devices.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Reaction { get; set; }
    /// <summary>A tab of another profile (<see cref="OtherProfileTabs"/>): its id, and <see cref="Url"/> is then empty. Only in <see cref="WindowState.Tabs"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProfileId { get; set; }
    /// <summary>Address of another profile's tab.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OtherUrl { get; set; }
}

/// <summary>A browser window that will return after a restart: where it stood and which tabs it had (in order).</summary>
public sealed class WindowState
{
    public WindowPlace? Place { get; set; }
    public List<TabState> Tabs { get; set; } = new();
    /// <summary>Index of the open tab in <see cref="Tabs"/>; -1: the start page.</summary>
    public int Active { get; set; } = -1;
    public bool Minimized { get; set; }
    public bool InTray { get; set; }
    /// <summary>This window was worked with last, it returns on top of the others.</summary>
    public bool Front { get; set; }
}

/// <summary>An extension in a profile: whether enabled, which copy is loaded, whether hidden ("removed from this profile").</summary>
public sealed class ExtensionProfileState
{
    public bool Enabled { get; set; }
    /// <summary>Folder of the copy loaded into the profile engine (if it changes, the extension is reloaded).</summary>
    public string? Folder { get; set; }
    /// <summary>Removed from this profile: not visible in the list, not in the engine.</summary>
    public bool Hidden { get; set; }
    /// <summary>"Allow in Incognito mode" (<see cref="IncognitoExtensions"/>). Like <see cref="Enabled"/>, not synced.</summary>
    public bool Incognito { get; set; }
}

/// <summary>Profile data (the profile.json file among the profile files).</summary>
public sealed class ProfileData
{
    public List<SiteConfig> Sites { get; set; } = new();
    public List<NotificationRecord> Notifications { get; set; } = new();
    public List<TabState> Tabs { get; set; } = new();
    public int ActiveTab { get; set; } = -1;
    /// <summary>Windows with their tabs, the first is the main one. <see cref="Tabs"/> is the same tabs as one list (sync, data of earlier versions).</summary>
    public List<WindowState> Windows { get; set; } = new();
    public BookmarkSyncInterval BookmarkSync { get; set; } = BookmarkSyncInterval.Off;
    public string? BookmarkSyncFile { get; set; }
    public DateTime? BookmarkLastImportUtc { get; set; }
    /// <summary>Extensions in this profile: whether enabled, which copy is loaded, whether removed from here.</summary>
    public Dictionary<string, ExtensionProfileState> Extensions { get; set; } = new();
    /// <summary>All extensions are temporarily turned off with the manager's switch; which are enabled (Extensions) is remembered and will return.</summary>
    public bool ExtensionsPaused { get; set; }
    /// <summary>Extensions pinned by the address bar, in order (up to 10).</summary>
    public List<string> PinnedExtensions { get; set; } = new();
    /// <summary>Which sites may send notifications (<see cref="MyBrowser.NotifySites"/>).</summary>
    public Dictionary<string, bool> NotifySites { get; set; } = new();
}

/// <summary>Where profile data lies and how old data (before profiles) moves into the main profile.</summary>
public static class ProfileStore
{
    public const string DefaultId = "default";
    public const string DataFile = "profile.json";

    /// <summary>A profile id also comes from the cloud and goes into paths.</summary>
    public static bool IsSafeId(string id) => id.Length is > 0 and <= 64 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>%APPDATA%\MyBrowser\profiles\&lt;id&gt;: the avatar (public) and profile data (data.vault for a password-protected profile).</summary>
    public static string ProfileDir(string id) => Path.Combine(Store.Dir, "profiles", id);
    public static string AvatarPath(string id) => Path.Combine(ProfileDir(id), "avatar.png");
    public static string DataVaultPath(string id) => Path.Combine(ProfileDir(id), "data.vault");

    /// <summary>%LOCALAPPDATA%\MyBrowser\Profiles: browser engines of profiles (except the main one) and their sealed copies.</summary>
    public static string WebRoot => Path.Combine(Store.WebDataDir, "Profiles");
    public static string WebVaultPath(string id) => Path.Combine(WebRoot, id + ".vault");
    public static string RecoveryVaultPath(string id) => Path.Combine(WebRoot, id + ".recovery.vault");
    /// <summary>A copy of a session about which it is unclear whether it is older than the rescued one (<see cref="ProfileRecovery.SealLeftovers"/>). It is not opened automatically.</summary>
    public static string OldCopyPath(string id, string work) => Path.Combine(WebRoot, id + "." + work + ".old.vault");
    /// <summary>The work folder of an open password-protected profile begins with this (followed by a random name).</summary>
    public const string WorkPrefix = "w-";

    /// <summary>Browser engine folder of a profile without a password. The main one stays where it always was.</summary>
    public static string PlainWebDir(ProfileInfo p) =>
        p.IsDefault ? Path.Combine(Store.WebDataDir, "WebView2") : Path.Combine(WebRoot, p.Id, "WebView2");

    /// <summary>Profile data; if profile.json is corrupt, from its backup copy (.bak), if there is nothing, empty.</summary>
    public static ProfileData LoadData(ProfileFiles files)
    {
        try
        {
            if (files.ReadJson<ProfileData>(DataFile, Json) is { } data) return data;
        }
        catch (Exception ex) { Journal.Log(ex); }
        return new ProfileData();
    }

    /// <summary>Data snapshot for writing (serialized at once), through the common save queue, so that writes do not overtake each other.</summary>
    private static SaveQueue.Snapshot? Snapshot(ProfileFiles files, ProfileData data)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Json);
        if (files is FolderFiles folder) return SaveQueue.Take(folder.PathOf(DataFile), () => folder.WriteChecked(DataFile, bytes));
        files.Write(DataFile, bytes); // password-protected profile: files are in memory, VaultFiles writes them to disk itself
        return null;
    }

    /// <summary>Saves profile data immediately (an error goes to the log).</summary>
    public static void SaveData(ProfileFiles files, ProfileData data)
    {
        try { if (Snapshot(files, data) is { } s) SaveQueue.WriteNow(s); }
        catch { /* already in the log */ }
    }

    /// <summary>
    /// Appends notifications (newest first) to the history of a profile that is not open now; the rest of the file is unchanged. Reads and writes
    /// in one go, so there may be several writers: tabs of this profile, its background apps, sync. All on the UI thread.
    /// </summary>
    public static void AddNotifications(ProfileFiles files, IReadOnlyList<NotificationRecord> added, int max)
    {
        if (added.Count == 0) return;
        SaveQueue.Flush(); // the profile might have just been left: first finish writing what is still being written from it
        var data = LoadData(files);
        data.Notifications = added.Concat(data.Notifications).Take(max).ToList();
        SaveData(files, data);
    }

    /// <summary>Replaces the notification history of a profile whose list is held in memory (its window or tab is open); the rest of the file is unchanged.</summary>
    public static void SaveNotifications(ProfileFiles files, IEnumerable<NotificationRecord> all)
    {
        SaveQueue.Flush();
        var data = LoadData(files);
        data.Notifications = all.ToList();
        SaveData(files, data);
    }

    /// <summary>A new notification goes to the top of the history; one with the same key is replaced, the oldest ones leave.</summary>
    public static void PutNotification(IList<NotificationRecord> history, NotificationRecord record, int max)
    {
        if (record.Key != null && history.FirstOrDefault(r => r.Key == record.Key) is { } previous) history.Remove(previous);
        history.Insert(0, record);
        while (history.Count > max) history.RemoveAt(history.Count - 1);
    }

    /// <summary>Saves profile data in the background: the snapshot now, the disk write in the queue (SaveQueue).</summary>
    public static void SaveDataLater(ProfileFiles files, ProfileData data)
    {
        if (Snapshot(files, data) is { } s) SaveQueue.Enqueue(s);
    }

    /// <summary>
    /// First start of the version with profiles: apps, notifications, bookmarks, icons and the frame snapshot move
    /// into the main profile. May be repeated: what has been moved is not touched. If the main profile's profile.json already
    /// exists (settings got corrupted and were reset), it is not overwritten, and profiles without a password whose folders remain
    /// are returned to the list.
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
            Journal.Log(new InvalidOperationException("The main profile's profile.json already exists, the data migration does not touch it."));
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
            try { if (Directory.GetFileSystemEntries(bookmarkIcons).Length == 0) Directory.Delete(bookmarkIcons); } catch { /* not important */ }
        }

        config.Profiles.Add(def);
        // Folders of profiles without a password that are not in the list (the list was lost with the corrupted settings) go back into the list.
        // Password-protected ones cannot be returned this way: their keys were only in the settings (the corrupt file is set aside nearby).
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
    /// Deletes all data of a profile (both folders, sealed copies); busy files are retried up to 5 seconds. If not everything was deleted, a mark remains,
    /// and the next start removes the rest (<see cref="FinishDeleted"/>). If WebView2 is still opening the engine folder at this time (stuck while connecting),
    /// the mark remains too: it may create the folder again after the deletion.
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
    /// Program start: finish deleting profiles that the user deleted while files were busy. Only by the mark: the folder of a profile that is merely
    /// not in the list may be the only copy of the data (the list has been lost together with corrupted settings).
    /// </summary>
    /// <param name="config">Settings definitely read from the main file.</param>
    internal static void FinishDeleted(AppConfig config)
    {
        foreach (var mark in Directory.GetFiles(WebRoot, "*" + DeletedSuffix))
        {
            var id = Path.GetFileName(mark)[..^DeletedSuffix.Length];
            // The profile exists again (returned from another device): do not touch its data.
            if (!IsSafeId(id) || id == DefaultId || config.Profiles.Any(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase))) TryDelete(mark);
            else DeleteLeft(id);
        }
    }

    private static string[] FoldersOf(string id) => [ProfileDir(id), Path.Combine(WebRoot, id)];

    private static bool IsOpening(string id) => EngineFolders.IsOpening(Path.Combine(WebRoot, id, "WebView2"));

    /// <summary>One attempt, without waiting; if everything is deleted and nobody opens the folder, the mark goes too.</summary>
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
        try { File.Delete(file); return true; } // no file is not an error
        catch (DirectoryNotFoundException) { return true; }
        catch (Exception ex) { Journal.Log(ex); return false; }
    }
}
