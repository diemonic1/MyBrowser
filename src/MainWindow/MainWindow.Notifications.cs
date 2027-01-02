using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

// Plan stage 8: site notifications and the tray. Notification windows and sound — Notifier.cs and ToastWindow.cs, the bell with history and
// "do not disturb" — NotifyPanel.cs, tray icon — TrayIcon.cs. Here: hooking up pages (apps — a substituted
// Notification API, tabs — the engine's NotificationReceived), "do not disturb", the unread counter notification, the tray.
public sealed partial class MainWindow
{
    private Notifier _notifier = null!;
    private TrayIcon _tray = null!;
    private Grid _bellButton = null!;
    private FontIcon _bellGlyph = null!;
    private NotifyPanel _notifyPanel = null!;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _dndTimer;

    private static readonly Dictionary<string, (int Badge, DateTime FirstSeenUtc)> _badgeSeen = new();
    private static readonly Dictionary<string, DateTime> _lastSiteNotice = new();
    /// <summary>One client for all avatars: a new one per notification means a new connection and extra sockets.</summary>
    private static readonly System.Net.Http.HttpClient AvatarHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    private bool IsDnd => Session.Config.DndUntilUtc is { } until && until > DateTime.UtcNow;
    private DateTime? DndUntil => IsDnd ? Session.Config.DndUntilUtc : null;

    /// <summary>"Do not disturb" choices — the same as in notification settings. Off is the choice that turns the mode off.</summary>
    public static IEnumerable<(string Text, bool Off, Func<DateTime?> Until)> DndOptions()
    {
        yield return (L.T("dnd.off"), true, () => null);
        yield return (L.T("dnd.minutes_30"), false, () => DateTime.UtcNow.AddMinutes(30));
        yield return (L.T("dnd.hour"), false, () => DateTime.UtcNow.AddHours(1));
        yield return (L.T("dnd.until_morning"), false, () =>
        {
            var now = DateTime.Now;
            return (now.Hour < 9 ? now.Date.AddHours(9) : now.Date.AddDays(1).AddHours(9)).ToUniversalTime();
        });
        yield return (L.T("dnd.until_turned_off"), false, () => DateTime.MaxValue);
    }

    private string DndStatus()
    {
        if (!IsDnd) return L.T("dnd.status_off");
        return Session.Config.DndUntilUtc == DateTime.MaxValue
            ? L.T("dnd.status_until_turned_off")
            : L.T("dnd.status_until", ("time", L.Date(Session.Config.DndUntilUtc!.Value.ToLocalTime(), "HH:mm")));
    }

    // ───────────────────────────── layout ─────────────────────────────

    /// <summary>The bell on the sidebar; called from BuildSidebar.</summary>
    private Grid BuildBellButton()
    {
        _bellButton = Look.IconButton("", 38, 34, 15, "", ToggleNotifyPanel);
        _bellGlyph = (FontIcon)_bellButton.Children[^1];
        _bellButton.HorizontalAlignment = HorizontalAlignment.Center;
        Hint.Attach(_bellButton, () => L.T("notifications.button_tip", ("status", DndStatus())), this, () => SideHint);
        return _bellButton;
    }

