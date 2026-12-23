using System.Text.Json;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Уведомления профиля, пока открыт другой (BackgroundProfileHost WPF-версии): у профиля без пароля с включённым
/// «Уведомления, когда открыт другой профиль» его приложения, которые загружаются сразу или держатся в памяти, работают в фоне
/// со своим браузерным движком (в папке этого профиля). Уведомление попадает в историю уведомлений ТОГО профиля и показывается
/// с его именем; щелчок — переключиться на профиль и открыть приложение.
///
/// Окна для страниц нет (в WPF было скрытое окно за краем экрана): страница — невидимый контроллер движка (IsVisible = false)
/// внутри основного окна браузера. Так же живут спрятанные приложения открытого профиля (страница в спрятанном попапе
/// невидима) и присылают уведомления; таймеры не замедляются — аргументы движка те же (Engine.Args).
/// Профиль с паролем в фоне не работает: пока он закрыт, его данные зашифрованы.
/// </summary>
public static class BackgroundProfiles
{
    private static readonly Dictionary<string, Host> Hosts = new();

    /// <summary>Окно, внутри которого живут невидимые страницы (основное окно браузера).</summary>
    public static Func<nint>? ParentWindow { get; set; }

    /// <summary>Уведомление фонового профиля: профиль, запись (уже в его истории), значок приложения, id приложения, id уведомления.</summary>
    public static event Action<ProfileInfo, NotificationRecord, ImageSource?, string>? Notified;

