using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace MyBrowser;

/// <summary>Вызовы Win32, которых нет в WPF: курсор, мониторы, позиция окна в физических пикселях.</summary>
public static class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public int Width => Right - Left;
        public int Height => Bottom - Top;
        public bool Contains(POINT p) => p.X >= Left && p.X < Right && p.Y >= Top && p.Y < Bottom;
        public RECT Inflate(int d) => new() { Left = Left - d, Top = Top - d, Right = Right + d, Bottom = Bottom + d };
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    public sealed record Monitor(IntPtr Handle, RECT Bounds, RECT Work, bool IsPrimary, double Scale);

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdc, ref RECT rect, IntPtr data);

    [DllImport("user32.dll")] public static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnumProc proc, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hMonitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hwnd);
    /// <summary>Разрешить другому процессу (например, только что запущенному браузеру) вывести своё окно на передний план.</summary>
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private const uint SWP_NOSIZE = 0x0001, SWP_NOMOVE = 0x0002, SWP_NOACTIVATE = 0x0010, SWP_NOZORDER = 0x0004;

    public static List<Monitor> Monitors()
    {
        var list = new List<Monitor>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr h, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
            if (GetMonitorInfo(h, ref info))
            {
                var scale = 1.0;
                try { if (GetDpiForMonitor(h, 0, out var dx, out _) == 0) scale = dx / 96.0; } catch { /* старые Windows */ }
                list.Add(new Monitor(h, info.rcMonitor, info.rcWork, (info.dwFlags & 1) != 0, scale));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string szDevice;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, EntryPoint = "GetMonitorInfoW")]
    private static extern bool GetMonitorInfoEx(IntPtr hMonitor, ref MONITORINFOEX info);

    /// <summary>Номер монитора в Windows (из имени устройства «\\.\DISPLAY2» → 2); не узнали — int.MaxValue.</summary>
    public static int SystemNumber(Monitor m)
    {
        var info = new MONITORINFOEX { cbSize = Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfoEx(m.Handle, ref info) || string.IsNullOrEmpty(info.szDevice)) return int.MaxValue;
        var digits = new string(info.szDevice.Reverse().TakeWhile(char.IsDigit).Reverse().ToArray());
        return int.TryParse(digits, out var n) ? n : int.MaxValue;
    }

    public static POINT Cursor() => GetCursorPos(out var p) ? p : default;

    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);

    /// <summary>Монитор, на котором (большей частью) стоит окно. Спрашиваем только про этот монитор, без перебора всех.</summary>
    public static Monitor? MonitorOf(IntPtr hwnd)
    {
        var h = MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */);
        if (h == IntPtr.Zero) return null;
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(h, ref info)) return null;
        var scale = 1.0;
        try { if (GetDpiForMonitor(h, 0, out var dx, out _) == 0) scale = dx / 96.0; } catch { /* старые Windows */ }
        return new Monitor(h, info.rcMonitor, info.rcWork, (info.dwFlags & 1) != 0, scale);
    }

    // ───────── место окна: обычное и развёрнутое за один шаг ─────────

    [StructLayout(LayoutKind.Sequential)]
    public struct WINDOWPLACEMENT
    {
        public int length, flags, showCmd;
        public POINT ptMinPosition, ptMaxPosition;
        public RECT rcNormalPosition;
    }

    [DllImport("user32.dll")] private static extern bool IsZoomed(IntPtr hwnd);

    /// <summary>Развёрнуто ли окно на самом деле — по мнению Windows, а не по WindowState в WPF.</summary>
    public static bool IsMaximized(Window w) => IsZoomed(Handle(w));

    [DllImport("user32.dll")] private static extern bool GetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT p);
    [DllImport("user32.dll")] private static extern bool SetWindowPlacement(IntPtr hwnd, ref WINDOWPLACEMENT p);

    /// <summary>Как окно стоит сейчас (обычное место и развёрнуто ли) — чтобы потом вернуть его одним шагом.</summary>
    public static WINDOWPLACEMENT? GetPlacement(Window w)
    {
        var p = new WINDOWPLACEMENT { length = Marshal.SizeOf<WINDOWPLACEMENT>() };
        return GetWindowPlacement(Handle(w), ref p) ? p : null;
    }

    /// <summary>Возвращает окно на место одним шагом: без промежуточного «оконного» вида перед разворачиванием.</summary>
    public static void SetPlacement(Window w, WINDOWPLACEMENT p)
    {
        p.length = Marshal.SizeOf<WINDOWPLACEMENT>();
        p.flags = 0;
        SetWindowPlacement(Handle(w), ref p);
    }

    /// <summary>
    /// Развёрнутое окно становится обычным сразу в прямоугольнике <paramref name="screen"/> (пиксели экрана) —
    /// без промежуточного шага «вернулось к прежнему размеру, потом переехало».
    /// </summary>
    public static void ShowNormalAt(Window w, RECT screen)
    {
        if (GetPlacement(w) is not { } p) return;
        // Обычное место окна задаётся в координатах рабочей области основного монитора (они сдвинуты, если панель задач слева или сверху).
        var primary = Primary();
        int dx = primary?.Work.Left - primary?.Bounds.Left ?? 0, dy = primary?.Work.Top - primary?.Bounds.Top ?? 0;
        p.rcNormalPosition = new RECT { Left = screen.Left - dx, Top = screen.Top - dy, Right = screen.Right - dx, Bottom = screen.Bottom - dy };
        p.showCmd = 1; // SW_SHOWNORMAL
        SetPlacement(w, p);
    }

    // ───────── вывести окно вперёд без мигания ─────────

    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool on);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr hwnd);

    /// <summary>
    /// Поднимает окно наверх и отдаёт ему фокус, даже если Windows не даёт перехватить фокус, — без переключения
    /// «поверх всех» туда-обратно (от него окно со страницей внутри заметно мигало).
    /// </summary>
    public static void BringToFront(Window w)
    {
        var h = Handle(w);
        if (GetForegroundWindow() == h) return;
        SetWindowPos(h, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE);
        if (SetForegroundWindow(h) && GetForegroundWindow() == h) return;
        var fg = GetForegroundWindow();
        var fgThread = fg == IntPtr.Zero ? 0 : GetWindowThreadProcessId(fg, out _);
        var me = GetCurrentThreadId();
        if (fgThread == 0 || fgThread == me || !AttachThreadInput(me, fgThread, true)) return;
        try
        {
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        finally { AttachThreadInput(me, fgThread, false); }
    }

    /// <summary>Основной монитор.</summary>
    public static Monitor? Primary() => Monitors().FirstOrDefault(m => m.IsPrimary) ?? Monitors().FirstOrDefault();

    /// <summary>Прямоугольник элемента на экране, в пикселях.</summary>
    public static RECT? ElementRect(FrameworkElement e)
    {
        try
        {
            if (!e.IsVisible || PresentationSource.FromVisual(e) == null) return null;
            var a = e.PointToScreen(new Point(0, 0));
            var b = e.PointToScreen(new Point(e.ActualWidth, e.ActualHeight));
            return new RECT
            {
                Left = (int)Math.Min(a.X, b.X), Top = (int)Math.Min(a.Y, b.Y),
                Right = (int)Math.Max(a.X, b.X), Bottom = (int)Math.Max(a.Y, b.Y),
            };
        }
        catch { return null; }
    }

    public static bool MouseButtonDown() =>
        (GetAsyncKeyState(0x01) & 0x8000) != 0 || (GetAsyncKeyState(0x02) & 0x8000) != 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO { public int cbSize; public int flags; public IntPtr hCursor; public POINT pt; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize; public int flags;
        public IntPtr hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] private static extern IntPtr LoadCursor(IntPtr instance, IntPtr name);

    /// <summary>Курсоры, с которыми кнопку держат точно не для перетаскивания: текст, размеры, перекрестие.</summary>
    private static readonly HashSet<IntPtr> NotDragCursors = new[]
    {
        32513 /* текст */, 32515 /* перекрестие */, 32642, 32643, 32644, 32645, 32646 /* размеры */,
    }.Select(id => LoadCursor(IntPtr.Zero, (IntPtr)id)).Where(h => h != IntPtr.Zero).ToHashSet();

    private static readonly HashSet<IntPtr> StandardCursors = new[]
    {
        32512, 32513, 32514, 32515, 32516, 32631, 32640, 32641, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651,
    }.Select(id => LoadCursor(IntPtr.Zero, (IntPtr)id)).Where(h => h != IntPtr.Zero).ToHashSet();

    /// <summary>
    /// Что-то перетаскивают (файлы из проводника, текст, ссылку): зажата левая кнопка, окно не двигают и не растягивают,
    /// меню не открыто, и либо курсор — курсор перетаскивания (не обычный), либо программа под мышью захватила её
    /// для перетаскивания (так делает проводник, курсор при этом может оставаться обычной стрелкой).
    /// </summary>
    public static bool DragInProgress()
    {
        if ((GetAsyncKeyState(0x01) & 0x8000) == 0) return false;
        var gti = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        var hasInfo = GetGUIThreadInfo(0, ref gti);
        if (hasInfo && (gti.flags & (0x2 | 0x4 | 0x10)) != 0) return false; // окно двигают, меню, всплывающее меню
        var ci = new CURSORINFO { cbSize = Marshal.SizeOf<CURSORINFO>() };
        if (!GetCursorInfo(ref ci) || ci.hCursor == IntPtr.Zero) return hasInfo && gti.hwndCapture != IntPtr.Zero;
        if (NotDragCursors.Contains(ci.hCursor)) return false;
        return !StandardCursors.Contains(ci.hCursor) || (hasInfo && gti.hwndCapture != IntPtr.Zero);
    }

    public static IntPtr Handle(Window w) => new WindowInteropHelper(w).EnsureHandle();

    public static RECT WindowRect(Window w) => GetWindowRect(Handle(w), out var r) ? r : default;

    /// <summary>Ставит окно в точку экрана в физических пикселях, поверх всех окон, не отбирая фокус.</summary>
    public static void MoveTopmost(Window w, int x, int y, int width = 0, int height = 0)
    {
        var flags = SWP_NOACTIVATE | (width <= 0 ? SWP_NOSIZE : 0);
        SetWindowPos(Handle(w), HWND_TOPMOST, x, y, width, height, flags);
    }

    /// <summary>Двигает окно (в физических пикселях), не меняя его места в стопке окон и не отбирая фокус.</summary>
    public static void MoveOnly(Window w, int x, int y, int width = 0, int height = 0)
    {
        var flags = SWP_NOACTIVATE | SWP_NOZORDER | (width <= 0 ? SWP_NOSIZE : 0);
        SetWindowPos(Handle(w), IntPtr.Zero, x, y, width, height, flags);
    }

    /// <summary>Окно не получает фокус при щелчке и не появляется в Alt+Tab.</summary>
    public static void MakeNoActivate(Window w)
    {
        const int GWL_EXSTYLE = -20, WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x00000080;
        var h = Handle(w);
        SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    /// <summary>Скруглённые углы окна Windows 11 (на старых системах ничего не делает).</summary>
    public static void RoundCorners(Window w)
    {
        try
        {
            var round = 2; // DWMWCP_ROUND
            DwmSetWindowAttribute(Handle(w), 33, ref round, 4);
        }
        catch { /* Windows 10 */ }
    }

    /// <summary>
    /// Прячет окно средствами DWM, не убирая его: окно живёт, раскладывается и рисуется, но на экране его не видно.
    /// Так окно сервиса не мелькает белым, пока страница не отрисовалась.
    /// </summary>
    public static void Cloak(Window w, bool cloak)
    {
        try
        {
            var v = cloak ? 1 : 0;
            DwmSetWindowAttribute(Handle(w), 13 /* DWMWA_CLOAK */, ref v, 4);
        }
        catch { /* Windows 7 */ }
    }

    /// <summary>Окно не ловит мышь (щелчки проходят сквозь него), не берёт фокус и не видно в Alt+Tab.</summary>
    public static void MakeClickThrough(Window w)
    {
        const int GWL_EXSTYLE = -20, WS_EX_TRANSPARENT = 0x20, WS_EX_LAYERED = 0x80000,
            WS_EX_NOACTIVATE = 0x08000000, WS_EX_TOOLWINDOW = 0x80;
        var h = Handle(w);
        SetWindowLong(h, GWL_EXSTYLE, GetWindowLong(h, GWL_EXSTYLE) | WS_EX_TRANSPARENT | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW);
    }

    /// <summary>Ставит окно сразу под другим (тень — под своим окном), в физических пикселях, без фокуса.</summary>
    public static void PlaceBelow(Window w, IntPtr above, int x, int y, int width, int height)
    {
        SetWindowPos(Handle(w), above == IntPtr.Zero ? HWND_TOPMOST : above, x, y, width, height, SWP_NOACTIVATE);
    }

    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hwnd, uint cmd);

    /// <summary>Окно <paramref name="upper"/> выше окна <paramref name="lower"/> в стопке окон.</summary>
    public static bool IsAbove(IntPtr upper, IntPtr lower)
    {
        if (upper == IntPtr.Zero || lower == IntPtr.Zero || upper == lower) return false;
        const uint GW_HWNDNEXT = 2;
        var h = upper;
        for (var i = 0; i < 5000; i++)
        {
            h = GetWindow(h, GW_HWNDNEXT);
            if (h == IntPtr.Zero) return false;
            if (h == lower) return true;
        }
        return false;
    }

    /// <summary>Только место в стопке окон (сразу под <paramref name="above"/>), без перемещения и перерисовки.</summary>
    public static void RestackBelow(Window w, IntPtr above)
    {
        SetWindowPos(Handle(w), above == IntPtr.Zero ? HWND_TOPMOST : above, 0, 0, 0, 0, SWP_NOACTIVATE | SWP_NOMOVE | SWP_NOSIZE);
    }

    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint key, byte alpha, uint flags);

    /// <summary>
    /// Прозрачность окна целиком, вместе со страницей внутри (0 — не видно, 255 — как обычно).
    /// Окно становится «слоистым» один раз; дальше меняется только число — это дёшево, перерисовки нет.
    /// </summary>
    public static void SetAlpha(Window w, byte alpha)
    {
        const int GWL_EXSTYLE = -20, WS_EX_LAYERED = 0x80000;
        var h = Handle(w);
        var style = GetWindowLong(h, GWL_EXSTYLE);
        if ((style & WS_EX_LAYERED) == 0) SetWindowLong(h, GWL_EXSTYLE, style | WS_EX_LAYERED);
        SetLayeredWindowAttributes(h, 0, alpha, 2 /* LWA_ALPHA */);
    }

    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attr, out RECT value, int size);

    /// <summary>Видимые границы окна, без невидимой рамки, за которую тянут размер.</summary>
    public static RECT VisibleRect(Window w)
    {
        try
        {
            if (DwmGetWindowAttribute(Handle(w), 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var r, Marshal.SizeOf<RECT>()) == 0
                && r.Width > 0)
                return r;
        }
        catch { /* без DWM */ }
        return WindowRect(w);
    }

    /// <summary>Снимок области экрана (для анимации окна сервиса).</summary>
    public static System.Windows.Media.Imaging.BitmapSource? CaptureScreen(RECT r)
    {
        if (r.Width <= 0 || r.Height <= 0) return null;
        try
        {
            using var bmp = new System.Drawing.Bitmap(r.Width, r.Height);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
                g.CopyFromScreen(r.Left, r.Top, 0, 0, bmp.Size);
            var hb = bmp.GetHbitmap();
            try
            {
                var src = Imaging.CreateBitmapSourceFromHBitmap(hb, IntPtr.Zero, Int32Rect.Empty,
                    System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                return src;
            }
            finally { DeleteObject(hb); }
        }
        catch { return null; }
    }

    /// <summary>Убирает светлую рамку, которую Windows 11 рисует вокруг окна.</summary>
    public static void NoBorder(Window w)
    {
        try
        {
            var none = unchecked((int)0xFFFFFFFE); // DWMWA_COLOR_NONE
            DwmSetWindowAttribute(Handle(w), 34 /* DWMWA_BORDER_COLOR */, ref none, 4);
        }
        catch { /* Windows 10 */ }
    }

    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);

    /// <summary>
    /// Окно — это <paramref name="owner"/> или принадлежит ему (диалоги страницы: выбор файла, печать).
    /// </summary>
    public static bool BelongsTo(IntPtr hwnd, IntPtr owner) =>
        hwnd != IntPtr.Zero && (hwnd == owner || GetAncestor(hwnd, 3 /* GA_ROOTOWNER */) == owner);

    [DllImport("user32.dll")] public static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("shell32.dll")]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid rfid, uint flags, IntPtr token, out IntPtr path);

    /// <summary>Папка Windows по её Known Folder ID (например, «Загрузки»), null — не нашлась.</summary>
    public static string? KnownFolder(Guid id)
    {
        if (SHGetKnownFolderPath(id, 0, IntPtr.Zero, out var p) != 0) return null;
        try { return Marshal.PtrToStringUni(p); }
        finally { Marshal.FreeCoTaskMem(p); }
    }

    // ───────── что под курсором ─────────

    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(POINT p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);

    /// <summary>Окно верхнего уровня в точке экрана.</summary>
    public static IntPtr RootWindowAt(POINT p)
    {
        var h = WindowFromPoint(p);
        return h == IntPtr.Zero ? h : GetAncestor(h, 2 /* GA_ROOT */);
    }

    public static string ClassName(IntPtr hwnd)
    {
        var sb = new System.Text.StringBuilder(256);
        return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    public static string ProcessName(IntPtr hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch { return ""; }
    }

    /// <summary>Панель задач Windows (основная или на втором мониторе).</summary>
    public static bool IsTaskbar(IntPtr hwnd) => ClassName(hwnd) is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd";

    /// <summary>На мониторе развёрнуто во весь экран окно (игра, видео, презентация).</summary>
    public static bool FullscreenOn(Monitor m)
    {
        var fg = GetForegroundWindow();
        if (fg == IntPtr.Zero || ClassName(fg) is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        if (!GetWindowRect(fg, out var r)) return false;
        return r.Left <= m.Bounds.Left && r.Top <= m.Bounds.Top && r.Right >= m.Bounds.Right && r.Bottom >= m.Bounds.Bottom;
    }

    // ───────── щелчки мыши по всей системе ─────────

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, HookProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, IntPtr hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>
    /// Сообщает о каждом нажатии кнопки мыши где угодно на экране (точка в пикселях).
    /// Работает, пока объект не освобождён. Хук живёт в своём фоновом потоке со своей очередью сообщений:
    /// пока поток интерфейса занят, движение мыши по всей системе не тормозит (Windows ждёт ответа хука).
    /// Обработчик вызывается в потоке интерфейса (того, кто создал объект), позже, не внутри хука.
    /// </summary>
    public sealed class MouseClickWatcher : IDisposable
    {
        private readonly HookProc _proc; // держим ссылку, иначе делегат соберёт GC
        private readonly Action<POINT> _onClick;
        private readonly System.Windows.Threading.Dispatcher _ui;
        private readonly ManualResetEventSlim _ready = new();
        private IntPtr _hook;
        private uint _threadId;
        private volatile bool _disposed;

        public MouseClickWatcher(Action<POINT> onClick)
        {
            _onClick = onClick;
            _proc = Callback;
            _ui = System.Windows.Application.Current?.Dispatcher ?? System.Windows.Threading.Dispatcher.CurrentDispatcher;
            new Thread(Run) { IsBackground = true, Name = "mouse-hook" }.Start();
        }

        private void Run()
        {
            _threadId = GetCurrentThreadId();
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0); // заводим очередь сообщений потока, чтобы до него дошёл WM_QUIT
            _ready.Set();
            if (_disposed) return;
            _hook = SetWindowsHookEx(14 /* WH_MOUSE_LL */, _proc, GetModuleHandle(null), 0);
            try
            {
                while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0) { /* хук вызывается внутри GetMessage */ }
            }
            finally
            {
                if (_hook != IntPtr.Zero) UnhookWindowsHookEx(_hook);
                _hook = IntPtr.Zero;
            }
        }

        private IntPtr Callback(int code, IntPtr wParam, IntPtr lParam)
        {
            const int WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207;
            if (code >= 0 && !_disposed && (int)wParam is WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN)
            {
                var p = Marshal.PtrToStructure<POINT>(lParam); // MSLLHOOKSTRUCT начинается с точки
                _ui.BeginInvoke(() => { if (!_disposed) _onClick(p); });
            }
            return CallNextHookEx(_hook, code, wParam, lParam);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // Поток только запускается — подождём, пока у него появится очередь сообщений (это мгновенно).
            if (_ready.Wait(500)) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, IntPtr.Zero, IntPtr.Zero);
        }
    }
}
