using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

/// <summary>
/// У каждой страницы есть окно движка без содержимого (Chrome_WidgetWin_0) внутри окна программы: ему движок отдаёт фокус клавиатуры.
/// WebView2 из WinUI ставит его в окно один раз, при создании. Страницу перенесли в другое окно — оно остаётся в прежнем: щелчок по
/// странице отдавал фокус туда, и прежнее окно выскакивало поверх других программ (docs/ARCHITECTURE.md, п. 42).
/// Поэтому при переносе окно движка переставляется вслед за страницей (<see cref="MoveTo"/>). Чьё оно, WebView2 не говорит —
/// запоминаем при подключении страницы (<see cref="Claim"/>), а не вышло — когда страница получает фокус: движок передаёт его своему окну.
/// Здесь же защита от вылета: фокус в страницу, чьё окно движка стоит в отключённом или свёрнутом окне, роняет программу (п. 36).
/// </summary>
internal static class PageHost
{
    private delegate nint HookProc(int code, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookExW(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint SetParent(nint hwnd, nint parent);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowExW(nint parent, nint after, string cls, string? title);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, StringBuilder name, int max);

    private const int WH_CBT = 5, HCBT_SETFOCUS = 9;

    private static readonly HookProc Proc = OnHook; // держим ссылку, иначе делегат соберёт GC
    private static nint _hook;
    /// <summary>Страница, которая сейчас в фокусе.</summary>
    private static WebView2? _focused;
    /// <summary>Опознанные окна движка: чьё какое.</summary>
    private static readonly Dictionary<nint, WeakReference<WebView2>> Owners = new();

    /// <summary>Вызывать в конструкторе страницы: наш обработчик фокуса должен сработать раньше, чем обработчик WebView2.</summary>
    public static void Attach(WebView2 view)
    {
        if (_hook == 0) _hook = SetWindowsHookExW(WH_CBT, Proc, 0, GetCurrentThreadId());
        view.GotFocus += (_, _) => { _focused = view; Shelter(view); };
        view.LostFocus += (_, _) => { if (_focused == view) _focused = null; };
    }

    /// <summary>
    /// Страницу поставили в окно <paramref name="window"/>: её окно движка — туда же. Вызывать сразу после переноса, до передачи фокуса.
    /// Страница ещё ни разу не была в фокусе — её окно неизвестно; тогда его переставит <see cref="Learn"/> при первом фокусе.
    /// </summary>
    public static void MoveTo(WebView2 view, nint window)
    {
        if (view is PageView page && BridgeOf(window) is not 0 and var bridge) page.SetParentWindow(bridge);
        foreach (var (host, owner) in Owners)
            if (owner.TryGetTarget(out var v) && v == view && IsWindow(host)) { Reparent(host, window); return; }
    }

    /// <summary>
    /// Можно ли отдать странице фокус: ни её окно, ни окно, где стоит её окно движка, не отключены и не свёрнуты. Иначе движок ответит
    /// E_INVALIDARG, а WebView2 из WinUI уронит программу. Окно движка, оставшееся в чужом окне, заодно возвращается к странице.
    /// </summary>
    public static bool CanFocus(WebView2 view)
    {
        var window = WindowOf(view);
        if (window != 0 && !Ready(window)) return false;
        if (HostOf(view) is not (not 0 and var host)) return true;
        if (window != 0) Reparent(host, window);
        return Ready(GetAncestor(host, 2 /* GA_ROOT */));
    }

    private static bool Ready(nint window) => Native.IsWindowEnabled(window) && !IsIconic(window);

    private static nint HostOf(WebView2 view)
    {
        foreach (var (host, owner) in Owners)
            if (owner.TryGetTarget(out var v) && v == view && IsWindow(host)) return host;
        return 0;
    }

    /// <summary>
    /// GotFocus приходит позже решения о переходе (<see cref="PageView"/>): за это время окно могли отключить или свернуть, а отменить
    /// переход уже нельзя — следом сработает обработчик WebView2. На время его работы окно движка уходит в невидимое служебное окно.
    /// </summary>
    private static void Shelter(WebView2 view)
    {
        try
        {
            if (CanFocus(view)) return;
            var host = HostOf(view);
            if (host == 0) { Journal.Log(new Exception("Фокус в страницу отключённого или свёрнутого окна, а её окно движка неизвестно")); return; }
            var front = GetForegroundWindow();
            SetParent(host, Native.HiddenOwner());
            view.DispatcherQueue.TryEnqueue(() =>
            {
                if (IsWindow(host) && WindowOf(view) is not 0 and var window) Reparent(host, window);
                if (front != 0 && GetForegroundWindow() != front) SetForegroundWindow(front); // клавиатура — диалогу, а не служебному окну
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Окна движка, которые сейчас стоят в окне программы (снимок до создания страницы — для <see cref="Claim"/>).</summary>
    public static HashSet<nint> HostsIn(nint window)
    {
        var found = new HashSet<nint>();
        for (nint bridge = 0; (bridge = FindWindowExW(window, bridge, "Microsoft.UI.Content.DesktopChildSiteBridge", null)) != 0;)
            for (nint host = 0; (host = FindWindowExW(bridge, host, "Chrome_WidgetWin_0", null)) != 0;) found.Add(host);
        return found;
    }

    /// <summary>
    /// Страницу только что создали в окне <paramref name="window"/>: новое окно движка — её. Так надёжнее, чем по фокусу: когда подряд открываются
    /// два окна, фокус прыгает между ними, и окно движка одной страницы записывалось на другую. Появилось не одно (одновременно создавалась другая страница) — чьё какое, неизвестно, остаётся <see cref="Learn"/>.
    /// </summary>
    public static void Claim(WebView2 view, nint window, HashSet<nint> before)
    {
        var fresh = HostsIn(window);
        fresh.ExceptWith(before);
        fresh.ExceptWith(Owners.Keys);
        if (fresh.Count == 1 && HostOf(view) == 0) Owners[fresh.First()] = new(view);
    }

    private static void Reparent(nint host, nint window)
    {
        if (GetAncestor(host, 2 /* GA_ROOT */) == window) return;
        if (BridgeOf(window) is not 0 and var bridge) SetParent(host, bridge);
    }

    /// <summary>Окно внутри окна программы, где WinUI рисует содержимое: в нём WebView2 и создаёт страницы.</summary>
    private static nint BridgeOf(nint window) => FindWindowExW(window, 0, "Microsoft.UI.Content.DesktopChildSiteBridge", null);

    private static nint OnHook(int code, nint wParam, nint lParam)
    {
        if (code == HCBT_SETFOCUS && wParam != 0 && _focused is { } view)
        {
            try { Learn(wParam, view); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        // Только смотрим: отменить переход или переставить окно прямо здесь нельзя — движок зависает вместе с программой.
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static void Learn(nint host, WebView2 view)
    {
        var name = new StringBuilder(64);
        if (GetClassNameW(host, name, name.Capacity) == 0 || name.ToString() != "Chrome_WidgetWin_0") return;
        foreach (var (h, o) in Owners.ToList())
        {
            if (!IsWindow(h) || !o.TryGetTarget(out var v)) Owners.Remove(h);
            else if (h == host || v == view) return; // уже известно; или фокус как раз переходит к другой странице
        }
        Owners[host] = new(view);
        if (WindowOf(view) is var window && (window == 0 || GetAncestor(host, 2) == window)) return;
        // Страницу перенесли раньше, чем она хоть раз получила фокус. Окна сейчас перетянут активность друг у друга (доли секунды) —
        // переставить, когда успокоятся, и вернуть вперёд окно со страницей.
        var timer = view.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(300);
        timer.IsRepeating = false;
        timer.Tick += (_, _) =>
        {
            var (old, now) = (GetAncestor(host, 2), WindowOf(view));
            if (!IsWindow(host) || now == 0 || old == now) return;
            Reparent(host, now);
            if (GetForegroundWindow() == old) SetForegroundWindow(now);
        };
        timer.Start();
    }

    /// <summary>Окно программы, где сейчас страница (0 — ни в каком).</summary>
    public static nint WindowOf(WebView2 view)
    {
        try { return view.XamlRoot?.ContentIslandEnvironment is { } island ? Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId) : 0; }
        catch { return 0; } // окно закрывается
    }
}
