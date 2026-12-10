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

    /// <summary>Только у основного окна: следит за сетью и сном компьютера.</summary>
    private void WatchNetwork()
    {
        // Смена сети приходит пачкой событий (адаптер VPN пропал, появился, получил адрес) — ждём, пока она уляжется.
        _netSettle.Tick += (_, _) =>
        {
            _netSettle.Stop();
            RecoverConnections();
        };
        // Страницы, которые не загрузились из-за сети, пробуем снова, даже если Windows не сообщила о смене сети.
        _netRetry.Tick += (_, _) => RetryFailedApps();
        _netRetry.Start();

        NetworkChange.NetworkAddressChanged += (_, _) => Dispatcher.BeginInvoke(QueueRecover);
        NetworkChange.NetworkAvailabilityChanged += (_, _) => Dispatcher.BeginInvoke(QueueRecover);
        SystemEvents.PowerModeChanged += (_, e) =>
        {
            if (e.Mode == PowerModes.Resume) Dispatcher.BeginInvoke(QueueRecover);
        };
        Closed += (_, _) => { _netSettle.Stop(); _netRetry.Stop(); };
    }

    private void QueueRecover()
    {
        _netSettle.Stop();
        _netSettle.Start();
    }

    /// <summary>Сеть поменялась и снова есть: приложения заново устанавливают связь.</summary>
    private void RecoverConnections()
    {
        if (!NetworkInterface.GetIsNetworkAvailable()) return; // сети нет — дождёмся, когда появится
        foreach (var site in AllSites)
        {
            var cw = site.View.CoreWebView2;
            if (!site.IsAlive || cw == null) continue;
            try
            {
                if (site.LoadFailed || !IsOnScreen(site)) cw.Reload();
                else _ = cw.ExecuteScriptAsync("window.dispatchEvent(new Event('online'))");
            }
            catch (Exception ex) { App.Log(ex); }
        }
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
