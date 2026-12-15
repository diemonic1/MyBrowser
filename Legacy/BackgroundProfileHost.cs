using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Уведомления профиля, пока открыт другой (у профиля без пароля, если включено «Уведомления, когда открыт другой профиль»).
/// Его приложения, которые загружаются сразу или держатся в памяти, работают в скрытом окне за краем экрана со своим
/// браузерным движком. Уведомление попадает в историю уведомлений ТОГО профиля и показывается с его именем;
/// щелчок — переключиться на профиль и открыть приложение.
/// </summary>
internal sealed class BackgroundProfileHost
{
    public ProfileInfo Profile { get; }
    private readonly Window _window;
    private readonly Grid _grid = new();
    private readonly FolderFiles _files;
    private readonly Dictionary<string, (string Name, ImageSource? Icon)> _apps = new();
    /// <summary>До этого времени уведомления приложения не показываются (см. Notifier.StartupQuiet).</summary>
    private readonly Dictionary<string, DateTime> _quietUntil = new();
    private int _browserPid;
    /// <summary>Хост останавливают: после каждого ожидания запуск проверяет это и прекращается.</summary>
    private volatile bool _stopped;
    private Task _start = Task.CompletedTask;
    /// <summary>История уведомлений профиля — в памяти; на диск — не чаще раза в секунду (и при остановке).</summary>
    private List<NotificationRecord> _notifications = new();
    private System.Windows.Threading.DispatcherTimer? _saveTimer;

    /// <summary>Пришло уведомление: запись (уже в истории профиля), иконка приложения, id приложения.</summary>
    public event Action<BackgroundProfileHost, NotificationRecord, ImageSource?, string>? Notified;

    public BackgroundProfileHost(ProfileInfo profile)
    {
        Profile = profile;
        _files = new FolderFiles(ProfileStore.ProfileDir(profile.Id));
        _window = new Window
        {
            Title = "MyBrowser — " + profile.Name, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Focusable = false,
            Left = -32000, Top = -32000, Width = 1024, Height = 720, Content = _grid,
        };
    }

    public Task StartAsync(string browserArgs, string notifyScript, string badgeScript) =>
        _start = StartCoreAsync(browserArgs, notifyScript, badgeScript);

