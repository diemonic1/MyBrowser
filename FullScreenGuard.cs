using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Полный экран (видео) — своими силами, как в Chromium: у окна убирается рамка, и оно один раз ставится на весь монитор, где стояло.
/// <c>FullScreenPresenter</c> не используем: на втором мониторе он оставлял рамку и сбрасывал размер окна на стандартный — было видно
/// панель задач, а видео дёргалось (docs/ARCHITECTURE.md, п. 46). Признак «развёрнуто» на это время тоже снимается: развёрнутое окно Windows
/// тут же возвращает в рабочую область, над панелью задач. При выходе всё возвращается как было.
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

    /// <summary>Живут, пока живо окно: Windows держит указатель на обработчик.</summary>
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
        Verify("on");
        _ = VerifyLaterAsync(session);
    }

    private async Task VerifyLaterAsync(int session)
    {
        foreach (var wait in new[] { 50, 250 })
        {
            await Task.Delay(wait);
            if (!_on || session != _session) return;
            Verify("+" + wait);
        }
    }

    /// <summary>Окно точно на весь монитор? Нет — обычное восстановление из развёрнутого сразу в эти размеры, затем — место без права его поправить.</summary>
    private void Verify(string when)
    {
        try
        {
            if (IsIconic(_hwnd) || Covers(when)) return;
            if (Native.IsMaximized(_hwnd))
            {
                var p = _placement;
                (p.Flags, p.Show, p.Normal) = (0, 1 /* SW_SHOWNORMAL */, (_current ?? _monitor!).Bounds);
                SetWindowPlacement(_hwnd, ref p);
            }
            Place((_current ?? _monitor!).Bounds, SWP_NOSENDCHANGING);
            Covers(when + " fixed");
        }
        catch (Exception ex) { Journal.Log(ex); } // окно закрывается
    }

    private bool Covers(string when)
    {
        if (!Native.GetWindowRect(_hwnd, out var r)) return true;
        // Перенесли на другой монитор — сверяемся с ним.
        if (Native.MonitorOf(_hwnd) is { } now) _current = now;
        var b = (_current ?? _monitor!).Bounds;
        DebugLog.Write($"FULLSCREEN {when} {r.Left},{r.Top} {r.Width}x{r.Height} monitor {b.Left},{b.Top} {b.Width}x{b.Height} style {(long)GetStyle(_hwnd, GWL_STYLE):X}");
        return r.Left == b.Left && r.Top == b.Top && r.Width == b.Width && r.Height == b.Height;
    }

    public void Leave()
    {
        if (!_on) return;
        _on = false;
        MarkFullscreen(false);
        SetStyle(_hwnd, GWL_STYLE, (nint)((long)GetStyle(_hwnd, GWL_STYLE) | (IsIconic(_hwnd) ? _removed & ~0x01000000L : _removed)));
        var (r, p) = (_before, _placement);
        // За время просмотра окно перенесли на другой монитор — вернуться там же, где оно теперь.
        if (_monitor is { } was && Native.MonitorOf(_hwnd) is { } now && now.Handle != was.Handle && !IsIconic(_hwnd))
        {
            int dx = now.Work.Left - was.Work.Left, dy = now.Work.Top - was.Work.Top;
            r = Shift(r, dx, dy);
            p.Normal = Shift(p.Normal, dx, dy);
            if (Native.IsMaximized(_hwnd)) (r.Right, r.Bottom) = (r.Right + now.Work.Width - was.Work.Width, r.Bottom + now.Work.Height - was.Work.Height);
        }
        if (IsIconic(_hwnd))
        {
            // Видео кончилось в свёрнутом окне: вернётся в прежнем виде, когда его откроют.
            if (p.Show == 3 /* SW_SHOWMAXIMIZED */) p.Flags |= 2 /* WPF_RESTORETOMAXIMIZED */;
            p.Show = 7; // SW_SHOWMINNOACTIVE
            SetWindowPlacement(_hwnd, ref p);
            return;
        }
        Place(r);
        // Размер, в который окно свернётся из развёрнутого, — прежний, а не «на весь монитор».
        if (Native.IsMaximized(_hwnd)) SetWindowPlacement(_hwnd, ref p);
        if (Native.GetWindowRect(_hwnd, out var end)) DebugLog.Write($"FULLSCREEN off {end.Left},{end.Top} {end.Width}x{end.Height}");
    }

    private static Native.RECT Shift(Native.RECT r, int dx, int dy) =>
        new() { Left = r.Left + dx, Top = r.Top + dy, Right = r.Right + dx, Bottom = r.Bottom + dy };

    private void Place(Native.RECT r, uint extra = 0) =>
        SetWindowPos(_hwnd, 0, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_FRAMECHANGED | extra);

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
