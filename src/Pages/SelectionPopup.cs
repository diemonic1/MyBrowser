using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Popup above selected page text. While text is being selected with the mouse nothing happens; on release a small
/// horizontal panel appears above the selection: a magnifier (search the selection in the chosen search engine, like the
/// right-click menu item "Search for …") and "Copy". Both buttons clear the selection after their action.
/// The panel is drawn by the page itself (script <see cref="Script"/>, closed shadow DOM, so site styles do not touch it), so
/// there is no program window over the page and nothing flickers. No panel in input fields. (Port of MainWindow.Selection.)
/// </summary>
public static class SelectionPopup
{
    /// <summary>
    /// Mark of the panel's messages in this launch: a "copy"/"search" message is accepted only if sent by
    /// our script (only it sees the mark, so the page itself cannot forge a clipboard write).
    /// </summary>
    public static readonly string Token = Guid.NewGuid().ToString("N");

    public static string Script => """
        (function (token, searchTitle, copyTitle, glass) {
          if (window.top !== window || window.__mbSel) return;
          window.__mbSel = 1;
          var post = window.chrome && chrome.webview && chrome.webview.postMessage.bind(chrome.webview);
          if (!post) return;
          var host = null, bar = null, mouseX = 0;

          function el(tag, ns) { return ns ? document.createElementNS('http://www.w3.org/2000/svg', tag) : document.createElement(tag); }
          function svg(parts) {
            var s = el('svg', 1);
            s.setAttribute('viewBox', '0 0 24 24');
            parts.forEach(function (p) {
              var n = el(p[0], 1);
              for (var k in p[1]) n.setAttribute(k, p[1][k]);
              s.appendChild(n);
            });
            return s;
          }
          function button(action, title, icon) {
            var b = el('button');
            b.setAttribute('data-a', action);
            b.title = title;
            b.appendChild(icon);
            return b;
          }
          var css = '.bar{display:flex;gap:2px;padding:4px;background:#1f1f23;border:1px solid #3a3a40;border-radius:10px;'
            + 'box-shadow:0 4px 16px rgba(0,0,0,.45);opacity:0;transition:opacity .12s ease-out}'
            + '.bar.on{opacity:1}'
            + 'button{all:unset;box-sizing:border-box;width:32px;height:30px;display:flex;align-items:center;justify-content:center;'
            + 'border-radius:7px;cursor:pointer;color:#e8e8e8}'
            + 'button:hover{background:#34343a}'
            + 'svg{width:16px;height:16px;fill:none;stroke:currentColor;stroke-width:2;stroke-linecap:round;stroke-linejoin:round}'
            + (glass ? '.bar{background:rgba(30,30,36,' + glass.fill + ');backdrop-filter:' + glass.filter + ';border-color:rgba(255,255,255,.2)}'
              + 'button:hover{background:rgba(255,255,255,.16)}' : '');

          function build() {
            host = el('mybrowser-selection');
            host.style.cssText = 'all:initial;position:fixed;z-index:2147483647;left:0;top:0;display:none;';
            var root = host.attachShadow({ mode: 'closed' });
            try {
              var sheet = new CSSStyleSheet();
              sheet.replaceSync(css);
              root.adoptedStyleSheets = [sheet];
            } catch (e) {
              var st = el('style'); st.textContent = css; root.appendChild(st);
            }
            bar = el('div');
            bar.className = 'bar';
            bar.appendChild(button('search', searchTitle, svg([['circle', { cx: 11, cy: 11, r: 7 }], ['path', { d: 'M20 20l-4.2-4.2' }]])));
            bar.appendChild(button('copy', copyTitle, svg([['rect', { x: 9, y: 9, width: 11, height: 11, rx: 2 }], ['path', { d: 'M5 15V6a2 2 0 0 1 2-2h9' }]])));
            root.appendChild(bar);
            // Pressing the panel does not clear the selection and does not reach the page.
            root.addEventListener('mousedown', function (e) { e.preventDefault(); e.stopPropagation(); }, true);
            root.addEventListener('click', function (e) {
              var b = e.target.closest && e.target.closest('button');
              if (!b) return;
              e.preventDefault(); e.stopPropagation();
              var s = window.getSelection(), raw = s ? s.toString() : '';
              var action = b.getAttribute('data-a');
              var text = action === 'search' ? raw.replace(/\s+/g, ' ').trim() : raw;
              if (text.trim()) post('mbsel|' + token + '|' + action + '|' + text);
              if (s) s.removeAllRanges();
              hide();
            }, true);
          }

          function hide() {
            if (!host || host.style.display === 'none') return;
            host.style.display = 'none';
            bar.classList.remove('on');
          }

          function editable(n) {
            var e = n && (n.nodeType === 1 ? n : n.parentElement);
            if (!e) return false;
            return e.isContentEditable || !!(e.closest && e.closest('input, textarea, select'));
          }

          function show() {
            var s = window.getSelection();
            if (!s || s.isCollapsed || s.rangeCount === 0 || !s.toString().trim()) { hide(); return; }
            var active = document.activeElement;
            if (editable(s.anchorNode) || editable(s.focusNode) || (active && active.matches && active.matches('input, textarea'))) { hide(); return; }
            var range = s.getRangeAt(0), rects = range.getClientRects();
            var box = range.getBoundingClientRect();
            if (!rects.length && !box.width && !box.height) { hide(); return; }
            var first = rects.length ? rects[0] : box, last = rects.length ? rects[rects.length - 1] : box;
            if (!host) build();
            if (!host.isConnected) (document.body || document.documentElement).appendChild(host);
            host.style.display = 'block';
            var w = bar.offsetWidth, h = bar.offsetHeight, vw = document.documentElement.clientWidth || window.innerWidth;
            // Above the first line of the selection: for one line at its middle, for several where the mouse was released.
            var cx = rects.length > 1 ? mouseX : (first.left + first.right) / 2;
            var x = Math.max(6, Math.min(cx - w / 2, vw - w - 6));
            var y = first.top - h - 8;
            if (y < 6) y = last.bottom + 8;
            host.style.left = Math.round(x) + 'px';
            host.style.top = Math.round(y) + 'px';
            requestAnimationFrame(function () { bar.classList.add('on'); });
          }

          function inside(e) { return host && e.composedPath && e.composedPath().indexOf(host) >= 0; }

          window.addEventListener('mouseup', function (e) {
            if (e.button !== 0 || inside(e)) return;
            mouseX = e.clientX;
            setTimeout(show, 0);
          }, true);
          window.addEventListener('mousedown', function (e) { if (!inside(e)) hide(); }, true);
          window.addEventListener('keydown', hide, true);
          window.addEventListener('scroll', hide, true);
          window.addEventListener('resize', hide);
          window.addEventListener('blur', hide);
          document.addEventListener('selectionchange', function () {
            var s = window.getSelection();
            if (!s || s.isCollapsed) hide();
          });
        })
        """ + $"('{Token}', {L.Quote(L.T("selection.search_tip"))}, {L.Quote(L.T("common.copy"))}, {(Glass.On ? Glass.Css().ToJsonString() : "null")});";

    /// <summary>
    /// Attaches the panel to a page. <paramref name="search"/> receives the text to search, <paramref name="copy"/> the text for the clipboard.
    /// </summary>
    public static async Task AttachAsync(CoreWebView2 cw, Action<string> search, Action<string> copy)
    {
        cw.WebMessageReceived += (_, e) =>
        {
            string? message = null;
            try { message = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
            if (message == null || !message.StartsWith("mbsel|", StringComparison.Ordinal)) return;
            var parts = message.Split('|', 4);
            if (parts.Length < 4 || parts[1] != Token) return;
            if (parts[2] == "search" && parts[3].Trim().Length > 0) search(parts[3]);
            else if (parts[2] == "copy") copy(parts[3]);
        };
        try { await cw.AddScriptToExecuteOnDocumentCreatedAsync(Script); }
        catch { /* the page was closed */ }
    }
}
