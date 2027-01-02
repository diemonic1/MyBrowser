using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MyBrowser.Next;

/// <summary>
/// Extensions for the interface: names, icons, installation and update, and the open profile's own (<see cref="Open"/>: list, on/off, pinned, removal).
/// Used by the buttons at the address bar, the extension manager and the "Extensions" settings section.
/// Browser windows connect themselves via delegates (<see cref="OpenUrl"/>, <see cref="OpenOptions"/>…).
/// </summary>
public static class ExtensionsHub
{
    public const int MaxPinned = 10;

    /// <summary>Extensions of the open profile. Members below without a profile are about it.</summary>
    public static ProfileExtensions Open { get; } = ProfileExtensions.OfOpenProfile();

    /// <summary>Extensions shown next to a page of this owner: incognito has the open profile's.</summary>
    internal static ProfileExtensions Of(TabContext context) => context.Other?.Extensions ?? Open;

    public static ExtensionRuntime? Runtime { get => Open.Runtime; set => Open.Runtime = value; }
    /// <summary>Id of the open MyBrowser profile.</summary>
    public static string ProfileId { get; set; } = "";
    public static Action Save { get; set; } = () => { };
    public static Func<UiSettings> Ui { get; set; } = () => Session.Ui;
    /// <summary>Common settings changed here (manager popup size): save.</summary>
    public static Action SaveUi { get; set; } = () => { };
    public static Action<string> OpenUrl { get; set; } = _ => { };
    public static Action<string> OpenOptions { get; set; } = _ => { };
    /// <summary>The program's question dialogs (DialogHost of the main window).</summary>
    public static Func<DialogHost?> Dialogs { get; set; } = () => null;
    /// <summary>The window over which system file pickers are shown.</summary>
    public static Func<nint> Hwnd { get; set; } = () => 0;

    /// <summary>The list, state or pinned ones changed: redraw.</summary>
    public static event Action? Changed;
    /// <summary>An extension's icon, badge or title changed.</summary>
    public static event Action<string>? ActionChanged;

    private static int _changedPending;

    /// <summary>Report that the list changed. Several changes in a row (install, reconcile, pin)
    /// make one redraw: subscribers are called once, on the UI thread, when it is free.</summary>
    public static void RaiseChanged()
    {
        if (Interlocked.Exchange(ref _changedPending, 1) == 1) return;
        UiThread.Post(() =>
        {
            _changedPending = 0;
            try { Changed?.Invoke(); } catch (Exception ex) { Journal.Log(ex); }
        });
    }

    public static void RaiseAction(string id)
    {
        try { ActionChanged?.Invoke(id); } catch (Exception ex) { Journal.Log(ex); }
    }

    static ExtensionsHub()
    {
        // The library changes from background tasks too (install, import): the interface updates on its own thread.
        ExtensionLibrary.Changed += () => UiThread.Post(() => { _icons.Clear(); _actionIcons.Clear(); RaiseChanged(); });
    }

    // ───────────────────────────── list ─────────────────────────────

    /// <inheritdoc cref="ProfileExtensions.Visible"/>
    public static IReadOnlyList<ExtensionEntry> Visible => Open.Visible;
    /// <inheritdoc cref="ProfileExtensions.IsEnabled"/>
    public static bool IsEnabled(string id) => Open.IsEnabled(id);
    /// <inheritdoc cref="ProfileExtensions.IsOn"/>
    public static bool IsOn(string id) => Open.IsOn(id);
    /// <inheritdoc cref="ProfileExtensions.IsHidden"/>
    public static bool IsHidden(string id) => Open.IsHidden(id);
    private static ExtensionProfileState? State(string id) => Open.State(id);
    /// <inheritdoc cref="ProfileExtensions.Paused"/>
    public static bool Paused => Open.Paused;

