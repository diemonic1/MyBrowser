using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Значок в области уведомлений (как TrayIcon WPF-версии): щелчок — открыть браузер, правая кнопка — меню «Открыть /
/// Выход»; красная точка на значке — есть непрочитанные. Без WinForms: Shell_NotifyIcon и невидимое окно для сообщений.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const int WM_USER = 0x0400, WM_TRAY = WM_USER + 1, WM_LBUTTONUP = 0x0202, WM_RBUTTONUP = 0x0205, WM_CONTEXTMENU = 0x007B;
    private const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4;
    private const uint MF_STRING = 0, MF_SEPARATOR = 0x800, TPM_RETURNCMD = 0x100, TPM_RIGHTBUTTON = 2, TPM_BOTTOMALIGN = 0x20;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public nint hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO { public bool fIcon; public int xHotspot, yHotspot; public nint hbmMask, hbmColor; }

    private delegate nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint message, ref NOTIFYICONDATA data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WNDCLASS wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(int exStyle, string cls, string? title, int style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint menu);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenu(nint menu, uint flags, int x, int y, int reserved, nint hwnd, nint rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint LoadImage(nint inst, string name, uint type, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint hdc, int x, int y, nint icon, int cx, int cy, uint step, nint brush, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern nint CreateIconIndirect(ref ICONINFO info);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFOHEADER bmi, uint usage, out nint bits, nint section, uint offset);
    [DllImport("gdi32.dll")] private static extern nint CreateBitmap(int w, int h, uint planes, uint bits, byte[]? data);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    // Тёмное меню, как у остальных окон Windows 11 (по порядковым номерам uxtheme — документированного вызова нет).
    [DllImport("uxtheme.dll", EntryPoint = "#135")] private static extern int SetPreferredAppMode(int mode);
    [DllImport("uxtheme.dll", EntryPoint = "#136")] private static extern void FlushMenuThemes();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    private static readonly uint TaskbarCreated = RegisterWindowMessage("TaskbarCreated");

    private static readonly WndProc Proc = WindowProc; // держим делегат живым, пока работает окно
    private static TrayIcon? _instance;
    private readonly nint _window;
    private readonly nint _plain, _unread;
    private bool _visible, _disposed;
    private int _total = -1;

    public event Action? OpenRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public TrayIcon()
    {
        _instance = this;
        var cls = new WNDCLASS { lpfnWndProc = Proc, hInstance = GetModuleHandle(null), lpszClassName = "MyBrowserTray" };
        RegisterClass(ref cls);
        // Невидимое окно верхнего уровня, а не «только для сообщений»: сообщение TaskbarCreated (Проводник перезапустился)
        // рассылается только окнам верхнего уровня — по нему значок ставится заново (WinForms NotifyIcon WPF-версии делал это сам).
        _window = CreateWindowEx(0x80 /* WS_EX_TOOLWINDOW */, "MyBrowserTray", L.T("tray.window_title"), 0, 0, 0, 0, 0, 0, 0, cls.hInstance, 0);
        var size = Math.Max(16, GetSystemMetrics(49 /* SM_CXSMICON */));
        _plain = Draw(size, false);
        _unread = Draw(size, true);
    }

    private static nint WindowProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_TRAY && _instance is { } t)
        {
            var e = (uint)lParam & 0xFFFF;
            if (e == WM_LBUTTONUP) t.OpenRequested?.Invoke();
            else if (e == WM_RBUTTONUP || e == WM_CONTEXTMENU) t.ShowMenu();
            return 0;
        }
        if (msg == TaskbarCreated && msg != 0 && _instance is { _visible: true, _disposed: false } shown)
        {
            var d = shown.Data(0);
            Shell_NotifyIcon(NIM_ADD, ref d);
            return 0;
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private NOTIFYICONDATA Data(uint flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = _window, uID = 1, uFlags = flags | NIF_MESSAGE | NIF_ICON | NIF_TIP,
        uCallbackMessage = WM_TRAY, hIcon = _total > 0 ? _unread : _plain,
        szTip = _total > 0 ? L.T("tray.unread", ("count", _total)) : "MyBrowser",
    };

    /// <summary>Показывает или прячет значок; программа при этом продолжает работать.</summary>
    public void SetVisible(bool visible)
    {
        if (_disposed || _visible == visible) return;
        _visible = visible;
        var d = Data(0);
        Shell_NotifyIcon(visible ? NIM_ADD : NIM_DELETE, ref d);
    }

    public void SetUnread(int total)
    {
        if (total == _total) return;
        _total = total;
        if (!_visible || _disposed) return;
        var d = Data(0);
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    private void ShowMenu()
    {
        try { SetPreferredAppMode(2 /* ForceDark */); FlushMenuThemes(); } catch { /* старая Windows — обычное меню */ }
        var menu = CreatePopupMenu();
        AppendMenu(menu, MF_STRING, 1, L.T("tray.open"));
        AppendMenu(menu, MF_STRING, 3, L.T("tray.settings"));
        AppendMenu(menu, MF_SEPARATOR, 0, null);
        AppendMenu(menu, MF_STRING, 2, L.T("tray.exit"));
        GetCursorPos(out var p);
        SetForegroundWindow(_window); // иначе меню не закроется щелчком мимо
        var cmd = TrackPopupMenu(menu, TPM_RETURNCMD | TPM_RIGHTBUTTON | TPM_BOTTOMALIGN, p.X, p.Y, 0, _window, 0);
        DestroyMenu(menu);
        if (cmd == 1) OpenRequested?.Invoke();
        else if (cmd == 3) SettingsRequested?.Invoke();
        else if (cmd == 2) ExitRequested?.Invoke();
    }

    /// <summary>Значок программы (Assets/app.ico) нужного размера; для непрочитанных — красная точка справа сверху.</summary>
    private static nint Draw(int size, bool unread)
    {
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        var source = LoadImage(0, path, 1 /* IMAGE_ICON */, size, size, 0x10 /* LR_LOADFROMFILE */);
        if (source == 0 || !unread) return source;
        var dc = CreateCompatibleDC(0);
        var header = new BITMAPINFOHEADER { Size = Marshal.SizeOf<BITMAPINFOHEADER>(), Width = size, Height = -size, Planes = 1, BitCount = 32 };
        var dib = CreateDIBSection(dc, ref header, 0, out var bits, 0, 0);
        var old = SelectObject(dc, dib);
        DrawIconEx(dc, 0, 0, source, size, size, 0, 0, 3 /* DI_NORMAL */);
        var pixels = new byte[size * size * 4];
        Marshal.Copy(bits, pixels, 0, pixels.Length);
        float k = size / 32f, cx = 25 * k, cy = 7 * k;
        for (var y = 0; y < size; y++)
            for (var x = 0; x < size; x++)
            {
                var d = MathF.Sqrt((x + 0.5f - cx) * (x + 0.5f - cx) + (y + 0.5f - cy) * (y + 0.5f - cy));
                var i = (y * size + x) * 4;
                if (d <= 7 * k) { pixels[i] = 0x1F; pixels[i + 1] = 0x1B; pixels[i + 2] = 0x1B; pixels[i + 3] = 255; }   // BGRA: рамка #1B1B1F
                if (d <= 5 * k) { pixels[i] = 0x4D; pixels[i + 1] = 0x48; pixels[i + 2] = 0xE5; pixels[i + 3] = 255; }   // красный #E5484D
            }
        Marshal.Copy(pixels, 0, bits, pixels.Length);
        SelectObject(dc, old);
        var mask = CreateBitmap(size, size, 1, 1, null);
        var info = new ICONINFO { fIcon = true, hbmMask = mask, hbmColor = dib };
        var icon = CreateIconIndirect(ref info);
        DeleteObject(mask);
        DeleteObject(dib);
        DeleteDC(dc);
        DestroyIcon(source);
        return icon != 0 ? icon : LoadImage(0, path, 1, size, size, 0x10);
    }

    public void Dispose()
    {
        if (_disposed) return;
        SetVisible(false);
        _disposed = true;
        if (_instance == this) _instance = null;
        DestroyWindow(_window);
        if (_plain != 0) DestroyIcon(_plain);
        if (_unread != 0) DestroyIcon(_unread);
    }
}
