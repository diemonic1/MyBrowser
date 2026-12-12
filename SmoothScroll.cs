using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser;

/// <summary>
/// Плавная прокрутка колесом мыши (настройки — в разделе «Общие», группа «Прокрутка»).
/// Своя, скриптом в странице: в движке WebView2 мягких режимов прокрутки нет (Яндекс дописывает их в свой движок).
///
/// Как гасятся рывки. Встроенная плавная прокрутка движка «догоняет по времени»: если страница на 30–40 мс занята
/// своей работой (на Steam — анимация шапки при смене направления), следующий кадр сразу прыгает на всё пропущенное
/// расстояние — это и видно как рывок. Здесь каждый кадр проходит долю оставшегося пути, а время кадра для расчёта
/// ограничено (<see cref="UiSettings.SmoothScrollDamp"/>): после подвисания прокрутка продолжается с того же места
/// плавно, а не скачком. Смена направления гасит остаток пути в старую сторону сразу.
///
/// Не трогает: тачпад и колёса с плавным шагом (движок сам ведёт их плавно), горизонтальную прокрутку, Ctrl/Shift+колесо,
/// сайты со своей прокруткой (отменили событие сами или используют Lenis / Locomotive Scroll).
/// </summary>
public static class SmoothScroll
{
    private const string PageScript = """
        (() => {
          if (window.__mbScroll) { window.__mbScroll.set(CFG); return; }
          let cfg = CFG;
          let el = null, pending = 0, carry = 0, raf = 0, last = 0;
          window.__mbScroll = { set(c) { cfg = c; if (!cfg.on) stop(); } };

          function stop() { if (raf) cancelAnimationFrame(raf); raf = 0; last = 0; pending = 0; carry = 0; }
          const root = () => document.scrollingElement || document.documentElement;
          const isRoot = (n) => n === root() || n === document.body || n === document.documentElement;
          function canScroll(n, dy) {
            if (isRoot(n)) {
              const r = root();
              return dy > 0 ? r.scrollTop + innerHeight < r.scrollHeight - 1 : r.scrollTop > 0;
            }
            if (n.scrollHeight <= n.clientHeight + 1) return false;
            const oy = getComputedStyle(n).overflowY;
            if (oy !== 'auto' && oy !== 'scroll' && oy !== 'overlay') return false;
            return dy > 0 ? n.scrollTop + n.clientHeight < n.scrollHeight - 1 : n.scrollTop > 0;
          }
          function target(e, dy) {
            for (let n = e.target instanceof Element ? e.target : null; n; n = n.parentElement || (n.getRootNode && n.getRootNode().host) || null) {
              if (isRoot(n)) break;
              if (canScroll(n, dy)) return n;
            }
            return canScroll(root(), dy) ? root() : null;
          }
          function scrollByPx(n, px) {
            if (isRoot(n)) window.scrollTo({ top: root().scrollTop + px, behavior: 'instant' });
            else n.scrollTo({ top: n.scrollTop + px, behavior: 'instant' });
          }

          function tick(now) {
            raf = 0;
            if (!el || !el.isConnected) { stop(); return; }
            let dt = last ? now - last : 1000 / 60;
            last = now;
            // Подвисла страница — считаем, будто прошёл обычный кадр: без скачка на пропущенное расстояние.
            if (cfg.damp) dt = Math.min(dt, 1000 / 50);
            const k = 1 - Math.exp(-dt / Math.max(16, cfg.ms / 4));
            let move = Math.abs(pending) < 1 ? pending : pending * k;
            pending -= move;
            carry += move;
            const px = Math.trunc(carry);
            if (px !== 0) {
              const before = el.scrollTop;
              scrollByPx(el, px);
              carry -= px;
              // Упёрлись в край — остаток пути не нужен.
              if (el.scrollTop === before) { stop(); return; }
            }
            if (Math.abs(pending) >= 0.5) raf = requestAnimationFrame(tick); else { last = 0; pending = 0; carry = 0; }
          }

          window.addEventListener('wheel', (e) => {
            if (!cfg.on || e.defaultPrevented || e.ctrlKey || e.shiftKey || e.altKey) return;
            if (e.deltaX !== 0 && Math.abs(e.deltaX) >= Math.abs(e.deltaY)) return;
            if (e.deltaY === 0) return;
            // Тачпад и колёса с плавным шагом присылают дробные шаги — их движок и так ведёт плавно.
            if (e.deltaMode === 0 && e.wheelDeltaY && e.wheelDeltaY % 120 !== 0) return;
            const h = document.documentElement;
            if (h.classList.contains('lenis') || h.classList.contains('has-scroll-smooth')) return;
            let dy = e.deltaY;
            if (e.deltaMode === 1) dy *= 40; else if (e.deltaMode === 2) dy *= innerHeight * 0.9;
            const t = target(e, dy);
            if (!t) return;
            e.preventDefault();
            if (t !== el || Math.sign(pending) !== Math.sign(dy)) { pending = 0; carry = 0; }
            el = t;
            pending += dy * cfg.step;
            if (!raf) raf = requestAnimationFrame(tick);
          }, { passive: false });
        })();
        """;

    private static readonly ConditionalWeakTable<CoreWebView2, string> Ids = new();
    private static readonly List<WeakReference<CoreWebView2>> Views = new();

    private static string Config(UiSettings s) => string.Format(CultureInfo.InvariantCulture,
        "{{on:{0},ms:{1},step:{2},damp:{3}}}",
        s.SmoothScroll ? "true" : "false", Math.Clamp(s.SmoothScrollMs, 60, 1000),
        Math.Clamp(s.SmoothScrollStep, 0.3, 4), s.SmoothScrollDamp ? "true" : "false");

    private static string Script(UiSettings s) => PageScript.Replace("CFG", Config(s));

    /// <summary>Подключает плавную прокрутку к странице (для всех её будущих документов).</summary>
    public static async Task AttachAsync(CoreWebView2 cw, UiSettings s)
    {
        try
        {
            var id = await cw.AddScriptToExecuteOnDocumentCreatedAsync(Script(s));
            Ids.AddOrUpdate(cw, id);
            lock (Views)
            {
                Views.RemoveAll(w => !w.TryGetTarget(out _));
                Views.Add(new WeakReference<CoreWebView2>(cw));
            }
        }
        catch { /* страницу закрыли */ }
    }

    /// <summary>Настройки изменились: открытые страницы получают их сразу, новые документы — с новым скриптом.</summary>
    public static void Apply(UiSettings s)
    {
        List<CoreWebView2> views;
        lock (Views) views = Views.Select(w => w.TryGetTarget(out var v) ? v : null).OfType<CoreWebView2>().ToList();
        var script = Script(s);
        var set = "window.__mbScroll && window.__mbScroll.set(" + Config(s) + ")";
        foreach (var cw in views) _ = ReapplyAsync(cw, script, set);
    }

    private static async Task ReapplyAsync(CoreWebView2 cw, string script, string set)
    {
        try
        {
            if (Ids.TryGetValue(cw, out var old)) cw.RemoveScriptToExecuteOnDocumentCreated(old);
            Ids.AddOrUpdate(cw, await cw.AddScriptToExecuteOnDocumentCreatedAsync(script));
            await cw.ExecuteScriptAsync(set);
        }
        catch { /* страницу закрыли */ }
    }
}
