using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;

namespace MyBrowser;

/// <summary>
/// Связь приложений после обрыва сети и ссылки из приложений во внешний браузер.
///
/// Обрыв: когда сеть пропадает и возвращается (переподключился VPN, сменился Wi-Fi, компьютер проснулся), страница
/// приложения часто остаётся с «мёртвым» соединением: сайт не узнаёт, что соединение оборвалось (VPN рвёт его молча),
/// и уведомления перестают приходить. Поэтому после любой смены сети приложения сами восстанавливают связь:
/// скрытые (их сейчас не видно) перезагружаются, а открытым на экране сообщаем «сеть снова есть» — так не теряется
/// то, что в них сейчас делают; открытое, но не загрузившееся из-за сети, тоже перезагружается.
/// </summary>
public partial class MainWindow
{
    private readonly DispatcherTimer _netSettle = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly DispatcherTimer _netRetry = new() { Interval = TimeSpan.FromSeconds(30) };

    /// <summary>Сеть, какой она была после прошлого восстановления связи (см. NetSignature); null — ещё не знаем.</summary>
    private string? _netBaseline;
    /// <summary>За время ожидания сеть хоть раз была не такой, как раньше (VPN пропал и вернулся — в конце всё как было, но связь рвалась).</summary>
    private bool _netChanged;
    /// <summary>Компьютер проснулся: восстанавливаем связь, даже если сеть выглядит так же.</summary>
    private bool _netForce;
    private DateTime _lastRecoverUtc;
    private bool _recovering;
    private static readonly TimeSpan RecoverMinInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReloadStagger = TimeSpan.FromMilliseconds(500);

    /// <summary>Только у основного окна: следит за сетью и сном компьютера.</summary>
    private void WatchNetwork()
    {
        // Смена сети приходит пачкой событий (адаптер VPN пропал, появился, получил адрес) — ждём, пока она уляжется.
        _netSettle.Tick += async (_, _) =>
        {
            _netSettle.Stop();
            await SettleNetworkAsync();
        };
        // Страницы, которые не загрузились из-за сети, пробуем снова, даже если Windows не сообщила о смене сети.
        _netRetry.Tick += (_, _) => RetryFailedApps();
        _netRetry.Start();

        // События сети приходят в фоновом потоке — там же и смотрим, какая сеть теперь (это может занять десятки мс).
        NetworkAddressChangedEventHandler onAddress = (_, _) => OnNetworkEvent();
        NetworkAvailabilityChangedEventHandler onAvailability = (_, _) => OnNetworkEvent();
        PowerModeChangedEventHandler onPower = (_, e) =>
        {
            if (e.Mode == PowerModes.Resume) Dispatcher.BeginInvoke(() => { _netForce = true; QueueRecover(); });
        };
        NetworkChange.NetworkAddressChanged += onAddress;
        NetworkChange.NetworkAvailabilityChanged += onAvailability;
        SystemEvents.PowerModeChanged += onPower;
        _ = Task.Run(() =>
        {
            var sig = NetSignature();
            Dispatcher.BeginInvoke(() => _netBaseline ??= sig);
        });
        // Подписки статические: без отписки они держали бы окно (и вызывали его) и после закрытия.
        Closed += (_, _) =>
        {
            _netSettle.Stop();
            _netRetry.Stop();
            NetworkChange.NetworkAddressChanged -= onAddress;
            NetworkChange.NetworkAvailabilityChanged -= onAvailability;
            SystemEvents.PowerModeChanged -= onPower;
        };
    }

    /// <summary>Событие сети (фоновый поток): запоминаем, стала ли сеть другой, и ждём, пока всё уляжется.</summary>
    private void OnNetworkEvent()
    {
        var sig = NetSignature();
        Dispatcher.BeginInvoke(() =>
        {
            if (sig != _netBaseline) _netChanged = true;
            QueueRecover();
        });
    }

