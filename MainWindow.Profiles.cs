using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser;

/// <summary>
/// Профили (см. словарь в Models.cs): кнопка профиля и её меню, переключение, пароль и шифрование, история просмотров.
///
/// Переключение: данные открытого профиля сохраняются, все его страницы закрываются, его браузерный движок
/// завершается (у профиля с паролем рабочая папка движка запечатывается в фоне), затем открывается новый профиль
/// со своим движком, приложениями, закладками, историей и уведомлениями. Окна, панели и настройки интерфейса остаются.
/// </summary>
public partial class MainWindow
{
    /// <summary>Все профили (то же, что в config.json).</summary>
    private static List<ProfileInfo> _profiles = new();
    private static string? _lastPlainId;
    /// <summary>Открытый профиль и его файлы. Пока профиль закрывается — _files == null (сохранять нечего).</summary>
    private static ProfileInfo? _profile;
    private static ProfileFiles? _files;
    /// <summary>Рабочая папка браузерного движка открытого профиля с паролем.</summary>
    private static string? _workFolder;
    private static int _browserPid;
    private static bool _switching;
    /// <summary>Запечатывание профилей, из которых ушли (id → задача).</summary>
    private static readonly Dictionary<string, Task> _sealing = new();
    private static readonly Dictionary<string, ImageSource?> _avatars = new();
    private static readonly BrowsingHistory _history = new();

    private static ProfileInfo DefaultProfile => _profiles.First(p => p.IsDefault);

    private static Hotkey? ProfileHotkey => Hotkey.Parse(_ui.ProfileHotkey);

    // ───────────────────────────── сохранение ─────────────────────────────
    //
    // Снимок данных делается сразу в потоке интерфейса, а на диск пишется в фоне по очереди (SaveQueue): интерфейс
    // не ждёт диска. RequestSave — то же, но с задержкой в полсекунды, чтобы частые мелкие изменения (ползунки,
    // перетаскивание) сохранялись одним разом. Перед сменой профиля, перезапуском и выходом всё дописывается (FlushSaves).

    /// <summary>Сохранить общие настройки и данные профиля (снимок — сейчас, запись — в фоне).</summary>
    private void SaveConfig()
    {
        CancelRequestedSave();
        SaveGlobal();
        SaveProfile();
    }

    private static System.Windows.Threading.DispatcherTimer? _saveTimer;
    private static DateTime _saveRequestedAt;

    /// <summary>
    /// Сохранить чуть позже (~0,5 с после последнего изменения, но не позже чем через 2 с после первого) — для частых
    /// изменений, которым не нужна немедленная запись.
    /// </summary>
    public static void RequestSave()
    {
        var dispatcher = Application.Current?.Dispatcher;
        if (dispatcher == null) return;
        if (!dispatcher.CheckAccess()) { dispatcher.BeginInvoke(RequestSave); return; }
        if (_saveTimer == null)
        {
            _saveTimer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background, dispatcher)
            {
                Interval = TimeSpan.FromMilliseconds(500),
            };
            _saveTimer.Tick += (_, _) => RunRequestedSave();
            // Программа закрывается, а сохранение ещё ждёт таймера — записать сразу.
            dispatcher.ShutdownStarted += (_, _) => FlushSaves();
        }
        if (!_saveTimer.IsEnabled) _saveRequestedAt = DateTime.UtcNow;
        if (DateTime.UtcNow - _saveRequestedAt > TimeSpan.FromSeconds(2)) { RunRequestedSave(); return; }
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    private static void RunRequestedSave()
    {
        CancelRequestedSave();
        SaveGlobal();
        SaveProfile();
    }

    private static void CancelRequestedSave() => _saveTimer?.Stop();

    /// <summary>
    /// Дописать всё сейчас: отложенное сохранение и очередь фоновой записи. Перед сменой профиля, перезапуском
    /// и выходом из программы.
    /// </summary>
    public static void FlushSaves()
    {
        if (_saveTimer?.IsEnabled == true) RunRequestedSave();
        SaveQueue.Flush();
    }

    /// <summary>Снимок общих настроек (config.json): интерфейс, окно, «не беспокоить», список профилей.</summary>
    private static AppConfig GlobalSnapshot()
    {
        var ui = _ui.Clone();
        // Синхронизация закладок у каждого профиля своя — в общий файл она не попадает.
        ui.BookmarkSync = BookmarkSyncInterval.Off;
        ui.BookmarkSyncFile = null;
        ui.BookmarkLastImportUtc = null;
        return new AppConfig
        {
            Profiles = _profiles,
            LastPlainProfileId = _lastPlainId,
            DndUntilUtc = _dndUntilUtc,
            Ui = ui,
            MainWindow = _mainPlace,
        };
    }

    /// <summary>Общие настройки (config.json) — в фоне.</summary>
    private static void SaveGlobal() => Store.SaveLater(GlobalSnapshot());

    /// <summary>
    /// Общие настройки — сразу и с проверкой: ошибка — исключение. Для пароля профиля: ключи должны лечь на диск
    /// раньше, чем удаляются открытые данные.
    /// </summary>
    private static void SaveGlobalChecked() => Store.SaveChecked(GlobalSnapshot());

    /// <summary>
    /// Данные открытого профиля (снимок — сейчас, запись — в фоне); <paramref name="withTabs"/> — запомнить открытые
    /// вкладки (при уходе из профиля).
    /// </summary>
    private static void SaveProfile(bool withTabs = false)
    {
        if (_files == null) return;
        var notifications = _notifier?.History.ToList() ?? new();
        foreach (var r in notifications) r.ShrinkAvatar(); // большие аватарки — один раз до 64 px, чтобы файл не разрастался
        var data = new ProfileData
        {
            Sites = AllSites.Select(s => new SiteConfig
            {
                Id = s.Id, Url = s.StartUrl, Name = s.Name, IconUrl = s.IconOverride,
                Preload = s.Preload, KeepAlive = s.KeepAlive, Extra = s.IsExtra,
                Popup = s.Popup, SidebarPopup = s.SidebarPopup, Window = s.Window,
            }).ToList(),
            Notifications = notifications,
            BookmarkSync = _ui.BookmarkSync,
            BookmarkSyncFile = _ui.BookmarkSyncFile,
            BookmarkLastImportUtc = _ui.BookmarkLastImportUtc,
            Extensions = _extStates,
            PinnedExtensions = _pinnedExt,
        };
        if (withTabs)
        {
            foreach (var w in AllWindows)
                foreach (var t in w._tabs.Where(t => !t.IsNewTab && (t.Url.StartsWith("http") || t.IsSettings)))
                {
                    if (w == _primaryWindow && w._active == t) data.ActiveTab = data.Tabs.Count;
                    data.Tabs.Add(new TabState { Url = t.Url, Title = t.Title });
                }
        }
        ProfileStore.SaveDataLater(_files, data);
    }

    // ───────────────────────────── открытие и закрытие профиля ─────────────────────────────

    /// <summary>Запускает браузерный движок профиля и загружает его приложения, закладки, историю, уведомления и вкладки.</summary>
    private async Task<bool> OpenProfileAsync(ProfileInfo profile, ProfileFiles files, string webDir)
    {
        try
        {
            // Настройки расширений, перенесённые из другого браузера, — пока движок этого профиля не запущен.
            ExtensionImport.ApplyPendingData(profile.Id, System.IO.Path.Combine(webDir, "EBWebView", "WV2Profile_" + MainProfile));
            var options = new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = BrowserArgs, AreBrowserExtensionsEnabled = true };
            _env = await CoreWebView2Environment.CreateAsync(null, webDir, options);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return false;
        }

