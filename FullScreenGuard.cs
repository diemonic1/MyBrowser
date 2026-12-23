using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Полный экран (видео) — своими силами, как в Chromium: у окна убирается рамка, и оно один раз ставится на весь монитор, где стояло.
/// <c>FullScreenPresenter</c> не используем: на втором мониторе он оставлял рамку и сбрасывал размер окна на стандартный — было видно
/// панель задач, а видео дёргалось (docs/ARCHITECTURE.md, п. 46). Развёрнутое окно всё это время остаётся развёрнутым.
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

    private const int GWL_STYLE = -16;
    private const long Frame = 0x00C00000 /* WS_CAPTION */ | 0x00040000 /* WS_THICKFRAME */;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_FRAMECHANGED = 0x20, SWP_NOOWNERZORDER = 0x200;
    private const nuint Id = 0x4D43;

    /// <summary>Живут, пока живо окно: Windows держит указатель на обработчик.</summary>
    private static readonly List<FullScreenGuard> Alive = new();
    private static ITaskbarList2? _taskbar;

    private readonly nint _hwnd;
    private readonly SubclassProc _proc;
    private bool _on;
    private long _removed;
    private Native.RECT _before;
    private Native.Monitor? _monitor;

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
        _monitor = monitor;
        var style = (long)GetStyle(_hwnd, GWL_STYLE);
        _removed = style & Frame;
        _on = true;
        SetStyle(_hwnd, GWL_STYLE, (nint)(style & ~Frame));
        Place(monitor.Bounds);
        MarkFullscreen(true);
        if (Native.GetWindowRect(_hwnd, out var r))
            DebugLog.Write($"FULLSCREEN on {_before.Left},{_before.Top} {_before.Width}x{_before.Height} -> {r.Left},{r.Top} {r.Width}x{r.Height}");
    }

    public void Leave()
    {
        if (!_on) return;
        _on = false;
        MarkFullscreen(false);
        SetStyle(_hwnd, GWL_STYLE, (nint)((long)GetStyle(_hwnd, GWL_STYLE) | _removed));
        var r = _before;
        // За время просмотра окно перенесли на другой монитор — вернуться там же, где оно теперь.
        if (_monitor is { } was && Native.MonitorOf(_hwnd) is { } now && now.Handle != was.Handle)
        {
            int dx = now.Work.Left - was.Work.Left, dy = now.Work.Top - was.Work.Top;
            (r.Left, r.Right, r.Top, r.Bottom) = (r.Left + dx, r.Right + dx, r.Top + dy, r.Bottom + dy);
            if (Native.IsMaximized(_hwnd)) (r.Right, r.Bottom) = (r.Right + now.Work.Width - was.Work.Width, r.Bottom + now.Work.Height - was.Work.Height);
        }
        Place(r);
    }

    private void Place(Native.RECT r) =>
        SetWindowPos(_hwnd, 0, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_FRAMECHANGED);

    /// <summary>Сказать панели задач, что окно полноэкранное: она уходит под него.</summary>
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
        catch (Exception ex) { _taskbar = null; Journal.Log(ex); } // проводник перезапускается
    }

    private nint Proc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data)
    {
        const uint WM_WINDOWPOSCHANGING = 0x0046, WM_NCDESTROY = 0x0082, WM_NCCALCSIZE = 0x0083;
        if (msg == WM_NCDESTROY)
        {
            RemoveWindowSubclass(hwnd, _proc, Id);
            Alive.Remove(this);
        }
        else if (_on && msg == WM_NCCALCSIZE && wParam != 0) return 0; // содержимое — на всё окно, отступов под рамку нет
        else if (_on && msg == WM_WINDOWPOSCHANGING)
        {
            var result = DefSubclassProc(hwnd, msg, wParam, lParam);
            Snap(lParam);
            return result;
        }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }

    /// <summary>Окну задают другое место (вернули из свёрнутого, перенесли, сменилось разрешение) — оно снова занимает монитор целиком.</summary>
    private static void Snap(nint lParam)
    {
        var p = Marshal.PtrToStructure<WINDOWPOS>(lParam);
        if ((p.Flags & (SWP_NOMOVE | SWP_NOSIZE)) != 0 || p.X <= -30000 /* сворачивается */) return;
        var info = Native.Monitors();
        var handle = MonitorFromPoint(new Native.POINT { X = p.X + p.W / 2, Y = p.Y + p.H / 2 }, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (info.FirstOrDefault(m => m.Handle == handle)?.Bounds is not { } b) return;
        (p.X, p.Y, p.W, p.H) = (b.Left, b.Top, b.Width, b.Height);
        Marshal.StructureToPtr(p, lParam, false);
    }
}
