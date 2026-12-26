using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

public sealed partial class MainWindow
{
    /// <summary>Скрытая страница для «Данных сайтов», если в профиле ещё не открыто ни одной (обычно не нужна).</summary>
    private WebView2? _siteDataView;

    /// <summary>Движок текущего профиля: любая открытая страница — у всех приложений и вкладок профиля он общий.</summary>
    public async Task<CoreWebView2?> SiteDataViewAsync()
    {
        var context = WindowContext;
        var views = _strip.Tabs.Where(t => t.Context == context).Select(t => (WebView2)t.View).Append(_home).Concat(Apps.All.Select(s => s.View)).Append(_siteDataView);
        foreach (var view in views)
            if (view?.CoreWebView2 is { } cw) return cw;
        if (context.IsClosed) return null;
        try
        {
            if (_siteDataView != null)
            {
                _pages.Children.Remove(_siteDataView);
                try { _siteDataView.Close(); } catch { /* уже закрыта */ }
            }
            _siteDataView = new PageView(context) { Visibility = Visibility.Collapsed };
            _pages.Children.Add(_siteDataView);
            await context.Engine.AttachAsync(_siteDataView);
            return _siteDataView.CoreWebView2;
        }
        catch (OperationCanceledException) { return null; }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return null;
        }
    }

    /// <summary>Профиль закрывается: скрытая страница для «Данных сайтов» тоже.</summary>
    private void CloseSiteDataView()
    {
        if (_siteDataView == null) return;
        _pages.Children.Remove(_siteDataView);
        try { _siteDataView.Close(); } catch { /* уже закрыта */ }
        _siteDataView = null;
    }
}
