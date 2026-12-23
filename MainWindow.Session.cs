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

    /// <summary>Монитор по номеру из настроек и «--monitor N»: 1 — самый левый, 0 — основной; такого нет — null.</summary>
    internal static Native.Monitor? MonitorByNumber(int number)
    {
        var list = NumberedMonitors();
        if (number == 0) return list.FirstOrDefault(m => m.IsPrimary) ?? list.FirstOrDefault();
        return number >= 1 && number <= list.Count ? list[number - 1] : null;
    }

    /// <summary>
    /// Куда поставить основное окно при запуске: аргумент --monitor или своё окно раскладки --window (--window-per-monitor — основной монитор), иначе настройка
    /// «Где открывать окно браузера»; обычно — развёрнутым на основном мониторе. Запуск в трей на это не влияет:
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
            else if (_ui.WindowMonitor == WindowMonitorMode.Remember && Session.Config.MainWindow is { } place)
            {
                // Оконный размер возвращается как был, если тот монитор всё ещё подключён.
                if (place is { Maximized: false, Width: > 200, Height: > 150 } && At(place.Left + 40, place.Top + 20) != null)
                {
                    AppWindow.MoveAndResize(new RectInt32(place.Left, place.Top, place.Width, place.Height));
                    return;
                }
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
            if (StartsInTray) _maximizeOnShow = true;
            else _presenter.Maximize();
        }
        finally { _placing = false; }
    }

    /// <summary>Запоминает, где окно: монитор, развёрнуто ли, а оконное — ещё и рамку.</summary>
    private void RememberPlace()
    {
        // Место помнит только основное окно: дополнительные не должны перезаписывать «там, где закрыли».
        if (!_isPrimary || _placing || !AppWindow.IsVisible || _presenter.State == OverlappedPresenterState.Minimized) return;
        var (pos, size) = (AppWindow.Position, AppWindow.Size);
        if (size.Width <= 0 || size.Height <= 0 || pos.X <= -30000) return;
        var place = Session.Config.MainWindow ??= new WindowPlace();
        place.Maximized = _presenter.State == OverlappedPresenterState.Maximized;
        place.MonitorX = pos.X + size.Width / 2;
        place.MonitorY = pos.Y + size.Height / 2;
        if (!place.Maximized) (place.Left, place.Top, place.Width, place.Height) = (pos.X, pos.Y, size.Width, size.Height);
        Session.SaveSoon();
    }

    // ───────────────────────────── вкладки между запусками ─────────────────────────────

    private static bool IsSaved(BrowserTab tab) => IsSaved(tab.Url);
    private static bool IsSaved(string url) => url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || UrlUtil.IsFile(url);

    /// <summary>
    /// Возвращает вкладки профиля. Сразу загружается только та, что была открыта; остальные — когда их откроют:
    /// запуск не ждёт двадцати страниц, а сайты не получают запросов, которых пользователь не делал.
    /// </summary>
    private void RestoreTabs()
    {
        var files = Session.Files;
        BrowserTab? active = null;
        var saved = Session.Data.Tabs.Where(t => IsSaved(t.Url) || t.Url == UrlUtil.SettingsUrl).ToList();
        var activeState = Session.Data.Tabs.ElementAtOrDefault(Session.Data.ActiveTab);
        foreach (var state in saved)
        {
            if (state.Url == UrlUtil.SettingsUrl)
            {
                if (_settingsTab != null) continue;
                OpenSettings(activate: false);
                if (state == activeState) active = _settingsTab;
                continue;
            }
            var tab = new BrowserTab { Url = state.Url, Title = state.Title, PendingUrl = state.Url };
            _pages.Children.Add(tab.View);
            _strip.Add(tab, _strip.Tabs.Count);
            if (state == activeState) active = tab;
            _ = RestoreIconAsync(tab, files);
        }
        // Значки сайтов нужны вкладкам, записям истории и закладкам (иначе иконка закладки пропадала, если сайта нет во вкладках и истории).
        TabIcons.Cleanup(files, saved.Where(t => t.Url != UrlUtil.SettingsUrl).Select(t => t.Url).Concat(Session.History.Items.Select(h => h.Url))
            .Concat(Session.Bookmarks.AllLinks().Select(n => n.Url ?? "")));
        // «Сколько угодно» стартовых: единственной стартовой страницы на экране нет — открыта вкладка (последняя или новая стартовая).
        if (active == null && _ui.StartMode == StartTabMode.Multiple)
        {
            if (_strip.Tabs.Count == 0) { OpenStart(); return; }
            active = _strip.Tabs[^1];
        }
        Activate(active);
    }

    private async Task RestoreIconAsync(BrowserTab tab, ProfileFiles? files)
    {
        var icon = await TabIcons.LoadAsync(files, tab.Url);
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

    /// <summary>Только что закрытые вкладки (адреса), последняя — в конце: Ctrl+Shift+T возвращает.</summary>
    private readonly List<string> _closedTabs = new();

    private void RememberClosed(BrowserTab tab)
    {
        if (!IsSaved(tab) && !tab.IsSettings) return; // «Настройки» Ctrl+Shift+T тоже возвращает
        _closedTabs.Add(tab.Url);
        if (_closedTabs.Count > 25) _closedTabs.RemoveAt(0);
    }

    private void ReopenClosedTab()
    {
        if (_closedTabs.Count == 0) return;
        var url = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);
        if (url == UrlUtil.SettingsUrl) OpenSettings();
        else OpenTab(url, activate: true);
    }

    // ───────────────────────────── меню вкладки ─────────────────────────────

    /// <summary>Правый щелчок по вкладке (как ShowTabMenu WPF-версии).</summary>
    private void ShowTabMenu(BrowserTab tab, Windows.Foundation.Point at)
    {
        var items = new List<Look.MenuItem>();
        // Как в WPF-версии: звук и автообновление — только у настоящих страниц; у «Настроек» ни звука, ни копии.
        if (!tab.IsSettings && tab.View.CoreWebView2 != null)
        {
            items.Add(new(tab.IsMuted ? "Включить звук" : "Выключить звук", false, () => ToggleTabMute(tab)) { Glyph = tab.IsMuted ? "\uE767" : "\uE74F" });
            items.Add(AutoReloadMenuItem(tab));
        }
        if (items.Count > 0) items.Add(Look.MenuItem.Separator);
        if (!tab.IsSettings)
        {
            items.Add(new("Дублировать вкладку", false, () => OpenTab(tab.Url, activate: true, after: tab)) { Glyph = "\uE8C8" });
            if (NextMonitor() != null)
                items.Add(new("Перенести на другой монитор", false, () => MoveTabToOtherMonitor(tab)) { Glyph = "\uE7F4" });
            items.Add(Look.MenuItem.Separator);
        }
        if (_strip.Tabs.Count > 1)
            items.Add(new("Закрыть все вкладки, кроме этой", false, () => CloseTabs(keep: tab)) { Glyph = "" });
        items.Add(new("Закрыть все вкладки", false, () => CloseTabs(keep: null)) { Glyph = "" });
        Look.Menu(items).ShowAt(tab.Cell, new FlyoutShowOptions { Position = at, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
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
        _profileBadge.Children.Add(ProfileBadge.Create(profile, 22));
        _profileButton.Visibility = Visibility.Visible;
    }

    private void ShowProfileMenu()
    {
        Hint.HideNow();
        var sealing = ProfileSealing.PendingIds.ToHashSet();
        var items = Session.Config.Profiles.Select(p => new Look.MenuItem(
            sealing.Contains(p.Id) ? p.Name + " — сохраняется…" : p.Name, p == Session.Profile, () => _ = App.SwitchProfileAsync(p))
        {
            Icon = ProfileBadge.Create(p, 16),
            // Как подсказки значков в WPF-версии: что значат галочка и замок
            Tip = string.Join(", ", new[] { p == Session.Profile ? "Открыт сейчас" : null, p.HasPassword ? "С паролем" : null }.Where(t => t != null)) is { Length: > 0 } tip ? tip : null,
            Mark = p.HasPassword ? "" : null,
        }).ToList();
        items.Add(Look.MenuItem.Separator);
        items.Add(new("Управление профилями…", false, () => { OpenSettings(); _settingsPage?.ShowProfilesPage(); }) { Glyph = "\uE713" });
        Look.Menu(items).ShowAt(_profileButton, new FlyoutShowOptions
        {
            Placement = _ui.ShowSidebarPanel ? FlyoutPlacementMode.BottomEdgeAlignedLeft : FlyoutPlacementMode.BottomEdgeAlignedRight,
        });
    }

    /// <summary>Уходим из профиля: все его страницы закрываются. Вкладки к этому моменту уже сохранены (Session.Close).</summary>
    public void CloseProfile()
    {
        // Профиль сменили или задали ему пароль из настроек — в новом профиле они остаются открытыми (как в WPF-версии).
        _reopenSettings = _active is { IsSettings: true };
        var home = _home;
        _home = null;
        ResetFrame();
        _history?.Hide();
        HideSuggestions();
        CloseBookmarkPanels();
        _downloadsPanel?.Hide();
        _notifyPanel?.Hide();
        _notifier?.CloseAll();
        _notifier?.LoadHistory([]);
        _dialogs?.Dismiss();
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
