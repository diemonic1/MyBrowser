using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser;

/// <summary>
/// Попап над выделенным текстом страницы. Пока текст выделяют мышью, ничего не происходит; отпустили кнопку — над
/// выделением появляется маленькая горизонтальная панель: лупа (искать выделенное в выбранном поисковике, как пункт
/// «Искать «…»» в меню правой кнопки) и «Копировать». Обе кнопки после своего действия снимают выделение.
/// Панель рисует сама страница (скрипт SelectionScript, закрытый shadow DOM — стили сайта её не трогают), поэтому
/// поверх страницы нет окна программы и ничего не мигает. В полях ввода панель не появляется.
/// </summary>
public partial class MainWindow
{
    /// <summary>
    /// Метка сообщений панели в этом запуске: сообщение «скопировать»/«искать» принимается, только если его прислал
    /// наш скрипт (метку видит лишь он — сама страница не может подделать запись в буфер обмена).
    /// </summary>
    private static readonly string SelectionToken = Guid.NewGuid().ToString("N");

    private static string SelectionScript => """
        (function (token) {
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
            + 'svg{width:16px;height:16px;fill:none;stroke:currentColor;stroke-width:2;stroke-linecap:round;stroke-linejoin:round}';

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
            bar.appendChild(button('search', 'Найти в поисковике', svg([['circle', { cx: 11, cy: 11, r: 7 }], ['path', { d: 'M20 20l-4.2-4.2' }]])));
            bar.appendChild(button('copy', 'Копировать', svg([['rect', { x: 9, y: 9, width: 11, height: 11, rx: 2 }], ['path', { d: 'M5 15V6a2 2 0 0 1 2-2h9' }]])));
            root.appendChild(bar);
            // Нажатие на панель не снимает выделение и не доходит до страницы.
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
            // Над первой строкой выделения: одна строка — по её середине, несколько — там, где отпустили мышь.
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
        """ + "('" + SelectionToken + "');";

    /// <summary>Нажали кнопку панели над выделенным текстом (SelectionScript). true — сообщение было от неё.</summary>
    private bool HandleSelectionMessage(PageHost host, string message)
    {
        if (!message.StartsWith("mbsel|", StringComparison.Ordinal)) return false;
        var parts = message.Split('|', 4);
        if (parts.Length < 4 || parts[1] != SelectionToken) return true;
        var text = parts[3];
        switch (parts[2])
        {
            case "search":
                if (text.Trim().Length == 0) break;
                OpenUrlInNewTab(UrlUtil.SearchUrl(_ui.SearchEngine, text));
                if (host is not BrowserTab) ShowThisWindow(); // искали из приложения (попап, окно) — показываем браузер
                break;
            case "copy":
                for (var attempt = 0; attempt < 3; attempt++)
                {
                    try { Clipboard.SetText(text); break; }
                    catch { System.Threading.Thread.Sleep(30); } // буфер обмена занят другой программой
                }
                break;
        }
        return true;
    }
}
