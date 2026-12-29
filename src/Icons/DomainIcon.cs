namespace MyBrowser.Next;

/// <summary>
/// Icon for pages without their own (as in Yandex Browser; WPF: DomainIconScript). A script in the page checks whether there is a working icon
/// (declared or /favicon.ico); if not, favicon.ico of the main domain and its www (store.epicgames.com → epicgames.com),
/// and if those are missing too, the first logo picture on the page. What is found is attached as &lt;link rel=icon&gt;, and the icon arrives
/// via FaviconChanged like a normal one. The requests are made by the page the user opened.
/// </summary>
public static class DomainIcon
{
    public const string Script = """
        (function (key) {
          if (window.top !== window || window.__mbIcon) return;
          window.__mbIcon = 1;
          // A picture by address: the address if it loaded within 4 seconds, otherwise null (a site may not answer at all).
          function load(u) {
            return new Promise(function (res) {
              var done = false, i = new Image();
              function end(v) { if (!done) { done = true; clearTimeout(t); res(v); } }
              var t = setTimeout(function () { end(null); }, 4000);
              i.onload = function () { end(i.naturalWidth > 0 ? u : null); };
              i.onerror = function () { end(null); };
              i.src = u;
            });
          }
          function attach(u) {
            document.querySelectorAll('link[rel~="icon" i]').forEach(function (l) { l.remove(); });
            var l = document.createElement('link'); l.rel = 'icon'; l.href = u;
            (document.head || document.documentElement).appendChild(l);
          }
          // The first picture on the page that looks like a logo (as Yandex picks): visible, nearly square, 12–256 px.
          function pageLogo() {
            return new Promise(function (res) {
              var els = document.querySelectorAll('svg, img');
              for (var n = 0; n < els.length; n++) {
                var el = els[n], r = el.getBoundingClientRect();
                if (r.width < 12 || r.height < 12 || r.width > 256 || r.height > 256) continue;
                var k = r.width / r.height;
                if (k < 0.6 || k > 1.7) continue;
                var src;
                if (el.tagName.toLowerCase() === 'svg') {
                  var c = el.cloneNode(true);
                  c.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
                  if (!c.getAttribute('viewBox')) c.setAttribute('viewBox', '0 0 ' + r.width + ' ' + r.height);
                  c.setAttribute('width', '64'); c.setAttribute('height', '64');
                  c.style.color = getComputedStyle(el).color;
                  src = 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(new XMLSerializer().serializeToString(c));
                } else {
                  if (!el.complete || !el.naturalWidth) continue;
                  src = el.currentSrc || el.src;
                }
                var img = new Image();
                img.onload = function () {
                  try {
                    var cv = document.createElement('canvas'); cv.width = cv.height = 64;
                    cv.getContext('2d').drawImage(img, 0, 0, 64, 64);
                    res(cv.toDataURL('image/png'));
                  } catch (e) { res(src); } // a picture from another site: as a link to it
                };
                img.onerror = function () { res(null); };
                img.src = src;
                return;
              }
              res(null);
            });
          }
          setTimeout(function () {
            var own = document.querySelector('link[rel~="icon" i]');
            load(own ? own.href : location.origin + '/favicon.ico').then(function (ok) {
              if (ok) return;
              var list = ['https://' + key + '/favicon.ico', 'https://www.' + key + '/favicon.ico']
                .filter(function (u) { return u.indexOf('https://' + location.host + '/') !== 0; });
              Promise.all(list.map(load)).then(function (found) {
                var u = found.filter(Boolean)[0];
                if (u) { attach(u); return; }
                pageLogo().then(function (d) { if (d) attach(d); });
              });
            });
          }, 800);
        })
        """;

    /// <summary>Run in a loaded tab page (also for pages with an error response: the page is shown but has no icon).</summary>
    public static void Run(Microsoft.Web.WebView2.Core.CoreWebView2 cw, Microsoft.Web.WebView2.Core.CoreWebView2NavigationCompletedEventArgs e)
    {
        try
        {
            if (!(e.IsSuccess || e.HttpStatusCode > 0) || MainWindow.SiteKey(cw.Source) is not { } key) return;
            _ = cw.ExecuteScriptAsync(Script + "('" + key.Replace("'", "") + "')");
        }
        catch { /* the page was closed */ }
    }
}
