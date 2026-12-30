using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

public sealed partial class MainWindow
{
    /// <summary>Hidden page for "Site data" if the profile has none open yet (usually not needed).</summary>
    private PageView? _siteDataView;

    /// <summary>The current profile's engine: any open page — all apps and tabs of the profile share it.</summary>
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
                try { _siteDataView.Close(); } catch { /* already closed */ }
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

    /// <summary>Any connected page of this owner in any window; null: none, nothing is started for it.</summary>
    internal static CoreWebView2? PageOf(TabContext context) =>
        All.SelectMany(w => w._strip.Tabs.Select(t => (WebView2?)t.View).Append(w._home)).OfType<PageView>().Where(v => v.Context == context)
            .Concat(context.IsOpenProfile ? Apps.All.Select(s => s.View) : []).Select(v => v?.CoreWebView2).FirstOrDefault(cw => cw != null);

    /// <summary>The profile is closing: the hidden "Site data" page too.</summary>
    private void CloseSiteDataView()
    {
        if (_siteDataView == null) return;
        _pages.Children.Remove(_siteDataView);
        try { _siteDataView.Close(); } catch { /* already closed */ }
        _siteDataView = null;
    }
}
