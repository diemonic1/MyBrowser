using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>Функции Windows, которых нет в WinUI.</summary>
public static partial class Native
{
    [StructLayout(LayoutKind.Sequential)]
    public struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left, Top, Right, Bottom;
        public readonly int Width => Right - Left;
        public readonly int Height => Bottom - Top;
        public readonly bool Contains(POINT p) => p.X >= Left && p.X < Right && p.Y >= Top && p.Y < Bottom;
        public readonly RECT Inflate(int d) => new() { Left = Left - d, Top = Top - d, Right = Right + d, Bottom = Bottom + d };
    }

    /// <summary>Монитор: границы и рабочая область (без панели задач) в пикселях, масштаб (1 = 100 %).</summary>
    public sealed record Monitor(nint Handle, RECT Bounds, RECT Work, bool IsPrimary, double Scale);

    // ───────── мониторы и курсор ─────────

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO { public int cbSize; public RECT rcMonitor, rcWork; public uint dwFlags; }

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdc, ref RECT rect, nint data);

    [DllImport("user32.dll")] private static extern bool EnumDisplayMonitors(nint hdc, nint clip, MonitorEnumProc proc, nint data);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFO info);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint hMonitor, int type, out uint dpiX, out uint dpiY);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);

    public static List<Monitor> Monitors()
    {
        var list = new List<Monitor>();
        EnumDisplayMonitors(0, 0, (nint h, nint _, ref RECT _, nint _) =>
        {
            if (Of(h) is { } m) list.Add(m);
            return true;
        }, 0);
        return list;
    }

    private static Monitor? Of(nint h)
    {
        var info = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (!GetMonitorInfo(h, ref info)) return null;
        double scale = 1;
        try { if (GetDpiForMonitor(h, 0, out var dx, out _) == 0) scale = dx / 96.0; } catch { /* старые Windows */ }
        return new Monitor(h, info.rcMonitor, info.rcWork, (info.dwFlags & 1) != 0, scale);
    }

    /// <summary>Монитор, на котором окно (большей частью).</summary>
    public static Monitor? MonitorOf(nint hwnd) => Of(MonitorFromWindow(hwnd, 2 /* MONITOR_DEFAULTTONEAREST */));

    public static POINT Cursor() => GetCursorPos(out var p) ? p : default;

    /// <summary>Правая кнопка мыши (с учётом переставленных кнопок) сейчас зажата.</summary>
    public static bool RightButtonDown() =>
        (GetAsyncKeyState(GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 0x01 : 0x02) & 0x8000) != 0;

    /// <summary>Левая кнопка мыши (с учётом переставленных кнопок) сейчас зажата.</summary>
    public static bool MouseButtonDown()
    {
        var key = GetSystemMetrics(23 /* SM_SWAPBUTTON */) != 0 ? 0x02 : 0x01;
        return (GetAsyncKeyState(key) & 0x8000) != 0;
    }

    // ───────── окна ─────────

    private const int GWL_STYLE = -16, GWL_EXSTYLE = -20;
    private const long WS_EX_TRANSPARENT = 0x20, WS_EX_TOOLWINDOW = 0x80, WS_EX_LAYERED = 0x80000, WS_EX_NOACTIVATE = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint hWnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hWnd, int index, nint value);
    [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(nint hwnd, uint key, byte alpha, uint flags);
    [DllImport("user32.dll")] public static extern uint GetDpiForWindow(nint hWnd);
    [DllImport("kernel32.dll")] private static extern int GetCurrentPackageFullName(ref int length, nint name);
    /// <summary>Процесс запущен внутри чужого пакета MSIX (у самой программы пакета нет): AppData и реестр для него подменены.</summary>
    public static bool InsidePackage()
    {
        var length = 0;
        return GetCurrentPackageFullName(ref length, 0) != 15700; // APPMODEL_ERROR_NO_PACKAGE
    }
    [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(nint hWnd, int attribute, ref uint value, int size);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(nint hWnd);
    [DllImport("user32.dll")] public static extern bool IsWindowEnabled(nint hWnd);
    [DllImport("user32.dll")] public static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll")] private static extern nint CreateIconFromResourceEx(byte[] data, uint size, bool icon, uint version, int cx, int cy, uint flags);

    /// <summary>Значок Windows из картинки PNG (как значок окна на панели задач); 0 — не вышло. Освобождать — <see cref="DestroyIcon"/>.</summary>
    public static nint IconFromPng(byte[] png) => png.Length > 0 ? CreateIconFromResourceEx(png, (uint)png.Length, true, 0x00030000, 0, 0, 0) : 0;
    [DllImport("user32.dll")] public static extern bool AllowSetForegroundWindow(int processId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint attach, uint to, bool on);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(nint hwnd);

    /// <summary>
    /// Поднимает окно наверх и отдаёт ему фокус, даже если Windows не даёт перехватить фокус (запуск из трея, повторный запуск):
    /// ввод на время присоединяется к потоку окна, у которого фокус сейчас (как Native.BringToFront WPF-версии) —
    /// без переключения «поверх всех» туда-обратно.
    /// </summary>
    public static void ForceForeground(nint h)
    {
        if (GetForegroundWindow() == h) return;
        SetWindowPos(h, 0 /* HWND_TOP */, 0, 0, 0, 0, SWP_NOSIZE | SWP_NOMOVE);
        if (SetForegroundWindow(h) && GetForegroundWindow() == h) return;
        var fg = GetForegroundWindow();
        var fgThread = fg == 0 ? 0 : GetWindowThreadProcessId(fg, out _);
        var me = GetCurrentThreadId();
        if (fgThread == 0 || fgThread == me || !AttachThreadInput(me, fgThread, true)) return;
        try
        {
            BringWindowToTop(h);
            SetForegroundWindow(h);
        }
        finally { AttachThreadInput(me, fgThread, false); }
    }
    [DllImport("user32.dll")] public static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] public static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetAncestor(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint WindowFromPoint(POINT p);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, System.Text.StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern nint SendMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    /// <summary>
    /// Окно без рамки с прозрачным фоном (под содержимым видно то, что за окном), поверх остальных.
    /// Windows не рисует ему ни рамку, ни тень, ни скругление: всё, что видно, рисуем сами.
    /// Окно «слоистое» (layered) — тогда можно на лету делать его сквозным для мыши (<see cref="SetClickThrough"/>).
    /// </summary>
    public static void MakeOverlay(nint hwnd, bool noActivate)
    {
        // Окно «всплывающее»: без заголовка и рамки изменения размера. Рамку Windows рисует белой полосой
        // по краю даже у окна без заголовка — от неё и были белые рамки вокруг панели и попапа.
        const long WsPopup = unchecked((long)0x80000000L), WsCaption = 0x00C00000, WsThickFrame = 0x00040000,
            WsMinimizeBox = 0x00020000, WsMaximizeBox = 0x00010000, WsSysMenu = 0x00080000;
        var style = (long)GetWindowLongPtr(hwnd, GWL_STYLE);
        style = (style & ~(WsCaption | WsThickFrame | WsMinimizeBox | WsMaximizeBox | WsSysMenu)) | WsPopup;
        SetWindowLongPtr(hwnd, GWL_STYLE, (nint)style);
        var ex = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE) | WS_EX_LAYERED | WS_EX_TOOLWINDOW;
        if (noActivate) ex |= WS_EX_NOACTIVATE;
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)ex);
        // Служебные окна (панели у края экрана, подсказки, уведомления) — с владельцем: в списке «Чем поделиться» при демонстрации
        // экрана таких окон нет ни в браузерах, ни в звонках. Попап приложения (noActivate: false) показать можно.
        if (noActivate) SetWindowLongPtr(hwnd, -8 /* GWLP_HWNDPARENT */, HiddenOwner());
        SetLayeredWindowAttributes(hwnd, 0, 255, 2 /* LWA_ALPHA */);
        uint off = 1 /* DWMNCRP_DISABLED */, corner = 1 /* DWMWCP_DONOTROUND */, border = 0xFFFFFFFE /* DWMWA_COLOR_NONE */;
        DwmSetWindowAttribute(hwnd, 2 /* DWMWA_NCRENDERING_POLICY */, ref off, 4);
        DwmSetWindowAttribute(hwnd, 33 /* DWMWA_WINDOW_CORNER_PREFERENCE */, ref corner, 4);
        DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, ref border, 4);
        SetWindowPos(hwnd, 0, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | 0x4 /* NOZORDER */ | SWP_NOACTIVATE | 0x20 /* FRAMECHANGED */);
    }

    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode)]
    private static extern nint CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    private static nint _hiddenOwner;

    /// <summary>Невидимое окно — владелец служебных окон. Живёт, пока работает программа (вместе с ним закрылись бы и они).</summary>
    internal static nint HiddenOwner()
    {
        if (_hiddenOwner != 0) return _hiddenOwner;
        _hiddenOwner = CreateWindowEx((uint)(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE), "Static", "MyBrowser — служебное", 0x80000000 /* WS_POPUP */, 0, 0, 0, 0, 0, 0, 0, 0);
        SetWindowPos(_hiddenOwner, 1 /* HWND_BOTTOM */, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        return _hiddenOwner;
    }

    /// <summary>Окно целиком пропускает мышь насквозь (к тому, что под ним) или снова ловит её.</summary>
    public static void SetClickThrough(nint hwnd, bool through)
    {
        var ex = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        var next = through ? ex | WS_EX_TRANSPARENT : ex & ~WS_EX_TRANSPARENT;
        if (next != ex) SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)next);
    }

    /// <summary>Скрывает окно средствами Windows (DWM cloak): оно остаётся «показанным», страницы в нём живут.</summary>
    public static void Cloak(nint hwnd, bool cloak)
    {
        uint v = cloak ? 1u : 0u;
        DwmSetWindowAttribute(hwnd, 13 /* DWMWA_CLOAK */, ref v, 4);
    }

    /// <summary>Окно сейчас скрыто средствами DWM — по словам самой Windows.</summary>
    public static bool IsCloaked(nint hwnd) => DwmGetWindowAttribute(hwnd, 14 /* DWMWA_CLOAKED */, out var v, 4) == 0 && v != 0;

    private static readonly nint HWND_TOPMOST = -1;
    private const uint SWP_NOSIZE = 0x1, SWP_NOMOVE = 0x2, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;

    /// <summary>Ставит окно поверх всех (не активируя), на место и в размер в пикселях.</summary>
    public static void PlaceTopmost(nint hwnd, int x, int y, int w, int h) =>
        SetWindowPos(hwnd, HWND_TOPMOST, x, y, w, h, SWP_NOACTIVATE | SWP_NOOWNERZORDER);

    /// <summary>Поднимает окно поверх всех, не двигая и не активируя.</summary>
    public static void RaiseTopmost(nint hwnd) =>
        SetWindowPos(hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);

    /// <summary>Ставит окно сразу под другое, не двигая и не активируя (под обычным окном оно перестаёт быть «поверх всех»).</summary>
    public static void PlaceUnder(nint hwnd, nint above) =>
        SetWindowPos(hwnd, above, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);

    /// <summary>Перетаскивание окна мышью, как за заголовок (вызывать при нажатой кнопке). Возвращается, когда отпустили.</summary>
    public static void DragMove(nint hwnd)
    {
        ReleaseCapture();
        SendMessage(hwnd, 0x0112 /* WM_SYSCOMMAND */, 0xF012 /* SC_MOVE | HTCAPTION */, 0);
    }

    [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref POINT p);

    /// <summary>Место элемента окна на экране, в пикселях.</summary>
    public static RECT ElementRect(Microsoft.UI.Xaml.FrameworkElement e, nint hwnd)
    {
        var k = e.XamlRoot?.RasterizationScale ?? 1;
        var b = e.TransformToVisual(null).TransformBounds(new Windows.Foundation.Rect(0, 0, e.ActualWidth, e.ActualHeight));
        var o = new POINT();
        ClientToScreen(hwnd, ref o);
        return new RECT
        {
            Left = o.X + (int)Math.Round(b.Left * k), Top = o.Y + (int)Math.Round(b.Top * k),
            Right = o.X + (int)Math.Round(b.Right * k), Bottom = o.Y + (int)Math.Round(b.Bottom * k),
        };
    }

    /// <summary>Тёмная рамка окна (как фон панелей), без белой полосы Windows.</summary>
    public static void DarkFrame(nint hwnd, uint borderColorRef)
    {
        uint dark = 1;
        DwmSetWindowAttribute(hwnd, 20 /* DWMWA_USE_IMMERSIVE_DARK_MODE */, ref dark, 4);
        DwmSetWindowAttribute(hwnd, 34 /* DWMWA_BORDER_COLOR */, ref borderColorRef, 4);
    }

    public static bool IsMaximized(nint hwnd) => IsZoomed(hwnd);

    /// <summary>Сторона или угол, за который тянут окно, чтобы изменить размер.</summary>
    public enum SizeEdge { Left = 1, Right = 2, Top = 3, TopLeft = 4, TopRight = 5, Bottom = 6, BottomLeft = 7, BottomRight = 8 }

    /// <summary>Изменение размера окна мышью за край (вызывать при нажатой кнопке). Возвращается, когда отпустили.</summary>
    public static void DragResize(nint hwnd, SizeEdge edge)
    {
        ReleaseCapture();
        SendMessage(hwnd, 0x0112 /* WM_SYSCOMMAND */, 0xF000 + (int)edge /* SC_SIZE */, 0);
    }

    public static string ClassName(nint hwnd)
    {
        var sb = new System.Text.StringBuilder(256);
        return GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    /// <summary>Окно верхнего уровня в точке экрана.</summary>
    public static nint RootWindowAt(POINT p)
    {
        var h = WindowFromPoint(p);
        return h == 0 ? h : GetAncestor(h, 2 /* GA_ROOT */);
    }

    /// <summary>Окно — это <paramref name="owner"/> или принадлежит ему (диалоги страницы: выбор файла, печать).</summary>
    public static bool BelongsTo(nint hwnd, nint owner)
    {
        // По цепочке владельцев, а не GA_ROOTOWNER: у служебных окон есть свой владелец (HiddenOwner), и самым верхним был бы он.
        for (var h = hwnd == 0 ? 0 : GetAncestor(hwnd, 2 /* GA_ROOT */); h != 0; h = GetWindow(h, 4 /* GW_OWNER */))
            if (h == owner) return true;
        return hwnd != 0 && hwnd == owner;
    }
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint command);

    public static uint ProcessId(nint hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid;
    }

    private delegate bool EnumWindowsProc(nint hwnd, nint data);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc proc, nint data);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out uint value, int size);

    /// <summary>Окна верхнего уровня, которые сейчас на экране (не свёрнутые и не скрытые средствами Windows).</summary>
    public static HashSet<nint> VisibleWindows()
    {
        var result = new HashSet<nint>();
        EnumWindows((h, _) =>
        {
            if (IsWindowVisible(h) && !IsIconic(h)
                && !(DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out var cloaked, 4) == 0 && cloaked != 0)) result.Add(h);
            return true;
        }, 0);
        return result;
    }

    /// <summary>Какое из этих окон выше остальных на экране; 0 — ни одного.</summary>
    public static nint Highest(IReadOnlyCollection<nint> windows)
    {
        if (windows.Count < 2) return windows.FirstOrDefault();
        nint found = 0;
        EnumWindows((h, _) => // сверху вниз
        {
            if (!windows.Contains(h)) return true;
            found = h;
            return false;
        }, 0);
        return found;
    }

    private delegate void WinEventProc(nint hook, uint evt, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint process, uint thread, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);

    /// <summary>Сообщает (в потоке, где создан), что активным стало другое окно — любой программы.</summary>
    public sealed class ForegroundWatcher : IDisposable
    {
        private readonly WinEventProc _proc; // держим ссылку, иначе делегат соберёт GC
        private nint _hook;

        public ForegroundWatcher(Action changed)
        {
            _proc = (_, _, _, _, _, _, _) =>
            {
                try { changed(); }
                catch (Exception ex) { Journal.Log(ex); }
            };
            _hook = SetWinEventHook(3 /* EVENT_SYSTEM_FOREGROUND */, 3, 0, _proc, 0, 0, 0 /* WINEVENT_OUTOFCONTEXT */);
        }

        public void Dispose()
        {
            if (_hook != 0) UnhookWinEvent(_hook);
            _hook = 0;
        }
    }

    /// <summary>Сообщает (в потоке, где создан), что процесс показал окно или сменил ему заголовок.</summary>
    public sealed class ProcessWindowWatcher : IDisposable
    {
        private readonly WinEventProc _shown, _renamed; // держим ссылки, иначе делегаты соберёт GC
        private nint _shownHook, _renamedHook;

        public ProcessWindowWatcher(uint pid, Action<nint> shown, Action<nint> renamed)
        {
            _shown = Wrap(shown);
            _renamed = Wrap(renamed);
            _shownHook = SetWinEventHook(0x8002 /* EVENT_OBJECT_SHOW */, 0x8002, 0, _shown, pid, 0, 0 /* WINEVENT_OUTOFCONTEXT */);
            _renamedHook = SetWinEventHook(0x800C /* EVENT_OBJECT_NAMECHANGE */, 0x800C, 0, _renamed, pid, 0, 0);
        }

        private static WinEventProc Wrap(Action<nint> action) => (_, _, hwnd, obj, child, _, _) =>
        {
            if (hwnd == 0 || obj != 0 /* OBJID_WINDOW */ || child != 0) return;
            try { action(hwnd); }
            catch (Exception ex) { Journal.Log(ex); }
        };

        public void Dispose()
        {
            if (_shownHook != 0) UnhookWinEvent(_shownHook);
            if (_renamedHook != 0) UnhookWinEvent(_renamedHook);
            _shownHook = _renamedHook = 0;
        }
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, System.Text.StringBuilder text, int max);
    [DllImport("user32.dll")] private static extern bool ShowWindowAsync(nint hwnd, int command);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint msg, nint wParam, nint lParam);

    public static string WindowTitle(nint hwnd)
    {
        var sb = new System.Text.StringBuilder(512);
        return GetWindowText(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    public static void HideWindow(nint hwnd) => ShowWindowAsync(hwnd, 0 /* SW_HIDE */);
    public static void ShowWithoutFocus(nint hwnd) => ShowWindowAsync(hwnd, 8 /* SW_SHOWNA */);
    /// <summary>Просит окно закрыться (как крестиком).</summary>
    public static void RequestClose(nint hwnd) => PostMessage(hwnd, 0x0010 /* WM_CLOSE */, 0, 0);

    /// <summary>Видимое самостоятельное окно Chromium с заголовком — не страница внутри окна программы, не меню и не подсказка.</summary>
    public static bool IsStandalonePageWindow(nint hwnd)
    {
        const long WsCaption = 0x00C00000, WsChild = 0x40000000;
        if (!IsWindowVisible(hwnd) || ClassName(hwnd) != "Chrome_WidgetWin_1") return false;
        var style = (long)GetWindowLongPtr(hwnd, GWL_STYLE);
        return (style & WsCaption) == WsCaption && (style & WsChild) == 0 && GetAncestor(hwnd, 3 /* GA_ROOTOWNER */) == hwnd;
    }

    /// <summary>Окно Chromium, у которого есть кнопка на панели задач («…предоставляет доступ к вашему экрану», инструменты разработчика).</summary>
    public static bool IsEngineTaskbarWindow(nint hwnd) =>
        IsWindowVisible(hwnd) && ClassName(hwnd) == "Chrome_WidgetWin_1" && GetWindow(hwnd, 4 /* GW_OWNER */) == 0
        && ((long)GetWindowLongPtr(hwnd, GWL_EXSTYLE) & (WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE)) == 0 && GetAncestor(hwnd, 2 /* GA_ROOT */) == hwnd;

    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode)] private static extern nint LoadImage(nint inst, string name, uint type, int cx, int cy, uint flags);
    private static nint _bigIcon, _smallIcon;

    /// <summary>Значок программы — чужому окну (окнам движка). Сообщения не ждут ответа: движок может быть занят.</summary>
    public static void SetProgramIcon(nint hwnd)
    {
        if (_bigIcon == 0)
        {
            var file = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
            _bigIcon = LoadImage(0, file, 1 /* IMAGE_ICON */, GetSystemMetrics(11 /* SM_CXICON */), GetSystemMetrics(12), 0x10 /* LR_LOADFROMFILE */);
            _smallIcon = LoadImage(0, file, 1, GetSystemMetrics(49 /* SM_CXSMICON */), GetSystemMetrics(50), 0x10);
        }
        PostMessage(hwnd, 0x0080 /* WM_SETICON */, 1 /* ICON_BIG */, _bigIcon);
        PostMessage(hwnd, 0x0080, 0 /* ICON_SMALL */, _smallIcon);
    }

    public static string ProcessName(nint hwnd)
    {
        try
        {
            GetWindowThreadProcessId(hwnd, out var pid);
            using var p = System.Diagnostics.Process.GetProcessById((int)pid);
            return p.ProcessName;
        }
        catch { return ""; }
    }

    /// <summary>
    /// На мониторе окно во весь экран (игра, видео, презентация). Развёрнутое обычное окно с заголовком,
    /// которое на мониторе без панели задач тоже накрывает его целиком, не считается.
    /// </summary>
    public static bool FullscreenOn(Monitor m)
    {
        var fg = GetForegroundWindow();
        if (fg == 0 || ClassName(fg) is "Progman" or "WorkerW" or "Shell_TrayWnd") return false;
        // Свои окна (браузер, окно приложения) — не игра: панель над ними нужна.
        GetWindowThreadProcessId(fg, out var pid);
        if (pid == Environment.ProcessId) return false;
        if (!GetWindowRect(fg, out var r)) return false;
        if (!(r.Left <= m.Bounds.Left && r.Top <= m.Bounds.Top && r.Right >= m.Bounds.Right && r.Bottom >= m.Bounds.Bottom)) return false;
        const long WsCaption = 0x00C00000;
        var style = (long)GetWindowLongPtr(fg, GWL_STYLE);
        return !(IsZoomed(fg) && (style & WsCaption) == WsCaption);
    }

    // ───────── перетаскивание файлов ─────────

    [StructLayout(LayoutKind.Sequential)]
    private struct CURSORINFO { public int cbSize; public int flags; public nint hCursor; public POINT pt; }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public int cbSize; public int flags;
        public nint hwndActive, hwndFocus, hwndCapture, hwndMenuOwner, hwndMoveSize, hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")] private static extern bool GetCursorInfo(ref CURSORINFO info);
    [DllImport("user32.dll")] private static extern bool GetGUIThreadInfo(uint thread, ref GUITHREADINFO info);
    [DllImport("user32.dll")] private static extern nint LoadCursor(nint instance, nint name);

    /// <summary>Курсоры, с которыми кнопку держат точно не для перетаскивания: текст, размеры, перекрестие.</summary>
    private static readonly HashSet<nint> NotDragCursors = new[] { 32513, 32515, 32642, 32643, 32644, 32645, 32646 }
        .Select(id => LoadCursor(0, id)).Where(h => h != 0).ToHashSet();

    private static readonly HashSet<nint> StandardCursors =
        new[] { 32512, 32513, 32514, 32515, 32516, 32631, 32640, 32641, 32642, 32643, 32644, 32645, 32646, 32648, 32649, 32650, 32651 }
            .Select(id => LoadCursor(0, id)).Where(h => h != 0).ToHashSet();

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
        if (!GetCursorInfo(ref ci) || ci.hCursor == 0) return hasInfo && gti.hwndCapture != 0;
        if (NotDragCursors.Contains(ci.hCursor)) return false;
        return !StandardCursors.Contains(ci.hCursor) || (hasInfo && gti.hwndCapture != 0);
    }

    // ───────── мышь по всей системе ─────────

    private delegate nint HookProc(int code, nint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)] private static extern nint SetWindowsHookEx(int id, HookProc proc, nint module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hook, int code, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG { public nint hwnd; public uint message; public nint wParam, lParam; public uint time; public POINT pt; }

    [DllImport("user32.dll")] private static extern int GetMessage(out MSG msg, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PeekMessage(out MSG msg, nint hwnd, uint min, uint max, uint remove);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, nint wParam, nint lParam);

    /// <summary>
    /// Мышь по всей системе. <paramref name="moved"/> вызывается прямо в потоке хука, на каждое движение, — должен быть
    /// мгновенным (им окна становятся сквозными или нет до того, как щелчок до них дойдёт). <paramref name="clicked"/> —
    /// на каждое нажатие кнопки, в потоке интерфейса. Хук живёт в своём фоновом потоке: пока интерфейс занят,
    /// мышь по системе не тормозит.
    /// </summary>
    public sealed class MouseWatcher : IDisposable
    {
        private readonly HookProc _proc; // держим ссылку, иначе делегат соберёт GC
        private readonly Action<POINT> _moved;
        private readonly Action<POINT> _clicked;
        private readonly Microsoft.UI.Dispatching.DispatcherQueue _ui;
        private readonly ManualResetEventSlim _ready = new();
        private nint _hook;
        private uint _threadId;
        private volatile bool _disposed;

        public MouseWatcher(Action<POINT> moved, Action<POINT> clicked)
        {
            _moved = moved;
            _clicked = clicked;
            _proc = Callback;
            _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
            new Thread(Run) { IsBackground = true, Name = "mouse-hook" }.Start();
        }

        private void Run()
        {
            _threadId = GetCurrentThreadId();
            PeekMessage(out _, 0, 0, 0, 0); // заводим очередь сообщений потока, чтобы до него дошёл WM_QUIT
            _ready.Set();
            if (_disposed) return;
            _hook = SetWindowsHookEx(14 /* WH_MOUSE_LL */, _proc, GetModuleHandle(null), 0);
            try
            {
                while (GetMessage(out _, 0, 0, 0) > 0) { /* хук вызывается внутри GetMessage */ }
            }
            finally
            {
                if (_hook != 0) UnhookWindowsHookEx(_hook);
                _hook = 0;
            }
        }

        private nint Callback(int code, nint wParam, nint lParam)
        {
            const int WM_MOUSEMOVE = 0x200, WM_LBUTTONDOWN = 0x201, WM_RBUTTONDOWN = 0x204, WM_MBUTTONDOWN = 0x207;
            if (code >= 0 && !_disposed)
            {
                var p = Marshal.PtrToStructure<POINT>(lParam); // MSLLHOOKSTRUCT начинается с точки
                switch ((int)wParam)
                {
                    case WM_MOUSEMOVE:
                        try { _moved(p); } catch { /* хук не должен падать */ }
                        break;
                    case WM_LBUTTONDOWN or WM_RBUTTONDOWN or WM_MBUTTONDOWN:
                        try { _moved(p); } catch { }
                        _ui.TryEnqueue(() => { if (!_disposed) _clicked(p); });
                        break;
                }
            }
            return CallNextHookEx(_hook, code, wParam, lParam);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (_ready.Wait(500)) PostThreadMessage(_threadId, 0x0012 /* WM_QUIT */, 0, 0);
        }
    }
}
