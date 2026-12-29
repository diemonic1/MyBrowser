using System.IO;

namespace MyBrowser.Next;

/// <summary>
/// Open settings and profile: the shared config.json (settings, profile list, window position) and the profile's profile.json
/// (apps, tabs, notifications, extensions…): the same files and classes as in the WPF version (Core).
/// Changes are saved automatically: the snapshot on the UI thread, the disk write in the background (SaveQueue).
/// </summary>
public static class Session
{
    // Frequent small changes (window dragging, page navigation) are written at once, at most twice a second.
    private static readonly UiTimer Timer = new() { Interval = TimeSpan.FromMilliseconds(500) };

    /// <summary>The settings could not be read (file busy): we work with defaults but do not write them over the real ones.</summary>
    private static bool _readOnly;

    /// <summary>The settings file was not read (held by another program): changes of this launch are not saved, so as not to overwrite it.</summary>
    public static bool ReadOnly => _readOnly;

    public static AppConfig Config { get; private set; } = new();
    public static UiSettings Ui => Config.Ui;

    /// <summary>The open profile; null: the profile is closing or not opened yet (nothing to save).</summary>
    public static ProfileInfo? Profile { get; private set; }
    public static ProfileFiles? Files { get; private set; }
    public static ProfileData Data { get; private set; } = new();

    /// <summary>History and bookmarks of the open profile (each profile has its own).</summary>
    public static BrowsingHistory History { get; } = new();
    public static BookmarkStore Bookmarks { get; } = new();

    /// <summary>Open tabs of the window and the number of the open one (-1: start page), asked on every save.</summary>
    public static Func<(List<TabState> Tabs, int Active)>? Tabs { get; set; }
    /// <summary>Browser windows with their tabs, the first is the main one (also updates in <see cref="Config"/> what is needed before a profile opens).</summary>
    public static Func<List<WindowState>>? Windows { get; set; }
    /// <summary>Notification history of the open profile (the window hands it over on save).</summary>
    public static Func<List<NotificationRecord>>? Notifications { get; set; }

    static Session() => Timer.Tick += (_, _) => Save();

    /// <summary>The very first launch: no program data at all yet (no settings, no profiles), so ready-made apps are on the sidebar.</summary>
    public static bool FirstRun { get; private set; }

    /// <summary>Ready-made apps of the first launch (like DefaultConfig of the WPF version).</summary>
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
        // Migration into the main profile takes apps from Config.Sites, so the ready ones go there.
        if (FirstRun && !_readOnly && Config.Profiles.Count == 0 && Config.Sites is not { Count: > 0 })
            Config.Sites = DefaultApps.Select(name => Catalog.All.FirstOrDefault(e => e.Name == name)).OfType<CatalogEntry>()
                .Select(e => new SiteConfig { Id = Guid.NewGuid().ToString("N"), Url = e.Url, Name = e.Name, IconUrl = e.IconUrl }).ToList();
        else FirstRun = false;
        if (!_readOnly && ProfileStore.Migrate(Config)) Store.SaveLater(Config);
        if (FirstRun) TabloPage.Start(Config.Profiles[0]);
    }

    /// <summary>The profile to start with: the last open one without a password, otherwise the main one.</summary>
    public static ProfileInfo? StartProfile() =>
        Config.Profiles.FirstOrDefault(p => p.Id == Config.LastPlainProfileId && !p.HasPassword)
        ?? Config.Profiles.FirstOrDefault(p => p.IsDefault)
        ?? Config.Profiles.FirstOrDefault(p => !p.HasPassword);

    /// <summary>Read in advance, in the background (<see cref="PrepareAsync"/>): when opening a profile the UI thread does not wait for the disk.</summary>
    public sealed record Prepared(ProfileFiles Files, ProfileData? Data, List<HistoryEntry>? History, List<BookmarkNode>? Bookmarks, SavedFrames Frames);

    /// <summary>
    /// Reads in the background what is needed to open a profile, changing nothing in the open one. The profile must not be open or working in the background,
    /// otherwise what was read would go stale. On failure null: <see cref="Open"/> reads it itself.
    /// </summary>
    public static Task<Prepared?> PrepareAsync(ProfileInfo profile, ProfileFiles? files = null) => Task.Run(async () =>
    {
        try
        {
            SaveQueue.Flush(); // the profile may have just been left: first finish writing what is still pending from it
            _ = ExtensionLibrary.Entries; // the extension list is needed by the very first frame
            // A password-protected profile's files are already decrypted and in memory, and error details must not reach the general log: Open reads them.
            if (files != null) return new Prepared(files, null, null, null, await SavedFrames.ReadAsync(files));
            var own = Folder(profile);
            return new Prepared(own, ProfileStore.LoadData(own), BrowsingHistory.Load(own), BookmarkStore.Load(own), await SavedFrames.ReadAsync(own));
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Profile data was not read in advance", ex);
            return (Prepared?)null;
        }
    });

    private static FolderFiles Folder(ProfileInfo profile)
    {
        var dir = ProfileStore.ProfileDir(profile.Id);
        Directory.CreateDirectory(dir);
        return new FolderFiles(dir);
    }

    /// <summary>Opens the profile data: from its folder, or for a password-protected one from the encrypted storage (<paramref name="files"/>).</summary>
    /// <param name="ready">Read in advance; null: read now.</param>
    public static void Open(ProfileInfo profile, ProfileFiles? files = null, Prepared? ready = null)
    {
        files ??= ready?.Files ?? Folder(profile);
        SaveQueue.Flush(); // went back to the profile at once: first finish writing what is still pending from it
        files.Delete("bookmark-sync.json"); // left over from the former bookmark sync via an extension
        Data = ready?.Data ?? ProfileStore.LoadData(files);
        Files = files;
        // Bookmark auto-import (period, browser, import time) is per profile, as in the WPF version: the settings show
        // the values of the open one. The main profile without its own yet takes those from the general settings (shared before stage 13).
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

    /// <summary>Saves and closes the profile. Call while its tabs are still open: they are remembered.</summary>
    public static void Close()
    {
        Save();
        History.Reload(null); // finishes writing history and releases the profile files
        Bookmarks.Reload(null);
        Downloads.Open.Reload(null); // running downloads are cancelled, the list is saved
        Profile = null;
        Files = null;
        Data = new();
    }

    /// <summary>Save a bit later (changes within half a second in one write).</summary>
    public static void SaveSoon()
    {
        if (!Timer.IsEnabled) Timer.Start();
    }

    /// <summary>Settings or profile data are being saved: something may have changed (sync).</summary>
    public static event Action? Saved;

    /// <summary>Snapshot now, write in the background.</summary>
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
