using Microsoft.Web.WebView2.Core;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls.Primitives;
using Windows.Graphics;
using Windows.System;

namespace MyBrowser.Next;

// Plan stage 4: what the window remembers between launches (place, tabs), profiles and the tab menu.
public sealed partial class MainWindow
{
    // ───────────────────────────── window place ─────────────────────────────

    private bool _placing;

    /// <summary>Monitors in left-to-right order — the numbers are the same as in the WPF version's settings.</summary>
    internal static List<Native.Monitor> NumberedMonitors() =>
        Native.Monitors().OrderBy(m => m.Bounds.Left).ThenBy(m => m.Bounds.Top).ToList();

    /// <summary>Start in tray: the window has not been shown yet, and it must be maximized — on the first show (<see cref="BringToFront"/>).</summary>
    private bool _maximizeOnShow;

    /// <summary>Start minimized to tray: by setting, if launch arguments (--monitor, --window, --window-per-monitor, addresses) do not ask for a window at once.</summary>
    internal static bool StartsInTray => Session.Ui.StartInTray && !LaunchOptions.Current.ForcesShow;

    /// <summary>The primary window is not shown at start: start in tray, or it was closed by the cross leaving other windows (they return without it).</summary>
    internal static bool StartsHidden => StartsInTray
        || (Session.Config is { MainWindowAway: true, SeveralWindows: true } && LaunchOptions.RestoresSession && !LaunchOptions.Current.ForcesShow);

    /// <summary>Monitor by the number from settings and "--monitor N": 1 — leftmost, 0 — primary; no such one — null.</summary>
    internal static Native.Monitor? MonitorByNumber(int number)
    {
        var list = NumberedMonitors();
        if (number == 0) return list.FirstOrDefault(m => m.IsPrimary) ?? list.FirstOrDefault();
        return number >= 1 && number <= list.Count ? list[number - 1] : null;
    }