        _profile = profile;
        ExtensionsHub.ProfileId = profile.Id;
        _files = files;
        // Ошибки, пока открыт профиль с паролем, пишутся в его зашифрованные файлы, а не в общий журнал
        // (дописывание под замком, размер журнала ограничен, запись на диск не откладывается бесконечно).
        Journal.Sink = files is VaultFiles vaultLog
            ? text => { try { vaultLog.AppendLog("errors.log", text); } catch { /* журнал не критичен */ } }
            : null;

        var data = ProfileStore.LoadData(files);
        _extStates = data.Extensions ?? new();
        _pinnedExt = data.PinnedExtensions ?? new();
        ExtensionsHub.Pinned = _pinnedExt;
        _ui.BookmarkSync = data.BookmarkSync;
        _ui.BookmarkSyncFile = data.BookmarkSyncFile;
        _ui.BookmarkLastImportUtc = data.BookmarkLastImportUtc;

        foreach (var sc in data.Sites) AddSiteInternal(sc);
        _notifier?.LoadHistory(data.Notifications);
        if (_notifier != null) foreach (var r in _notifier.History) r.AppIcon = FindSite(r.SiteId)?.Icon;
        ResetBookmarkIconCaches();
        _bookmarks.Reload(files);
        _history.Reload(files);
        Downloads.Reload(files);
        UpdateTrayBadge();

        foreach (var w in AllWindows)
        {
            w.UpdateHistoryEmpty();
            w.UpdateProfileButton();
            w.CloseHistory();
            w.CloseBell();
        }