    /// <summary>Запустить фоновые профили, где это включено (кроме открытого), и остановить лишние. Зовётся после смены профиля и настроек.</summary>
    public static async void Refresh()
    {
        // Идёт смена профиля (или пароля) — она сама позовёт Refresh в конце; иначе запустили бы профиль, который сейчас откроется.
        if (App.IsExiting || App.IsSwitching) return;
        if (_refreshing) { _again = true; return; } // идёт запуск — пройдём ещё раз, когда он закончится
        _refreshing = true;
        try
        {
            var config = Session.Config;
            foreach (var id in Hosts.Keys.ToList())
            {
                var p = config.Profiles.FirstOrDefault(x => x.Id == id);
                if (p == null || p == Session.Profile || !p.NotifyInBackground || p.HasPassword) await StopAsync(id);
            }
            foreach (var p in config.Profiles.Where(Eligible).ToList())
            {
                if (Hosts.ContainsKey(p.Id) || App.IsExiting || App.IsSwitching) continue;
                var host = new Host(p);
                Hosts[p.Id] = host;
                await host.StartAsync();
                // Пока запускался, профиль открыли или настройку сняли.
                if (Hosts.TryGetValue(p.Id, out var h) && h == host && !Eligible(p)) await StopAsync(p.Id);
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _refreshing = false; }
        if (_again)
        {
            _again = false;
            Refresh();
        }
    }

    private static bool _refreshing, _again;

    private static bool Eligible(ProfileInfo p) => p != Session.Profile && p.NotifyInBackground && !p.HasPassword;

    /// <summary>Остановить фоновый профиль (null — все): страницы закрываются, история уведомлений записывается.</summary>
    /// <param name="waitEngine">Дождаться, пока движок профиля завершится и отпустит его папку (перед шифрованием или удалением).</param>
    public static async Task StopAsync(string? id, bool waitEngine = false)
    {
        foreach (var host in Hosts.Values.Where(h => id == null || h.Profile.Id == id).ToList())
        {
            Hosts.Remove(host.Profile.Id);
            try
            {
                var pid = await host.StopAsync();
                if (waitEngine && pid != 0)
                {
                    try
                    {
                        using var process = System.Diagnostics.Process.GetProcessById(pid);
                        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                        await process.WaitForExitAsync(cts.Token);
                    }
                    catch (ArgumentException) { /* уже завершился */ }
                }
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    /// <summary>Выход из программы: страницы закрываются штатно (движки дописывают данные), история — на диск.</summary>
    public static void CloseAll()
    {
        foreach (var host in Hosts.Values.ToList())
            try { host.Close(); } catch (Exception ex) { Journal.Log(ex); }
        Hosts.Clear();
    }

    private sealed class Host(ProfileInfo profile)
    {
        public ProfileInfo Profile { get; } = profile;
        private readonly FolderFiles _files = new(ProfileStore.ProfileDir(profile.Id));
        private readonly List<CoreWebView2Controller> _pages = new();
        private readonly Dictionary<string, (string Name, ImageSource? Icon)> _apps = new();
        private readonly Dictionary<string, DateTime> _quietUntil = new();
        private List<NotificationRecord> _notifications = new();
        private Microsoft.UI.Dispatching.DispatcherQueueTimer? _saveTimer;
        private string _folder = "";
        private int _browserPid;
        private volatile bool _stopped;
        private Task _start = Task.CompletedTask;

        public Task StartAsync() => _start = StartCoreAsync();

        private async Task StartCoreAsync()
        {
            try
            {
                var data = ProfileStore.LoadData(_files);
                _notifications = data.Notifications;
                var sites = data.Sites.Where(s => (s.Preload || s.KeepAlive) && !string.IsNullOrWhiteSpace(s.Url)).ToList();
                if (sites.Count == 0 || ParentWindow?.Invoke() is not { } parent || parent == 0) return;

                _folder = ProfileStore.PlainWebDir(Profile);
                var env = await CoreWebView2Environment.CreateWithOptionsAsync("", _folder,
                    new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = Engine.Args, AreBrowserExtensionsEnabled = true });
                if (_stopped) return;
                foreach (var sc in sites)
                {
                    if (_stopped) return;
                    _apps[sc.Id] = (sc.Name, LoadIcon(sc));
                    var options = env.CreateCoreWebView2ControllerOptions();
                    options.ProfileName = "main"; // входы этого профиля — там же, где у его открытых страниц
                    var controller = await env.CreateCoreWebView2ControllerAsync(CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)parent), options);
                    if (_stopped) { controller.Close(); return; }
                    _pages.Add(controller);
                    controller.IsVisible = false;
                    var cw = controller.CoreWebView2;
                    try { _browserPid = (int)cw.BrowserProcessId; } catch { /* не важно */ }
                    cw.IsMuted = Site.MuteAudio();
                    Engine.FixUserAgent(cw);
                    cw.NewWindowRequested += (_, e) => e.Handled = true; // ссылки из фона никуда не открываются
                    cw.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
                    var siteId = sc.Id;
                    cw.WebMessageReceived += (_, e) => OnMessage(siteId, e);
                    // Пока страница грузится и ещё немного после — без уведомлений: это старые сообщения.
                    _quietUntil[siteId] = DateTime.MaxValue;
                    cw.NavigationStarting += (_, _) => _quietUntil[siteId] = DateTime.MaxValue;
                    cw.NavigationCompleted += (_, _) => _quietUntil[siteId] = DateTime.UtcNow + Notifier.StartupQuiet;
                    await cw.AddScriptToExecuteOnDocumentCreatedAsync(NotifyScripts.Notify);
                    if (_stopped) return;
                    cw.Navigate(sc.Url);
                }
                Journal.Log(new Exception($"Фоновый профиль «{Profile.Name}»: запущено приложений {_pages.Count}")); // для проверки этапа 15
            }
            catch (Exception ex) when (!_stopped) { Journal.Log(ex); }
            catch { /* остановили посреди запуска */ }
        }

        private ImageSource? LoadIcon(SiteConfig sc)
        {
            try
            {
                var path = Site.BuiltinIcon(sc.Url) ?? _files.PathOf(Store.IconFile(sc.Id));
                return System.IO.File.Exists(path) ? new BitmapImage(new Uri(path)) { DecodePixelType = DecodePixelType.Logical } : null;
            }
            catch { return null; }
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
                // В историю уведомлений этого профиля (пока он закрыт, его profile.json пишет только этот хост).
                _notifications.Insert(0, record);
                if (_notifications.Count > Notifier.HistorySize)
                    _notifications.RemoveRange(Notifier.HistorySize, _notifications.Count - Notifier.HistorySize);
                ScheduleSave();
                Notified?.Invoke(Profile, record, app.Icon, siteId);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        private void ScheduleSave()
        {
            if (_saveTimer == null)
            {
                _saveTimer = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread().CreateTimer();
                _saveTimer.Interval = TimeSpan.FromSeconds(1);
                _saveTimer.IsRepeating = false;
                _saveTimer.Tick += (_, _) => SaveNotifications();
            }
            if (!_saveTimer.IsRunning) _saveTimer.Start(); // пишем через секунду после первого из пачки
        }

        /// <summary>Записывает историю уведомлений в profile.json профиля (остальное в файле не трогается).</summary>
        private void SaveNotifications()
        {
            if (_saveTimer is not { } timer) return;
            timer.Stop();
            _saveTimer = null;
            try
            {
                var data = ProfileStore.LoadData(_files);
                data.Notifications = _notifications.ToList();
                ProfileStore.SaveData(_files, data);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        /// <summary>Закрывает страницы; движок завершится сам — открытие этого профиля дождётся его (Engine.MarkClosing).</summary>
        /// <returns>Номер процесса движка (0 — не запускался).</returns>
        public async Task<int> StopAsync()
        {
            _stopped = true;
            SaveNotifications(); // профиль сейчас откроют — его история должна быть уже на диске
            try { await _start; } catch { /* ошибка запуска уже в журнале */ }
            var pid = _browserPid;
            Close();
            return pid;
        }

        public void Close()
        {
            _stopped = true;
            SaveNotifications();
            foreach (var c in _pages)
                try { c.Close(); } catch (Exception ex) { Journal.Log(ex); }
            _pages.Clear();
            Engine.MarkClosing(_folder, _browserPid);
            _browserPid = 0;
        }
    }
}
