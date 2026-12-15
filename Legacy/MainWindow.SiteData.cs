using System.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

public partial class MainWindow
{
    /// <summary>Скрытая страница для «Данных сайтов», если в профиле ещё не открыто ни одной (обычно не нужна).</summary>
    private WebView2? _siteDataView;

    /// <summary>Движок текущего профиля: любая открытая страница — у всех приложений и вкладок профиля он общий.</summary>
    public async Task<CoreWebView2?> SiteDataViewAsync()
    {
        var hosts = AllWindows.SelectMany(w => w._tabs.Cast<PageHost>().Append(w._home!)).Concat(AllSites);
        foreach (var host in hosts)
            if (host?.View.CoreWebView2 is { } cw && cw.Environment == _env) return cw;

        if (_env == null) return null;
        if (_siteDataView?.CoreWebView2 is { } ready && ready.Environment == _env) return ready;
        try
        {
            if (_siteDataView != null) { ContentHost.Children.Remove(_siteDataView); _siteDataView.Dispose(); }
            _siteDataView = new WebView2 { Width = 1, Height = 1, Visibility = Visibility.Hidden };
            ContentHost.Children.Add(_siteDataView);
            var options = _env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = MainProfile;
            await _siteDataView.EnsureCoreWebView2Async(_env, options);
            return _siteDataView.CoreWebView2;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            return null;
        }
    }
}