        // Страницы: стартовая, затем вкладки, которые были открыты, когда из профиля уходили.
        _frameLocked = false;
        _startLoadedAt = null;
        _framePixels = null;
        _frameImage = null;
        if (_ui.StartMode == StartTabMode.Single) ShowHome();
        else await OpenStartTabAsync();
        BrowserTab? active = null;
        for (var i = 0; i < data.Tabs.Count; i++)
        {
            if (UrlUtil.IsSettings(data.Tabs[i].Url))
            {
                var st = _tabs.FirstOrDefault(t => t.IsSettings) ?? CreateSettingsTab();
                if (i == data.ActiveTab) active = st;
                continue;
            }
            var tab = CreateTab();
            tab.Title = data.Tabs[i].Title;
            tab.Url = data.Tabs[i].Url;
            _ = InitAsync(tab, data.Tabs[i].Url);
            if (i == data.ActiveTab) active = tab;
        }
        if (active != null) Activate(active, focusView: false);
        UpdateTabStrip();
        LoadFrameCache();
        _ = Dispatcher.BeginInvoke(async () => await SyncBookmarksAsync(), System.Windows.Threading.DispatcherPriority.ApplicationIdle);
        _ = StartExtensionsAsync(); // не задерживает открытие профиля: расширения догружаются следом
        return true;
    }

    /// <summary>
    /// Закрывает открытый профиль: сохраняет данные (с вкладками), закрывает страницы и дополнительные окна,
    /// ждёт, пока браузерный движок завершится и отпустит файлы.
    /// </summary>
    private async Task CloseProfileAsync()
    {
        CancelRequestedSave(); // данные профиля сохраняются здесь же, общие — после открытия следующего (SaveGlobal)
        SaveProfile(withTabs: true);
        _history.Flush();
        Downloads.Flush();
        var files = _files;
        _files = null;

        _edge?.CloseAll();
        foreach (var w in AllWindows.Where(w => w != this).ToList()) w.Close();
        foreach (var t in _tabs.ToList()) Detach(t);
        _tabs.Clear();
        _tabHistory.Clear();
        if (_home != null) { Detach(_home); _home = null; }
        _homeReady = false;
        _active = null;

        foreach (var site in AllSites.ToList())
        {
            site.PropertyChanged -= OnSitePropertyChanged;
            if (site.IsAlive) Detach(site);
            else _edge?.Release(site);
        }
        _sites.Clear();
        _extra.Items.Clear();
        _notifier?.CloseAll();
        _notifier?.LoadHistory([]);
        UpdateHistoryEmpty();
        _badgeSeen.Clear();
        _lastSiteNotice.Clear();
        // Расширения — до закладок: их отложенные правки закладок дописываются в этот профиль, а не в пустоту.
        StopExtensions();
        // Иконки закладок пишутся в фоне — дождаться, пока лягут в файлы этого профиля.
        await AwaitBookmarkIconWrites();
        ResetBookmarkIconCaches();
        _bookmarks.Reload(null);
        _history.Reload(null);
        Downloads.Reload(null);
        UpdateTrayBadge();

        _extStates = new();
        _pinnedExt = new();
        ExtensionsHub.Pinned = _pinnedExt;
        _env = null;
        var pid = _browserPid;
        _browserPid = 0;
        await WaitForProcessExitAsync(pid, TimeSpan.FromSeconds(30));
        Journal.Sink = null;
        // Шифрование и запись — в фоне. Не записалось — данные не теряются: VaultFiles держит их и повторяет запись.
        if (files is VaultFiles vault) await Task.Run(vault.Close);
        else files?.Flush();
        // Всё, что стоит в очереди записи, — на диск, прежде чем файлы профиля прочитает кто-то другой.
        await Task.Run(() => SaveQueue.Flush());
    }

    private static async Task WaitForProcessExitAsync(int pid, TimeSpan timeout)
    {
        if (pid == 0) { await Task.Delay(500); return; }
        try
        {
            using var p = Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(timeout);
            await p.WaitForExitAsync(cts.Token);
        }
        catch (ArgumentException) { /* уже завершился */ }
        catch (OperationCanceledException) { App.Log(new TimeoutException("Браузерный движок профиля не завершился вовремя.")); }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>
    /// Рабочие папки, которые не удалось запечатать (id профиля → папка). Папка при этом не удаляется — в ней свежие
    /// данные; перед новым открытием профиля запечатывание повторяется (иначе открылась бы старая копия).
    /// </summary>
    private static readonly Dictionary<string, string> _sealFailed = new();

    /// <summary>Запечатывает рабочую папку профиля с паролем в фоне (без пароля — открытым ключом).</summary>
    private static void StartSealing(ProfileInfo p, string work)
    {
        var task = Task.Run(() =>
        {
            try { SealWork(p, work); }
            catch
            {
                lock (_sealFailed) _sealFailed[p.Id] = work;
                throw;
            }
        });
        _sealing[p.Id] = task;
        task.ContinueWith(t => { if (t.Exception != null) App.Log(t.Exception); }, TaskScheduler.Default);
    }

    private static void SealWork(ProfileInfo p, string work)
    {
        using var lk = ProfileRecovery.Lock(work);
        if (Directory.Exists(work))
            ProfileVault.SealFolder(work, ProfileStore.WebVaultPath(p.Id), Convert.FromBase64String(p.Crypto!.PublicKey), p.CreatedUtc);
    }

    /// <summary>Ждёт запечатывания профиля; false — не запечаталось (рабочая папка осталась).</summary>
    private static async Task<bool> WaitSealedAsync(string id)
    {
        var ok = true;
        if (_sealing.TryGetValue(id, out var task))
        {
            try { await task; } catch { ok = false; /* ошибка уже в журнале */ }
            _sealing.Remove(id);
        }
        lock (_sealFailed) if (ok && _sealFailed.ContainsKey(id)) ok = false;
        return ok;
    }

    /// <summary>
    /// Ждёт запечатывания; если прошлое не удалось — пробует ещё раз. false — данные профиля остались в рабочей папке
    /// (их запечатает следующий запуск), открывать или переделывать профиль сейчас нельзя.
    /// </summary>
    private static async Task<bool> EnsureSealedAsync(ProfileInfo p)
    {
        if (await WaitSealedAsync(p.Id)) return true;
        string? work;
        lock (_sealFailed) _sealFailed.TryGetValue(p.Id, out work);
        if (work == null) return false;
        // Файл обычно держит ещё не закрывшийся процесс движка — несколько попыток с паузой.
        for (var attempt = 1; attempt <= 3; attempt++)
        {
            try
            {
                await Task.Run(() => SealWork(p, work));
                lock (_sealFailed) _sealFailed.Remove(p.Id);
                return true;
            }
            catch (Exception ex)
            {
                if (attempt == 3) { App.Log(ex); return false; }
                await Task.Delay(2000 * attempt);
            }
        }
        return false;
    }

    /// <summary>Переключение на профиль (с паролем — после ввода пароля).</summary>
    private async Task SwitchProfileAsync(ProfileInfo target, byte[]? knownKey = null)
    {
        if (!_isPrimary) { if (_primaryWindow != null) await _primaryWindow.SwitchProfileAsync(target, knownKey); return; }
        if (_switching || _env == null && _profile != null || target == _profile && knownKey == null) return;

        byte[]? key = knownKey;
        if (target.HasPassword && key == null)
        {
            var owner = AllWindows.FirstOrDefault(w => w.IsActive) ?? this;
            if (PasswordDialog.Ask(owner, "Профиль «" + target.Name + "»", "Введите пароль профиля.",
                    pw => (key = ProfileVault.Unlock(target.Crypto!, pw)) == null ? "Неверный пароль." : null) == null || key == null)
                return;
        }

        _switching = true;
        var wasShown = AllWindows.Any(w => w.IsVisible && w.WindowState != WindowState.Minimized);
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var old = _profile;
            if (old != null)
            {
                await CloseProfileAsync();
                if (old.HasPassword && _workFolder != null) StartSealing(old, _workFolder);
                _workFolder = null;
            }
            await BackgroundStopAsync(target.Id);

            if (!await OpenAnyAsync(target, key))
            {
                bool sealFailed;
                lock (_sealFailed) sealFailed = _sealFailed.ContainsKey(target.Id);
                Dialogs.Info(this, "Профиль не открылся", sealFailed
                    ? "Данные прошлого сеанса профиля «" + target.Name + "» ещё заняты браузерным движком и не зашифровались. " +
                      "Они не потеряны: перезапустите программу — она зашифрует их сама, и профиль откроется. Пока открываю основной."
                    : "Не удалось открыть профиль «" + target.Name + "». Открываю основной.\n\nПодробности — в errors.log.");
                if (target.IsDefault || !await OpenAnyAsync(DefaultProfile, null)) { ExitApp(); return; }
            }
            SaveGlobal();
            BackgroundRefresh();
            ProfilesChanged(); // открытые настройки — со значениями нового профиля
            if (wasShown && !AllWindows.Any(w => w.IsVisible)) ShowFromTray(null);
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            Mouse.OverrideCursor = null;
            _switching = false;
        }
    }

    /// <summary>Открывает профиль: без пароля — из его папок, с паролем — распаковав запечатанное закрытым ключом.</summary>
    private async Task<bool> OpenAnyAsync(ProfileInfo p, byte[]? key)
    {
        if (!p.HasPassword)
        {
            var dir = ProfileStore.ProfileDir(p.Id);
            Directory.CreateDirectory(dir);
            if (!await OpenProfileAsync(p, new FolderFiles(dir), ProfileStore.PlainWebDir(p))) return false;
            _lastPlainId = p.Id;
            return true;
        }
        if (key == null) return false;

        // Прошлый сеанс не запечатался — сначала он, иначе откроется старая копия, а свежие данные позже лягут поверх новых.
        if (!await EnsureSealedAsync(p)) return false;
        var work = System.IO.Path.Combine(ProfileStore.WebRoot, ProfileStore.WorkPrefix + Convert.ToHexString(RandomNumberGenerator.GetBytes(8)).ToLowerInvariant());
        VaultFiles? files = null;
        var recovered = false;
        try
        {
            await Task.Run(() =>
            {
                var main = ProfileStore.WebVaultPath(p.Id);
                var recovery = ProfileStore.RecoveryVaultPath(p.Id);
                var source = File.Exists(recovery) ? recovery : main;
                if (File.Exists(source)) ProfileVault.UnsealFolder(source, work, key);
                else ProfileVault.PrepareWorkFolder(work);
                File.WriteAllText(System.IO.Path.Combine(work, ProfileVault.OwnerFile), JsonSerializer.Serialize(new { Id = p.Id }));
                if (source == recovery)
                {
                    // Свежая копия после падения становится основной.
                    File.Move(recovery, main, overwrite: true);
                    ProfileVault.Restamp(main, p.CreatedUtc);
                    recovered = true;
                }
                files = VaultFiles.Open(p, key);
            });
        }
        catch (Exception ex)
        {
            App.Log(ex);
            await ProfileVault.DeleteFolderAsync(work);
            return false;
        }

        _workFolder = work;
        ProfileRecovery.StartGuard(work);
        if (!await OpenProfileAsync(p, files!, work))
        {
            await Task.Run(files!.Close);
            StartSealing(p, work);
            _workFolder = null;
            return false;
        }
        if (recovered)
            Dialogs.Info(this, "Профиль «" + p.Name + "»", "В прошлый раз браузер закрылся с ошибкой, когда был открыт этот профиль. Данные того сеанса восстановлены.");
        return true;
    }

    /// <summary>Выход из программы: открытый профиль с паролем запечатывается, ждём все запечатывания.</summary>
    private async Task CloseForExitAsync()
    {
        var p = _profile;
        if (p is { HasPassword: true })
        {
            foreach (var w in AllWindows) w.Hide();
            _edge?.Shutdown();
            await CloseProfileAsync();
            if (_workFolder != null) StartSealing(p, _workFolder);
            _workFolder = null;
            _profile = null;
        }
        else SaveProfile();
        await BackgroundStopAsync(null);
        foreach (var id in _sealing.Keys.ToList()) await WaitSealedAsync(id);
        // Всё отложенное — на диск: настройки, данные профилей и то, что не записалось при закрытии профилей с паролем.
        CancelRequestedSave();
        SaveGlobal();
        await Task.Run(() =>
        {
            VaultFiles.FlushPending();
            SaveQueue.Flush();
        });
    }

    // ───────────────────────────── кнопка и меню профиля ─────────────────────────────

    /// <summary>Аватарка профиля (из его папки) или null — тогда рисуется буква.</summary>
    private static ImageSource? AvatarOf(ProfileInfo p)
    {
        if (_avatars.TryGetValue(p.Id, out var cached)) return cached;
        ImageSource? image = null;
        try
        {
            var path = ProfileStore.AvatarPath(p.Id);
            if (File.Exists(path)) image = IconService.Decode(File.ReadAllBytes(path));
        }
        catch (Exception ex) { App.Log(ex); }
        return _avatars[p.Id] = image;
    }

    /// <summary>Круглая аватарка профиля размером <paramref name="size"/>.</summary>
    public static FrameworkElement ProfileBadge(ProfileInfo p, double size)
    {
        if (AvatarOf(p) is { } image)
        {
            var e = new Ellipse { Width = size, Height = size, Fill = new ImageBrush(image) { Stretch = Stretch.UniformToFill } };
            RenderOptions.SetBitmapScalingMode(e, BitmapScalingMode.HighQuality);
            return e;
        }
        var name = p.Name.Trim();
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = BrandBrush.For(name),
            Child = new TextBlock
            {
                Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?", Foreground = Brushes.White,
                FontWeight = FontWeights.SemiBold, FontSize = Math.Max(8, size * 0.5),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private void UpdateProfileButton()
    {
        if (_profile == null) return;
        ProfileButton.Content = ProfileBadge(_profile, 22);
        ProfileButton.ToolTip = "Профиль: " + _profile.Name + (_profiles.Count > 1 ? "" : " (профили создаются в настройках)");
    }

    /// <summary>Список профилей изменился: кнопки профиля и открытые страницы настроек.</summary>
    private static void ProfilesChanged()
    {
        foreach (var w in AllWindows)
        {
            w.UpdateProfileButton();
            if (w.SettingsOpen) w.SettingsPage.RefreshPage();
        }
    }

    private void Profile_Click(object sender, RoutedEventArgs e) => ShowProfileMenu();

    private void ShowProfileMenu()
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("BookmarkMenu"),
            PlacementTarget = ProfileButton,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 2,
        };
        foreach (var p in _profiles)
        {
            var header = new DockPanel { LastChildFill = true };
            void Mark(string glyph, Brush brush, string tip)
            {
                var t = new TextBlock
                {
                    Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 12, Foreground = brush,
                    Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = tip,
                };
                DockPanel.SetDock(t, Dock.Right);
                header.Children.Add(t);
            }
            if (p == _profile) Mark("", (Brush)FindResource("AccentBrush"), "Открыт сейчас");
            if (p.HasPassword) Mark("", (Brush)FindResource("MutedBrush"), "С паролем");
            var title = p.Name;
            if (_sealing.ContainsKey(p.Id) && !_sealing[p.Id].IsCompleted) title += " — сохраняется…";
            header.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis });
            var item = new MenuItem
            {
                Style = (Style)FindResource("BookmarkMenuItem"), Header = header, Cursor = Cursors.Hand, Icon = ProfileBadge(p, 16),
            };
            var target = p;
            item.Click += async (_, _) => await SwitchProfileAsync(target);
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var manage = new MenuItem
        {
            Style = (Style)FindResource("BookmarkMenuItem"), Header = "Управление профилями…", Cursor = Cursors.Hand,
            Icon = new TextBlock
            {
                Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13,
                Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Center,
            },
        };
        manage.Click += (_, _) => { OpenSettings(); SettingsPage.ShowProfilesPage(); };
        menu.Items.Add(manage);
        menu.IsOpen = true;
    }

    /// <summary>Горячая клавиша «на основной профиль» (по умолчанию Alt+S) — из окна браузера, попапа или отдельного окна приложения.</summary>
    public static bool TryProfileHotkey(Hotkey? pressed)
    {
        if (pressed == null || pressed != ProfileHotkey || _primaryWindow == null) return false;
        if (_profile?.IsDefault == true) return true;
        _primaryWindow.Dispatcher.BeginInvoke(async () => await _primaryWindow.SwitchProfileAsync(DefaultProfile));
        return true;
    }

    public static void ProfileHotkeyKeyDown(object sender, KeyEventArgs e)
    {
        if (TryProfileHotkey(Hotkey.FromEvent(e))) e.Handled = true;
    }

    // ───────────────────────────── ISettingsHost: управление профилями ─────────────────────────────

    public IReadOnlyList<ProfileInfo> Profiles => _profiles;
    public ProfileInfo? CurrentProfile => _profile;
    /// <summary>Текущие настройки интерфейса (в них и значения открытого профиля — синхронизация закладок).</summary>
    public UiSettings CurrentUi => _ui;
    public bool IsProfileBusy(ProfileInfo p) => _sealing.TryGetValue(p.Id, out var t) && !t.IsCompleted;

    public void AddProfile()
    {
        var dialog = new BookmarkDialog(this, "Новый профиль", "Профиль " + (_profiles.Count + 1), null, isFolder: true);
        if (dialog.ShowDialog() != true || dialog.BookmarkTitle.Length == 0) return;
        var p = new ProfileInfo { Name = dialog.BookmarkTitle, CreatedUtc = DateTime.UtcNow };
        Directory.CreateDirectory(ProfileStore.ProfileDir(p.Id));
        _profiles.Add(p);
        SaveGlobal();
        ProfilesChanged();
    }

    public void RenameProfile(ProfileInfo p, string name)
    {
        p.Name = name;
        _avatars.Remove(p.Id);
        SaveGlobal();
        ProfilesChanged();
    }

    public void ChangeProfileAvatar(ProfileInfo p)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Аватарка профиля «" + p.Name + "»",
            Filter = "Картинки|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp;*.ico|Все файлы|*.*",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var bi = new BitmapImage();
            bi.BeginInit();
            bi.CacheOption = BitmapCacheOption.OnLoad;
            bi.UriSource = new Uri(dialog.FileName);
            bi.EndInit();
            // Квадрат из середины картинки, 128×128.
            var side = Math.Min(bi.PixelWidth, bi.PixelHeight);
            var crop = new CroppedBitmap(bi, new Int32Rect((bi.PixelWidth - side) / 2, (bi.PixelHeight - side) / 2, side, side));
            var scaled = new TransformedBitmap(crop, new ScaleTransform(128.0 / side, 128.0 / side));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(scaled));
            Directory.CreateDirectory(ProfileStore.ProfileDir(p.Id));
            using (var fs = File.Create(ProfileStore.AvatarPath(p.Id))) encoder.Save(fs);
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(this, "Не удалось открыть картинку", ex.Message);
            return;
        }
        _avatars.Remove(p.Id);
        ProfilesChanged();
    }

    public void RemoveProfileAvatar(ProfileInfo p)
    {
        try { File.Delete(ProfileStore.AvatarPath(p.Id)); } catch { /* не важно */ }
        _avatars.Remove(p.Id);
        ProfilesChanged();
    }

    public void SetProfileBackgroundNotify(ProfileInfo p, bool on)
    {
        p.NotifyInBackground = on && !p.HasPassword;
        SaveGlobal();
        BackgroundRefresh();
    }

    public void SwitchProfile(ProfileInfo p) => _ = SwitchProfileAsync(p);

    /// <summary>Спросить пароль профиля; возвращает закрытый ключ (затереть после использования) или null.</summary>
    private byte[]? AskKey(ProfileInfo p, string heading, string hint)
    {
        byte[]? key = null;
        return PasswordDialog.Ask(this, heading, hint,
            pw => (key = ProfileVault.Unlock(p.Crypto!, pw)) == null ? "Неверный пароль." : null) == null ? null : key;
    }

    /// <summary>
    /// Задать пароль профилю без пароля: все его данные шифруются, открытые файлы удаляются. Порядок такой, чтобы сбой
    /// на любом шаге не терял данные: зашифровать и проверить (открытые данные на месте) → записать ключи в config.json
    /// с проверкой (с этого момента профиль с паролем) → только потом удалить открытые данные.
    /// </summary>
    public async void SetProfilePassword(ProfileInfo p)
    {
        if (p.IsDefault || _switching) return;
        if (p.HasPassword) { ChangeProfilePassword(p); return; }
        var password = PasswordDialog.AskNew(this, "Пароль для профиля «" + p.Name + "»",
            "Все данные профиля — приложения, входы в аккаунты, закладки, история — будут храниться зашифрованными. " +
            "Без пароля их не открыть: если вы его забудете, данные профиля пропадут.");
        if (password == null) return;

        _switching = true;
        Mouse.OverrideCursor = Cursors.Wait;
        byte[]? key = null;
        var current = p == _profile;
        var committed = false;
        try
        {
            if (current) await CloseProfileAsync();
            await BackgroundStopAsync(p.Id);
            // Сеанс прошлого пароля, так и не записавшийся, не должен потом затереть новый data.vault.
            VaultFiles.DiscardPending(p.Id);
            var (crypto, priv) = await Task.Run(() => ProfileVault.Create(password));
            key = priv;
            var dir = ProfileStore.ProfileDir(p.Id);
            var web = ProfileStore.PlainWebDir(p);
            var dataVault = ProfileStore.DataVaultPath(p.Id);
            var webVault = ProfileStore.WebVaultPath(p.Id);
            var publicKey = Convert.FromBase64String(crypto.PublicKey);

            // 1. Шифруем и проверяем, что зашифрованное читается и совпадает. Открытые данные пока не трогаем.
            await Task.Run(() =>
            {
                var plain = new FolderFiles(dir);
                var files = new Dictionary<string, byte[]>();
                foreach (var f in plain.List(""))
                {
                    if (f is "avatar.png" or "data.vault" || f.EndsWith(".tmp") || f.EndsWith(".bak")) continue;
                    files[f] = File.ReadAllBytes(plain.PathOf(f)); // не прочиталось — исключение, а не тихий пропуск
                }
                ProfileVault.WriteFiles(dataVault, files, publicKey, p.CreatedUtc);
                var back = ProfileVault.ReadFiles(dataVault, priv);
                if (back.Count != files.Count || files.Any(kv => !back.TryGetValue(kv.Key, out var b) || !b.AsSpan().SequenceEqual(kv.Value)))
                    throw new InvalidDataException("Зашифрованная копия данных профиля не совпала с исходной.");
                if (Directory.Exists(web))
                {
                    ProfileVault.SealFolder(web, webVault, publicKey, p.CreatedUtc, deleteAfter: false);
                    ProfileVault.Verify(webVault, priv);
                }
            });

            // 2. Ключи — в config.json, сразу и с проверкой. Не записались — всё как было.
            var oldNotify = p.NotifyInBackground;
            var oldLast = _lastPlainId;
            p.Crypto = crypto;
            p.NotifyInBackground = false;
            if (_lastPlainId == p.Id) _lastPlainId = DefaultProfile.Id;
            try { SaveGlobalChecked(); }
            catch
            {
                p.Crypto = null;
                p.NotifyInBackground = oldNotify;
                _lastPlainId = oldLast;
                await Task.Run(() =>
                {
                    try { File.Delete(dataVault); } catch (Exception e) { App.Log(e); }
                    try { File.Delete(webVault); } catch (Exception e) { App.Log(e); }
                });
                throw;
            }
            committed = true;

            // 3. Только теперь удаляем открытые данные. Что-то не удалилось — данные целы (они в шифре), в журнал.
            await Task.Run(() =>
            {
                try
                {
                    foreach (var f in Directory.GetFiles(dir, "*", SearchOption.AllDirectories))
                        if (System.IO.Path.GetFileName(f) is not ("avatar.png" or "data.vault"))
                            try { File.Delete(f); } catch (Exception e) { App.Log(e); }
                    foreach (var d in Directory.GetDirectories(dir)) ProfileVault.DeleteFolder(d);
                    if (Directory.Exists(web)) ProfileVault.DeleteSealed(web);
                    ProfileVault.DeleteFolder(System.IO.Path.Combine(ProfileStore.WebRoot, p.Id));
                }
                catch (Exception e) { App.Log(e); }
            });
            if (current)
            {
                _switching = false;
                if (!await OpenAnyAsync(p, key)) await OpenAnyAsync(DefaultProfile, null);
                SaveGlobal();
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(this, "Не удалось зашифровать профиль",
                ex.Message + (committed ? "" : "\n\nПрофиль остался без пароля, его данные не тронуты."));
            if (_profile == null || _files == null)
            {
                _switching = false;
                // Пароль не задан — открываем тот же профиль, как был; иначе — основной.
                if (!(current && !committed && await OpenAnyAsync(p, null))) await OpenAnyAsync(DefaultProfile, null);
            }
        }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            Mouse.OverrideCursor = null;
            _switching = false;
            ProfilesChanged();
        }
    }

    /// <summary>Сменить пароль: закрытый ключ шифруется новым паролем; не записалось в config.json — действует прежний.</summary>
    private async void ChangeProfilePassword(ProfileInfo p)
    {
        var key = AskKey(p, "Сменить пароль профиля «" + p.Name + "»", "Сначала введите текущий пароль.");
        if (key == null) return;
        try
        {
            var password = PasswordDialog.AskNew(this, "Новый пароль профиля «" + p.Name + "»", "");
            if (password == null) return;
            var old = p.Crypto!;
            var updated = new ProfileCrypto { PublicKey = old.PublicKey };
            Mouse.OverrideCursor = Cursors.Wait;
            try { await Task.Run(() => ProfileVault.Rewrap(updated, key, password)); }
            finally { Mouse.OverrideCursor = null; }
            p.Crypto = updated;
            try { SaveGlobalChecked(); }
            catch (Exception ex)
            {
                p.Crypto = old;
                Dialogs.Info(this, "Пароль не сменился", "Не удалось записать настройки: " + ex.Message + "\n\nДействует прежний пароль.");
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(this, "Пароль не сменился", ex.Message);
        }
        finally { CryptographicOperations.ZeroMemory(key); }
    }

    /// <summary>
    /// Снять пароль: данные профиля расшифровываются в обычные папки. Порядок обратный установке: расшифровать и
    /// проверить (шифр на месте) → записать config.json без ключей с проверкой → только потом удалить зашифрованное.
    /// </summary>
    public async void RemoveProfilePassword(ProfileInfo p)
    {
        if (!p.HasPassword || _switching) return;
        var key = AskKey(p, "Снять пароль с профиля «" + p.Name + "»",
            "Данные профиля будут храниться открыто, как у профиля без пароля. Введите текущий пароль.");
        if (key == null) return;
        _switching = true;
        Mouse.OverrideCursor = Cursors.Wait;
        var current = p == _profile;
        var committed = false;
        var unsealed = false;
        var written = new List<string>();
        var dir = ProfileStore.ProfileDir(p.Id);
        var web = ProfileStore.PlainWebDir(p);
        try
        {
            if (current)
            {
                await CloseProfileAsync();
                if (_workFolder != null) StartSealing(p, _workFolder);
                _workFolder = null;
            }
            if (!await EnsureSealedAsync(p))
                throw new IOException("Данные последнего сеанса профиля не запечатались — снять пароль сейчас нельзя. " +
                                      "Перезапустите программу (она запечатает их сама) и попробуйте снова.");
            var main = ProfileStore.WebVaultPath(p.Id);
            var recovery = ProfileStore.RecoveryVaultPath(p.Id);

            // 1. Расшифровываем в открытые папки и проверяем. Зашифрованное пока на месте.
            await Task.Run(() =>
            {
                var vault = VaultFiles.Open(p, key);
                var plain = new FolderFiles(dir);
                foreach (var (path, data) in vault.Snapshot())
                {
                    plain.WriteChecked(path, data, durable: true);
                    written.Add(path);
                    if (!File.ReadAllBytes(plain.PathOf(path)).AsSpan().SequenceEqual(data))
                        throw new InvalidDataException("Расшифрованный файл профиля не совпал: " + path);
                }
                // Остаток прошлой неудачной попытки — не смешиваем с данными из шифра.
                if (Directory.Exists(web)) ProfileVault.DeleteFolder(web);
                var source = File.Exists(recovery) ? recovery : main;
                if (File.Exists(source))
                {
                    unsealed = true;
                    ProfileVault.UnsealFolder(source, web, key);
                }
                // Папка движка без пароля — обычная: снимаем скрытость, которую ставит распаковка.
                try
                {
                    var info = new DirectoryInfo(web);
                    if (info.Exists) info.Attributes &= ~FileAttributes.Hidden;
                }
                catch { /* не важно */ }
                // Всё перенесено и проверено — сейф выбрасываем без записи (отложенная запись не воскресит data.vault).
                vault.Discard();
            });

            // 2. config.json без ключей — сразу и с проверкой. Не записалось — профиль остаётся с паролем.
            var crypto = p.Crypto;
            p.Crypto = null;
            try { SaveGlobalChecked(); }
            catch { p.Crypto = crypto; throw; }
            committed = true;

            // 3. Только теперь удаляем зашифрованное.
            await Task.Run(() =>
            {
                foreach (var f in new[] { ProfileStore.DataVaultPath(p.Id), main, recovery })
                    try { if (File.Exists(f)) File.Delete(f); } catch (Exception e) { App.Log(e); }
            });
            if (current)
            {
                _switching = false;
                await OpenAnyAsync(p, null);
                SaveGlobal();
            }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(this, "Не удалось снять пароль",
                ex.Message + (committed ? "" : "\n\nПрофиль остался с паролем, его зашифрованные данные не тронуты."));
            if (!committed)
            {
                // Убираем то, что успели расшифровать: профиль с паролем не должен оставлять открытых копий.
                await Task.Run(() =>
                {
                    var plain = new FolderFiles(dir);
                    foreach (var path in written)
                    {
                        plain.Delete(path);
                        try { File.Delete(plain.PathOf(path) + ".bak"); } catch { /* не важно */ }
                    }
                    if (unsealed) ProfileVault.DeleteFolder(web);
                });
            }
            if (_profile == null || _files == null) { _switching = false; await OpenAnyAsync(DefaultProfile, null); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            Mouse.OverrideCursor = null;
            _switching = false;
            ProfilesChanged();
        }
    }

    public async void DeleteProfile(ProfileInfo p)
    {
        if (p.IsDefault || _switching) return;
        if (p.HasPassword)
        {
            var key = AskKey(p, "Удалить профиль «" + p.Name + "»", "Чтобы удалить профиль с паролем, введите его пароль.");
            if (key == null) return;
            CryptographicOperations.ZeroMemory(key);
        }
        if (Dialogs.Choose(this, "Удалить профиль «" + p.Name + "»?", "Удалятся все его приложения, входы в аккаунты, закладки и история. Это нельзя отменить.", "Удалить") != 0) return;
        if (p == _profile) await SwitchProfileAsync(DefaultProfile);
        if (p == _profile) return;
        await BackgroundStopAsync(p.Id);
        await WaitSealedAsync(p.Id);
        _profiles.Remove(p);
        if (_lastPlainId == p.Id) _lastPlainId = _profile?.Id;
        SaveGlobal();
        await Task.Run(() => ProfileStore.DeleteAll(p));
        _avatars.Remove(p.Id);
        ProfilesChanged();
    }

    // ───────────────────────────── история просмотров ─────────────────────────────

    /// <summary>Открыли страницу во вкладке или в приложении — в историю профиля (стартовые страницы не записываются).</summary>
    private void RecordHistory(PageHost host, string url)
    {
        if (_files == null || host == _home || host is BrowserTab { IsNewTab: true }) return;
        if (host is PinnedSite site && !AllSites.Contains(site)) return;
        if (host is BrowserTab tab && WindowOf(tab) == null) return;
        if (UrlUtil.IsStartPage(url, _ui.StartUrl)) return;
        _history.Record(url, host.Title, (host as PinnedSite)?.Id);
    }

    /// <summary>Когда закрылся попап истории: щелчок по кнопке при открытом попапе сначала уводит из него фокус.</summary>
    private DateTime _historyClosedAt;

    /// <summary>
    /// Попап истории — отдельное окно без рамки (как менеджер расширений), а не WPF Popup: прозрачный Popup поверх
    /// страницы при открытии и при каждой подгрузке строк заставлял окно страницы перерисоваться — она моргала белым.
    /// Содержимое описано в MainWindow.xaml внутри HistoryPopup и при первом открытии переезжает сюда.
    /// Окно при каждом открытии новое и закрывается, а не прячется: когда закрывается активное окно, Windows отдаёт
    /// фокус его владельцу (браузеру), а спрятанное отдавало фокус «следующему» окну — часто чужой программе.
    /// </summary>
    private Window? _historyWindow;
    private UIElement? _historyContent;

    private bool HistoryOpen => _historyWindow != null;

    private Window NewHistoryWindow()
    {
        if (_historyContent == null)
        {
            _historyContent = HistoryPopup.Child;
            HistoryPopup.Child = null;
        }
        // Прошлое окно ещё не успело закрыться (закрытие отложено) — содержимое забираем у него.
        if (_historyContent is FrameworkElement { Parent: Window old }) old.Content = null;
        var w = new Window
        {
            Owner = this, Title = "История", WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight, Content = _historyContent,
        };
        // Ушёл фокус — закрывается (как StaysOpen=False у попапа); окно-вопрос над историей («Очистить историю?») — не повод.
        w.Deactivated += (_, _) => { if (w == _historyWindow && w.OwnedWindows.Count == 0) CloseHistory(); };
        w.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; CloseHistory(); } };
        w.Closed += (_, _) =>
        {
            if (w.Content == _historyContent) w.Content = null; // содержимое понадобится следующему окну
            if (_historyWindow == w) _historyWindow = null;
        };
        return w;
    }

    private void CloseHistory()
    {
        if (_historyWindow is not { } w) return;
        _historyWindow = null;
        _historyClosedAt = DateTime.UtcNow;
        // Закрытие — после текущего события (как у менеджера расширений): из обработчика Deactivated окно не закрыть.
        Dispatcher.BeginInvoke(() => { try { w.Close(); } catch { /* уже */ } });
    }

    private void History_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryOpen) { CloseHistory(); return; }
        // Этот же щелчок только что спрятал попап (увёл из него фокус) — не открывать его снова.
        if ((DateTime.UtcNow - _historyClosedAt).TotalMilliseconds < 300) return;
        var w = NewHistoryWindow();
        _historyWindow = w;
        HistoryCalendar.Visibility = Visibility.Collapsed;
        // Поиск каждый раз с чистого листа; FillHistory ниже заполнит список целиком.
        _historyFilling = true;
        HistorySearchBox.Text = "";
        _historyFilling = false;
        UpdateHistorySearchHint();
        // Попап на всю высоту окна, справа от боковой панели, с отступом 8 сверху и снизу. Поля вокруг рамки
        // (место для тени) тоже входят в окно — вычитаем их, чтобы оно не вылезало за окно браузера.
        const double gap = 8;
        double margins = 0;
        for (DependencyObject? el = HistoryBox; el is FrameworkElement fe && el != w; el = LogicalTreeHelper.GetParent(el))
            margins += fe.Margin.Top + fe.Margin.Bottom;
        var x = HistoryButton.TranslatePoint(new Point(HistoryButton.ActualWidth, 0), RootGrid).X + 6;
        HistoryBox.Height = Math.Max(200, RootGrid.ActualHeight - gap * 2 - margins);
        // Список заполняется до показа и сразу на всю высоту: подгрузка сразу после открытия перерисовывала попап.
        FillHistory();
        // Место на экране — в единицах WPF (с учётом масштаба монитора).
        var source = PresentationSource.FromVisual(RootGrid);
        var screen = RootGrid.PointToScreen(new Point(x, gap));
        if (source?.CompositionTarget != null) screen = source.CompositionTarget.TransformFromDevice.Transform(screen);
        w.Left = screen.X;
        w.Top = screen.Y;
        w.Show();
        w.Activate();
        HistorySearchBox.Focus(); // сразу можно печатать запрос
    }

    // ───── поиск по истории ─────

    /// <summary>Список заполняется сам (открытие попапа) — TextChanged поиска не перезаполняет его ещё раз.</summary>
    private bool _historyFilling;
    /// <summary>День, выбранный в календаре: поиск ищет с него и раньше.</summary>
    private DateTime? _historyDayFilter;

    private void HistorySearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateHistorySearchHint();
        if (_historyFilling || !HistoryOpen) return;
        FillHistory(_historyDayFilter);
    }

    private void HistorySearchClear_Click(object sender, RoutedEventArgs e)
    {
        HistorySearchBox.Text = "";
        HistorySearchBox.Focus();
    }

    private void UpdateHistorySearchHint()
    {
        var empty = HistorySearchBox.Text.Length == 0;
        HistorySearchHint.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        HistorySearchClear.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Запись подходит под запрос: каждое слово запроса есть в названии или адресе (без учёта регистра).</summary>
    private static bool HistoryMatches(HistoryEntry entry, string[] words)
    {
        foreach (var word in words)
            if (!entry.Title.Contains(word, StringComparison.CurrentCultureIgnoreCase)
                && !entry.Url.Contains(word, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    // Список истории подгружается порциями, по мере прокрутки: все сразу (тысячи строк с иконками) подвешивали окно.
    private const int HistoryPage = 20;
    /// <summary>Примерная высота строки истории — сколько строк нужно, чтобы заполнить попап с запасом.</summary>
    private const double HistoryRowHeight = 34;
    private System.Collections.ObjectModel.ObservableCollection<object> _historyItems = new();
    /// <summary>
    /// Записи, с которыми работает открытый список: снимок истории на момент заполнения. Новые посещения вставляются
    /// в начало истории, и номера в живом списке сдвигались бы — подгрузка повторяла бы строки.
    /// </summary>
    private List<HistoryEntry> _historyShown = new();
    private int _historyNext;
    private string? _historyDay;
    private DateTime _calendarMonth;

    /// <summary>Заполняет список истории: с самых новых записей или, если выбран день, — с этого дня и раньше.</summary>
    private void FillHistory(DateTime? day = null)
    {
        _historyDayFilter = day;
        var words = HistorySearchBox.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var searching = words.Length > 0;
        _historyShown = searching ? _history.Items.Where(x => HistoryMatches(x, words)).ToList() : _history.Items.ToList();
        _historyDay = null;
        _historyNext = 0;
        if (day is { } d)
        {
            var limit = d.Date.AddDays(1);
            _historyNext = _historyShown.FindIndex(x => x.TimeUtc.ToLocalTime() < limit);
            if (_historyNext < 0) _historyNext = _historyShown.Count;
        }
        // Сразу столько строк, чтобы заполнить попап с запасом, и одним набором (одна перерисовка, а не по строке).
        var height = double.IsNaN(HistoryBox.Height) ? RootGrid.ActualHeight : HistoryBox.Height;
        var rows = new List<object>();
        MoreHistory(rows, Math.Max(HistoryPage, (int)((height + 400) / HistoryRowHeight)));
        _historyItems = new(rows);
        BrowseList.ItemsSource = _historyItems;
        BrowseScroll.ScrollToTop();
        var empty = _historyItems.Count == 0;
        BrowseEmpty.Text = searching
            ? (_historyShown.Count == 0 ? "Ничего не найдено" : "Раньше этого дня ничего не найдено")
            : _historyShown.Count == 0 ? "История пуста" : "Раньше этого дня записей нет";
        BrowseEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearBrowseButton.Visibility = _history.Items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        HistoryCalendarButton.Visibility = ClearBrowseButton.Visibility;
    }

    /// <summary>Следующие <paramref name="count"/> записей (с заголовками дней) — в <paramref name="into"/>.</summary>
    private void MoreHistory(IList<object> into, int count = HistoryPage)
    {
        var end = Math.Min(_historyShown.Count, _historyNext + count);
        for (var i = _historyNext; i < end; i++)
        {
            var entry = _historyShown[i];
            var d = BrowsingHistory.DayText(entry.TimeUtc);
            if (d != _historyDay) { into.Add(new HistoryDay(d)); _historyDay = d; }
            // IconFor помнит, у каких адресов иконки нет, — файлы не перечитываются при каждой подгрузке.
            entry.Icon ??= HistoryIcon(entry);
            into.Add(entry);
        }
        _historyNext = end;
    }

    /// <summary>
    /// Иконка записи истории: приложения, в котором её открыли; запомненная для самой страницы (закладки); запомненная
    /// для сайта (любая открытая страница сайта, OnFaviconAsync); иконка приложения с этого сайта.
    /// </summary>
    private ImageSource? HistoryIcon(HistoryEntry entry)
    {
        if (entry.SiteId != null && FindSite(entry.SiteId)?.Icon is { } own) return own;
        if (IconFor(IconKey(entry.Url)) is { } page) return page;
        if (!IsWebUrl(entry.Url)) return null;
        var host = HostOf(entry.Url);
        return IconFor(HostIconKey(host))
            ?? AllSites.FirstOrDefault(s => s.Icon != null && IsWebUrl(s.StartUrl) && HostOf(s.StartUrl) == host)?.Icon;
    }

    private bool _historyMorePending;

    private void BrowseScroll_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        // Изменился только размер окна просмотра (раскладка), а не прокрутка и не содержимое — не повод подгружать.
        if (e.VerticalChange == 0 && e.ExtentHeightChange == 0) return;
        if (_historyMorePending || _historyNext >= _historyShown.Count) return;
        if (e.VerticalOffset + e.ViewportHeight < e.ExtentHeight - 300) return;
        _historyMorePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _historyMorePending = false;
            var items = _historyItems;
            var rows = new List<object>();
            MoreHistory(rows);
            foreach (var row in rows) items.Add(row);
        }, System.Windows.Threading.DispatcherPriority.Background);
    }

    private void HistoryCalendar_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryCalendar.Visibility == Visibility.Visible) { HistoryCalendar.Visibility = Visibility.Collapsed; return; }
        var first = _historyNext > 0 && _historyNext - 1 < _historyShown.Count ? _historyShown[Math.Max(0, _historyNext - 1)].TimeUtc.ToLocalTime() : DateTime.Now;
        _calendarMonth = new DateTime(first.Year, first.Month, 1);
        BuildHistoryCalendar();
        HistoryCalendar.Visibility = Visibility.Visible;
    }

    /// <summary>Месяц в календаре истории: дни, в которые что-то открывали, — яркие и щёлкаются.</summary>
    private void BuildHistoryCalendar()
    {
        var days = _history.Items.Select(x => x.TimeUtc.ToLocalTime().Date).ToHashSet();
        var text = (Brush)FindResource("TextBrush");
        var subtle = (Brush)FindResource("SubtleBrush");
        var root = new StackPanel();

        var head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        Button Arrow(string glyph, int delta, HorizontalAlignment side)
        {
            var b = new Button
            {
                Style = (Style)FindResource("IconButton"), Width = 30, Height = 28, HorizontalAlignment = side,
                Content = new TextBlock { Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 11 },
            };
            b.Click += (_, _) => { _calendarMonth = _calendarMonth.AddMonths(delta); BuildHistoryCalendar(); };
            return b;
        }
        head.Children.Add(Arrow("\uE76B", -1, HorizontalAlignment.Left));
        var month = _calendarMonth.ToString("LLLL yyyy", new System.Globalization.CultureInfo("ru-RU"));
        head.Children.Add(new TextBlock
        {
            Text = char.ToUpper(month[0]) + month[1..], Foreground = text, FontSize = 14, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        });
        var next = Arrow("\uE76C", 1, HorizontalAlignment.Right);
        next.IsEnabled = _calendarMonth.AddMonths(1) <= DateTime.Today;
        head.Children.Add(next);
        root.Children.Add(head);

        var grid = new UniformGrid { Columns = 7 };
        foreach (var name in new[] { "Пн", "Вт", "Ср", "Чт", "Пт", "Сб", "Вс" })
            grid.Children.Add(new TextBlock { Text = name, Foreground = subtle, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) });
        var offset = ((int)_calendarMonth.DayOfWeek + 6) % 7;
        for (var i = 0; i < offset; i++) grid.Children.Add(new Border());
        for (var day = _calendarMonth; day.Month == _calendarMonth.Month; day = day.AddDays(1))
        {
            var has = days.Contains(day);
            var date = day;
            var cell = new Border
            {
                Height = 30, Margin = new Thickness(2), CornerRadius = new CornerRadius(8), Background = Brushes.Transparent,
                BorderBrush = day == DateTime.Today ? (Brush)FindResource("AccentBrush") : null, BorderThickness = new Thickness(day == DateTime.Today ? 1 : 0),
                Cursor = has ? Cursors.Hand : null,
                ToolTip = has ? null : "В этот день ничего не открывали",
                Child = new TextBlock
                {
                    Text = day.Day.ToString(), FontSize = 13, Foreground = has ? text : subtle,
                    FontWeight = has ? FontWeights.SemiBold : FontWeights.Normal,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
            if (has)
            {
                cell.MouseEnter += (_, _) => cell.Background = (Brush)FindResource("CardBrush");
                cell.MouseLeave += (_, _) => cell.Background = Brushes.Transparent;
                cell.MouseLeftButtonUp += (_, _) => { HistoryCalendar.Visibility = Visibility.Collapsed; FillHistory(date); };
            }
            grid.Children.Add(cell);
        }
        root.Children.Add(grid);

        var latest = new Button { Style = (Style)FindResource("LinkButton"), Content = "К последним записям", FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 2) };
        latest.Click += (_, _) => { HistoryCalendar.Visibility = Visibility.Collapsed; FillHistory(); };
        root.Children.Add(latest);
        HistoryCalendar.Child = root;
    }

    private void BrowseItem_Click(object sender, MouseButtonEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not HistoryEntry entry) return;
        CloseHistory();
        if (!IsVisible || _inTray || WindowState == WindowState.Minimized) ShowThisWindow();
        OpenUrlInNewTab(entry.Url);
    }

    /// <summary>Корзина у строки истории: запись удаляется сразу, без вопроса.</summary>
    private void BrowseItemDelete_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true; // не открывать страницу (щелчок по строке)
        if ((sender as FrameworkElement)?.DataContext is not HistoryEntry entry) return;
        _history.Remove(entry);
        var shown = _historyShown.IndexOf(entry);
        if (shown >= 0)
        {
            _historyShown.RemoveAt(shown);
            if (shown < _historyNext) _historyNext--;
        }
        var items = _historyItems;
        var i = items.IndexOf(entry);
        if (i < 0) return;
        items.RemoveAt(i);
        // Заголовок дня, под которым больше нет записей, тоже убираем.
        if (i > 0 && items[i - 1] is HistoryDay && (i == items.Count || items[i] is HistoryDay))
        {
            items.RemoveAt(i - 1);
            // Следующая подгрузка начнёт с этого же дня — заголовок появится снова, если там ещё есть записи.
            if (i - 1 == items.Count) _historyDay = null;
        }
        if (_historyShown.Count == 0) FillHistory();
    }

    private void ClearBrowse_Click(object sender, RoutedEventArgs e)
    {
        if (Dialogs.Choose(_historyWindow ?? (Window)this, "Очистить историю?", "Удалится вся история просмотров профиля «" + _profile?.Name + "».", "Очистить") != 0) return;
        _history.Clear();
        FillHistory();
    }
}