    /// <summary>
    /// Как выглядит сеть сейчас: есть ли она, какие адаптеры работают, их IPv4-адреса и шлюзы. События сети приходят
    /// и без настоящих изменений (обновился адрес IPv6, виртуальный адаптер), а перезагрузка приложений из-за них — лишняя.
    /// </summary>
    private static string NetSignature()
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
            App.Log(ex);
            return Guid.NewGuid().ToString(); // не узнали — считаем, что сеть поменялась (как раньше)
        }
    }

    private void QueueRecover()
    {
        _netSettle.Stop();
        _netSettle.Start();
    }

    /// <summary>Сеть улеглась: если она правда менялась (или компьютер проснулся) — восстанавливаем связь приложений.</summary>
    private async Task SettleNetworkAsync()
    {
        var sig = await Task.Run(NetSignature);
        if (sig != _netBaseline) _netChanged = true;
        _netBaseline = sig;
        if (!_netChanged && !_netForce) return;
        if (!NetworkInterface.GetIsNetworkAvailable()) return; // сети нет — дождёмся, когда появится (флаги остаются)
        // Не чаще раза в 15 секунд (кроме пробуждения): сеть, которая «дребезжит», не должна без конца перезагружать приложения.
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
    /// Сеть поменялась и снова есть: приложения заново устанавливают связь. Перезагрузки — по одной, с паузой
    /// в полсекунды: все сразу нагружали компьютер и подвешивали окно.
    /// </summary>
    private async Task RecoverConnectionsAsync()
    {
        if (_recovering) return;
        _recovering = true;
        try
        {
            var reloaded = false;
            foreach (var site in AllSites.ToList())
            {
                var cw = site.View.CoreWebView2;
                if (!site.IsAlive || cw == null) continue;
                try
                {
                    if (site.LoadFailed || !IsOnScreen(site))
                    {
                        if (reloaded) await Task.Delay(ReloadStagger);
                        if (!site.IsAlive || site.View.CoreWebView2 != cw) continue; // пока ждали, приложение выгрузили
                        cw.Reload();
                        reloaded = true;
                    }
                    else _ = cw.ExecuteScriptAsync("window.dispatchEvent(new Event('online'))");
                }
                catch (Exception ex) { App.Log(ex); }
            }
        }
        finally { _recovering = false; }
    }

    private void RetryFailedApps()
    {
        if (!NetworkInterface.GetIsNetworkAvailable()) return;
        foreach (var site in AllSites)
        {
            if (!site.IsAlive || !site.LoadFailed || site.IsLoading || site.View.CoreWebView2 is not { } cw) continue;
            try { cw.Reload(); } catch (Exception ex) { App.Log(ex); }
        }
    }

    /// <summary>Приложение сейчас видно: в попапе, в отдельном окне или открыто в окне браузера, которое на экране.</summary>
    private bool IsOnScreen(PinnedSite site) =>
        _edge?.IsShowing(site) == true
        || AllWindows.Any(w => w._active == site && w.IsVisible && !w._inTray && w.WindowState != WindowState.Minimized);

    /// <summary>Ошибка загрузки из-за сети (а не отмена перехода и не ответ сайта).</summary>
    private static bool IsNetworkError(CoreWebView2WebErrorStatus status) => status is
        CoreWebView2WebErrorStatus.Disconnected or CoreWebView2WebErrorStatus.ConnectionAborted
        or CoreWebView2WebErrorStatus.ConnectionReset or CoreWebView2WebErrorStatus.CannotConnect
        or CoreWebView2WebErrorStatus.HostNameNotResolved or CoreWebView2WebErrorStatus.Timeout
        or CoreWebView2WebErrorStatus.ServerUnreachable;

    // ───────────────────────────── ссылки во внешний браузер ─────────────────────────────

    /// <summary>
    /// Ссылку из приложения открыть во внешнем браузере: так выбрано для панели, с которой приложение открыто
    /// (открытое в самом окне браузера считается открытым с боковой). Окна входа в аккаунт (window.open с размером)
    /// и пустые окна, в которые страница потом сама что-то загрузит, всегда остаются здесь — иначе вход не сработает.
    /// </summary>
    private bool OpensExternally(PinnedSite app, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (!e.IsUserInitiated) return false;
        if (!Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return false;
        try
        {
            var f = e.WindowFeatures;
            if (f.HasSize || f.HasPosition) return false;
        }
        catch { /* признаков окна нет */ }
        var target = _edge?.SourceOf(app) == PopupSource.Edge ? _ui.EdgeLinks : _ui.SidebarLinks;
        return target == LinkTarget.External;
    }

    /// <summary>Открывает адрес в браузере, выбранном в Windows по умолчанию, и даёт ему забрать фокус.</summary>
    private static void OpenExternally(string url)
    {
        // Щелчок по ссылке был у нас, поэтому право вывести окно вперёд сейчас у нас: передаём его любому процессу —
        // иначе Windows может оставить уже запущенный браузер позади и только мигнуть его кнопкой на панели задач.
        try { Native.AllowSetForegroundWindow(-1 /* ASFW_ANY */); } catch { /* не критично */ }
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { App.Log(ex); }
    }
}
