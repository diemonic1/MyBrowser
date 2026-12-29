using System.Diagnostics;
using System.Net.NetworkInformation;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>Сетевые мелочи, общие для окна и приложений.</summary>
public static class Network
{
    /// <summary>Ошибка загрузки из-за сети (а не отмена перехода и не ответ сайта).</summary>
    public static bool IsNetworkError(CoreWebView2WebErrorStatus status) => status is
        CoreWebView2WebErrorStatus.Disconnected or CoreWebView2WebErrorStatus.ConnectionAborted
        or CoreWebView2WebErrorStatus.ConnectionReset or CoreWebView2WebErrorStatus.CannotConnect
        or CoreWebView2WebErrorStatus.HostNameNotResolved or CoreWebView2WebErrorStatus.Timeout
        or CoreWebView2WebErrorStatus.ServerUnreachable;

    /// <summary>
    /// Как выглядит сеть сейчас: есть ли она, какие адаптеры работают, их IPv4-адреса и шлюзы. События сети приходят
    /// и без настоящих изменений (обновился адрес IPv6, виртуальный адаптер), а перезагрузка приложений из-за них — лишняя.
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
            return Guid.NewGuid().ToString(); // не узнали — считаем, что сеть поменялась
        }
    }

    /// <summary>Открывает адрес в браузере, выбранном в Windows по умолчанию, и даёт ему забрать фокус.</summary>
    public static void OpenExternally(string url)
    {
        // Щелчок по ссылке был у нас, поэтому право вывести окно вперёд сейчас у нас: передаём его любому процессу —
        // иначе Windows может оставить уже запущенный браузер позади и только мигнуть его кнопкой на панели задач.
        try { Native.AllowSetForegroundWindow(-1 /* ASFW_ANY */); } catch { /* не критично */ }
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { Journal.Log(ex); }
    }
}

/// <summary>
/// Связь приложений после обрыва сети и ссылки из приложений во внешний браузер.
///
/// Обрыв: когда сеть пропадает и возвращается (переподключился VPN, сменился Wi-Fi, компьютер проснулся), страница
/// приложения часто остаётся с «мёртвым» соединением: сайт не узнаёт, что соединение оборвалось (VPN рвёт его молча),
/// и уведомления перестают приходить. Поэтому после любой смены сети приложения сами восстанавливают связь:
/// скрытые (их сейчас не видно) перезагружаются, а открытым на экране сообщаем «сеть снова есть» — так не теряется
/// то, что в них сейчас делают; открытое, но не загрузившееся из-за сети, тоже перезагружается.
/// (Порт MainWindow.Network WPF-версии; «компьютер проснулся» приходит из скрытого окна — <see cref="SystemWindow"/>.)
/// </summary>
public sealed partial class MainWindow
{
    private DispatcherQueueTimer _netSettle = null!, _netRetry = null!;

    /// <summary>Сеть, какой она была после прошлого восстановления связи (см. Network.Signature); null — ещё не знаем.</summary>
    private string? _netBaseline;
    /// <summary>За время ожидания сеть хоть раз была не такой, как раньше (VPN пропал и вернулся — в конце всё как было, но связь рвалась).</summary>
    private bool _netChanged;
    /// <summary>Компьютер проснулся: восстанавливаем связь, даже если сеть выглядит так же.</summary>
    private bool _netForce;
    private DateTime _lastRecoverUtc;
    private bool _recovering;
    private static readonly TimeSpan RecoverMinInterval = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan ReloadStagger = TimeSpan.FromMilliseconds(500);