    /// <summary>Notifications, their history, the tray. Called from BuildOverlays, when the layers above the page exist.</summary>
    private void BuildNotifyOverlay()
    {
        if (_isPrimary)
        {
            Images.FromDataUrl = DecodeDataUrl;
            _notifier = new Notifier(() => _ui, () => IsDnd, SetDnd);
            _notifier.HistoryChanged += Session.SaveSoon;
            Session.Notifications = () => _notifier.History.ToList();
            Site.MuteAudio = () => IsDnd;
            Site.NotificationPosted += OnAppNotification;
            BackgroundProfiles.Notified += OnBackgroundNotification;
        }
        else _notifier = Primary!._notifier; // one per program; the history on the bell is of the window's profile

        _notifyPanel = new NotifyPanel(this, () => _owner?.Other?.Notifications ?? _notifier.History, () =>
        {
            if (_owner?.Other is { } other) ClosedNotifications.Clear(other);
            else _notifier.ClearHistory();
        }, DndStatus, () => IsDnd, SetDnd, r =>
        {
            if (_owner?.Other is { } profile) // its apps are not running here: the app's site opens in a tab
            {
                if (profile.AppUrl(r.SiteId) is { Length: > 0 } url) OpenTab(url, WindowContext, activate: true, after: _active);
                return;
            }
            if (FindSite(r.SiteId) is { } site) OpenFromNotification(site, null);
        });
        Grid.SetRow(_notifyPanel, 3);
        Grid.SetColumn(_notifyPanel, 1);
        Root.Children.Add(_notifyPanel);
        UpdateBell();
        if (!_isPrimary) AppWindow.Closing += (_, e) => { if (AsksBeforeClose()) e.Cancel = true; };
        if (!_isPrimary) return;

        // "Do not disturb" ended by itself — the sound returns, the bell is redrawn.
        _dndTimer = DispatcherQueue.CreateTimer();
        _dndTimer.Interval = TimeSpan.FromSeconds(15);
        _dndTimer.Tick += (_, _) =>
        {
            if (Session.Config.DndUntilUtc != null && !IsDnd) SetDnd(null);
        };
        _dndTimer.Start();

        _tray = new TrayIcon();
        _tray.SetVisible(!_ui.HideTrayIcon);
        _tray.OpenRequested += BringToFront;
        _tray.SettingsRequested += () => OpenSettings();
        _tray.ExitRequested += AskAndExit;
        Closed += (_, _) =>
        {
            Site.NotificationPosted -= OnAppNotification;
            BackgroundProfiles.Notified -= OnBackgroundNotification;
            _dndTimer?.Stop();
            _notifier.CloseAll();
            _tray.Dispose();
        };

        // "Close to tray": the cross hides the window, the program keeps running. Other browser windows are open — the primary one (it holds
        // apps and the tray) is only hidden too; when the last of them closes, the program closes (OnSecondaryClosed).
        // Alt+F4 and closing from the taskbar arrive here; the cross and "Close window" go to RequestClose (Windows App SDK does not report
        // closing from code with this event — so the program exited although "close to tray" was chosen).
        AppWindow.Closing += (_, e) =>
        {
            if (HideInsteadOfClose()) { e.Cancel = true; return; }
            // The primary window is being closed (cross without "to tray", Alt+F4) — that is exit: the window stays while a password-protected profile
            // is written and encrypted, and the exit itself closes it (like OnClosing → ExitApp in the WPF version).
            if (_isPrimary && !App.IsExiting)
            {
                e.Cancel = true;
                AskAndExit();
            }
        };
    }

    /// <summary>
    /// The primary window is hidden instead of closed on the cross: by the "close to tray" setting or because other windows are open.
    /// Returns true if the window stayed: hidden, or asking about an unfinished download.
    /// </summary>
    /// <param name="asked">The incognito download question was already asked.</param>
    private bool HideInsteadOfClose(bool asked = false)
    {
        if (!_isPrimary || App.IsExiting) return false;
        var othersOpen = All.Any(w => !w._isPrimary && (w.AppWindow.IsVisible || w._inTray));
        if (!_ui.CloseToTray && !othersOpen) return false;
        // Without "to tray" the window is closed for the person, and so are its incognito tabs: hidden, they would hold the session and its data.
        if (!_ui.CloseToTray && !asked && AsksBefore(IncognitoTabs, () => { if (!HideInsteadOfClose(asked: true)) App.ExitApp(); })) return true;
        _closedAway = !_ui.CloseToTray;
        HideToTray();
        if (_closedAway) CloseIncognitoTabs();
        return true;
    }

    /// <summary>Window cross and the "Close window" item: the primary one goes to tray by setting, an extra one closes.</summary>
    private void RequestClose()
    {
        if (HideInsteadOfClose()) return;
        if (_isPrimary) AskAndExit(); // exit itself waits for the password-protected profile encryption and closes windows
        else if (!AsksBeforeClose()) Close();
    }

    private static object? DecodeDataUrl(string? url)
    {
        if (string.IsNullOrEmpty(url) || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return null;
        var comma = url.IndexOf(',');
        if (comma < 0) return null;
        try
        {
            var bytes = url.AsSpan(0, comma).Contains(";base64", StringComparison.OrdinalIgnoreCase)
                ? Convert.FromBase64String(url[(comma + 1)..])
                : System.Text.Encoding.UTF8.GetBytes(Uri.UnescapeDataString(url[(comma + 1)..]));
            var stream = new InMemoryRandomAccessStream();
            using (var writer = new DataWriter(stream.GetOutputStreamAt(0)))
            {
                writer.WriteBytes(bytes);
                writer.StoreAsync().AsTask().GetAwaiter().GetResult();
                writer.DetachStream();
            }
            stream.Seek(0);
            var image = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
            image.SetSource(stream);
            return image;
        }
        catch { return null; } // not an image (svg etc.)
    }

