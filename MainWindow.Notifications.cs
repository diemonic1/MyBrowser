using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

// Этап 8 плана: уведомления сайтов и трей. Окна уведомлений и звук — Notifier.cs и ToastWindow.cs, колокольчик с историей и
// «не беспокоить» — NotifyPanel.cs, значок в трее — TrayIcon.cs. Здесь: подключение страниц (приложения — подменённый
// Notification API, вкладки — NotificationReceived движка), «не беспокоить», уведомление по счётчику непрочитанных, трей.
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
    /// <summary>Один клиент на все аватарки: новый на каждое уведомление — новое соединение и лишние сокеты.</summary>
    private static readonly System.Net.Http.HttpClient AvatarHttp = new() { Timeout = TimeSpan.FromSeconds(4) };

    private bool IsDnd => Session.Config.DndUntilUtc is { } until && until > DateTime.UtcNow;
    private DateTime? DndUntil => IsDnd ? Session.Config.DndUntilUtc : null;

    /// <summary>Варианты «не беспокоить» — те же, что в настройках уведомлений. Off — вариант, который выключает режим.</summary>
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

    // ───────────────────────────── разметка ─────────────────────────────

    /// <summary>Колокольчик на боковой панели; зовётся из BuildSidebar.</summary>
    private Grid BuildBellButton()
    {
        _bellButton = Look.IconButton("", 38, 34, 15, "", ToggleNotifyPanel);
        _bellGlyph = (FontIcon)_bellButton.Children[^1];
        _bellButton.HorizontalAlignment = HorizontalAlignment.Center;
        Hint.Attach(_bellButton, () => L.T("notifications.button_tip", ("status", DndStatus())), this, () => SideHint);
        return _bellButton;
    }

    /// <summary>Уведомления, их история, трей. Зовётся из BuildOverlays, когда слои над страницей уже есть.</summary>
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
        else _notifier = Primary!._notifier; // уведомления и их история — одни на программу, колокольчик — в каждом окне

        _notifyPanel = new NotifyPanel(this, _notifier, DndStatus, () => IsDnd, SetDnd, r =>
        {
            if (FindSite(r.SiteId) is { } site) OpenFromNotification(site, null);
        });
        Grid.SetRow(_notifyPanel, 3);
        Grid.SetColumn(_notifyPanel, 1);
        Root.Children.Add(_notifyPanel);
        UpdateBell();
        if (!_isPrimary) AppWindow.Closing += (_, e) => { if (AsksBeforeClose()) e.Cancel = true; };
        if (!_isPrimary) return;

        // Режим «не беспокоить» кончился сам — звук возвращается, колокольчик перерисовывается.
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

        // «Закрывать в трей»: крестик прячет окно, программа остаётся работать. Открыты другие окна браузера — основное (оно держит
        // приложения и трей) тоже только прячется; закроют последнее из них — программа закроется (OnSecondaryClosed).
        // Alt+F4 и закрытие с панели задач приходят сюда; крестик и «Закрыть окно» — в RequestClose (закрытие из кода
        // Windows App SDK этим событием не сообщает — так программа выходила, хотя выбрано «закрывать в трей»).
        AppWindow.Closing += (_, e) =>
        {
            if (HideInsteadOfClose()) { e.Cancel = true; return; }
            // Основное окно закрывают (крестик без «в трей», Alt+F4) — это выход: окно остаётся, пока профиль с паролем
            // дописывается и шифруется, а закрывает его сам выход (как OnClosing → ExitApp в WPF-версии).
            if (_isPrimary && !App.IsExiting)
            {
                e.Cancel = true;
                AskAndExit();
            }
        };
    }

    /// <summary>
    /// Основное окно по крестику прячется, а не закрывается: по настройке «закрывать в трей» или потому что открыты другие окна.
    /// Возвращает true, если окно осталось: спрятано или спрашивает о незаконченной загрузке.
    /// </summary>
    /// <param name="asked">О загрузке инкогнито уже спросили.</param>
    private bool HideInsteadOfClose(bool asked = false)
    {
        if (!_isPrimary || App.IsExiting) return false;
        var othersOpen = All.Any(w => !w._isPrimary && (w.AppWindow.IsVisible || w._inTray));
        if (!_ui.CloseToTray && !othersOpen) return false;
        // Без «в трей» окно для человека закрыто, и его вкладки инкогнито — тоже: спрятанные, они держали бы сессию и её данные.
        if (!_ui.CloseToTray && !asked && AsksBefore(IncognitoTabs, () => { if (!HideInsteadOfClose(asked: true)) App.ExitApp(); })) return true;
        _closedAway = !_ui.CloseToTray;
        HideToTray();
        if (_closedAway) CloseIncognitoTabs();
        return true;
    }

    /// <summary>Крестик окна и пункт «Закрыть окно»: основное — по настройке в трей, дополнительное закрывается.</summary>
    private void RequestClose()
    {
        if (HideInsteadOfClose()) return;
        if (_isPrimary) AskAndExit(); // выход сам дождётся шифрования профиля с паролем и закроет окна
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
        catch { return null; } // не картинка (svg и т. п.)
    }

    // ───────────────────────────── не беспокоить, колокольчик ─────────────────────────────

    private void ToggleNotifyPanel()
    {
        if (IsIncognito) return;
        if (_notifyPanel.IsOpen)
        {
            _notifyPanel.Hide();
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
        // Звук приложений глушим на время режима; счётчики на иконках продолжают считать.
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

    // ───────────────────────────── уведомления ─────────────────────────────

    private Site? FindSite(string? id) => id == null ? null : _sites.FirstOrDefault(s => s.Id == id);

    private void OpenFromNotification(Site site, int? id)
    {
        var onScreen = SidebarWindow?.Shown == true;
        _edge?.OpenAnywhere(site, onScreen);
        if (id != null) site.PostNotificationClick(id.Value);
    }

    /// <summary>Уведомление приложения (из NotifyScripts.Notify).</summary>
    private void OnAppNotification(Site site, string json)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            // Страница только загрузилась и досылает уведомления о том, что пришло до неё, — не показываем.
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
            catch (Exception ex) { Journal.Log(ex); /* испорченное сообщение страницы */ }
        });
    }

    /// <summary>
    /// Уведомление профиля, который сейчас не открыт: окно с именем профиля (в историю ТОГО профиля оно уже записано);
    /// щелчок — переключиться на профиль и открыть приложение.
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

    /// <summary>Уведомления обычных вкладок (Notification API самого WebView2) и пауза после загрузки страницы.</summary>
    private void WireTabNotifications(CoreWebView2 cw, BrowserTab? tab)
    {
        // У стартовой страницы вкладки нет (tab == null): её навигации не должны падать и обрывать остальные обработчики.
        if (tab == null) return;
        cw.NavigationStarting += (_, _) => tab.NotifyQuietUntilUtc = DateTime.MaxValue;
        cw.NavigationCompleted += (_, _) => tab.NotifyQuietUntilUtc = DateTime.UtcNow + Notifier.StartupQuiet;
        cw.NotificationReceived += (_, e) => Host(tab).OnTabNotification(tab, e);
    }

    private async void OnTabNotification(BrowserTab tab, CoreWebView2NotificationReceivedEventArgs e)
    {
        e.Handled = true; // своё окно уведомления вместо стандартного
        if (DateTime.UtcNow < tab.NotifyQuietUntilUtc) return; // старые сообщения сразу после загрузки страницы
        var other = tab.Context.Other?.Profile;
        if (other != null && BackgroundProfiles.Notifies(other.Id, e.SenderOrigin)) return;
        var deferral = e.GetDeferral();
        try
        {
            var n = e.Notification;
            var avatar = await LoadAvatarAsync(n.IconUri);
            if (tab.Context.IsClosed) return; // профиль сменили: в истории уведомлений уже другой
            var record = new NotificationRecord
            {
                App = Uri.TryCreate(e.SenderOrigin, UriKind.Absolute, out var origin) ? origin.Host : e.SenderOrigin ?? "",
                Title = n.Title ?? "",
                Body = n.Body ?? "",
                Avatar = avatar,
                TimeUtc = DateTime.UtcNow,
            };
            n.ReportShown();
            void Click()
            {
                try { n.ReportClicked(); } catch { /* страница закрыта */ }
                var w = Host(tab);
                w.BringToFront();
                if (w._strip.Tabs.Contains(tab)) w.Activate(tab);
            }
            // История уведомлений — открытого профиля: страницы других владельцев в неё не пишут, у другого профиля она своя.
            if (tab.Context.IsOpenProfile) _notifier.Show(record, tab.Icon.Source, Click);
            else if (other == null) _notifier.ShowToast(record, tab.Icon.Source, Click);
            else
            {
                ClosedNotifications.Add(other.Id, record);
                _notifier.ShowToast(new NotificationRecord
                {
                    App = other.Name + " · " + record.App, Title = record.Title, Body = record.Body, Avatar = record.Avatar, TimeUtc = record.TimeUtc,
                }, tab.Icon.Source, Click);
            }
        }
        catch (Exception ex) { Journal.Log(ex); /* уведомление необязательно */ }
        finally { deferral.Complete(); }
    }

    /// <summary>
    /// Системное уведомление движка у страницы приложения — то, что обошло подменённый Notification API (уведомления из фреймов,
    /// service worker): своим окном и в историю, как уведомление приложения, а не системным от «неизвестного приложения» (WPF: все страницы подписаны).
    /// </summary>
    private async void OnAppEngineNotification(Site site, CoreWebView2NotificationReceivedEventArgs e)
    {
        e.Handled = true;
        if (DateTime.UtcNow < site.NotifyQuietUntilUtc) return; // старые сообщения сразу после загрузки страницы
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
                try { n.ReportClicked(); } catch { /* страница закрыта */ }
                OpenFromNotification(site, null);
            });
        }
        catch (Exception ex) { Journal.Log(ex); /* уведомление необязательно */ }
        finally { deferral.Complete(); }
    }

    private static async Task<string?> LoadAvatarAsync(string? uri)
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

    // ───────────────────────────── счётчик непрочитанных ─────────────────────────────

    /// <summary>Приложение изменилось: значок в трее и уведомление по росту счётчика.</summary>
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
            // Первое значение — то, что накопилось до загрузки страницы: о нём не уведомляем.
            _badgeSeen[site.Id] = (site.Badge, now);
            return;
        }
        var previous = seen.Badge;
        _badgeSeen[site.Id] = (site.Badge, seen.FirstSeenUtc);
        if (site.Badge <= previous) return;
        // Пока страница только загружается, счётчик скачет — первые 20 секунд молчим.
        if (now - seen.FirstSeenUtc < Notifier.StartupQuiet) return;
        _ = NotifyBadgeRiseAsync(site, previous, now);
    }

    /// <summary>
    /// Уведомление по счётчику — для сайтов, которые сами уведомлений не присылают (например, мобильная версия ВКонтакте):
    /// счётчик вырос, а за несколько секунд уведомления от приложения не пришло — показываем своё.
    /// </summary>
    private async Task NotifyBadgeRiseAsync(Site site, int previous, DateTime roseAt)
    {
        // Даём приложению время прислать своё уведомление (Telegram, Discord…) — тогда своё не нужно.
        await Task.Delay(TimeSpan.FromSeconds(4));
        if (site.Badge <= previous || site.Context.IsClosed) return;
        if (_lastSiteNotice.TryGetValue(site.Id, out var noticed) && noticed > roseAt - TimeSpan.FromSeconds(10)) return;
        // Приложение сейчас перед глазами — уведомлять незачем.
        if (site.IsInPopup) return;
        // Пока не прочитаны, новые уведомления по тому же приложению не чаще раза в 30 секунд.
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
