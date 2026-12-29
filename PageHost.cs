using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

/// <summary>
/// Every page has an engine window without content (Chrome_WidgetWin_0) inside the program window: the engine gives it keyboard focus.
/// WebView2 from WinUI puts it into a window once, at creation. When a page is moved to another window, it stays in the old one: a click on
/// the page gave focus there, and the old window popped over other programs (docs/ARCHITECTURE.md, item 42).
/// So on a move the engine window is moved along with the page (<see cref="MoveTo"/>). WebView2 does not say whose it is,
/// so we remember it when the page is attached (<see cref="Claim"/>), or, failing that, when the page gets focus: the engine passes it to its window.
/// Also here is crash protection: focusing a page whose engine window is in a disabled or minimized window crashes the program (item 36).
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

    private static readonly HookProc Proc = OnHook; // keep a reference, otherwise the GC collects the delegate
    private static nint _hook;
    /// <summary>The page that has focus now.</summary>
    private static WebView2? _focused;
    /// <summary>Identified engine windows: which belongs to whom.</summary>
    private static readonly Dictionary<nint, WeakReference<WebView2>> Owners = new();

    /// <summary>Call in the page constructor: our focus handler must run before the WebView2 one.</summary>
    public static void Attach(WebView2 view)
    {
        if (_hook == 0) _hook = SetWindowsHookExW(WH_CBT, Proc, 0, GetCurrentThreadId());
        view.GotFocus += (_, _) => { _focused = view; Shelter(view); };
        view.LostFocus += (_, _) => { if (_focused == view) _focused = null; };
    }

    /// <summary>
    /// The page was put into <paramref name="window"/>: move its engine window there too. Call right after the move, before passing focus.
    /// If the page has never had focus, its window is unknown; then <see cref="Learn"/> moves it on the first focus.
    /// </summary>
    public static void MoveTo(WebView2 view, nint window)
    {
        if (view is PageView page && BridgeOf(window) is not 0 and var bridge) page.SetParentWindow(bridge);
        foreach (var (host, owner) in Owners)
            if (owner.TryGetTarget(out var v) && v == view && IsWindow(host)) { Reparent(host, window); return; }
    }

    /// <summary>
    /// Whether the page may be given focus: neither its window nor the one holding its engine window is disabled or minimized. Otherwise the engine replies
    /// E_INVALIDARG and WebView2 from WinUI crashes the program. An engine window left in a foreign window is returned to the page along the way.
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
    /// GotFocus arrives after the focus change is decided (<see cref="PageView"/>): meanwhile the window could be disabled or minimized, and the change
    /// can no longer be cancelled; the WebView2 handler runs next. For its duration the engine window moves to an invisible service window.
    /// </summary>
    private static void Shelter(WebView2 view)
    {
        try
        {
            if (CanFocus(view)) return;
            var host = HostOf(view);
            if (host == 0) { Journal.Log(new Exception("Focus into a page of a disabled or minimized window, and its engine window is unknown")); return; }
            var front = GetForegroundWindow();
            SetParent(host, Native.HiddenOwner());
            view.DispatcherQueue.TryEnqueue(() =>
            {
                if (IsWindow(host) && WindowOf(view) is not 0 and var window) Reparent(host, window);
                if (front != 0 && GetForegroundWindow() != front) SetForegroundWindow(front); // keyboard goes to the dialog, not the service window
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Engine windows currently in the program window (a snapshot before creating a page, for <see cref="Claim"/>).</summary>
    public static HashSet<nint> HostsIn(nint window)
    {
        var found = new HashSet<nint>();
        for (nint bridge = 0; (bridge = FindWindowExW(window, bridge, "Microsoft.UI.Content.DesktopChildSiteBridge", null)) != 0;)
            for (nint host = 0; (host = FindWindowExW(bridge, host, "Chrome_WidgetWin_0", null)) != 0;) found.Add(host);
        return found;
    }

    /// <summary>
    /// A page has just been created in <paramref name="window"/>: the new engine window is its. More reliable than by focus: when two windows open
    /// in a row, focus jumps between them and one page's engine window was recorded for another. If more than one appeared (another page was being created), whose is unknown, left to <see cref="Learn"/>.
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

    /// <summary>The window inside the program window where WinUI draws the content: WebView2 creates pages in it.</summary>
    private static nint BridgeOf(nint window) => FindWindowExW(window, 0, "Microsoft.UI.Content.DesktopChildSiteBridge", null);

    private static nint OnHook(int code, nint wParam, nint lParam)
    {
        if (code == HCBT_SETFOCUS && wParam != 0 && _focused is { } view)
        {
            try { Learn(wParam, view); }
            catch (Exception ex) { Journal.Log(ex); }
        }
        // Only look: cancelling the focus change or moving the window right here is not allowed, the engine hangs together with the program.
        return CallNextHookEx(_hook, code, wParam, lParam);
    }

    private static void Learn(nint host, WebView2 view)
    {
        var name = new StringBuilder(64);
        if (GetClassNameW(host, name, name.Capacity) == 0 || name.ToString() != "Chrome_WidgetWin_0") return;
        foreach (var (h, o) in Owners.ToList())
        {
            if (!IsWindow(h) || !o.TryGetTarget(out var v)) Owners.Remove(h);
            else if (h == host || v == view) return; // already known, or focus is just moving to another page
        }
        Owners[host] = new(view);
        if (WindowOf(view) is var window && (window == 0 || GetAncestor(host, 2) == window)) return;
        // The page was moved before it ever got focus. The windows are about to fight over activation (fractions of a second):
        // move it once they settle, and bring the window with the page back to front.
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

    /// <summary>The program window the page is in now (0: none).</summary>
    public static nint WindowOf(WebView2 view)
    {
        try { return view.XamlRoot?.ContentIslandEnvironment is { } island ? Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId) : 0; }
        catch { return 0; } // the window is closing
    }
}