    // ───────────────────────────── do not disturb, bell ─────────────────────────────

    private void ToggleNotifyPanel()
    {
        if (IsIncognito) return; // no notification history
        if (_notifyPanel.IsOpen)
        {
            _notifyPanel.Hide();
            return;
        }
        if (_owner?.Other is { LiveHistory: null })
        {
            _ = WhenReadAsync(() => { if (!_notifyPanel.IsOpen) ToggleNotifyPanel(); });
            return;
        }
        CloseOverlays();
        _notifyPanel.Anchor = _ui.ShowQuickButtons ? _bellButton : _profileButton;
        _notifyPanel.AtRight = !_ui.ShowSidebarPanel;
        _notifyPanel.Show();
    }

    public void SetDnd(DateTime? untilUtc)
    {
        Session.Config.DndUntilUtc = untilUtc;
        Session.SaveSoon();
        // App sound is muted for the duration of the mode; icon counters keep counting.
        foreach (var s in _sites) s.ApplyMute();
        foreach (var w in All)
        {
            w.UpdateBell();
            w._notifyPanel?.RefreshDnd();
            w._settingsPage?.RefreshPage();
        }
    }

    private void UpdateBell()
    {
        _bellGlyph.Glyph = IsDnd ? "" : "";
        _bellGlyph.Foreground = new SolidColorBrush(IsDnd ? Look.Muted : Look.Text);
    }

    // ───────────────────────────── notifications ─────────────────────────────

    private Site? FindSite(string? id) => id == null ? null : _sites.FirstOrDefault(s => s.Id == id);

    private void OpenFromNotification(Site site, int? id)
    {
        var onScreen = SidebarWindow?.Shown == true;
        _edge?.OpenAnywhere(site, onScreen);
        if (id != null) site.PostNotificationClick(id.Value);
    }