    private async Task StartCoreAsync(string browserArgs, string notifyScript, string badgeScript)
    {
        try
        {
            var data = ProfileStore.LoadData(_files);
            _notifications = data.Notifications;
            var sites = data.Sites.Where(s => s.Preload || s.KeepAlive).ToList();
            if (sites.Count == 0) return;

            var env = await CoreWebView2Environment.CreateAsync(null, ProfileStore.PlainWebDir(Profile),
                new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = browserArgs, AreBrowserExtensionsEnabled = true });
            if (_stopped) return;
            // После сна или смены мониторов Windows переносит окна из-за экрана на экран — прятать ещё и средствами DWM.
            Native.Cloak(_window, true);
            Native.MakeNoActivate(_window);
            _window.Show();
            foreach (var sc in sites)
            {
                if (_stopped) return;
                ImageSource? icon = null;
                try { if (_files.Read(Store.IconFile(sc.Id)) is { } b) icon = IconService.Decode(b); } catch { /* без иконки */ }
                _apps[sc.Id] = (sc.Name, icon);

                var view = new WebView2();
                _grid.Children.Add(view);
                var options = env.CreateCoreWebView2ControllerOptions();
                options.ProfileName = "main";
                await view.EnsureCoreWebView2Async(env, options);
                if (_stopped) return;
                var cw = view.CoreWebView2;
                try { _browserPid = (int)cw.BrowserProcessId; } catch { /* не важно */ }
                cw.Settings.UserAgent = System.Text.RegularExpressions.Regex.Replace(cw.Settings.UserAgent, @"\s+Edg/[\d.]+", "");
                cw.NewWindowRequested += (_, e) => e.Handled = true;
                var siteId = sc.Id;
                cw.WebMessageReceived += (_, e) => OnMessage(siteId, e);
                // Пока страница грузится и ещё немного после — без уведомлений: это старые сообщения, они только на счётчике.
                _quietUntil[siteId] = DateTime.MaxValue;
                cw.NavigationStarting += (_, _) => _quietUntil[siteId] = DateTime.MaxValue;
                cw.NavigationCompleted += (_, _) => _quietUntil[siteId] = DateTime.UtcNow + Notifier.StartupQuiet;
                await cw.AddScriptToExecuteOnDocumentCreatedAsync(badgeScript);
                if (_stopped) return;
                await cw.AddScriptToExecuteOnDocumentCreatedAsync(notifyScript);
                if (_stopped) return;
                cw.Navigate(sc.Url);
            }
        }
        catch when (_stopped) { /* остановили посреди запуска — страницы уже закрыты */ }
    }

    private void OnMessage(string siteId, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_stopped) return;
        string? message;
        try { message = e.TryGetWebMessageAsString(); } catch { return; }
        if (message == null || !message.StartsWith("notify|") || !_apps.TryGetValue(siteId, out var app)) return;
        if (_quietUntil.TryGetValue(siteId, out var quiet) && DateTime.UtcNow < quiet) return;
        try
        {
            using var doc = JsonDocument.Parse(message[7..]);
            var root = doc.RootElement;
            var icon = root.TryGetProperty("icon", out var i) ? i.GetString() : null;
            var record = new NotificationRecord
            {
                SiteId = siteId,
                App = app.Name,
                Title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "",
                Body = root.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
                Avatar = icon is { Length: > 0 and < 300_000 } ? icon : null,
                TimeUtc = DateTime.UtcNow,
            };
            record.ShrinkAvatar();
            // В историю уведомлений этого профиля (пока он закрыт, его файлы пишет только этот хост).
            _notifications.Insert(0, record);
            if (_notifications.Count > Notifier.HistorySize)
                _notifications.RemoveRange(Notifier.HistorySize, _notifications.Count - Notifier.HistorySize);
            ScheduleSave();
            Notified?.Invoke(this, record, app.Icon, siteId);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    private void ScheduleSave()
    {
        if (_saveTimer == null)
        {
            _saveTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
            _saveTimer.Tick += (_, _) => SaveNotifications();
        }
        if (!_saveTimer.IsEnabled) _saveTimer.Start(); // не переводим: пишем через секунду после первого из пачки
    }

    /// <summary>Записывает историю уведомлений в profile.json профиля (остальное в файле не трогается).</summary>
    private void SaveNotifications()
    {
        if (_saveTimer is not { IsEnabled: true }) return;
        _saveTimer.Stop();
        try
        {
            var data = ProfileStore.LoadData(_files);
            data.Notifications = _notifications.ToList();
            ProfileStore.SaveData(_files, data);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Закрывает страницы и ждёт, пока браузерный движок профиля отпустит его папку.</summary>
    public async Task StopAsync()
    {
        _stopped = true;
        SaveNotifications(); // профиль сейчас откроют — его история должна быть уже на диске
        try { await _start; } catch { /* ошибка запуска уже в журнале */ }
        foreach (var v in _grid.Children.OfType<WebView2>().ToList()) v.Dispose();
        _grid.Children.Clear();
        _window.Close();
        var pid = _browserPid;
        _browserPid = 0;
        if (pid == 0) return;
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await p.WaitForExitAsync(cts.Token);
        }
        catch { /* уже завершился или не дождались */ }
    }
}

public partial class MainWindow
{
    private static readonly Dictionary<string, BackgroundProfileHost> _background = new();

    /// <summary>Остановить фоновые уведомления профиля (null — всех профилей).</summary>
    private static async Task BackgroundStopAsync(string? id)
    {
        foreach (var host in _background.Values.Where(h => id == null || h.Profile.Id == id).ToList())
        {
            _background.Remove(host.Profile.Id);
            try { await host.StopAsync(); } catch (Exception ex) { App.Log(ex); }
        }
    }

    /// <summary>Запустить фоновые уведомления для профилей, где они включены (кроме открытого), и остановить лишние.</summary>
    private async void BackgroundRefresh()
    {
        if (_exitStarted) return;
        foreach (var id in _background.Keys.ToList())
        {
            var p = _profiles.FirstOrDefault(x => x.Id == id);
            if (p == null || p == _profile || !p.NotifyInBackground || p.HasPassword) await BackgroundStopAsync(id);
        }
        foreach (var p in _profiles.Where(p => p != _profile && p.NotifyInBackground && !p.HasPassword && !_background.ContainsKey(p.Id)).ToList())
        {
            var host = new BackgroundProfileHost(p);
            _background[p.Id] = host;
            host.Notified += OnBackgroundNotification;
            try { await host.StartAsync(BrowserArgs, NotifyScript, BadgeScript); }
            catch (Exception ex)
            {
                App.Log(ex);
                if (_background.TryGetValue(p.Id, out var h) && h == host) _background.Remove(p.Id);
                await host.StopAsync();
            }
        }
    }

    private void OnBackgroundNotification(BackgroundProfileHost host, NotificationRecord record, ImageSource? icon, string siteId)
    {
        var p = host.Profile;
        var shown = new NotificationRecord
        {
            SiteId = record.SiteId, App = p.Name + " · " + record.App, Title = record.Title, Body = record.Body,
            Avatar = record.Avatar, TimeUtc = record.TimeUtc,
        };
        _notifier?.ShowToast(shown, icon, async () =>
        {
            await SwitchProfileAsync(p);
            if (_profile == p && FindSite(siteId) is { } site) OpenFromNotification(site, null);
        });
    }
}