    /// <summary>Works with pages of this owner: for a profile, enabled; for incognito, also allowed.</summary>
    internal static bool WorksIn(string id, TabContext context) => context.IsIncognito ? context.HasExtensions && WorksInIncognito(id) : Of(context).IsEnabled(id);

    private static bool WorksInIncognito(string id) => !Paused && IncognitoExtensions.IsAllowed(State(id), IncognitoSession.Forbids(id) != false);

    // ───────────────────────────── incognito ─────────────────────────────

    /// <summary>The "Allow in incognito" checkbox is set.</summary>
    public static bool IsIncognitoAllowed(string id) => State(id)?.Incognito == true;

    /// <summary>Set or clear the checkbox. Cleared takes effect at once; for set see <see cref="IncognitoNote"/>.</summary>
    public static async Task SetIncognitoAsync(string id, bool on)
    {
        if (Session.Profile == null || IsHidden(id)) return;
        if (!Session.Data.Extensions.TryGetValue(id, out var st)) Session.Data.Extensions[id] = st = new ExtensionProfileState();
        if (st.Incognito == on) return;
        st.Incognito = on;
        Save();
        RaiseChanged();
        await IncognitoSession.RefreshExtensionsAsync();
        RaiseChanged();
    }

    /// <summary>What the checkbox means: shown next to it.</summary>
    public static readonly string IncognitoAbout = L.T("extensions.incognito.about");

    /// <summary>What is going on with the checkbox right now; null: nothing to add.</summary>
    public static string? IncognitoNote(string id)
    {
        if (IncognitoSession.Forbids(id) == true) return L.T("extensions.incognito.forbidden_by_author");
        if (!IsIncognitoAllowed(id)) return null;
        if (!IsOn(id)) return L.T("extensions.incognito.off_now");
        if (Paused) return L.T("extensions.incognito.all_paused");
        if (IncognitoSession.Current is not { } session) return null;
        return session.HasExtensions ? L.T("extensions.incognito.works_reload")
            : L.T("extensions.incognito.works_after_restart");
    }

    public static List<string> Keywords(string text) =>
        text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Where(w => w.Length > 0).ToList();

    public static string DisplayName(ExtensionEntry e)
    {
        var info = ExtensionLibrary.Info(e);
        return info.Name.Length > 0 ? info.Name : e.Name;
    }

    public static string TypeText(ExtensionEntry e) => e.Source switch
    {
        ExtensionSource.Store => "Chrome Web Store",
        ExtensionSource.Unpacked => L.T("extensions.type_unpacked"),
        _ => L.T("extensions.type_imported"),
    };

    // ───────────────────────────── icons ─────────────────────────────

    private static readonly Dictionary<string, ImageSource?> _icons = new();
    /// <summary>Icons set by an extension (action.setIcon): one entry per extension and tab (or common),
    /// with what it was made from. An animated icon replaces its entry rather than piling up new ones.</summary>
    private static readonly Dictionary<string, (string Set, string? Base, ImageSource? Img)> _actionIcons = new();