    /// <summary>App notification (from NotifyScripts.Notify).</summary>
    private void OnAppNotification(Site site, string json)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // The page has just loaded and sends late notifications about what arrived before it — not shown.
            if (DateTime.UtcNow < site.NotifyQuietUntilUtc || site.Context.IsClosed) return;
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                var id = root.GetProperty("id").GetInt32();
                var icon = root.TryGetProperty("icon", out var i) ? i.GetString() : null;
                var record = new NotificationRecord
                {
                    SiteId = site.Id,
                    App = site.Name,
                    Title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                    Body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
                    Avatar = icon is { Length: > 0 and < 300_000 } ? icon : null,
                    TimeUtc = DateTime.UtcNow,
                };
                _lastSiteNotice[site.Id] = DateTime.UtcNow;
                _notifier.Show(record, site.Icon, () => OpenFromNotification(site, id));
            }
            catch (Exception ex) { Journal.Log(ex); /* a broken page message */ }
        });
    }

    /// <summary>
    /// Notification of a profile that is not open now: a window with the profile name (it is already written to THAT profile's history);
    /// click — switch to the profile and open the app.
    /// </summary>
    private void OnBackgroundNotification(ProfileInfo p, NotificationRecord record, ImageSource? icon, string siteId)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            var shown = new NotificationRecord
            {
                SiteId = record.SiteId, App = p.Name + " · " + record.App, Title = record.Title, Body = record.Body,
                Avatar = record.Avatar, TimeUtc = record.TimeUtc,
            };
            _notifier.ShowToast(shown, icon, async () =>
            {
                try
                {
                    await App.SwitchProfileAsync(p);
                    if (Session.Profile == p && FindSite(siteId) is { } site) OpenFromNotification(site, null);
                }
                catch (Exception ex) { Journal.Log(ex); }
            });
        });
    }

    /// <summary>Notifications of regular tabs (WebView2's own Notification API) and the quiet period after page load.</summary>
    private void WireTabNotifications(CoreWebView2 cw, BrowserTab? tab)
    {
        // The start page has no tab (tab == null): its navigations must not fail and cut off the other handlers.
        if (tab == null) return;
        cw.NavigationStarting += (_, _) => tab.NotifyQuietUntilUtc = DateTime.MaxValue;
        cw.NavigationCompleted += (_, _) => tab.NotifyQuietUntilUtc = DateTime.UtcNow + Notifier.StartupQuiet;
        cw.NotificationReceived += (_, e) => OnPageNotification(tab.Context, e, () => tab.NotifyQuietUntilUtc, () => tab.Icon.Source, () =>
        {
            var w = Host(tab);
            w.BringToFront();
            if (w._strip.Tabs.Contains(tab)) w.Activate(tab);
        });
        _ = AddPersistentNotificationsAsync(cw);
    }

    private static async Task AddPersistentNotificationsAsync(CoreWebView2 cw)
    {
        try { await cw.AddScriptToExecuteOnDocumentCreatedAsync(NotifyScripts.Persistent); }
        catch { /* the page was closed */ }
    }

    /// <summary>Notifications of a window opened by a site: without this the engine shows a Windows one, and it stays in the notification center.</summary>
    private static void WirePageWindowNotifications(PageWindow window, CoreWebView2 cw)
    {
        var quietUntil = DateTime.MaxValue;
        cw.NavigationStarting += (_, _) => quietUntil = DateTime.MaxValue;
        cw.NavigationCompleted += (_, _) => quietUntil = DateTime.UtcNow + Notifier.StartupQuiet;
        cw.NotificationReceived += (_, e) => OnPageNotification(window.View.Context, e, () => quietUntil, () => null, () => { if (!window.IsClosed) Native.ForceForeground(window.Hwnd); });
        _ = AddPersistentNotificationsAsync(cw);
    }

    /// <summary>Notifications of an extension's own page (popup, side panel, window).</summary>
    internal static void WireExtensionNotifications(CoreWebView2 cw, TabContext context, string extId) =>
        cw.NotificationReceived += (_, e) =>
        {
            var entry = ExtensionLibrary.Find(extId);
            OnPageNotification(context, e, () => DateTime.MinValue, () => entry != null ? ExtensionsHub.Icon(entry) : null, () => { },
                entry != null ? ExtensionsHub.DisplayName(entry) : L.T("extensions.extension"), "ext:" + extId);
        };

    /// <summary>The engine's notification of any page that is not an app: into our window and the history of the page's owner.</summary>
    private static async void OnPageNotification(TabContext context, CoreWebView2NotificationReceivedEventArgs e, Func<DateTime> quietUntil,
        Func<ImageSource?> icon, Action open, string? app = null, string? siteId = null)
    {
        e.Handled = true; // our own notification window instead of the standard one
        if (DateTime.UtcNow < quietUntil()) return; // old messages right after page load
        if (context.Other is { } other && BackgroundProfiles.Notifies(other.Profile.Id, e.SenderOrigin)) return;
        var deferral = e.GetDeferral();
        try
        {
            var n = e.Notification;
            var avatar = await LoadAvatarAsync(n.IconUri);
            if (context.IsClosed) return; // the profile changed: notification history is already another one
            var record = new NotificationRecord
            {
                SiteId = siteId,
                App = app ?? (Uri.TryCreate(e.SenderOrigin, UriKind.Absolute, out var origin) ? origin.Host : e.SenderOrigin ?? ""),
                Title = n.Title ?? "",
                Body = n.Body ?? "",
                Avatar = avatar,
                TimeUtc = DateTime.UtcNow,
            };
            n.ReportShown();
            PostNotification(context, record, icon(), () =>
            {
                try { n.ReportClicked(); } catch { /* the page is closed */ }
                open();
            });
        }
        catch (Exception ex) { Journal.Log(ex); /* the notification is optional */ }
        finally { deferral.Complete(); }
    }

    /// <summary>
    /// Shows a notification of a page or an extension of this owner. The history is the open profile's: pages of other owners do not write to it,
    /// another profile has its own, incognito has none.
    /// </summary>
    private static void PostNotification(TabContext context, NotificationRecord record, ImageSource? icon, Action click)
    {
        if (Primary?._notifier is not { } notifier) return;
        if (context.IsOpenProfile) notifier.Show(record, icon, click);
        else if (context.Other?.Profile is not { } other) notifier.ShowToast(record, icon, click);
        else
        {
            ClosedNotifications.Add(other.Id, record, icon);
            notifier.ShowToast(new NotificationRecord
            {
                App = other.Name + " · " + record.App, Title = record.Title, Body = record.Body, Avatar = record.Avatar, TimeUtc = record.TimeUtc,
            }, icon, click);
        }
    }

    /// <summary>
    /// The engine's system notification of an app page — what bypassed the substituted Notification API (notifications from frames,
    /// service worker): in our window and into history, as an app notification, not a system one from an "unknown app" (WPF: all pages are subscribed).
    /// </summary>
    private async void OnAppEngineNotification(Site site, CoreWebView2NotificationReceivedEventArgs e)
    {
        e.Handled = true;
        if (DateTime.UtcNow < site.NotifyQuietUntilUtc) return; // old messages right after page load
        var deferral = e.GetDeferral();
        try
        {
            var n = e.Notification;
            var avatar = await LoadAvatarAsync(n.IconUri);
            if (site.Context.IsClosed) return;
            var record = new NotificationRecord
            {
                SiteId = site.Id,
                App = site.Name,
                Title = n.Title ?? "",
                Body = n.Body ?? "",
                Avatar = avatar,
                TimeUtc = DateTime.UtcNow,
            };
            n.ReportShown();
            _lastSiteNotice[site.Id] = DateTime.UtcNow;
            _notifier.Show(record, site.Icon, () =>
            {
                try { n.ReportClicked(); } catch { /* the page is closed */ }
                OpenFromNotification(site, null);
            });
        }
        catch (Exception ex) { Journal.Log(ex); /* the notification is optional */ }
        finally { deferral.Complete(); }
    }

    internal static async Task<string?> LoadAvatarAsync(string? uri)
    {
        if (string.IsNullOrEmpty(uri)) return null;
        if (uri.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return uri.Length < 300_000 ? uri : null;
        if (!uri.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            var bytes = await AvatarHttp.GetByteArrayAsync(uri);
            if (bytes.Length > 220_000) return null;
            return "data:image/png;base64," + Convert.ToBase64String(bytes);
        }
        catch { return null; }
    }

    // ───────────────────────────── unread counter ─────────────────────────────

    /// <summary>An app changed: tray icon and a notification when the badge grows.</summary>
    private void OnSiteChanged(Site site)
    {
        _tray.SetUnread(_sites.Sum(s => s.Badge));
        WatchBadge(site);
    }

    private void WatchBadge(Site site)
    {
        var now = DateTime.UtcNow;
        if (!_badgeSeen.TryGetValue(site.Id, out var seen))
        {
            // The first value is what accumulated before page load: no notification for it.
            _badgeSeen[site.Id] = (site.Badge, now);
            return;
        }
        var previous = seen.Badge;
        _badgeSeen[site.Id] = (site.Badge, seen.FirstSeenUtc);
        if (site.Badge <= previous) return;
        // While the page is still loading the counter jumps — silent for the first 20 seconds.
        if (now - seen.FirstSeenUtc < Notifier.StartupQuiet) return;
        _ = NotifyBadgeRiseAsync(site, previous, now);
    }

    /// <summary>
    /// Counter notification — for sites that send none themselves (e.g. the mobile VK):
    /// the counter grew, and within a few seconds no notification came from the app — show our own.
    /// </summary>
    private async Task NotifyBadgeRiseAsync(Site site, int previous, DateTime roseAt)
    {
        // Give the app time to send its own notification (Telegram, Discord…) — then ours is not needed.
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (site.Badge <= previous || site.Context.IsClosed) return;
        if (_lastSiteNotice.TryGetValue(site.Id, out var noticed) && noticed > roseAt - TimeSpan.FromSeconds(10)) return;
        // The app is in front of the eyes now — no point notifying.
        if (site.IsInPopup) return;
        // Until read, new notifications for the same app no more than once per 30 seconds.
        if (_lastSiteNotice.TryGetValue(site.Id, out var last) && DateTime.UtcNow - last < TimeSpan.FromSeconds(30)) return;
        _lastSiteNotice[site.Id] = DateTime.UtcNow;

        var added = site.Badge - previous;
        var record = new NotificationRecord
        {
            SiteId = site.Id,
            App = site.Name,
            Title = added == 1 ? L.T("notifications.new_message") : L.T("notifications.new_messages", ("count", added)),
            Body = L.T("notifications.unread", ("count", site.BadgeText)),
            TimeUtc = DateTime.UtcNow,
        };
        _notifier.Show(record, site.Icon, () => OpenFromNotification(site, null));
    }
}
