using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MyBrowser.Next;

// Plan stage 12: settings — a page inside the browser window (the "Settings" tab), changes apply at once.
public sealed partial class MainWindow
{
    private SettingsPage? _settingsPage;
    private BrowserTab? _settingsTab;
    /// <summary>Settings as the page last saw them: the difference shows what exactly was changed.</summary>
    private UiSettings? _applied;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _applyTimer;
    private UiSettings? _pendingUi;
    private bool _pendingPreview;
    private KeyboardAccelerator? _profileKey;

    // ───────────────────────────── the "Settings" tab ─────────────────────────────

    private EdgeController? _edgeWatched;

    /// <summary>Settings show where the edge panel was dragged. At start they are sometimes open before the panel is built.</summary>
    private void WatchEdgePlacement()
    {
        if (_edge == null || _settingsPage == null || _edgeWatched == _edge) return;
        _edgeWatched = _edge;
        _edge.PlacementChanged += (side, offset) => { if (!_closed) _settingsPage?.EdgePlacementChanged(side, offset); };
    }

    /// <summary>Opens settings in a tab (one per window); <paramref name="section"/> — the needed section at once.</summary>
    public void OpenSettings(string? section = null, bool activate = true)
    {
        if (Session.Profile == null) return;
        if (!IsRegular) // settings belong to the program and profile: their place is a regular window
        {
            Focused?.OpenSettings(section, activate);
            return;
        }
        if (_settingsPage == null)
        {
            _settingsPage = new SettingsPage { Host = new SettingsHost(this), Visibility = Visibility.Collapsed };
            _settingsPage.Changed += OnSettingsChanged;
            _settingsPage.CloseRequested += () => { if (_settingsTab != null) CloseTab(_settingsTab); };
            WatchEdgePlacement();
        }
        var page = _settingsPage;
        var reopened = false;
        if (_settingsTab == null || _settingsTab.Removed)
        {
            var tab = new BrowserTab(WindowContext) { IsSettings = true, Url = UrlUtil.SettingsUrl, Title = L.T("settings.title"), Page = page };
            _settingsTab = tab;
            _pages.Children.Add(page);
            var index = _active != null ? _strip.Tabs.ToList().IndexOf(_active) + 1 : _strip.Tabs.Count;
            _strip.Add(tab, index);
            reopened = true;
        }
        if (reopened || section != null || _applied == null) _applied = Session.Ui.Clone();
        page.Load(Session.Ui, keepScroll: !reopened);
        if (section != null) page.ShowPageNamed(section);
        if (!activate) return; // returns after restart: the tab that was open becomes the open one
        Activate(_settingsTab);
        BringToFront();
    }

    private void SettingsTabRemoved(BrowserTab tab)
    {
        if (tab != _settingsTab) return;
        _settingsPage?.RememberScroll();
        if (_settingsPage != null) _pages.Children.Remove(_settingsPage);
        _settingsTab = null;
    }

    // ───────────────────────────── settings changes ─────────────────────────────

    private void OnSettingsChanged(UiSettings changed, bool previewEdge)
    {
        _pendingUi = changed;
        _pendingPreview |= previewEdge;
        // A slider emits dozens of changes per second: apply at most once per 80 ms, the last value.
        if (_applyTimer == null)
        {
            _applyTimer = DispatcherQueue.CreateTimer();
            _applyTimer.Interval = TimeSpan.FromMilliseconds(80);
            _applyTimer.IsRepeating = false;
            _applyTimer.Tick += (_, _) => ApplyPendingSettings();
        }
        if (!_applyTimer.IsRunning) _applyTimer.Start();
    }