    /// <summary>Extension icon from the manifest.</summary>
    public static ImageSource? Icon(ExtensionEntry e, int size = 32)
    {
        var key = e.Id + "|" + e.Folder + "|" + size;
        if (_icons.TryGetValue(key, out var cached)) return cached;
        ImageSource? img = null;
        try
        {
            if (ExtensionLibrary.Info(e).IconPath(size) is { } rel)
                img = LoadImage(Path.Combine(ExtensionLibrary.PathOf(e), rel.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
        }
        catch (Exception ex) { Journal.Log(ex); }
        return _icons[key] = img;
    }

    /// <summary>Icon on the button: set by the extension (action.setIcon) or from the manifest.</summary>
    public static ImageSource? ActionIcon(ExtensionEntry e, ExtensionRuntime? rt, int? tabWindow)
    {
        var a = rt?.Action(e.Id);
        var set = a?.Get(tabWindow, p => p.Icon);
        if (set != null)
        {
            var iconBase = a!.Get(tabWindow, p => p.IconBase);
            var own = tabWindow is { } tw && a.PerTab.TryGetValue(tw, out var part) && part.Icon != null;
            var key = IconKey(rt!, own ? tabWindow : null, e.Id);
            ImageSource? img;
            if (_actionIcons.TryGetValue(key, out var c) && c.Set == set && c.Base == iconBase) img = c.Img;
            else
            {
                img = null;
                try
                {
                    if (set.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                    {
                        var comma = set.IndexOf(',');
                        if (comma > 0) img = LoadImage(Convert.FromBase64String(set[(comma + 1)..]));
                    }
                    else if (ExtensionRuntime.ExtensionFile(e.Id, set, iconBase) is { } file)
                        img = LoadImage(file);
                }
                catch { /* the icon was not read: use the manifest one */ }
                // Failure is remembered too: an unreadable icon is not decoded again on every redraw.
                _actionIcons[key] = (set, iconBase, img);
            }
            if (img != null) return img;
        }
        try
        {
            if (ExtensionLibrary.Info(e).IconPath(32, action: true) is { } rel)
            {
                var key = e.Id + "|" + e.Folder + "|action";
                if (_icons.TryGetValue(key, out var c)) return c;
                return _icons[key] = LoadImage(Path.Combine(ExtensionLibrary.PathOf(e), rel.TrimStart('/').Replace('/', Path.DirectorySeparatorChar)));
            }
        }
        catch { /* below */ }
        return Icon(e);
    }

    private static ImageSource? LoadImage(string file) => File.Exists(file) ? LoadImage(File.ReadAllBytes(file)) : null;

    /// <summary>A picture from bytes: reads itself when it can (SVG and others WinUI cannot read stay empty).</summary>
    private static ImageSource? LoadImage(byte[] bytes)
    {
        try
        {
            var bmp = new BitmapImage();
            var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            using (var writer = new Windows.Storage.Streams.DataWriter(stream))
            {
                writer.WriteBytes(bytes);
                _ = writer.StoreAsync().AsTask().Result;
                writer.DetachStream();
            }
            stream.Seek(0);
            _ = bmp.SetSourceAsync(stream);
            return bmp;
        }
        catch { return null; }
    }

    private static readonly Dictionary<string, ImageSource> _managerIcons = new();

    /// <summary>
    /// Manager button icon: a puzzle outline, variant v1–v11 or "custom", the user's own picture
    /// (<paramref name="custom"/>, a data address from settings). One ready-made per variant: a redraw does not reread it.
    /// </summary>
    public static ImageSource ManagerIcon(string? variant, string? custom = null)
    {
        if (variant == "custom" && Images.FromDataUrl?.Invoke(custom) is ImageSource own) return own;
        var v = variant is { Length: > 0 } and not "custom" ? variant : "outline";
        if (_managerIcons.TryGetValue(v, out var cached)) return cached;
        var file = Path.Combine(AppContext.BaseDirectory, "Assets", "ext-icons", v + ".png");
        if (!File.Exists(file)) file = Path.Combine(AppContext.BaseDirectory, "Assets", "ext-icons", "outline.png");
        return _managerIcons[v] = new BitmapImage(new Uri(file));
    }

    /// <summary>Tab numbers of different engines may coincide: icons of each are separate.</summary>
    private static string IconKey(ExtensionRuntime rt, int? window, string id = "") => id + "|" + (rt.IsIncognito ? "i" : rt.Tag) + "|" + window;

    /// <summary>The environment of another profile has stopped: its icons are no longer needed.</summary>
    internal static void ForgetIcons(ExtensionRuntime rt)
    {
        var mark = IconKey(rt, null);
        foreach (var key in _actionIcons.Keys.Where(k => k.Contains(mark, StringComparison.Ordinal)).ToList()) _actionIcons.Remove(key);
    }

    /// <summary>A tab was closed: its icons and action settings are no longer needed.</summary>
    public static void TabClosed(ExtensionRuntime? rt, int window)
    {
        if (rt == null) return;
        rt.TabClosed(window);
        var suffix = IconKey(rt, window);
        foreach (var key in _actionIcons.Keys.Where(k => k.EndsWith(suffix, StringComparison.Ordinal)).ToList()) _actionIcons.Remove(key);
    }

    public static IReadOnlyList<string> ManagerIconVariants { get; } = new[] { "outline" }.Concat(Enumerable.Range(1, 11).Select(i => "v" + i)).ToList();

    // ───────────────────────────── actions ─────────────────────────────

    /// <summary>
    /// Brings engines of the open profile, of profiles open next to it and the running incognito session in line with the library and their states. After that old
    /// extension folders can be deleted: nobody uses them anymore.
    /// </summary>
    public static Task SyncAsync() =>
        Task.WhenAll(Runtime?.SyncAsync() ?? Task.CompletedTask, OtherProfiles.SyncExtensionsAsync(), IncognitoSession.RefreshExtensionsAsync());

    /// <inheritdoc cref="ProfileExtensions.SetEnabledAsync"/>
    public static Task SetEnabledAsync(string id, bool on) => Open.SetEnabledAsync(id, on);

    /// <inheritdoc cref="ProfileExtensions.SetPausedAsync"/>
    public static Task SetPausedAsync(bool paused) => Open.SetPausedAsync(paused);

    public static bool HasOptions(ExtensionEntry e) => ExtensionLibrary.Info(e).OptionsPage is { Length: > 0 };

    /// <inheritdoc cref="ProfileExtensions.AskRemoveAsync"/>
    public static Task AskRemoveAsync(ExtensionEntry e) => Open.AskRemoveAsync(e);

    /// <inheritdoc cref="ProfileExtensions.InstalledAsync"/>
    public static Task InstalledAsync(ExtensionEntry e) => Open.InstalledAsync(e);

    /// <summary>A file or folder picker is open: the browser window is inactive, but the extension manager need not close.</summary>
    public static bool Picking { get; private set; }

    /// <summary>"Load unpacked": folders with manifest.json (dev extensions).</summary>
    /// <param name="into">The profile to install into; null: the open one.</param>
    public static async Task LoadUnpackedAsync(ProfileExtensions? into = null)
    {
        var picker = new Windows.Storage.Pickers.FolderPicker();
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());
        picker.FileTypeFilter.Add("*");
        Windows.Storage.StorageFolder? folder;
        Picking = true;
        try { folder = await picker.PickSingleFolderAsync(); }
        finally { Picking = false; }
        if (folder != null) await LoadUnpackedFoldersAsync([folder.Path], into);
    }

    /// <summary>The folder (or its subfolder) has manifest.json: it is an unpacked extension.</summary>
    public static bool LooksLikeExtension(string folder)
    {
        try
        {
            return Directory.Exists(folder) && (File.Exists(Path.Combine(folder, "manifest.json"))
                || Directory.EnumerateDirectories(folder).Any(d => File.Exists(Path.Combine(d, "manifest.json"))));
        }
        catch { return false; }
    }

    /// <summary>Installs unpacked extensions from folders (chosen in the dialog or dragged with the mouse).</summary>
    public static async Task LoadUnpackedFoldersAsync(IEnumerable<string> folders, ProfileExtensions? into = null)
    {
        var errors = new List<string>();
        foreach (var folder in folders)
        {
            try
            {
                var dir = File.Exists(Path.Combine(folder, "manifest.json")) ? folder
                    : Directory.EnumerateDirectories(folder).FirstOrDefault(d => File.Exists(Path.Combine(d, "manifest.json")));
                if (dir == null) { errors.Add(L.T("extensions.folder_without_manifest", ("folder", Path.GetFileName(folder)))); continue; }
                // Copying the folder and a new key in the background: the window does not freeze on large extensions.
                var entry = await Task.Run(() => ExtensionLibrary.InstallFolder(dir, ExtensionSource.Unpacked, dir));
                await (into ?? Open).InstalledAsync(entry);
            }
            catch (Exception ex) { errors.Add(Path.GetFileName(folder) + ": " + ex.Message); }
        }
        WatchUnpacked();
        if (errors.Count > 0 && Dialogs() is { } d) await d.Info(L.T("extensions.load_partial_title"), string.Join("\n", errors));
    }

    public static async Task<ExtensionEntry?> InstallFromStoreAsync(string id, ProfileExtensions? into = null)
    {
        try
        {
            var entry = await ExtensionLibrary.InstallFromStoreAsync(id);
            await (into ?? Open).InstalledAsync(entry);
            return entry;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Dialogs() is { } d) await d.Info(L.T("extensions.install_failed_title"), ex.Message);
            return null;
        }
    }

    private static bool _updating;

    /// <summary>Check for updates in the Chrome Web Store; returns the updated ones.</summary>
    public static async Task<List<ExtensionEntry>> CheckUpdatesAsync()
    {
        if (_updating) return new();
        _updating = true;
        try
        {
            var updated = await ExtensionLibrary.UpdateFromStoreAsync();
            if (updated.Count == 0) return updated; // nothing updated: nothing to redraw or clean
            await SyncAsync();
            await Task.Run(() => ExtensionLibrary.CleanupFolders());
            RaiseChanged();
            return updated;
        }
        catch (Exception ex) { Journal.Log(ex); return new(); }
        finally { _updating = false; }
    }

    /// <summary>Download an extension as a file: CRX (for installing in Chrome) or ZIP.</summary>
    public static async Task DownloadPackageAsync(ExtensionEntry e, bool crx)
    {
        var name = string.Concat(DisplayName(e).Split(Path.GetInvalidFileNameChars())).Trim();
        var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = (name.Length > 0 ? name : e.Id) + " " + e.Version };
        WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());
        picker.FileTypeChoices.Add(crx ? L.T("extensions.file_type_crx") : L.T("extensions.file_type_zip"), [crx ? ".crx" : ".zip"]);
        Windows.Storage.StorageFile? file;
        Picking = true;
        try { file = await picker.PickSaveFileAsync(); }
        finally { Picking = false; }
        if (file == null) return;
        try { await File.WriteAllBytesAsync(file.Path, await ExtensionLibrary.PackageAsync(e, crx)); }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Dialogs() is { } d) await d.Info(L.T("extensions.save_failed_title"), ex.Message);
        }
    }

    // ───────────────────────────── list in a file ─────────────────────────────

    /// <summary>Save the profile's extension list to a text file (<see cref="ExtensionListFile"/>): straight into the download folder, without a location dialog.</summary>
    public static async Task ExportListAsync(ProfileExtensions? of = null)
    {
        try
        {
            var set = of ?? Open;
            var items = set.Visible.OrderBy(DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .Select(e => ExtensionListFile.From(e, DisplayName(e), set.IsOn(e.Id))).ToList();
            if (items.Count == 0)
            {
                if (Dialogs() is { } none) await none.Info(L.T("extensions.list_file.nothing_title"), L.T("extensions.list_file.nothing_text"));
                return;
            }
            var path = Downloads.UniquePath(Downloads.Folder(), $"extensions_{DateTime.Now:yyyy-MM-dd}.txt");
            await File.WriteAllTextAsync(path, ExtensionListFile.Write(items, DateTime.Now), new System.Text.UTF8Encoding(true));
            if (Dialogs() is { } d) await d.Info(L.T("extensions.list_file.saved_title"), L.T("extensions.list_file.saved_text", ("count", items.Count), ("path", path)));
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Dialogs() is { } d) await d.Info(L.T("extensions.list_file.save_failed_title"), ex.Message);
        }
    }

    /// <summary>Install extensions from a text file. <paramref name="picked"/>: the file is chosen, the install dialog is about to open.</summary>
    public static async Task ImportListAsync(Action? picked = null, ProfileExtensions? into = null)
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Hwnd());
            picker.FileTypeFilter.Add(".txt");
            picker.FileTypeFilter.Add("*");
            Windows.Storage.StorageFile? file;
            Picking = true;
            try { file = await picker.PickSingleFileAsync(); }
            finally { Picking = false; }
            if (file == null || Dialogs() is not { } d) return;
            picked?.Invoke();
            var content = await Task.Run(() => ExtensionListFile.ReadFile(file.Path));
            await d.InstallExtensionList(file.Name, content, into ?? Open);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Dialogs() is { } d) await d.Info(L.T("extensions.list_file.read_failed_title"), ex.Message);
        }
    }

    // ───────────────────────────── dev extensions ─────────────────────────────

    private static readonly Dictionary<string, FileSystemWatcher> _watchers = new();
    /// <summary>A "the edits have settled" timer per folder: file events only reset it, one call to the interface per batch.</summary>
    private static readonly Dictionary<string, System.Threading.Timer> _devTimers = new();

    /// <summary>Watch unpacked extension folders: a file edit updates the copy and reloads the extension.</summary>
    public static void WatchUnpacked()
    {
        var dev = ExtensionLibrary.Entries.Where(e => e.IsDev && e.SourcePath is { Length: > 0 } && Directory.Exists(e.SourcePath)).ToList();
        foreach (var id in _watchers.Keys.Where(id => dev.All(e => e.Id != id)).ToList())
        {
            _watchers[id].Dispose();
            _watchers.Remove(id);
            if (_devTimers.Remove(id, out var t)) t.Dispose();
        }
        foreach (var e in dev)
        {
            if (_watchers.ContainsKey(e.Id)) continue;
            try
            {
                var w = new FileSystemWatcher(e.SourcePath!) { IncludeSubdirectories = true, NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.Size };
                var id = e.Id;
                if (!_devTimers.TryGetValue(id, out var timer))
                    _devTimers[id] = timer = new System.Threading.Timer(_ => UiThread.Post(async () =>
                    {
                        try { await RefreshDevAsync(id); } catch (Exception ex) { Journal.Log(ex); }
                    }));
                // Events arrive on a background thread and in batches: each only postpones the timer (900 ms of quiet, then update).
                FileSystemEventHandler h = (_, a) =>
                {
                    if (ExtensionPackage.InSkippedDir(a.FullPath)) return;
                    try { timer.Change(900, System.Threading.Timeout.Infinite); } catch (ObjectDisposedException) { /* the folder is no longer watched */ }
                };
                w.Changed += h; w.Created += h; w.Deleted += h;
                w.Renamed += (s, a) => h(s, a);
                w.EnableRaisingEvents = true;
                _watchers[e.Id] = w;
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    /// <summary>Reconcile dev extensions with their folders (at startup and on a file edit).</summary>
    public static async Task RefreshDevAsync(string? onlyId = null)
    {
        // Folder fingerprints and copying in the background; engine reconciliation on the calling thread (UI).
        var changed = await Task.Run(() =>
        {
            var any = false;
            foreach (var e in ExtensionLibrary.Entries.Where(e => e.IsDev && (onlyId == null || e.Id == onlyId)).ToList())
            {
                try { any |= ExtensionLibrary.RefreshUnpacked(e); }
                catch (Exception ex) { Journal.Log(new Exception("Unpacked extension \"" + e.Name + "\" was not updated: " + ex.Message, ex)); }
            }
            return any;
        });
        if (!changed) return;
        await SyncAsync();
        await Task.Run(() => ExtensionLibrary.CleanupFolders());
        RaiseChanged();
    }
}