    /// <summary>Следит за сетью и сном компьютера, обрабатывает ссылки приложений.</summary>
    private void WatchNetwork()
    {
        // Смена сети приходит пачкой событий (адаптер VPN пропал, появился, получил адрес) — ждём, пока она уляжется.
        _netSettle = DispatcherQueue.CreateTimer();
        _netSettle.Interval = TimeSpan.FromSeconds(4);
        _netSettle.IsRepeating = false;
        _netSettle.Tick += async (_, _) => await SettleNetworkAsync();
        // Страницы, которые не загрузились из-за сети, пробуем снова, даже если Windows не сообщила о смене сети.
        _netRetry = DispatcherQueue.CreateTimer();
        _netRetry.Interval = TimeSpan.FromSeconds(30);
        _netRetry.Tick += (_, _) => RetryFailedApps();
        _netRetry.Start();

        // События сети приходят в фоновом потоке — там же и смотрим, какая сеть теперь (это может занять десятки мс).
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
        // Подписки статические: без отписки они держали бы окно (и вызывали его) и после закрытия.
        Closed += (_, _) =>
        {
            _netSettle.Stop();
            _netRetry.Stop();
            NetworkChange.NetworkAddressChanged -= onAddress;
            NetworkChange.NetworkAvailabilityChanged -= onAvailability;
            SystemWindow.Resumed -= onResume;
        };

        // Приложения: окна страниц и ссылки «в новом окне».
        Site.PageReady += OnAppPageReady;
        Site.NewWindowRequested += OnAppNewWindow;
        Closed += (_, _) =>
        {
            Site.PageReady -= OnAppPageReady;
            Site.NewWindowRequested -= OnAppNewWindow;
        };
    }

    private void OnAppPageReady(Site site, CoreWebView2 cw) => AttachPageExtras(cw, site.Context, null, site);

    /// <summary>Событие сети (фоновый поток): запоминаем, стала ли сеть другой, и ждём, пока всё уляжется.</summary>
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

    /// <summary>Сеть улеглась: если она правда менялась (или компьютер проснулся) — восстанавливаем связь приложений.</summary>
    private async Task SettleNetworkAsync()
    {
        var sig = await Task.Run(Network.Signature);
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
            foreach (var site in Apps.All.ToList())
            {
                var cw = site.View?.CoreWebView2;
                if (!site.IsAlive || cw == null) continue;
                try
                {
                    if (site.LoadFailed || !site.IsInPopup)
                    {
                        if (reloaded) await Task.Delay(ReloadStagger);
                        if (!site.IsAlive || site.View?.CoreWebView2 != cw) continue; // пока ждали, приложение выгрузили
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

    // ───────────────────────────── ссылки из приложений ─────────────────────────────

    /// <summary>
    /// Ссылка из приложения — во внешний браузер, если так выбрано для панели, с которой приложение открыто
    /// (открытое в самом окне браузера считается открытым с боковой). Окна входа в аккаунт (window.open с размером)
    /// и пустые окна, в которые страница потом сама что-то загрузит, всегда остаются здесь — иначе вход не сработает.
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
        catch { /* признаков окна нет */ }
        var target = _edge?.SourceOf(app) == PopupSource.Edge ? _ui.EdgeLinks : _ui.SidebarLinks;
        return target == LinkTarget.External;
    }

    /// <summary>
    /// Ссылка «в новом окне» из приложения: во внешний браузер (по настройке) или новой вкладкой браузера. Попап приложения
    /// при этом убирается, чтобы он не заслонял открытое.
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
        // Вынесли видео приложения: «вернуться» открывает приложение там же, где по щелчку на уведомлении.
        if (VideoWindow.TryOpen(e, app.Context, app.View, near, () => OpenFromNotification(app, null), ex => SayNotOpened(ex, app.Context))) return;
        // «Картинка в картинке» попап не заслоняет; всплывающее окно (вход) открылось бы под ним — попап убирается.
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
        // Новой вкладкой — в окне браузера, с которым работают (их может быть несколько). Вкладка получает настоящее новое окно
        // движка: вход через всплывающее окно (Google, Microsoft) возвращается в приложение (WPF: OnNewWindow, e.NewWindow).
        var w = Focused ?? this;
        if (e.IsUserInitiated)
        {
            _edge?.ClosePopup();
            w.BringToFront();
        }
        _ = w.OpenLinkedTabAsync(e, app.Context, after: w._active);
    }
}
