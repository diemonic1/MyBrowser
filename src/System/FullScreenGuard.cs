using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Full screen (video) done ourselves, as in Chromium: the window frame is removed, and the window is placed once over the whole monitor where it was.
/// We do not use <c>FullScreenPresenter</c>: on the second monitor it left the frame and reset the window size to default, so
/// the taskbar was visible and the video jerked (docs/ARCHITECTURE.md, item 46). The "maximized" state is removed for this time too: Windows
/// immediately returns a maximized window to the work area, above the taskbar. On exit everything goes back as it was.
/// </summary>
internal sealed class FullScreenGuard
{
    private delegate nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Native.POINT p, uint flags);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetStyle(nint hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetStyle(nint hwnd, int index, nint value);

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPOS { public nint Hwnd, After; public int X, Y, W, H; public uint Flags; }

    [ComImport, Guid("602D4995-B13A-429b-A66E-1935E44F4317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList2
    {
        void HrInit();
        void AddTab(nint hwnd);
        void DeleteTab(nint hwnd);
        void ActivateTab(nint hwnd);
        void SetActiveAlt(nint hwnd);
        void MarkFullscreenWindow(nint hwnd, [MarshalAs(UnmanagedType.Bool)] bool on);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct WINDOWPLACEMENT { public int Length, Flags, Show; public Native.POINT Min, Max; public Native.RECT Normal; }

    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT p);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(nint hwnd, ref WINDOWPLACEMENT p);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);

    private const int GWL_STYLE = -16;
    private const long Frame = 0x00C00000 /* WS_CAPTION */ | 0x00040000 /* WS_THICKFRAME */ | 0x01000000 /* WS_MAXIMIZE */;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20, SWP_NOOWNERZORDER = 0x200, SWP_NOSENDCHANGING = 0x400;
    private const nuint Id = 0x4D43;

    /// <summary>Live while the window lives: Windows holds a pointer to the handler.</summary>
    private static readonly List<FullScreenGuard> Alive = new();
    private static ITaskbarList2? _taskbar;

    private readonly nint _hwnd;
    private readonly SubclassProc _proc;
    private bool _on;
    private long _removed;
    private int _session;
    private Native.RECT _before;
    private WINDOWPLACEMENT _placement;
    private Native.Monitor? _monitor, _current;

    public FullScreenGuard(nint hwnd)
    {
        _hwnd = hwnd;
        _proc = Proc;
        Alive.Add(this);
        SetWindowSubclass(hwnd, _proc, Id, 0);
    }

    public void Enter()
    {
        if (_on || Native.MonitorOf(_hwnd) is not { } monitor || !Native.GetWindowRect(_hwnd, out _before)) return;
        _monitor = _current = monitor;
        _placement = new WINDOWPLACEMENT { Length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        GetWindowPlacement(_hwnd, ref _placement);
        var style = (long)GetStyle(_hwnd, GWL_STYLE);
        _removed = style & Frame;
        _on = true;
        var session = ++_session;
        SetStyle(_hwnd, GWL_STYLE, (nint)(style & ~Frame));
        Place(monitor.Bounds);
        MarkFullscreen(true);
        Verify();
        _ = VerifyLaterAsync(session);
    }

    private async Task VerifyLaterAsync(int session)
    {
        foreach (var wait in new[] { 50, 250 })
        {
            await Task.Delay(wait);
            if (!_on || session != _session) return;
            Verify();
        }
    }

    /// <summary>Is the window exactly over the whole monitor? No: an ordinary restore from maximized straight into these dimensions, then a position without the right to adjust it.</summary>
    private void Verify()
    {
        try
        {
            if (IsIconic(_hwnd) || Covers()) return;
            if (Native.IsMaximized(_hwnd))
            {
                var p = _placement;
                (p.Flags, p.Show, p.Normal) = (0, 1 /* SW_SHOWNORMAL */, (_current ?? _monitor!).Bounds);
                SetWindowPlacement(_hwnd, ref p);
            }
            Place((_current ?? _monitor!).Bounds, SWP_NOSENDCHANGING);
        }
        catch (Exception ex) { Journal.Log(ex); } // the window is closing
    }

    private bool Covers()
    {
        if (!Native.GetWindowRect(_hwnd, out var r)) return true;
        // Moved to another monitor: match it.
        if (Native.MonitorOf(_hwnd) is { } now) _current = now;
        var b = (_current ?? _monitor!).Bounds;
        return r.Left == b.Left && r.Top == b.Top && r.Width == b.Width && r.Height == b.Height;
    }

    public void Leave()
    {
        if (!_on) return;
        _on = false;
        MarkFullscreen(false);
        SetStyle(_hwnd, GWL_STYLE, (nint)((long)GetStyle(_hwnd, GWL_STYLE) | (IsIconic(_hwnd) ? _removed & ~0x01000000L : _removed)));
        var (r, p) = (_before, _placement);
        // The window was moved to another monitor while viewing: return to where it is now.
        if (_monitor is { } was && Native.MonitorOf(_hwnd) is { } now && now.Handle != was.Handle && !IsIconic(_hwnd))
        {
            int dx = now.Work.Left - was.Work.Left, dy = now.Work.Top - was.Work.Top;
            r = Shift(r, dx, dy);
            p.Normal = Shift(p.Normal, dx, dy);
            if (Native.IsMaximized(_hwnd)) (r.Right, r.Bottom) = (r.Right + now.Work.Width - was.Work.Width, r.Bottom + now.Work.Height - was.Work.Height);
        }
        if (IsIconic(_hwnd))
        {
            // The video ended in a minimized window: it comes back in its former look when opened.
            if (p.Show == 3 /* SW_SHOWMAXIMIZED */) p.Flags |= 2 /* WPF_RESTORETOMAXIMIZED */;
            p.Show = 7; // SW_SHOWMINNOACTIVE
            SetWindowPlacement(_hwnd, ref p);
            return;
        }
        Place(r);
        // The size the window restores to from maximized is the previous one, not "the whole monitor".
        if (Native.IsMaximized(_hwnd)) SetWindowPlacement(_hwnd, ref p);
    }

    private static Native.RECT Shift(Native.RECT r, int dx, int dy) =>
        new() { Left = r.Left + dx, Top = r.Top + dy, Right = r.Right + dx, Bottom = r.Bottom + dy };

    private void Place(Native.RECT r, uint extra = 0) =>
        SetWindowPos(_hwnd, 0, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_FRAMECHANGED | extra);

    /// <summary>Tell the taskbar the window is full screen: it goes under it.</summary>
    private void MarkFullscreen(bool on)
    {
        try
        {
            if (_taskbar == null)
            {
                var list = (ITaskbarList2)Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("56FDF344-FD6D-11d0-958A-006097C9A090"))!)!;
                list.HrInit();
                _taskbar = list;
            }
            _taskbar.MarkFullscreenWindow(_hwnd, on);
        }
        catch (Exception ex) { _taskbar = null; Journal.Log(ex); } // Explorer is restarting
    }

    private nint Proc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data)
    {
        const uint WM_WINDOWPOSCHANGING = 0x0046, WM_NCDESTROY = 0x0082, WM_NCCALCSIZE = 0x0083;
        if (msg == WM_NCDESTROY)
        {
            RemoveWindowSubclass(hwnd, _proc, Id);
            Alive.Remove(this);
        }
        else if (_on && msg == WM_NCCALCSIZE && wParam != 0) return 0; // content fills the whole window, no margins for a frame
        else if (_on && msg == WM_WINDOWPOSCHANGING)
        {
            var result = DefSubclassProc(hwnd, msg, wParam, lParam);
            Snap(lParam);
            return result;
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>The window is given another place (restored from minimized, moved, resolution changed): it takes the whole monitor again.</summary>
    private static void Snap(nint lParam)
    {
        var p = Marshal.PtrToStructure<WINDOWPOS>(lParam);
        if ((p.Flags & (SWP_NOMOVE | SWP_NOSIZE)) != 0 || p.X <= -30000 /* minimizing */) return;
        var info = Native.Monitors();
        var handle = MonitorFromPoint(new Native.POINT { X = p.X + p.W / 2, Y = p.Y + p.H / 2 }, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (info.FirstOrDefault(m => m.Handle == handle)?.Bounds is not { } b) return;
        (p.X, p.Y, p.W, p.H) = (b.Left, b.Top, b.Width, b.Height);
        Marshal.StructureToPtr(p, lParam, false);
    }
}
