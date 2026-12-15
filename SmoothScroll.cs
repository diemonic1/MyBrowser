using System.Globalization;
using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Плавная прокрутка колесом мыши (настройки — раздел «Общие», группа «Прокрутка»). Скрипт в странице, как у WPF-версии:
/// в движке WebView2 мягких режимов прокрутки нет.
///
/// Как гасятся рывки: каждый кадр проходит долю оставшегося пути, а время кадра для расчёта ограничено
/// (<see cref="UiSettings.SmoothScrollDamp"/>) — после подвисания страницы прокрутка продолжается с того же места, а не скачком.
/// Смена направления гасит остаток пути в старую сторону сразу.
///
/// Не трогает: тачпад и колёса с плавным шагом (движок ведёт их сам), горизонтальную прокрутку, Ctrl/Shift+колесо,
/// сайты со своей прокруткой (отменили событие сами или используют Lenis / Locomotive Scroll).
/// </summary>
public static class SmoothScroll
{
    private const string PageScript = """
        (() => {
          if (window.__mbScroll) { window.__mbScroll.set(CFG); return; }
          let cfg = CFG;
          // pos — своё дробное положение прокрутки: положение страницы движок округляет до пикселей экрана, и если каждый кадр
          // прибавлять шаг к уже округлённому scrollTop, ошибки копятся (мелкая дрожь, шаги вразнобой, на пиксель назад).
          let el = null, pending = 0, pos = 0, raf = 0, last = 0;
          window.__mbScroll = { set(c) { cfg = c; if (!cfg.on) stop(); } };

          function stop() { if (raf) cancelAnimationFrame(raf); raf = 0; last = 0; pending = 0; }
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
          const maxTop = (n) => n.scrollHeight - n.clientHeight;
          function scrollToPx(n, top) {
            if (isRoot(n)) window.scrollTo({ top, behavior: 'instant' });
            else n.scrollTo({ top, behavior: 'instant' });
          }

          function tick(now) {
            raf = 0;
            if (!el || !el.isConnected) { stop(); return; }
            let dt = last ? now - last : 1000 / 60;
            last = now;
            // Подвисла страница — считаем, будто прошёл обычный кадр: без скачка на пропущенное расстояние.
            if (cfg.damp) dt = Math.min(dt, 1000 / 50);
            const k = 1 - Math.exp(-dt / Math.max(16, cfg.ms / 4));
            const move = Math.abs(pending) < 0.5 ? pending : pending * k;
            pending -= move;
            const max = Math.max(0, maxTop(el));
            pos += move;
            // Упёрлись в край — остаток пути не нужен.
            const edge = pos <= 0 || pos >= max;
            pos = Math.min(Math.max(pos, 0), max);
            scrollToPx(el, pos);
            if (edge || pending === 0) { stop(); return; }
            raf = requestAnimationFrame(tick);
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
            // Новая цель, смена направления или страницу прокрутили иначе (полоса, клавиши) — начинаем от её положения.
            if (t !== el || !raf || Math.sign(pending) !== Math.sign(dy) || Math.abs(t.scrollTop - pos) > 2) {
              pending = 0;
              pos = t.scrollTop;
            }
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

    /// <summary>Настройки изменились: открытые страницы получают их сразу, новые документы — с новым скриптом. Зовётся из потока интерфейса.</summary>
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