/// <summary>
/// Защита данных профиля с паролем при падении программы. Пока профиль открыт, его браузерный движок работает в рабочей
/// папке. Если программа завершилась не штатно, папку запечатывает в recovery.vault сторож (отдельный процесс
/// «MyBrowser.exe --guard»), а если не успел (выключили питание) — следующий запуск, до всего остального.
/// При следующем входе в профиль recovery.vault становится основной копией — данные сеанса не теряются.
/// </summary>
public static class ProfileRecovery
{
    /// <summary>Запечатывать одну папку может только один процесс (сторож или запуск).</summary>
    public static IDisposable Lock(string work)
    {
        var m = new Mutex(false, @"Local\MyBrowser.Seal." + System.IO.Path.GetFileName(work));
        try { m.WaitOne(); } catch (AbandonedMutexException) { /* прежний владелец упал — мьютекс наш */ }
        return new Releaser(m);
    }

    private sealed class Releaser(Mutex m) : IDisposable
    {
        public void Dispose() { try { m.ReleaseMutex(); } catch { /* не наш */ } m.Dispose(); }
    }

    public static void StartGuard(string work)
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            Process.Start(new ProcessStartInfo(exe)
            {
                ArgumentList = { "--guard", Environment.ProcessId.ToString(), work },
                UseShellExecute = false,
                CreateNoWindow = true,
            });
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Сторож: ждёт, пока программа завершится; осталась рабочая папка — запечатывает её.</summary>
    public static void RunGuard(int pid, string work)
    {
        Process? main = null;
        try { main = Process.GetProcessById(pid); } catch { /* уже завершилась */ }
        while (Directory.Exists(work))
        {
            if (main == null || main.WaitForExit(1000)) break;
        }
        if (!Directory.Exists(work)) return;
        // Программа завершилась, а папка осталась: штатный выход её бы запечатал. Ждём, пока движок отпустит файлы.
        if (main != null)
        {
            // Штатный выход мог как раз запечатывать её — даём ему закончить.
            Thread.Sleep(1500);
            if (!Directory.Exists(work)) return;
        }
        SealOrphan(work);
    }

