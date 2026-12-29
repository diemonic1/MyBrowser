using System.Net.NetworkInformation;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

/// <summary>
/// Watchdog for app page loading: an empty page stuck in the middle of loading is reloaded automatically.
///
/// After the computer is turned on, the autostarted program opens the "load right away" apps while the network (DNS, VPN) does not
/// work properly yet. A request can hang: the engine reports neither success nor error, so the retry on
/// <see cref="Site.LoadFailed"/> does not fire, and the popup stays a dark blank screen. The second case: the page
/// "has loaded" but its script has not: also blank, but this shows only when the app is open (a hidden page
/// is allowed to draw nothing).
/// A page with anything at all on it is left alone.
/// </summary>
internal sealed class LoadGuard
{
    private static readonly TimeSpan Every = TimeSpan.FromSeconds(3);
    /// <summary>How long to wait for a hung load; longer with each attempt, but at most a minute.</summary>
    private static readonly TimeSpan StallAfter = TimeSpan.FromSeconds(15), StallMax = TimeSpan.FromSeconds(60);
    /// <summary>How long an open, "loaded" page may stay blank, and how many times to reload it.</summary>
    private static readonly TimeSpan BlankAfter = TimeSpan.FromSeconds(8);
    private const int BlankReloads = 3;

    /// <summary>Nothing is visible on the page: no text, images or fields (shadow trees count as content).</summary>
    private const string BlankScript = """
        (() => {
          const b = document.body;
          if (!b) return true;
          if ((b.innerText || '').trim()) return false;
          for (const e of b.querySelectorAll('*')) {
            if (e.shadowRoot) return false;
            if (/^(img|svg|canvas|video|iframe|embed|object|input|textarea|button)$/i.test(e.tagName)) {
              const r = e.getBoundingClientRect();
              if (r.width > 0 && r.height > 0) return false;
            }
          }
          return true;
        })()
        """;

    private readonly Site _site;
    private readonly WebView2 _view;
    private readonly DispatcherQueueTimer _timer;
    private ulong _navigation;
    private bool _loading, _done, _checking;
    private int _stalls, _blanks;
    private DateTime _startedAt = DateTime.UtcNow;
    private DateTime? _visibleSince;

    private LoadGuard(Site site, WebView2 view)
    {
        _site = site;
        _view = view;
        _timer = view.DispatcherQueue.CreateTimer();
        _timer.Interval = Every;
        _timer.Tick += async (_, _) => await CheckAsync();
        view.CoreWebView2.NavigationStarting += (_, e) =>
        {
            _navigation = e.NavigationId;
            _loading = true;
            _done = false;
            _startedAt = DateTime.UtcNow;
            _visibleSince = null;
            _timer.Start();
        };
        view.CoreWebView2.NavigationCompleted += (_, e) =>
        {
            if (e.NavigationId != _navigation) return; // the previous load, interrupted by a new one
            _loading = false;
            // The error is shown by ErrorPage and retried by MainWindow.RetryFailedApps.
            if (!e.IsSuccess) _done = true;
        };
    }

    /// <summary>Watch an app page (the engine is attached, the URL is not opened yet).</summary>
    public static void Watch(Site site, WebView2 view) => _ = new LoadGuard(site, view);

    private async Task CheckAsync()
    {
        if (_site.View != _view || _done) { _timer.Stop(); return; }
        if (_checking) return;
        var now = DateTime.UtcNow;
        bool stalled;
        if (_loading)
        {
            var wait = TimeSpan.FromSeconds(Math.Min(StallMax.TotalSeconds, StallAfter.TotalSeconds * (_stalls + 1)));
            if (now - _startedAt < wait) return;
            stalled = true;
        }
        else
        {
            if (!_site.IsInPopup) { _visibleSince = null; return; }
            if (now - (_visibleSince ??= now) < BlankAfter) return;
            stalled = false;
        }
        if (!NetworkInterface.GetIsNetworkAvailable()) return;

        _checking = true;
        try
        {
            var navigation = _navigation;
            var blank = await IsBlankAsync();
            if (_site.View != _view || navigation != _navigation) return; // the page moved on while we were checking
            // No answer: a hung load is retried, a loaded page (busy with its own work) is left alone.
            if (!(blank ?? stalled))
            {
                if (blank == false) { _stalls = _blanks = 0; _done = true; }
                return;
            }
            if (!stalled && ++_blanks > BlankReloads) { _done = true; return; } // the page is just like that
            if (stalled) _stalls++;
            Journal.Log(new Exception($"App: the page is blank ({(stalled ? "loading hung" : "loaded without content")}), reloading"));
            _startedAt = now;
            _visibleSince = null;
            // The URL has not opened yet (blank about:blank page): nothing to reload, open it again.
            var cw = _view.CoreWebView2;
            if (cw.Source is null or "" or "about:blank") cw.Navigate(_site.StartUrl);
            else cw.Reload();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _checking = false; }
    }

    /// <summary>Whether the page is blank; null if it did not answer within 5 seconds.</summary>
    private async Task<bool?> IsBlankAsync()
    {
        var ask = _view.CoreWebView2.ExecuteScriptAsync(BlankScript).AsTask();
        if (await Task.WhenAny(ask, Task.Delay(TimeSpan.FromSeconds(5))) != ask) return null;
        return await ask switch { "true" => true, "false" => false, _ => null };
    }
}