    /// <summary>
    /// Where to put the primary window at start: the --monitor argument or its window of the --window layout (--window-per-monitor — the primary monitor), otherwise the setting
    /// "Where to open the browser window"; usually maximized on the primary monitor. Several windows are being restored — where it was. Start in tray does not affect this:
    /// the window frame is already on the right monitor, and from the tray the window is maximized there.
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
                target = MonitorByNumber(Math.Max(1, _ui.WindowMonitorNumber)); // disconnected — the primary one
            target ??= monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
            if (target != null)
            {
                var work = target.Work;
                int w = Math.Min((int)(1280 * target.Scale), work.Width - 40), h = Math.Min((int)(820 * target.Scale), work.Height - 40);
                AppWindow.MoveAndResize(new RectInt32(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 2, w, h));
            }
            // Maximizing shows the window by itself: on start in tray an empty black window flashed. So we maximize on first show.
            if (StartsHidden) _maximizeOnShow = true;
            else _presenter.Maximize();
        }
        finally { _placing = false; }
    }

    /// <summary>The frame the window is being placed in now: on a monitor with a different scale Windows changes its size, and it must be restored (DpiGuard).</summary>
    private Native.RECT? _placingRect;

    /// <summary>A restored (not maximized) window goes where it was, same size; false — it was maximized or that monitor is disconnected.</summary>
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

    /// <summary>Place of an extra window; the primary one's is in shared settings (needed before a profile opens).</summary>
    private WindowPlace? _place;

    /// <summary>Remembers where the window is: monitor, whether maximized, and for a restored one the frame too.</summary>
    private void RememberPlace()
    {
        // Full-screen video is not the window place; a window not yet shown from tray is not positioned as it will be.
        if (IsIncognito || _closed || _placing || _pageFullScreen || _maximizeOnShow || !AppWindow.IsVisible || _presenter.State == OverlappedPresenterState.Minimized) return;
        var (pos, size) = (AppWindow.Position, AppWindow.Size);
        if (size.Width <= 0 || size.Height <= 0 || pos.X <= -30000) return;
        var place = _isPrimary ? Session.Config.MainWindow ??= new WindowPlace() : _place ??= new WindowPlace();
        place.Maximized = _presenter.State == OverlappedPresenterState.Maximized;
        place.MonitorX = pos.X + size.Width / 2;
        place.MonitorY = pos.Y + size.Height / 2;
        if (!place.Maximized) (place.Left, place.Top, place.Width, place.Height) = (pos.X, pos.Y, size.Width, size.Height);
        if (IsRegular) Session.SaveSoon(); // another profile's window place is kept only in memory (HandOverWindows)
    }

    // ───────────────────────────── tabs between launches ─────────────────────────────

    /// <summary>The open profile remembers the tab: on disk and for other devices.</summary>
    private static bool IsSaved(BrowserTab tab) => tab.Context.IsOpenProfile && IsSaved(tab.Url);
    private static bool IsSaved(string url) => url.StartsWith("http", StringComparison.OrdinalIgnoreCase) || UrlUtil.IsFile(url);

    /// <summary>Extra windows still to be restored after the primary one (<see cref="RestoreWindows"/>).</summary>
    private static List<WindowState> _windowsToRestore = new();

    /// <summary>
    /// A profile was opened: the primary window's tabs; other windows follow. A launch with its own arguments does not restore the past,
    /// but does not lose it either: the last tabs can be opened with Ctrl+Shift+T.
    /// </summary>
    private void RestoreSession()
    {
        var data = Session.Data;
        // Site icons are needed by tabs, history entries and bookmarks (otherwise a bookmark icon vanished if the site was in neither tabs nor history).
        TabIcons.Cleanup(Session.Files, data.Tabs.Where(t => t.Url != UrlUtil.SettingsUrl).Select(t => t.Url).Concat(Session.History.Items.Select(h => h.Url))
            .Concat(Session.Bookmarks.AllLinks().Select(n => n.Url ?? "")));
        _windowsToRestore = new();
        if (!_launchReady && !LaunchOptions.RestoresSession)
        {
            var last = data.Windows.Count > 0 ? data.Windows.SelectMany(w => w.Tabs) : data.Tabs; // Data.Tabs has no tabs of other profiles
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
        else RestoreTabs(data.Tabs, data.ActiveTab); // data of the previous version: tabs of all windows in one list
    }

    /// <summary>
    /// Restores the window tabs. Only the one that was open loads at once; the rest when opened:
    /// start does not wait for twenty pages, and sites get no requests the user did not make.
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
        // "Any number" of start pages: there is no single start page on screen — a tab is open (the last one or a new start one).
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
        // The page may already have loaded and set its icon — it is fresher.
        if (icon != null && !tab.Removed && tab.Icon.Source == null) _strip.SetIcon(tab, icon);
    }

    /// <summary>A restored tab is opened for the first time — time to load its page.</summary>
    private void LoadPending(BrowserTab tab)
    {
        if (tab.PendingUrl is not { } url) return;
        tab.PendingUrl = null;
        tab.Loading = true;
        _strip.Refresh(tab);
        tab.Loaded = LoadTabAsync(tab, url);
    }

    /// <summary>The "Settings" tab was open when leaving the profile — open it again in the next profile.</summary>
    private bool _reopenSettings;

    /// <summary>Tabs in the order they were opened (the last is open now).</summary>
    private readonly List<BrowserTab> _recent = new();

    /// <summary>
    /// Recently closed tabs (address and owner), the last at the end: Ctrl+Shift+T returns to the same owner. Other — a tab of another
    /// profile: with its last tab the Context ends, and for the return the profile is opened again.
    /// </summary>
    private readonly List<(string Url, TabContext Context, ProfileInfo? Other)> _closedTabs = new();

    private void RememberClosed(BrowserTab tab)
    {
        // Tabs of a password-protected profile are remembered only by its own window — in memory, until closed.
        if (tab.Context.Other is { } owner && !OtherProfileTabs.CanRemember(owner.Profile) && !IsOther) return;
        if (!tab.Context.Store.KeepsPages || !IsSaved(tab.Url) && !tab.IsSettings) return; // Ctrl+Shift+T returns "Settings" too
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

    // ───────────────────────────── tab menu ─────────────────────────────

    /// <summary>Right click on a tab (like ShowTabMenu of the WPF version).</summary>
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
                    // After the menu has closed: WinUI does not show two popups at once.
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
        // As in the WPF version: sound and auto-reload only for real pages; "Settings" has neither sound nor duplicate.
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

    /// <summary>Put an emoji on the tab; the same one again removes it.</summary>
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

    // ───────────────────────────── profiles ─────────────────────────────

    public void ShowProfileBadge(ProfileInfo profile)
    {
        _profileBadge.Children.Clear();
        if (IsIncognito)
        {
            _profileBadge.Children.Add(IncognitoMask.Badge(22));
            _profileButton.Visibility = Visibility.Visible;
            return;
        }
        // In another profile's window — that profile, whichever is opened in regular ones.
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
    /// Right button on the tablo: the profile menu and program version instead of the page menu. Input fields, selected text and
    /// links keep the ordinary menu (paste, copy, open). false — not our menu, <see cref="PageMenu"/> builds it.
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
            // Not from inside an engine event: it waits for an answer.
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

    /// <summary>Profiles, sync, settings, notifications, history: the profile button menu and the tablo menu.</summary>
    private List<Look.MenuItem> ProfileMenuItems()
    {
        var items = Session.Config.Profiles.Select(p => new Look.MenuItem(
            ProfileSealing.IsBusy(p) ? L.T("profiles.menu.saving", ("name", p.Name)) : p.Name, p == WindowContext.Profile && !IsIncognito, () =>
            {
                if (!IsOther || p != WindowContext.Profile) _ = ChooseProfileAsync(p, showRegular: !IsRegular); // this window is its already
            })
        {
            Context = ProfileItemMenu(p),
            Icon = ProfileBadge.Create(p, 16),
            // Like icon tooltips in the WPF version: what the check mark and lock mean
            Tip = string.Join(", ", new[] { p == Session.Profile ? L.T("profiles.menu.open_now") : null, p.HasPassword ? L.T("profiles.menu.has_password") : null }.Where(t => t != null)) is { Length: > 0 } tip ? tip : null,
            Mark = p.HasPassword ? "" : null,
        }).ToList();
        // Right after the main one: separates it from the rest.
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
        // Sync (if enabled), settings, notifications and history are always reachable from here — even when their buttons are removed (ShowQuickButtons).
        // The panel opens when the menu has closed: closing, it returns focus to the previous element.
        Action Later(Action open) => () => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => open());
        if (IsOther) // sync and notifications belong to the open profile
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

    /// <summary>Leaving the profile: all its pages close. Tabs are already saved by now (Session.Close).</summary>
    public void CloseProfile()
    {
        // The profile was changed or given a password from settings — in the new profile they stay open (as in the WPF version).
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
        if (_isPrimary) PageWindow.CloseAll(TabContext.Open); // incognito page windows stay
        CloseSiteDataView();
        _areaPicker?.Cancel();
        _lens?.Close();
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

    /// <summary>A shortcut from settings, e.g. "Alt+S".</summary>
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
