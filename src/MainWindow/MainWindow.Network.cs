using System.Diagnostics;
using System.Net.NetworkInformation;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>Small network things shared by the window and apps.</summary>
public static class Network
{
    /// <summary>A load error caused by the network (not a cancelled navigation and not a site response).</summary>
    public static bool IsNetworkError(CoreWebView2WebErrorStatus status) => status is
        CoreWebView2WebErrorStatus.Disconnected or CoreWebView2WebErrorStatus.ConnectionAborted
        or CoreWebView2WebErrorStatus.ConnectionReset or CoreWebView2WebErrorStatus.CannotConnect
        or CoreWebView2WebErrorStatus.HostNameNotResolved or CoreWebView2WebErrorStatus.Timeout
        or CoreWebView2WebErrorStatus.ServerUnreachable;

    /// <summary>
    /// What the network looks like now: whether there is one, which adapters work, their IPv4 addresses and gateways. Network events also come
    /// without real changes (an IPv6 address updated, a virtual adapter), and reloading apps because of them is pointless.
    /// </summary>
    public static string Signature()
    {
        try
        {
            var sb = new System.Text.StringBuilder(NetworkInterface.GetIsNetworkAvailable() ? "1" : "0");
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces()
                         .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                         .OrderBy(n => n.Id))
            {
                sb.Append('|').Append(ni.Id);
                var ip = ni.GetIPProperties();
                foreach (var a in ip.UnicastAddresses.Where(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork))
                    sb.Append(',').Append(a.Address);
                foreach (var g in ip.GatewayAddresses) sb.Append(";g").Append(g.Address);
            }
            return sb.ToString();
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return Guid.NewGuid().ToString(); // could not find out — assume the network changed
        }
    }

    /// <summary>Opens an address in the Windows default browser and lets it take focus.</summary>
    public static void OpenExternally(string url)
    {
        // The link click was on our side, so we hold the right to bring a window forward: pass it to any process —
        // otherwise Windows may leave an already running browser behind and only flash its taskbar button.
        try { Native.AllowSetForegroundWindow(-1 /* ASFW_ANY */); } catch { /* not critical */ }
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Journal.Log(ex); }
    }
}

/// <summary>
/// App connectivity after a network drop, and links from apps to an external browser.
///
/// Drop: when the network disappears and returns (VPN reconnected, Wi-Fi changed, the computer woke up), an app
/// page often stays with a "dead" connection: the site does not learn it broke (a VPN cuts it silently),
/// and notifications stop arriving. So after any network change the apps restore connectivity themselves:
/// hidden ones (not visible now) are reloaded, and those on screen are told "the network is back" — so what is
/// being done in them is not lost; an open one that failed to load because of the network is reloaded too.
/// (Port of MainWindow.Network of the WPF version; "the computer woke up" comes from a hidden window — <see cref="SystemWindow"/>.)
/// </summary>
public sealed partial class MainWindow
{
    private DispatcherQueueTimer _netSettle = null!, _netRetry = null!;

    /// <summary>The network as it was after the last connectivity restore (see Network.Signature); null — not known yet.</summary>
    private string? _netBaseline;
    /// <summary>During the wait the network was different at least once (VPN vanished and returned — same in the end, but the link broke).</summary>
    private bool _netChanged;
    /// <summary>The computer woke up: restore connectivity even if the network looks the same.</summary>
    private bool _netForce;
    private DateTime _lastRecoverUtc;
    private bool _recovering;
    private static readonly TimeSpan RecoverMinInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReloadStagger = TimeSpan.FromMilliseconds(500);

