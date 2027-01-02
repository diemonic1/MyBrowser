using System.Text.Json;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Notifications of a profile while another one is open (BackgroundProfileHost of the WPF version): for a profile without a password with
/// "Notifications while another profile is open" enabled, its apps that load at once or stay in memory run in the background
/// with their own browser engine (in that profile's folder). A notification goes into the notification history of THAT profile and is shown
/// with its name; a click switches to the profile and opens the app.
///
/// There is no window for the pages (WPF had a hidden window off screen): a page is an invisible engine controller (IsVisible = false)
/// inside the main browser window. Hidden apps of the open profile live the same way (a page in a hidden popup
/// is invisible) and send notifications; timers are not slowed down, the engine arguments are the same (Engine.Args).
/// A password-protected profile does not run in the background: while it is closed its data is encrypted.
/// </summary>
public static class BackgroundProfiles
{
    private static readonly Dictionary<string, Host> Hosts = new();

    /// <summary>The window inside which invisible pages live (the main browser window).</summary>
    public static Func<nint>? ParentWindow { get; set; }

    /// <summary>A notification of a background profile: profile, record (already in its history), app icon, app id, notification id.</summary>
    public static event Action<ProfileInfo, NotificationRecord, ImageSource?, string>? Notified;

    /// <summary>Start background profiles where enabled (except the open one) and stop extra ones. Called after a profile switch or settings change.</summary>
    public static async void Refresh()
    {
        // A profile (or password) change is in progress: it calls Refresh itself at the end; otherwise we would start the profile about to open.
        if (App.IsExiting || App.IsSwitching) return;
        if (_refreshing) { _again = true; return; } // a start is in progress: go over once more when it ends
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
                // While it was starting, the profile was opened or the setting turned off.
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

    /// <summary>A profile's engine crashed along with its apps: start them again.</summary>
    public static async void Restart(string id)
    {
        if (!Hosts.ContainsKey(id)) return;
        try { await StopAsync(id); }
        catch (Exception ex) { Journal.Log(ex); }
        Refresh();
    }

    /// <summary>A running background app of the profile already notifies about this site: no need for a tab of the same profile to notify.</summary>
    public static bool Notifies(string profileId, string? origin) =>
        Hosts.TryGetValue(profileId, out var host) && OtherProfileTabs.NotifiesInBackground(host.Running, origin);

    private static bool Eligible(ProfileInfo p) => p != Session.Profile && p.NotifyInBackground && !p.HasPassword;

    /// <summary>Stop a background profile (null means all): pages are closed, notification history is written.</summary>
    /// <remarks>The engine shuts down by itself; wait for it with <see cref="EngineHosts.ExitedAsync"/>.</remarks>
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

    /// <summary>Program exit: pages are closed properly (engines finish writing data), history goes to disk.</summary>
    public static void CloseAll()
    {
        foreach (var host in Hosts.Values.ToList())
            try { host.Close(); } catch (Exception ex) { Journal.Log(ex); }
        Hosts.Clear();
    }

    /// <summary>Icon of an app of a profile that is not open.</summary>
    internal static ImageSource? AppIcon(ProfileFiles files, SiteConfig app) => Host.LoadIcon(files, app);

    private sealed class Host(ProfileInfo profile)
    {
        public ProfileInfo Profile { get; } = profile;
        /// <summary>Addresses of the running apps.</summary>
        public List<string> Running { get; } = new();
        private readonly FolderFiles _files = new(ProfileStore.ProfileDir(profile.Id));
        private readonly List<CoreWebView2Controller> _pages = new();
        private readonly Dictionary<string, (string Name, ImageSource? Icon)> _apps = new();
        private readonly Dictionary<string, DateTime> _quietUntil = new();
        private EngineHost? _engine;
        private volatile bool _stopped;
        private Task _start = Task.CompletedTask;
        private readonly TaskCompletionSource _stopping = new(TaskCreationOptions.RunContinuationsAsynchronously);

        /// <summary>We wait no longer for a page that is starting. Usually it is created in a second, the first engine start can take 5 s.</summary>
        private static readonly TimeSpan StopLimit = TimeSpan.FromSeconds(10);

        /// <summary>Completes when everything is started or the profile is stopped: a hung start does not hold up other profiles.</summary>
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
                    _apps[sc.Id] = (sc.Name, LoadIcon(_files, sc));
                    var controller = await engine.CreatePageAsync(parent);
                    if (_stopped) { controller.Close(); return; }
                    _pages.Add(controller);
                    controller.IsVisible = false;
                    var cw = controller.CoreWebView2;
                    cw.IsMuted = Site.MuteAudio();
                    cw.NewWindowRequested += (_, e) => e.Handled = true; // links from the background open nowhere
                    cw.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
                    var siteId = sc.Id;
                    cw.WebMessageReceived += (_, e) => OnMessage(siteId, e);
                    cw.NotificationReceived += (_, e) => OnEngineNotification(siteId, e);
                    // While the page loads and a bit after, no notifications: those are old messages.
                    _quietUntil[siteId] = DateTime.MaxValue;
                    cw.NavigationStarting += (_, _) => _quietUntil[siteId] = DateTime.MaxValue;
                    cw.NavigationCompleted += (_, _) => _quietUntil[siteId] = DateTime.UtcNow + Notifier.StartupQuiet;
                    await cw.AddScriptToExecuteOnDocumentCreatedAsync(NotifyScripts.Notify);
                    if (_stopped) return;
                    cw.Navigate(sc.Url);
                    Running.Add(sc.Url);
                }
                Journal.Log(new Exception($"Background profile \"{Profile.Name}\": apps started {_pages.Count}")); // to verify stage 15
            }
            catch (Exception ex) when (!_stopped) { Journal.Log(ex); }
            catch { /* stopped in the middle of starting */ }
        }

        internal static ImageSource? LoadIcon(ProfileFiles files, SiteConfig sc)
        {
            try
            {
                var path = Site.BuiltinIcon(sc.Url) ?? (files as FolderFiles)?.PathOf(Store.IconFile(sc.Id));
                if (path == null) // a password-protected profile: its files have no open copy on disk
                    return files.Read(Store.IconFile(sc.Id)) is { } bytes ? Images.FromDataUrl?.Invoke("data:image/png;base64," + Convert.ToBase64String(bytes)) as ImageSource : null;
                return System.IO.File.Exists(path) ? new BitmapImage(new Uri(path)) { DecodePixelType = DecodePixelType.Logical } : null;
            }
            catch { return null; }
        }

        private void OnMessage(string siteId, CoreWebView2WebMessageReceivedEventArgs e)
        {
            if (_stopped) return;
            string? message;
            try { message = e.TryGetWebMessageAsString(); } catch { return; }
            if (message == null || !message.StartsWith("notify|")) return;
            try
            {
                using var doc = JsonDocument.Parse(message[7..]);
                var root = doc.RootElement;
                var icon = root.TryGetProperty("icon", out var i) ? i.GetString() : null;
                Post(siteId, root.TryGetProperty("title", out var t) ? t.GetString() : null, root.TryGetProperty("body", out var b) ? b.GetString() : null,
                    icon is { Length: > 0 and < 300_000 } ? icon : null);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        /// <summary>What bypassed the replaced Notification API (a frame): otherwise the engine shows a Windows notification.</summary>
        private async void OnEngineNotification(string siteId, CoreWebView2NotificationReceivedEventArgs e)
        {
            e.Handled = true;
            try
            {
                var n = e.Notification;
                var (title, body) = (n.Title, n.Body);
                Post(siteId, title, body, await MainWindow.LoadAvatarAsync(n.IconUri));
            }
            catch (Exception ex) { Journal.Log(ex); }
        }

        private void Post(string siteId, string? title, string? body, string? avatar)
        {
            if (_stopped || !_apps.TryGetValue(siteId, out var app)) return;
            if (_quietUntil.TryGetValue(siteId, out var quiet) && DateTime.UtcNow < quiet) return;
            var record = new NotificationRecord { SiteId = siteId, App = app.Name, Title = title ?? "", Body = body ?? "", Avatar = avatar, TimeUtc = DateTime.UtcNow };
            ClosedNotifications.Add(Profile.Id, record, app.Icon);
            Notified?.Invoke(Profile, record, app.Icon, siteId);
        }

        /// <summary>Closes pages; the engine shuts down by itself, opening this profile waits for it (<see cref="EngineHosts"/>).</summary>
        public async Task StopAsync()
        {
            _stopped = true;
            ClosedNotifications.Flush(Profile.Id); // the profile is about to be opened: its history must already be on disk
            if (_engine is { Env.IsCompleted: false }) ReleaseEngine(); // still waiting for the previous engine of its folder: do not hold up the profile switch
            // The page was never created: the start itself closes it when it appears; until then nobody seals or deletes the folder (EngineFolders).
            if (!await Steps.WithinAsync(_start, StopLimit))
                Journal.Log(new TimeoutException($"A background page of the profile was not created in {StopLimit.TotalSeconds:0} s: the profile is closed without it"));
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