    /// <summary>
    /// Запуск программы: запечатать рабочие папки, оставшиеся после падения, и доудалить уже запечатанные
    /// (с приставкой ProfileVault.SealedPrefix — их не запечатывают снова). Может ждать движок до минуты на папку.
    /// </summary>
    public static void SealOrphans()
    {
        try
        {
            if (!Directory.Exists(ProfileStore.WebRoot)) return;
            foreach (var dir in Directory.GetDirectories(ProfileStore.WebRoot, ProfileStore.WorkPrefix + "*")) SealOrphan(dir);
            foreach (var dir in Directory.GetDirectories(ProfileStore.WebRoot, ProfileVault.SealedPrefix + "*")) ProfileVault.DeleteFolder(dir);
            foreach (var f in Directory.GetFiles(ProfileStore.WebRoot, "*.vault.tmp"))
                try { File.Delete(f); } catch (Exception ex) { App.Log(ex); }
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>То же в фоне — чтобы не держать поток интерфейса.</summary>
    public static Task SealOrphansAsync() => Task.Run(SealOrphans);

    private static void SealOrphan(string work)
    {
        try
        {
            using var lk = Lock(work);
            if (!Directory.Exists(work)) return;
            // Папку уже запечатали, но не успели удалить: это остаток, запечатать его — затереть настоящие данные.
            if (File.Exists(System.IO.Path.Combine(work, ProfileVault.SealedMarker))) { ProfileVault.DeleteFolder(work); return; }
            DataTransfer.WaitForBrowserExit(System.IO.Path.Combine(work, "EBWebView", "lockfile"), TimeSpan.FromSeconds(60));
            string? id = null;
            try
            {
                var owner = System.IO.Path.Combine(work, ProfileVault.OwnerFile);
                if (File.Exists(owner)) id = JsonDocument.Parse(File.ReadAllText(owner)).RootElement.GetProperty("Id").GetString();
            }
            catch { /* маркер испорчен */ }
            // Настройки не прочитались целиком (испорчены или пропали) — не знаем, чей это профиль: папку не трогаем.
            var config = Store.Load(out var state);
            var profile = config.Profiles.FirstOrDefault(p => p.Id == id && p.HasPassword);
            if (profile == null)
            {
                if (state is (StoreState.Ok or StoreState.FromBackup) && id != null && config.Profiles.Count > 0)
                    ProfileVault.DeleteFolder(work); // профиль удалили или сняли пароль
                else App.Log(new InvalidOperationException("Рабочая папка профиля оставлена как есть (не ясно, чья): " + work));
                return;
            }
            ProfileVault.SealFolder(work, ProfileStore.RecoveryVaultPath(profile.Id),
                Convert.FromBase64String(profile.Crypto!.PublicKey), profile.CreatedUtc);
        }
        catch (Exception ex) { App.Log(ex); }
    }
}
