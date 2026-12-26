using System.Reflection;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MyBrowser.Next;

// Этап 12 плана: настройки — страница внутри окна браузера (вкладка «Настройки»), изменения применяются сразу.
public sealed partial class MainWindow
{
    private SettingsPage? _settingsPage;
    private BrowserTab? _settingsTab;
    /// <summary>Настройки, как их последний раз видела страница: по разнице с ними видно, что именно изменили.</summary>
    private UiSettings? _applied;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _applyTimer;
    private UiSettings? _pendingUi;
    private bool _pendingPreview;
    private KeyboardAccelerator? _profileKey;

    // ───────────────────────────── вкладка «Настройки» ─────────────────────────────

    private EdgeController? _edgeWatched;

    /// <summary>Настройки показывают, куда перетащили панель у края. При запуске они бывают открыты раньше, чем построена панель.</summary>
    private void WatchEdgePlacement()
    {
        if (_edge == null || _settingsPage == null || _edgeWatched == _edge) return;
        _edgeWatched = _edge;
        _edge.PlacementChanged += (side, offset) => { if (!_closed) _settingsPage?.EdgePlacementChanged(side, offset); };
    }

    /// <summary>Открывает настройки во вкладке (одна на окно); <paramref name="section"/> — сразу нужный раздел.</summary>
    public void OpenSettings(string? section = null, bool activate = true)
    {
        if (Session.Profile == null) return;
        if (IsIncognito) // настройки — программы и профиля: их место в обычном окне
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
            var tab = new BrowserTab(WindowContext) { IsSettings = true, Url = UrlUtil.SettingsUrl, Title = "Настройки", Page = page };
            _settingsTab = tab;
            _pages.Children.Add(page);
            var index = _active != null ? _strip.Tabs.ToList().IndexOf(_active) + 1 : _strip.Tabs.Count;
            _strip.Add(tab, index);
            reopened = true;
        }
        if (reopened || section != null || _applied == null) _applied = Session.Ui.Clone();
        page.Load(Session.Ui, keepScroll: !reopened);
        if (section != null) page.ShowPageNamed(section);
        if (!activate) return; // возвращается после перезапуска: открытой станет вкладка, что была открыта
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

    // ───────────────────────────── изменения настроек ─────────────────────────────