    private static readonly PropertyInfo[] UiProps = typeof(UiSettings).GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.CanRead && p.CanWrite).ToArray();

    /// <summary>
    /// Moves into the shared settings object only what changed on the page: the rest (extension window sizes,
    /// downloads, disabled sites, bookmark import time) the program changes itself, and the page does not know about it.
    /// </summary>
    private void ApplyPendingSettings()
    {
        if (_pendingUi is not { } changed) return;
        var preview = _pendingPreview;
        _pendingUi = null;
        _pendingPreview = false;
        var before = _applied ?? changed;
        var names = new HashSet<string>();
        foreach (var p in UiProps)
        {
            var (a, b) = (p.GetValue(before), p.GetValue(changed));
            if (JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b)) continue;
            names.Add(p.Name);
            p.SetValue(_ui, b is System.Collections.IList list && !(p.PropertyType.IsArray)
                ? JsonSerializer.Deserialize(JsonSerializer.Serialize(b), p.PropertyType) : b);
        }
        _applied = changed;
        if (names.Count == 0 && !preview) return;
        Session.SaveSoon();
        ApplyUi(names, preview);
    }

    private static bool Any(HashSet<string> names, params string[] prefixes) =>
        names.Any(n => prefixes.Any(n.StartsWith));

    /// <summary>What to rebuild after these settings change (by UiSettings property names).</summary>
    private void ApplyUi(HashSet<string> names, bool preview)
    {
        // Program-wide things once; window appearance in every open browser window.
        if (names.Contains(nameof(UiSettings.HideTrayIcon))) Primary?._tray?.SetVisible(!_ui.HideTrayIcon);
        if (names.Contains(nameof(UiSettings.HardwareAcceleration))) Engine.HardwareAcceleration = _ui.HardwareAcceleration; // from the next launch
        if (names.Contains(nameof(UiSettings.EcoMode)))
        {
            ApplySleep();
            BackgroundProfiles.Refresh();
            SyncHub.EcoChanged();
        }
        if (Any(names, "Glass", "EcoMode")) Glass.Refresh();
        if (Any(names, "SearchEngine", "SearchButtons", "Glass", "EcoMode")) TabloPage.BrowserSettingsChanged();
        if (names.Contains(nameof(UiSettings.ExtGroups))) ExtensionsHub.RaiseChanged(); // the manager and the list in settings follow the new groups
        // Bookmark auto-import was enabled or the browser changed — check at once, not in 10 minutes (as in the WPF version).
        if (names.Contains(nameof(UiSettings.BookmarkSync)) || names.Contains(nameof(UiSettings.BookmarkSyncFile))) _ = Primary?.SyncBookmarksAsync();
        if (preview || Any(names, "Edge", "Panel", "Popup", "Hover", "Trigger", "ShowHandle", "Glow", "AnimationMs", "Tile", "Icon",
                "Badge", "Open", "Active", "Loaded", "AccentColor"))
            _edge?.ApplySettings(preview);
        foreach (var w in All.ToList())
        {
            try { w.ApplyUiToWindow(names); }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    // ───────────────────────────── sync between devices ─────────────────────────────

    /// <summary>
    /// Deletes a profile with all data (asked earlier). The open one — first switches to the main one. While waiting, it was opened again (or is being
    /// opened) — not deleted, and this is said; false — not deleted.
    /// </summary>
    internal static async Task<bool> DeleteProfileAsync(ProfileInfo p)
    {
        if (p.IsDefault || App.IsSwitching) return false;
        if (p == Session.Profile && Session.Config.Profiles.FirstOrDefault(x => x.IsDefault) is { } main)
            await App.SwitchProfileAsync(main);
        await ProfileSealing.WaitAsync(p.Id); // long: profiles can be switched while the engine finishes
        var deleted = false;
        await App.RunAloneAsync(async () => // from here nobody can open it any more
        {
            if (p == Session.Profile || !Session.Config.Profiles.Contains(p)) return;
            await ProfileSealing.WaitAsync(p.Id); // it may have been opened and closed once more
            // Its engine — a background one, of tabs or of a just closed profile — releases the folder before deletion: a busy one would not be deleted.
            await BackgroundProfiles.StopAsync(p.Id);
            await OtherProfiles.CloseAsync(p);
            await SyncHub.PauseAsync();
            Session.Config.Profiles.Remove(p);
            if (Session.Config.LastPlainProfileId == p.Id) Session.Config.LastPlainProfileId = Session.Profile?.Id ?? ProfileStore.DefaultId;
            Session.SaveSoon();
            deleted = true;
            await Task.Run(() =>
            {
                VaultFiles.DiscardPending(p.Id); // an unwritten session must not bring back deleted files
                ProfileStore.DeleteAll(p);
            });
        });
        BackgroundProfiles.Refresh();
        if (!deleted && !App.IsExiting && Session.Config.Profiles.Contains(p))
            _ = (Focused ?? Primary)?.Dialogs.Info(L.T("profiles.not_deleted_title"), L.T("profiles.not_deleted_text", ("name", p.Name)));
        return deleted;
    }

    /// <summary>Settings not applied yet (the slider is being moved right now) — apply before others' arrive.</summary>
    internal static void FlushPendingSettings()
    {
        foreach (var w in All.ToList()) w.ApplyPendingSettings();
    }

    /// <summary>Settings arrived from another device (already in Session.Ui): redraw windows, panels and the open settings page.</summary>
    internal static void SettingsSynced(HashSet<string> names)
    {
        Session.SaveSoon();
        foreach (var w in All.Where(w => w._settingsPage != null).ToList())
        {
            w._applied = Session.Ui.Clone();
            w._settingsPage!.TakeSettings(Session.Ui);
        }
        Primary?.ApplyUi(names, false);
    }

    internal static void RefreshSettingsPages()
    {
        foreach (var w in All.ToList()) w._settingsPage?.RefreshPage();
    }

    /// <summary>The name or avatar of the open profile arrived from another device.</summary>
    internal static void ShowSynced(ProfileInfo p)
    {
        foreach (var w in All.ToList()) w.ShowProfileBadge(p);
    }

    /// <summary>A profile's color, name or avatar changed: redraw its tabs in others' windows and its own windows.</summary>
    internal static void RefreshTabOwners()
    {
        foreach (var w in All.ToList())
        {
            w._strip.RefreshOwners();
            w.ShowOwner();
        }
    }

    /// <summary>Site and bookmark icons arrived: reread and redraw.</summary>
    internal static void IconsSynced()
    {
        Icons.Reset();
        foreach (var w in All.ToList()) w.RenderBookmarks(force: true);
    }

    /// <summary>What to rebuild in this window after a settings change.</summary>
    private void ApplyUiToWindow(HashSet<string> names)
    {
        if (_closed) return;
        if (names.Contains(nameof(UiSettings.EcoMode))) UpdateAddressWave();
        if (names.Contains(nameof(UiSettings.ProfileHotkey))) ApplyProfileHotkey();
        if (names.Contains(nameof(UiSettings.StartUrl))) ReloadStartPage();
        if (names.Contains(nameof(UiSettings.StartMode))) ApplyStartMode();
        if (names.Contains(nameof(UiSettings.PasteImageSearch))) ApplyPasteImageSearch();
        if (Any(names, "SidebarTint", "FrameColor")) QueueTint();
        if (Any(names, "ShowSidebar", "ShowQuickButtons", "SidebarWidth", "SidebarScale", "SidebarAlign", "LoadedStyle", "Active", "Badge", "TileSize", "IconSize", "TileGap", "AccentColor", "PanelRadius"))
            ApplySidebar();
        if (Any(names, "TabText", "TabActiveColor", "FrameColor", "TabWidth", "TabHeight", "TabRadius", "TabReactions", "SpecialTabs", "BookmarkIconPx"))
        {
            Root.RowDefinitions[0].Height = new GridLength(_strip.RowHeight); // header height follows the tabs
            SizeTitleButtons();
            _strip.RefreshAll();
            SizeDeviceButton();
            UpdateDevices();
        }
        if (Any(names, "Bookmark"))
        {
            UpdateBookmarksBar();
            RenderBookmarks(force: true);
        }
        if (Any(names, "SearchButtons", "AddressBarIcon", "SearchEngine"))
        {
            RenderSearchButtons();
            RenderExtensionsBar();
            UpdateDownloadsButton();
        }
        if (Any(names, "Ext")) RenderExtensionsBar();
        if (Any(names, "Download")) UpdateDownloadsButton();
    }

    /// <summary>Width, alignment and icons of the sidebar.</summary>
    private void ApplySidebar()
    {
        var width = SidebarHasApps ? Math.Clamp(_ui.SidebarWidth, 44, 120) * Math.Clamp(_ui.SidebarScale, 0.5, 3) : 44;
        _corner.Width = width;
        _sidebar.Width = width;
        _sidebarScroll.Visibility = SidebarHasApps ? Visibility.Visible : Visibility.Collapsed;
        _sitesPanel.VerticalAlignment = _ui.SidebarAlign switch
        {
            SidebarAlign.Top => VerticalAlignment.Top,
            SidebarAlign.Center => VerticalAlignment.Center,
            _ => VerticalAlignment.Bottom,
        };
        PlaceSideButtons();
        RebuildSidebar();
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateCaption);
    }

    /// <summary>The "instantly to main profile" shortcut — again after a change in settings.</summary>
    private void ApplyProfileHotkey()
    {
        if (_profileKey != null) Root.KeyboardAccelerators.Remove(_profileKey);
        _profileKey = null;
        if (ParseHotkey(_ui.ProfileHotkey) is not { } hotkey) return;
        var a = new KeyboardAccelerator { Modifiers = hotkey.Modifiers, Key = hotkey.Key };
        a.Invoked += (s, e) =>
        {
            e.Handled = true;
            SwitchToMainProfile();
        };
        Root.KeyboardAccelerators.Add(a);
        _profileKey = a;
    }

    /// <summary>After a data export or import the new launch shows the result in a window.</summary>
    private async Task ShowTransferResultAsync()
    {
        try
        {
            var file = Program.TransferResultFile;
            if (!File.Exists(file)) return;
            var lines = File.ReadAllText(file).Split('\n', 2);
            File.Delete(file);
            // Launch "minimized to tray" — the result is a separate window on top of all, the browser is not pulled out (as in the WPF version).
            await Notice.Info(lines[0].Trim(), lines.Length > 1 ? lines[1].Trim() : "");
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── what settings can do with the browser ─────────────────────────────

    private sealed class SettingsHost(MainWindow w) : ISettingsHost
    {
        public Window Owner => w;
        public DialogHost Dialogs => w._dialogs;
        public Task<Microsoft.Web.WebView2.Core.CoreWebView2?> SiteDataViewAsync() => w.SiteDataViewAsync();
        public async Task SetNotifySiteAsync(string origin, bool allowed)
        {
            var context = w.WindowContext;
            if (await w.SiteDataViewAsync() is { } view) await NotifyPermission.ChangeAsync(context, view, origin, allowed);
        }
        public nint Hwnd => w._hwnd;
        public ProfileFiles? Files => w.WindowContext.Store.Files;
        public IReadOnlyList<Site> MainApps => Apps.All.Where(s => !s.IsExtra).ToList();
        public IReadOnlyList<Site> ExtraApps => Apps.All.Where(s => s.IsExtra).ToList();
        public Task AddApp(bool extra) => w.AddAppAsync(extra);
        public void RemoveApp(Site site) => Apps.Remove(site);
        public void MoveApp(Site site, int delta) => Apps.Move(site, delta);
        public void RenameApp(Site site, string name) => site.Rename(name);
        public void SetExtra(Site site, bool extra) => Apps.SetExtra(site, extra);
        public void AppPreloadChanged(Site site) { if (site.Preload) Apps.Edge?.Preload(site); }

        public void ResetPopups()
        {
            foreach (var s in Apps.All)
            {
                s.SetPlace(PopupSource.Sidebar, null);
                s.SetPlace(PopupSource.Edge, null);
                s.Window = null;
            }
            Session.SaveSoon();
        }

        public void ShowOnTablo(System.Text.Json.Nodes.JsonObject show)
        {
            // The only start page is already loaded — send it a message, otherwise the page about to open gets the request.
            if (w._ui.StartMode == StartTabMode.Single && TabloPage.IsPage(w.StartUrl))
            {
                TabloPage.Show(w._homeReady ? w._home?.CoreWebView2 : null, show);
                w.Activate(null);
                return;
            }
            TabloPage.Show(null, show);
            w.OpenTab(UiSettings.DefaultStartUrl, w.WindowContext, activate: true);
        }

        public void ReloadAllApps()
        {
            foreach (var s in Apps.All.Where(s => s.IsAlive)) s.View?.Reload();
        }

        public void OpenDataFolder()
        {
            try { System.Diagnostics.Process.Start("explorer.exe", Store.Dir); }
            catch (Exception ex) { Journal.Log(ex); }
        }

        public void ExportData() => _ = ExportAsync();
        public void ImportData() => _ = ImportAsync();

        private async Task ExportAsync()
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = $"MyBrowser_{DateTime.Now:yyyy-MM-dd}" };
                WinRT.Interop.InitializeWithWindow.Initialize(picker, w._hwnd);
                picker.FileTypeChoices.Add(L.T("transfer.archive_file_type"), new List<string> { ".zip" });
                var file = await picker.PickSaveFileAsync();
                if (file == null) return;
                if (await w._dialogs.Choose(L.T("transfer.export_question"),
                        L.T("transfer.export_question_text"), L.T("common.save")) != 0) return;
                Restart("--export", file.Path);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        private async Task ImportAsync()
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, w._hwnd);
                picker.FileTypeFilter.Add(".zip");
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                if (await w._dialogs.Choose(L.T("transfer.import_question"),
                        L.T("transfer.import_question_text"), L.T("transfer.load_button")) != 0) return;
                Restart("--import", file.Path);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        /// <summary>Export and import are done by a separate launch of the program once this copy and its engine have closed.</summary>
        private static void Restart(string command, string path)
        {
            if (Environment.ProcessPath is not { } exe) return;
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = false, ArgumentList = { command, path },
            });
            App.ExitApp();
        }

        public DateTime? DndUntil => w.DndUntil;
        public void SetDnd(DateTime? untilUtc) => w.SetDnd(untilUtc);
        public void ClearNotifications() => w._notifier.ClearHistory();
        public void TestNotification() => w._notifier.Test();
        public void PlayNotificationSound(double volume) => w._notifier.PlaySound(volume);

        public IReadOnlyList<BookmarkTransfer.Source> BookmarkSources()
        {
            try { return BookmarkTransfer.FindSources(); }
            catch (Exception ex) { Journal.Log(ex); return []; }
        }

        public void ImportBookmarks(BookmarkTransfer.Source source) => w.ImportBookmarks(source);
        public void ImportBookmarksHtml() => w.ImportBookmarksHtml();
        public void ExportBookmarks() => w.ExportBookmarks();

        public IReadOnlyList<ProfileInfo> Profiles => Session.Config.Profiles;
        public ProfileInfo? CurrentProfile => Session.Profile;
        public UiSettings CurrentUi => Session.Ui;

        public async void AddProfile()
        {
            try
            {
                var r = await w._dialogs.Bookmark(L.T("profiles.new_title"), L.T("profiles.new_name", ("number", (Session.Config.Profiles.Count + 1))), null, isFolder: true, canDelete: false);
                if (!r.Saved || r.Title.Length == 0) return;
                var p = new ProfileInfo { Name = r.Title, CreatedUtc = DateTime.UtcNow };
                Directory.CreateDirectory(ProfileStore.ProfileDir(p.Id));
                TabloPage.Start(p);
                Session.Config.Profiles.Add(p);
                Changed();
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        public void SetProfileBackgroundNotify(ProfileInfo p, bool on)
        {
            p.NotifyInBackground = on && !p.HasPassword;
            Changed();
            BackgroundProfiles.Refresh();
        }

        public void RenameProfile(ProfileInfo p, string name)
        {
            MainName.Rename(p, name);
            if (p == Session.Profile) w.ShowProfileBadge(p);
            Changed();
        }

        public async void ChangeProfileAvatar(ProfileInfo p)
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, w._hwnd);
                foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif", ".webp", ".ico" }) picker.FileTypeFilter.Add(ext);
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                await ImageFiles.SaveSquareAsync(file.Path, ProfileStore.AvatarPath(p.Id), 128);
                if (p == Session.Profile) w.ShowProfileBadge(p);
                Changed();
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                await w._dialogs.Info(L.T("profiles.avatar_failed_title"), L.T("profiles.avatar_failed_text", ("error", ex.Message)));
            }
        }

        public void RemoveProfileAvatar(ProfileInfo p)
        {
            try { File.Delete(ProfileStore.AvatarPath(p.Id)); }
            catch (Exception ex) { Journal.Log(ex); }
            if (p == Session.Profile) w.ShowProfileBadge(p);
            Changed();
        }

        public void SetProfileColor(ProfileInfo p, string? color)
        {
            if (p.Color == color) return;
            p.Color = color;
            // A profile with a picture does not show color on its icon — do not reread it on every palette movement.
            if (p == Session.Profile && !File.Exists(ProfileStore.AvatarPath(p.Id))) ShowSynced(p);
            RefreshTabOwners();
            Session.SaveSoon();
        }

        private ProfilePasswords? _passwords;
        private ProfilePasswords Passwords => _passwords ??= new ProfilePasswords(w._dialogs, () => w._settingsPage?.RefreshPage());
        public void SetProfilePassword(ProfileInfo p) => Passwords.Set(p);
        public void RemoveProfilePassword(ProfileInfo p) => Passwords.Remove(p);
        public bool IsProfileBusy(ProfileInfo p) => ProfileSealing.IsBusy(p);

        public async void DeleteProfile(ProfileInfo p)
        {
            try
            {
                if (p.IsDefault || App.IsSwitching) return;
                if (p.HasPassword)
                {
                    var key = await App.AskKeyAsync(p, L.T("profiles.delete_title", ("name", p.Name)), L.T("profiles.delete_password_hint"));
                    if (key == null) return;
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
                }
                if (await w._dialogs.Choose(L.T("profiles.delete_question", ("name", p.Name)),
                        L.T("profiles.delete_text"), L.T("common.delete")) != 0) return;
                if (!await DeleteProfileAsync(p)) return;
                Changed();
                if (w._settingsTab == null) w.OpenSettings("profiles");
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        public async void SwitchProfile(ProfileInfo p)
        {
            try
            {
                await App.SwitchProfileAsync(p);
                w.OpenSettings("profiles");
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        private void Changed()
        {
            RefreshTabOwners();
            Session.SaveSoon();
            w._settingsPage?.RefreshPage();
        }
    }
}
