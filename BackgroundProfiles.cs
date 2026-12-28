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

    /// <summary>Движок профиля упал вместе с его приложениями: запустить их заново.</summary>
    public static async void Restart(string id)
    {
        if (!Hosts.ContainsKey(id)) return;
        try { await StopAsync(id); }
        catch (Exception ex) { Journal.Log(ex); }
        Refresh();
    }

    /// <summary>О сайте этого адреса уведомляет работающее фоновое приложение профиля — вкладке того же профиля уведомлять незачем.</summary>
    public static bool Notifies(string profileId, string? origin) =>
        Hosts.TryGetValue(profileId, out var host) && OtherProfileTabs.NotifiesInBackground(host.Running, origin);

    private static bool Eligible(ProfileInfo p) => p != Session.Profile && p.NotifyInBackground && !p.HasPassword;

    /// <summary>Остановить фоновый профиль (null — все): страницы закрываются, история уведомлений записывается.</summary>
    /// <remarks>Движок завершается сам; дождаться его — <see cref="EngineHosts.ExitedAsync"/>.</remarks>
    public static async Task StopAsync(string? id)
    {
        foreach (var host in Hosts.Values.Where(h => id == null || h.Profile.Id == id).ToList())
        {
            Hosts.Remove(host.Profile.Id);
            try
            {
                await host.StopAsync();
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
        /// <summary>Адреса запущенных приложений.</summary>
        public List<string> Running { get; } = new();
        private readonly FolderFiles _files = new(ProfileStore.ProfileDir(profile.Id));
        private readonly List<CoreWebView2Controller> _pages = new();
        private readonly Dictionary<string, (string Name, ImageSource? Icon)> _apps = new();
        private readonly Dictionary<string, DateTime> _quietUntil = new();
        private EngineHost? _engine;
        private volatile bool _stopped;
        private Task _start = Task.CompletedTask;
        private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>Дольше запускающуюся страницу не ждём. Обычно она создаётся за секунду, первый запуск движка бывает и 5 с.</summary>
        private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);

        /// <summary>Кончается, когда всё запущено или профиль остановили: зависший запуск не держит остальные профили.</summary>
        public Task StartAsync() => Task.WhenAny(_start = StartCoreAsync(), _stopping.Task);

        private async Task StartCoreAsync()
        {
            try
            {
                var data = ProfileStore.LoadData(_files);
                var sites = data.Sites.Where(s => (s.Preload || s.KeepAlive) && !string.IsNullOrWhiteSpace(s.Url)).ToList();
                if (sites.Count == 0 || ParentWindow?.Invoke() is not { } parent || parent == 0) return;

                var engine = _engine = EngineHosts.Open(ProfileStore.PlainWebDir(Profile), isPrivate: false);
                foreach (var sc in sites)
                {
                    if (_stopped) return;
                    _apps[sc.Id] = (sc.Name, LoadIcon(sc));
                    var controller = await engine.CreatePageAsync(parent);
                    if (_stopped) { controller.Close(); return; }
                    _pages.Add(controller);
                    controller.IsVisible = false;
                    var cw = controller.CoreWebView2;
                    cw.IsMuted = Site.MuteAudio();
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
                    Running.Add(sc.Url);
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
                ClosedNotifications.Add(Profile.Id, record);
                Notified?.Invoke(Profile, record, app.Icon, siteId);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        /// <summary>Закрывает страницы; движок завершится сам — открытие этого профиля дождётся его (<see cref="EngineHosts"/>).</summary>
        public async Task StopAsync()
        {
            _stopped = true;
            ClosedNotifications.Flush(Profile.Id); // профиль сейчас откроют — его история должна быть уже на диске
            if (_engine is { Env.IsCompleted: false }) ReleaseEngine(); // ещё ждёт прежний движок своей папки — смену профиля этим не держать
            // Страница так и не создалась — её закроет сам запуск, когда она появится; папку до тех пор никто не запечатает и не удалит (EngineFolders).
            if (!await Steps.WithinAsync(_start, StopLimit))
                Journal.Log(new TimeoutException($"Фоновая страница профиля не создалась за {StopLimit.TotalSeconds:0} с.: профиль закрывается без неё"));
            Close();
        }

        private void ReleaseEngine()
        {
            var engine = _engine;
            _engine = null;
            engine?.Release();
        }

        public void Close()
        {
            _stopped = true;
            _stopping.TrySetResult();
            ClosedNotifications.Flush(Profile.Id);
            foreach (var c in _pages)
                try { c.Close(); } catch (Exception ex) { Journal.Log(ex); }
            _pages.Clear();
            ReleaseEngine();
        }
    }
}
