using Microsoft.Web.WebView2.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Graphics;
using Windows.System;

namespace MyBrowser.Next;

// Этап 4 плана: то, что окно помнит между запусками (место, вкладки), профили и меню вкладки.
public sealed partial class MainWindow
{
    // ───────────────────────────── место окна ─────────────────────────────

    private bool _placing;

    /// <summary>Мониторы по порядку слева направо — номера те же, что в настройках WPF-версии.</summary>
    internal static List<Native.Monitor> NumberedMonitors() =>
        Native.Monitors().OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();

    /// <summary>Запуск в трей: окно ещё не показывали, а развернуть его нужно — при первом показе (<see cref="BringToFront"/>).</summary>
    private bool _maximizeOnShow;

    /// <summary>Запуск свёрнутым в трей: по настройке, если аргументы запуска (--monitor, --window, --window-per-monitor, адреса) не просят окно сразу.</summary>
    internal static bool StartsInTray => Session.Ui.StartInTray && !LaunchOptions.Current.ForcesShow;

    /// <summary>Основное окно при запуске не показывается: старт в трей или его закрыли крестиком, оставив другие окна (они вернутся без него).</summary>
    internal static bool StartsHidden => StartsInTray
        || (Session.Config is { MainWindowAway: true, SeveralWindows: true } && LaunchOptions.RestoresSession && !LaunchOptions.Current.ForcesShow);

    /// <summary>Монитор по номеру из настроек и «--monitor N»: 1 — самый левый, 0 — основной; такого нет — null.</summary>
    internal static Native.Monitor? MonitorByNumber(int number)
    {
        var list = NumberedMonitors();
        if (number == 0) return list.FirstOrDefault(m => m.IsPrimary) ?? list.FirstOrDefault();
        return number >= 1 && number <= list.Count ? list[number - 1] : null;
    }