    private void OnSettingsChanged(UiSettings changed, bool previewEdge)
    {
        _pendingUi = changed;
        _pendingPreview |= previewEdge;
        // Бегунок отдаёт десятки изменений в секунду: применяем не чаще, чем раз в 80 мс, последнее значение.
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
    /// Переносит в общий объект настроек только то, что изменилось на странице: остальное (размеры окон расширений,
    /// загрузок, отключённые сайты, время импорта закладок) программа меняет сама, и страница о них не знает.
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

    /// <summary>Что перестроить после изменения этих настроек (по названиям свойств UiSettings).</summary>
    private void ApplyUi(HashSet<string> names, bool preview)
    {
        // Общее для программы — один раз; вид окна — в каждом открытом окне браузера.
        if (names.Contains(nameof(UiSettings.HideTrayIcon))) Primary?._tray?.SetVisible(!_ui.HideTrayIcon);
        if (names.Contains(nameof(UiSettings.HardwareAcceleration))) Engine.HardwareAcceleration = _ui.HardwareAcceleration; // со следующего запуска
        if (Any(names, "SearchEngine", "SearchButtons")) TabloPage.SearchChanged();
        if (names.Contains(nameof(UiSettings.ExtGroups))) ExtensionsHub.RaiseChanged(); // менеджер и список в настройках — по новым группам
        // Автоимпорт закладок включили или сменили браузер — проверить сразу, а не через 10 минут (как в WPF-версии).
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

    // ───────────────────────────── синхронизация между устройствами ─────────────────────────────

    /// <summary>
    /// Удаляет профиль со всеми данными (спросили раньше). Открытый — сначала переключает на основной. Пока ждали, его открыли снова (или как раз
    /// открывают) — не удаляется, об этом говорится; false — не удалён.
    /// </summary>
    internal static async Task<bool> DeleteProfileAsync(ProfileInfo p)
    {
        if (p.IsDefault || App.IsSwitching) return false;
        if (p == Session.Profile && Session.Config.Profiles.FirstOrDefault(x => x.IsDefault) is { } main)
            await App.SwitchProfileAsync(main);
        await ProfileSealing.WaitAsync(p.Id); // долго: пока движок завершается, профили можно переключать
        var deleted = false;
        await App.RunAloneAsync(async () => // отсюда его уже никто не откроет
        {
            if (p == Session.Profile || !Session.Config.Profiles.Contains(p)) return;
            await ProfileSealing.WaitAsync(p.Id); // успели открыть и закрыть ещё раз
            await BackgroundProfiles.StopAsync(p.Id, waitEngine: true); // его фоновый движок отпускает папку до удаления
            // Был открыт — его движок ещё дописывает cookie: занятая папка не удалилась бы.
            await EngineHosts.ExitedAsync(ProfileStore.PlainWebDir(p), 30);
            await SyncHub.PauseAsync();
            Session.Config.Profiles.Remove(p);
            if (Session.Config.LastPlainProfileId == p.Id) Session.Config.LastPlainProfileId = Session.Profile?.Id ?? ProfileStore.DefaultId;
            Session.SaveSoon();
            deleted = true;
            await Task.Run(() =>
            {
                VaultFiles.DiscardPending(p.Id); // незаписанный сеанс не должен вернуть удалённые файлы
                ProfileStore.DeleteAll(p);
            });
        });
        BackgroundProfiles.Refresh();
        if (!deleted && !App.IsExiting && Session.Config.Profiles.Contains(p))
            _ = (Focused ?? Primary)?.Dialogs.Info("Профиль не удалён", "Пока он закрывался, профиль «" + p.Name + "» или другой стали открывать. Дождитесь, пока он откроется, и повторите.");
        return deleted;
    }

    /// <summary>Настройки, которые ещё не применились (бегунок двигают прямо сейчас), — применить до прихода чужих.</summary>
    internal static void FlushPendingSettings()
    {
        foreach (var w in All.ToList()) w.ApplyPendingSettings();
    }

    /// <summary>С другого устройства пришли настройки (уже в Session.Ui): перерисовать окна, панели и открытую страницу настроек.</summary>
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

    /// <summary>Имя или аватарка открытого профиля пришли с другого устройства.</summary>
    internal static void ShowSynced(ProfileInfo p)
    {
        foreach (var w in All.ToList()) w.ShowProfileBadge(p);
    }

    /// <summary>Сменились цвет, имя или аватарка какого-то профиля: перерисовать его вкладки в чужих окнах.</summary>
    internal static void RefreshTabOwners()
    {
        foreach (var w in All.ToList()) w._strip.RefreshOwners();
    }

    /// <summary>Пришли значки сайтов и закладок: перечитать и перерисовать.</summary>
    internal static void IconsSynced()
    {
        Icons.Reset();
        foreach (var w in All.ToList()) w.RenderBookmarks(force: true);
    }

    /// <summary>Что перестроить в этом окне после изменения настроек.</summary>
    private void ApplyUiToWindow(HashSet<string> names)
    {
        if (_closed) return;
        if (names.Contains(nameof(UiSettings.ProfileHotkey))) ApplyProfileHotkey();
        if (names.Contains(nameof(UiSettings.StartUrl))) ReloadStartPage();
        if (names.Contains(nameof(UiSettings.StartMode))) ApplyStartMode();
        if (names.Contains(nameof(UiSettings.PasteImageSearch))) ApplyPasteImageSearch();
        if (Any(names, "SidebarTint", "FrameColor")) QueueTint();
        if (Any(names, "ShowSidebar", "ShowQuickButtons", "SidebarWidth", "SidebarScale", "SidebarAlign", "LoadedStyle", "Active", "Badge", "TileSize", "IconSize", "TileGap", "AccentColor", "PanelRadius"))
            ApplySidebar();
        if (Any(names, "TabText", "TabActiveColor", "FrameColor", "TabWidth", "TabHeight", "TabRadius", "TabReactions", "SpecialTabs", "BookmarkIconPx"))
        {
            Root.RowDefinitions[0].Height = new GridLength(_strip.RowHeight); // высота шапки — по вкладкам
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

    /// <summary>Ширина, выравнивание и значки боковой панели.</summary>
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

    /// <summary>Сочетание «мгновенно на основной профиль» — заново после смены в настройках.</summary>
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

    /// <summary>После экспорта или импорта данных новый запуск показывает итог окном.</summary>
    private async Task ShowTransferResultAsync()
    {
        try
        {
            var file = Program.TransferResultFile;
            if (!File.Exists(file)) return;
            var lines = File.ReadAllText(file).Split('\n', 2);
            File.Delete(file);
            // Запуск «свёрнутым в трей» — итог отдельным окном поверх всех, браузер не вытаскивается (как в WPF-версии).
            await Notice.Info(lines[0].Trim(), lines.Length > 1 ? lines[1].Trim() : "");
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── то, что настройки умеют делать с браузером ─────────────────────────────

    private sealed class SettingsHost(MainWindow w) : ISettingsHost
    {
        public Window Owner => w;
        public DialogHost Dialogs => w._dialogs;
        public Task<Microsoft.Web.WebView2.Core.CoreWebView2?> SiteDataViewAsync() => w.SiteDataViewAsync();
        public nint Hwnd => w._hwnd;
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
            // Единственная стартовая уже загружена — сообщение ей, иначе просьбу получит страница, которая сейчас откроется.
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
                picker.FileTypeChoices.Add("Архив данных MyBrowser", new List<string> { ".zip" });
                var file = await picker.PickSaveFileAsync();
                if (file == null) return;
                if (await w._dialogs.Choose("Сохранить все данные в архив?",
                        "Программа закроется, сохранит приложения, закладки, историю, входы в аккаунты и настройки в архив и откроется снова. " +
                        "Архив содержит входы в аккаунты — берегите его как пароль.", "Сохранить") != 0) return;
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
                if (await w._dialogs.Choose("Загрузить данные из архива?",
                        "Все текущие данные будут заменены данными из архива (прежние сохранятся в соседней папке «before-import»). " +
                        "Программа закроется и откроется снова.", "Загрузить") != 0) return;
                Restart("--import", file.Path);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        /// <summary>Экспорт и импорт делает отдельный запуск программы, когда эта копия и её движок закрылись.</summary>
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
                var r = await w._dialogs.Bookmark("Новый профиль", "Профиль " + (Session.Config.Profiles.Count + 1), null, isFolder: true, canDelete: false);
                if (!r.Saved || r.Title.Length == 0) return;
                var p = new ProfileInfo { Name = r.Title, CreatedUtc = DateTime.UtcNow };
                Directory.CreateDirectory(ProfileStore.ProfileDir(p.Id));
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
            p.Name = name;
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
                await w._dialogs.Info("Аватарка не изменена", "Не удалось прочитать картинку: " + ex.Message);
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
            // У профиля с картинкой цвет на значке не виден — не перечитывать её на каждое движение в палитре.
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
                    var key = await App.AskKeyAsync(p, "Удалить профиль «" + p.Name + "»", "Чтобы удалить профиль с паролем, введите его пароль.");
                    if (key == null) return;
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
                }
                if (await w._dialogs.Choose("Удалить профиль «" + p.Name + "»?",
                        "Удалятся все его приложения, входы в аккаунты, закладки и история. Это нельзя отменить.", "Удалить") != 0) return;
                if (!await DeleteProfileAsync(p)) return;
                Changed();
                if (w._settingsTab == null) w.OpenSettings("Профили");
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        public async void SwitchProfile(ProfileInfo p)
        {
            try
            {
                await App.SwitchProfileAsync(p);
                w.OpenSettings("Профили");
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