    /// <summary>Watches the network and computer sleep, handles app links.</summary>
    private void WatchNetwork()
    {
        // A network change comes as a burst of events (VPN adapter gone, appeared, got an address) — wait until it settles.
        _netSettle = DispatcherQueue.CreateTimer();
        _netSettle.Interval = TimeSpan.FromSeconds(4);
        _netSettle.IsRepeating = false;
        _netSettle.Tick += async (_, _) => await SettleNetworkAsync();
        // Pages that failed to load because of the network are retried even if Windows did not report a change.
        _netRetry = DispatcherQueue.CreateTimer();
        _netRetry.Interval = TimeSpan.FromSeconds(30);
        _netRetry.Tick += (_, _) => RetryFailedApps();
        _netRetry.Start();

        // Network events arrive on a background thread — look at the current network right there (may take tens of ms).
        NetworkAddressChangedEventHandler onAddress = (_, _) => OnNetworkEvent();
        NetworkAvailabilityChangedEventHandler onAvailability = (_, _) => OnNetworkEvent();
        Action onResume = () => { _netForce = true; QueueRecover(); };
        NetworkChange.NetworkAddressChanged += onAddress;
        NetworkChange.NetworkAvailabilityChanged += onAvailability;
        SystemWindow.Resumed += onResume;
        _ = Task.Run(() =>
        {
            var sig = Network.Signature();
            UiThread.Post(() => _netBaseline ??= sig);
        });
        // Static subscriptions: without unsubscribing they would hold the window (and call it) after it closes.
        Closed += (_, _) =>
        {
            _netSettle.Stop();
            _netRetry.Stop();
            NetworkChange.NetworkAddressChanged -= onAddress;
            NetworkChange.NetworkAvailabilityChanged -= onAvailability;
            SystemWindow.Resumed -= onResume;
        };

        // Apps: page windows and "open in new window" links.
        Site.PageReady += OnAppPageReady;
        Site.NewWindowRequested += OnAppNewWindow;
        Closed += (_, _) =>
        {
            Site.PageReady -= OnAppPageReady;
            Site.NewWindowRequested -= OnAppNewWindow;
        };
    }

    private void OnAppPageReady(Site site, CoreWebView2 cw) => AttachPageExtras(cw, site.Context, null, site);

    /// <summary>A network event (background thread): remember whether the network became different, and wait for things to settle.</summary>
    private void OnNetworkEvent()
    {
        var sig = Network.Signature();
        UiThread.Post(() =>
        {
            if (sig != _netBaseline) _netChanged = true;
            QueueRecover();
        });
    }

    private void QueueRecover()
    {
        _netSettle.Stop();
        _netSettle.Start();
    }

    /// <summary>The network settled: if it really changed (or the computer woke up), restore app connectivity.</summary>
    private async Task SettleNetworkAsync()
    {
        var sig = await Task.Run(Network.Signature);
        if (sig != _netBaseline) _netChanged = true;
        _netBaseline = sig;
        if (!_netChanged && !_netForce) return;
        if (!NetworkInterface.GetIsNetworkAvailable()) return; // no network — wait until it appears (the flags stay)
        // At most once per 15 seconds (except wake-up): a "flapping" network must not reload apps endlessly.
        var wait = RecoverMinInterval - (DateTime.UtcNow - _lastRecoverUtc);
        if (!_netForce && wait > TimeSpan.Zero)
        {
            _netSettle.Interval = wait < TimeSpan.FromSeconds(4) ? TimeSpan.FromSeconds(4) : wait;
            _netSettle.Start();
            return;
        }
        _netSettle.Interval = TimeSpan.FromSeconds(4);
        _netChanged = false;
        _netForce = false;
        _lastRecoverUtc = DateTime.UtcNow;
        await RecoverConnectionsAsync();
    }

    /// <summary>
    /// The network changed and is back: apps re-establish connections. Reloads go one at a time with a half-second
    /// pause: all at once they loaded the computer and froze the window.
    /// </summary>
    private async Task RecoverConnectionsAsync()
    {
        if (_recovering) return;
        _recovering = true;
        try
        {
            var reloaded = false;
            foreach (var site in Apps.All.ToList())
            {
                var cw = site.View?.CoreWebView2;
                if (!site.IsAlive || cw == null) continue;
                try
                {
                    if (site.LoadFailed || !site.IsInPopup)
                    {
                        if (reloaded) await Task.Delay(ReloadStagger);
                        if (!site.IsAlive || site.View?.CoreWebView2 != cw) continue; // the app was unloaded while waiting
                        cw.Reload();
                        reloaded = true;
                    }
                    else _ = cw.ExecuteScriptAsync("window.dispatchEvent(new Event('online'))");
                }
                catch (Exception ex) { Journal.Log(ex); }
            }
        }
        finally { _recovering = false; }
    }