    /// <summary>
    /// Куда поставить основное окно при запуске: аргумент --monitor или своё окно раскладки --window (--window-per-monitor — основной монитор), иначе настройка
    /// «Где открывать окно браузера»; обычно — развёрнутым на основном мониторе. Возвращаются несколько окон — туда, где стояло. Запуск в трей на это не влияет:
    /// рамка окна уже стоит на нужном мониторе, и из трея окно развернётся там же.
    /// </summary>
    private void PlaceAtStartup()
    {
        var monitors = NumberedMonitors();
        Native.Monitor? At(int x, int y) => monitors.FirstOrDefault(m => m.Work.Contains(new Native.POINT { X = x, Y = y }));

        _placing = true;
        try
        {
            Native.Monitor? target = null;
            var launch = LaunchOptions.Current;
            if ((launch.MainWindow?.Monitor ?? launch.Monitor) is { } n) target = MonitorByNumber(n);
            else if (launch.PerMonitor) target = MonitorByNumber(0);
            else if (Session.Config.MainWindow is { } place
                     && (_ui.WindowMonitor == WindowMonitorMode.Remember || (Session.Config.SeveralWindows && LaunchOptions.RestoresSession)))
            {
                if (PlaceNormal(place)) return;
                target = At(place.MonitorX, place.MonitorY);
            }
            else if (_ui.WindowMonitor == WindowMonitorMode.Specific)
                target = MonitorByNumber(Math.Max(1, _ui.WindowMonitorNumber)); // отключён — на основном
            target ??= monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            if (target != null)
            {
                var work = target.Work;
                int w = Math.Min((int)(1280 * target.Scale), work.Width - 40), h = Math.Min((int)(820 * target.Scale), work.Height - 40);
                AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h));
            }
            // Разворачивание само показывает окно: при запуске в трей на экране мелькало пустое чёрное окно. Тогда развернём при первом показе.
            if (StartsHidden) _maximizeOnShow = true;
            else _presenter.Maximize();
        }
        finally { _placing = false; }
    }

    /// <summary>Рамка, в которую окно ставится сейчас: на мониторе с другим масштабом Windows меняет её размер, и её нужно вернуть (DpiGuard).</summary>
    private Native.RECT? _placingRect;

    /// <summary>Оконное окно — туда, где стояло, того же размера; false — оно было развёрнуто или тот монитор отключён.</summary>
    private bool PlaceNormal(WindowPlace place)
    {
        if (place is not { Maximized: false, Width: > 200, Height: > 150 }) return false;
        var corner = new Native.POINT { X = place.Left + 40, Y = place.Top + 20 };
        if (!Native.Monitors().Any(m => m.Work.Contains(corner))) return false;
        _placingRect = new Native.RECT { Left = place.Left, Top = place.Top, Right = place.Left + place.Width, Bottom = place.Top + place.Height };
        try { AppWindow.MoveAndResize(new RectInt32(place.Left, place.Top, place.Width, place.Height)); }
        finally { _placingRect = null; }
        return true;
    }

    /// <summary>Место дополнительного окна; основного — в общих настройках (нужно до открытия профиля).</summary>
    private WindowPlace? _place;

    /// <summary>Запоминает, где окно: монитор, развёрнуто ли, а оконное — ещё и рамку.</summary>
    private void RememberPlace()
    {
        // Видео во весь экран — не место окна; ещё не показанное из трея окно стоит не так, как будет стоять.
        if (IsIncognito || _closed || _placing || _pageFullScreen || _maximizeOnShow || !AppWindow.IsVisible || _presenter.State == OverlappedPresenterState.Minimized) return;
        var (pos, size) = (AppWindow.Position, AppWindow.Size);
        if (size.Width <= 0 || size.Height <= 0 || pos.X <= -30000) return;
        var place = _isPrimary ? Session.Config.MainWindow ??= new WindowPlace() : _place ??= new WindowPlace();
        place.Maximized = _presenter.State == OverlappedPresenterState.Maximized;
        place.MonitorX = pos.X + size.Width / 2;
        place.MonitorY = pos.Y + size.Height / 2;
        if (!place.Maximized) (place.Left, place.Top, place.Width, place.Height) = (pos.X, pos.Y, size.Width, size.Height);
        if (IsRegular) Session.SaveSoon(); // место окна другого профиля — только в памяти (HandOverWindows)
    }

    // ───────────────────────────── вкладки между запусками ─────────────────────────────

    /// <summary>Вкладку запоминает открытый профиль: на диске и для других устройств.</summary>
    private static bool IsSaved(BrowserTab tab) => tab.Context.IsOpenProfile && IsSaved(tab.Url);
    private static bool IsSaved(string url) => url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || UrlUtil.IsFile(url);

    /// <summary>Дополнительные окна, которые осталось вернуть вслед за основным (<see cref="RestoreWindows"/>).</summary>
    private static List<WindowState> _windowsToRestore = new();

    /// <summary>
    /// Открыли профиль: вкладки основного окна; остальные окна — следом. Запуск со своими аргументами прошлое не возвращает,
    /// но и не теряет: последние вкладки можно открыть через Ctrl+Shift+T.
    /// </summary>
    private void RestoreSession()
    {
        var data = Session.Data;
        // Значки сайтов нужны вкладкам, записям истории и закладкам (иначе иконка закладки пропадала, если сайта нет во вкладках и истории).
        TabIcons.Cleanup(Session.Files, data.Tabs.Where(t => t.Url != UrlUtil.SettingsUrl).Select(t => t.Url).Concat(Session.History.Items.Select(h => h.Url))
            .Concat(Session.Bookmarks.AllLinks().Select(n => n.Url ?? "")));
        _windowsToRestore = new();
        if (!_launchReady && !LaunchOptions.RestoresSession)
        {
            var last = data.Windows.Count > 0 ? data.Windows.SelectMany(w => w.Tabs) : data.Tabs; // в Data.Tabs нет вкладок других профилей
            _closedTabs.AddRange(last.Select(t => OtherProfileTabs.Read(t, Session.Config.Profiles, Session.Profile)).OfType<(ProfileInfo? Owner, string Url)>()
                .Where(t => IsSaved(t.Url)).TakeLast(25).Select(t => (t.Url, WindowContext, t.Owner)));
            RestoreTabs([], -1);
        }
        else if (data.Windows.Count > 0)
        {
            _windowsToRestore = data.Windows.Skip(1).ToList();
            ReturnToPlace(data.Windows);
            RestoreTabs(data.Windows[0].Tabs, data.Windows[0].Active);
        }
        else RestoreTabs(data.Tabs, data.ActiveTab); // данные прежней версии: вкладки всех окон одним списком
    }

    /// <summary>
    /// Возвращает вкладки окна. Сразу загружается только та, что была открыта; остальные — когда их откроют:
    /// запуск не ждёт двадцати страниц, а сайты не получают запросов, которых пользователь не делал.
    /// </summary>
    private void RestoreTabs(List<TabState> tabs, int activeIndex)
    {
        var context = WindowContext;
        BrowserTab? active = null;
        var activeState = tabs.ElementAtOrDefault(activeIndex);
        foreach (var state in tabs)
        {
            if (state.Url == UrlUtil.SettingsUrl)
            {
                if (_settingsTab != null) continue;
                OpenSettings(activate: false);
                if (_settingsTab is { } settings && state.Reaction != null) { settings.Reaction = state.Reaction; _strip.Refresh(settings); }
                if (state == activeState) active = _settingsTab;
                continue;
            }
            if (OtherProfileTabs.Read(state, Session.Config.Profiles, Session.Profile) is not var (other, url) || !IsSaved(url)) continue;
            var seat = new object();
            if ((other == null ? context : OtherProfiles.Enter(other, seat, restoring: true)) is not { } owner) continue;
            var tab = new BrowserTab(owner) { Url = url, Title = state.Title, PendingUrl = url, Reaction = state.Reaction };
            Hold(tab);
            owner.Other?.Leave(seat);
            if (TabRequests.IsId(state.Id)) tab.Id = state.Id!;
            _pages.Children.Add(tab.View);
            _strip.Add(tab, _strip.Tabs.Count);
            if (state == activeState) active = tab;
            _ = RestoreIconAsync(tab);
        }
        // «Сколько угодно» стартовых: единственной стартовой страницы на экране нет — открыта вкладка (последняя или новая стартовая).
        if (active == null && _ui.StartMode == StartTabMode.Multiple)
        {
            if (_strip.Tabs.Count == 0) { OpenStart(focusAddress: false); return; }
            active = _strip.Tabs[^1];
        }
        Activate(active);
    }

    private async Task RestoreIconAsync(BrowserTab tab)
    {
        var icon = await TabIcons.LoadAsync(tab.Context.Store.Files, tab.Url);
        // Страница могла успеть загрузиться и поставить свой значок — он свежее.
        if (icon != null && !tab.Removed && tab.Icon.Source == null) _strip.SetIcon(tab, icon);
    }

    /// <summary>Восстановленную вкладку открыли впервые — пора загрузить её страницу.</summary>
    private void LoadPending(BrowserTab tab)
    {
        if (tab.PendingUrl is not { } url) return;
        tab.PendingUrl = null;
        tab.Loading = true;
        _strip.Refresh(tab);
        tab.Loaded = LoadTabAsync(tab, url);
    }

    /// <summary>При уходе из профиля была открыта вкладка «Настройки» — в следующем профиле открыть её снова.</summary>
    private bool _reopenSettings;

    /// <summary>Вкладки в порядке, в котором их открывали (последняя — открытая сейчас).</summary>
    private readonly List<BrowserTab> _recent = new();

    /// <summary>
    /// Только что закрытые вкладки (адрес и чья), последняя — в конце: Ctrl+Shift+T возвращает тому же владельцу. Other — вкладка другого
    /// профиля: с последней его вкладкой Context кончается, и для возврата профиль открывается заново.
    /// </summary>
    private readonly List<(string Url, TabContext Context, ProfileInfo? Other)> _closedTabs = new();

    private void RememberClosed(BrowserTab tab)
    {
        // Вкладки профиля с паролем помнит только его собственное окно — в памяти, до закрытия.
        if (tab.Context.Other is { } owner && !OtherProfileTabs.CanRemember(owner.Profile) && !IsOther) return;
        if (!tab.Context.Store.KeepsPages || !IsSaved(tab.Url) && !tab.IsSettings) return; // «Настройки» Ctrl+Shift+T тоже возвращает
        _closedTabs.Add((tab.Url, tab.Context, tab.IsSettings ? null : tab.Context.Other?.Profile));
        if (_closedTabs.Count > ClosedTabsMax) _closedTabs.RemoveAt(0);
    }

    private const int ClosedTabsMax = 25;

    private void ReopenClosedTab()
    {
        if (App.IsSwitching) return;
        _closedTabs.RemoveAll(t => t.Other is { } p ? !Session.Config.Profiles.Contains(p) || !OtherProfileTabs.CanOpen(p, Session.Profile, OtherProfiles.IsUnlocked(p.Id)) : t.Context.IsClosed);
        if (_closedTabs.Count == 0) return;
        var (url, context, other) = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);
        if (url == UrlUtil.SettingsUrl) OpenSettings();
        else if (other != null) OpenInOtherProfile(url, other);
        else OpenTab(url, context, activate: true);
    }

    // ───────────────────────────── меню вкладки ─────────────────────────────

    /// <summary>Правый щелчок по вкладке (как ShowTabMenu WPF-версии).</summary>
    private void ShowTabMenu(BrowserTab tab, Windows.Foundation.Point at)
    {
        var items = new List<Look.MenuItem>();
        if (_ui.TabReactions)
        {
            items.Add(new("", false, () => { })
            {
                Row = hide => EmojiPicker.Row(tab.Reaction, emoji => { hide(); SetReaction(tab, emoji); }, () =>
                {
                    hide();
                    // Когда меню уже закрылось: два всплывающих окна сразу WinUI не показывает.
                    DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
                    {
                        if (tab.Removed || tab.Cell.XamlRoot == null) return;
                        EmojiPicker.Show(tab.Cell, new FlyoutShowOptions { Position = at, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft },
                            tab.Reaction, emoji => SetReaction(tab, emoji));
                    });
                }),
            });
            items.Add(Look.MenuItem.Separator);
        }
        var before = items.Count;
        // Как в WPF-версии: звук и автообновление — только у настоящих страниц; у «Настроек» ни звука, ни копии.
        if (!tab.IsSettings && tab.View.CoreWebView2 != null)
        {
            items.Add(new(tab.IsMuted ? L.T("tabs.sound_on") : L.T("tabs.sound_off"), false, () => ToggleTabMute(tab)) { Glyph = tab.IsMuted ? "\uE767" : "\uE74F" });
            items.Add(AutoReloadMenuItem(tab));
        }
        if (items.Count > before) items.Add(Look.MenuItem.Separator);
        if (!tab.IsSettings)
        {
            items.Add(new(L.T("tabs.duplicate"), false, () => OpenTab(tab.Url, tab.Context, activate: true, after: tab)) { Glyph = "\uE8C8" });
            if (NextMonitor() != null)
                items.Add(new(L.T("tabs.move_to_monitor"), false, () => MoveTabToOtherMonitor(tab)) { Glyph = "\uE7F4" });
            items.Add(Look.MenuItem.Separator);
        }
        if (_strip.Tabs.Count > 1)
            items.Add(new(L.T("tabs.close_others"), false, () => CloseTabs(keep: tab)) { Glyph = "" });
        items.Add(new(L.T("tabs.close_all"), false, () => CloseTabs(keep: null)) { Glyph = "" });
        Look.Menu(items).ShowAt(tab.Cell, new FlyoutShowOptions { Position = at, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
    }

    /// <summary>Поставить на вкладку смайлик; тот же ещё раз — убрать.</summary>
    private void SetReaction(BrowserTab tab, string emoji)
    {
        if (tab.Removed) return;
        if (tab.Reaction == emoji) tab.Reaction = null;
        else
        {
            tab.Reaction = emoji;
            EmojiList.Use(Session.Config.RecentEmoji, emoji);
        }
        Host(tab)._strip.Refresh(tab);
        Session.SaveSoon();
    }

    private void CloseTabs(BrowserTab? keep)
    {
        if (keep != null && keep.Removed) return;
        Activate(keep);
        foreach (var tab in _strip.Tabs.Where(t => t != keep).ToList()) CloseTab(tab);
    }

    // ───────────────────────────── профили ─────────────────────────────

    public void ShowProfileBadge(ProfileInfo profile)
    {
        _profileBadge.Children.Clear();
        if (IsIncognito)
        {
            _profileBadge.Children.Add(IncognitoMask.Badge(22));
            _profileButton.Visibility = Visibility.Visible;
            return;
        }
        // В окне другого профиля — он сам, какой бы ни открывали в обычных.
        _profileBadge.Children.Add(ProfileBadge.Create(IsOther ? WindowContext.Profile! : profile, 22));
        if (!IsOther) _profileBadge.Children.Add(_syncRing);
        _profileButton.Visibility = Visibility.Visible;
    }

    private void ShowProfileMenu()
    {
        Hint.HideNow();
        Look.Menu(ProfileMenuItems(), closed: () => _syncMenuGlyph = null, inside: true).ShowAt(_profileButton, new FlyoutShowOptions
        {
            Placement = _ui.ShowSidebarPanel ? FlyoutPlacementMode.BottomEdgeAlignedLeft : FlyoutPlacementMode.BottomEdgeAlignedRight,
        });
    }

    /// <summary>
    /// Правая кнопка на табло: вместо меню страницы — меню профиля и версия программы. У поля ввода, выделенного текста и
    /// ссылки остаётся обычное меню (вставить, копировать, открыть). false — меню не наше, его строит <see cref="PageMenu"/>.
    /// </summary>
    private bool TryShowTabloMenu(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, FrameworkElement? view)
    {
        try
        {
            if (view?.XamlRoot == null || !TabloPage.IsPage(cw.Source)) return false;
            var target = e.ContextMenuTarget;
            if (target.IsEditable || target.HasSelection || target.HasLinkUri) return false;
            var at = PageMenu.Place(e, view);
            e.Handled = true;
            // Не изнутри события движка: он ждёт ответа.
            DispatcherQueue.TryEnqueue(() =>
            {
                if (view.XamlRoot == null) return;
                Hint.HideNow();
                var items = ProfileMenuItems();
                items.Add(Look.MenuItem.Separator);
                items.Add(new(L.T("app.version", ("version", ErrorConsent.Version)), false, () => { }) { Glyph = "\uE946", Enabled = false });
                Look.Menu(items, closed: () => _syncMenuGlyph = null, inside: true)
                    .ShowAt(view, new FlyoutShowOptions { Position = at, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
            });
            return true;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return false;
        }
    }

    /// <summary>Профили, синхронизация, настройки, уведомления, история: меню кнопки профиля и меню табло.</summary>
    private List<Look.MenuItem> ProfileMenuItems()
    {
        var items = Session.Config.Profiles.Select(p => new Look.MenuItem(
            ProfileSealing.IsBusy(p) ? L.T("profiles.menu.saving", ("name", p.Name)) : p.Name, p == WindowContext.Profile && !IsIncognito, () =>
            {
                if (!IsOther || p != WindowContext.Profile) _ = ChooseProfileAsync(p, showRegular: !IsRegular); // это окно и так его
            })
        {
            RightClick = () => ShowProfileItemMenu(p),
            Icon = ProfileBadge.Create(p, 16),
            // Как подсказки значков в WPF-версии: что значат галочка и замок
            Tip = string.Join(", ", new[] { p == Session.Profile ? L.T("profiles.menu.open_now") : null, p.HasPassword ? L.T("profiles.menu.has_password") : null }.Where(t => t != null)) is { Length: > 0 } tip ? tip : null,
            Mark = p.HasPassword ? "" : null,
        }).ToList();
        // Сразу после основного: отделяет его от остальных.
        var main = Session.Config.Profiles.FindIndex(p => p.IsDefault);
        items.Insert(main + 1, new(L.T("incognito.mode"), IsIncognito, () => OpenIncognito(this))
        {
            Icon = IncognitoMask.Badge(16), Keys = "Ctrl+Shift+N", Tip = L.T("incognito.menu_tip"),
        });
        items.Add(Look.MenuItem.Separator);
        if (IsIncognito)
        {
            items.Add(new(L.T("settings.title"), false, () => OpenSettings()) { Glyph = "\uE713" });
            return items;
        }
        // Синхронизация (если включена), настройки, уведомления и история доступны отсюда всегда — даже когда их кнопки убраны (ShowQuickButtons).
        // Панель открывается, когда меню уже закрылось: закрываясь, оно возвращает фокус прежнему элементу.
        Action Later(Action open) => () => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => open());
        if (IsOther) // синхронизация и уведомления — открытого профиля
        {
            items.Add(new(L.T("settings.title"), false, () => OpenSettings()) { Glyph = "\uE713" });
            items.Add(new(L.T("history.title"), false, Later(ToggleHistory)) { Glyph = "\uE81C", Keys = "Ctrl+H" });
            return items;
        }
        if (SyncHub.Phase != SyncPhase.Off) items.Add(SyncMenuItem(Later(ToggleSyncPopup)));
        items.Add(new(L.T("settings.title"), false, () => OpenSettings()) { Glyph = "\uE713" });
        items.Add(new(L.T("notifications.title"), false, Later(ToggleNotifyPanel)) { Glyph = _bellGlyph.Glyph, Tip = DndStatus() });
        items.Add(new(L.T("history.title"), false, Later(ToggleHistory)) { Glyph = "\uE81C", Keys = "Ctrl+H" });
        return items;
    }

    /// <summary>Уходим из профиля: все его страницы закрываются. Вкладки к этому моменту уже сохранены (Session.Close).</summary>
    public void CloseProfile()
    {
        // Профиль сменили или задали ему пароль из настроек — в новом профиле они остаются открытыми (как в WPF-версии).
        _reopenSettings = _active is { IsSettings: true };
        var home = _home;
        _home = null;
        ForgetFrame();
        _history?.Hide();
        HideSuggestions();
        CloseBookmarkPanels();
        _downloadsPanel?.Hide();
        _notifyPanel?.Hide();
        _notifier?.CloseAll();
        _notifier?.LoadHistory([]);
        _dialogs?.Dismiss();
        if (_isPrimary) PageWindow.CloseAll(TabContext.Open); // окна страниц инкогнито остаются
        CloseSiteDataView();
        StopExtensions();
        Icons.Reset();
        _recent.Clear();
        _closedTabs.Clear();
        Activate(null);
        foreach (var tab in _strip.Tabs.ToList()) RemoveTab(tab);
        if (home == null) return;
        _pages.Children.Remove(home);
        try { home.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Сочетание из настроек, например «Alt+S».</summary>
    private static (VirtualKeyModifiers Modifiers, VirtualKey Key)? ParseHotkey(string? text)
    {
        var mods = VirtualKeyModifiers.None;
        VirtualKey? key = null;
        foreach (var part in (text ?? "").Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            switch (part.ToLowerInvariant())
            {
                case "ctrl": mods |= VirtualKeyModifiers.Control; break;
                case "alt": mods |= VirtualKeyModifiers.Menu; break;
                case "shift": mods |= VirtualKeyModifiers.Shift; break;
                case "win": mods |= VirtualKeyModifiers.Windows; break;
                default:
                    if (Enum.TryParse<VirtualKey>(part.Length == 1 && char.IsDigit(part[0]) ? "Number" + part : part, true, out var k)) key = k;
                    break;
            }
        }
        return key is { } kk && mods != VirtualKeyModifiers.None ? (mods, kk) : null;
    }
}