    private void RetryFailedApps()
    {
        if (!NetworkInterface.GetIsNetworkAvailable()) return;
        foreach (var site in Apps.All)
        {
            if (!site.IsAlive || !site.LoadFailed || site.IsLoading || site.View?.CoreWebView2 is not { } cw) continue;
            try { cw.Reload(); } catch (Exception ex) { Journal.Log(ex); }
        }
    }

    // ───────────────────────────── links from apps ─────────────────────────────

    /// <summary>
    /// A link from an app goes to the external browser if so chosen for the panel the app is opened from
    /// (one opened in the browser window itself counts as from the sidebar). Account sign-in windows (window.open with a size)
    /// and empty windows the page later loads something into always stay here — otherwise sign-in fails.
    /// </summary>
    private bool OpensExternally(Site app, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (!e.IsUserInitiated) return false;
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        try
        {
            var f = e.WindowFeatures;
            if (f.HasSize || f.HasPosition || !f.ShouldDisplayToolbar) return false;
        }
        catch { /* no window features */ }
        var target = _edge?.SourceOf(app) == PopupSource.Edge ? _ui.EdgeLinks : _ui.SidebarLinks;
        return target == LinkTarget.External;
    }

    /// <summary>
    /// An app's "new window" link: to the external browser (by setting) or as a new browser tab. The app popup
    /// is then removed so it does not cover what was opened.
    /// </summary>
    private void OnAppNewWindow(Site app, CoreWebView2NewWindowRequestedEventArgs e)
    {
        var url = e.Uri;
        if (AppLinks.Is(url))
        {
            e.Handled = true;
            if (app.View is not { CoreWebView2: { } page } view) return;
            var (from, byUser) = (AppLinks.OpenerOf(page, e), e.IsUserInitiated);
            DispatcherQueue.TryEnqueue(() => _ = AppLinks.OpenAsync(url, from, byUser, ScriptDialogs.HostFor(view) ?? (Focused ?? this)._dialogs));
            return;
        }
        var near = app.View?.XamlRoot?.ContentIslandEnvironment is { } island ? Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId) : 0;
        if (near == 0 || !Native.IsWindowVisible(near)) near = (Focused ?? this)._hwnd;
        // An app video was taken out: "back to tab" opens the app where a notification click would.
        if (VideoWindow.TryOpen(e, app.Context, app.View, near, () => OpenFromNotification(app, null), ex => SayNotOpened(ex, app.Context)))
        {
            app.Picture?.Take(e);
            return;
        }
        // Picture-in-picture does not cover the popup; a pop-up window (sign-in) would open under it — the popup is removed.
        if (TryOpenPageWindow(e, app.Picture, app.Context, app.View, near, null))
        {
            if (PageWindow.All.LastOrDefault() is { IsPicture: false }) _edge?.ClosePopup();
            return;
        }
        if (OpensExternally(app, e))
        {
            e.Handled = true;
            DispatcherQueue.TryEnqueue(() =>
            {
                _edge?.ClosePopup();
                Network.OpenExternally(url);
            });
            return;
        }
        // New tab — in the browser window in use (there can be several). The tab gets a real new engine
        // window: sign-in through a pop-up (Google, Microsoft) returns to the app (WPF: OnNewWindow, e.NewWindow).
        var w = Focused ?? this;
        if (e.IsUserInitiated)
        {
            _edge?.ClosePopup();
            w.BringToFront();
        }
        _ = w.OpenLinkedTabAsync(e, app.Context, after: w._active);
    }
}
