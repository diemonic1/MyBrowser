using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Скрытое окно верхнего уровня (не «только для сообщений»): оно нужно медиапанели Windows (SystemMediaTransportControls
/// привязывается к окну) и получает широковещательные сообщения Windows — например, «компьютер проснулся».
/// </summary>
public static class SystemWindow
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
    }

    private delegate nint WndProc(nint hwnd, uint msg, nint wParam, nint lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WNDCLASS wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern nint CreateWindowEx(int exStyle, string cls, string? title, int style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);

    private const uint WM_POWERBROADCAST = 0x0218, WM_DISPLAYCHANGE = 0x007E, WM_SETTINGCHANGE = 0x001A;
    private const int SPI_SETWORKAREA = 0x002F;
    private const int PBT_APMRESUMEAUTOMATIC = 0x12, PBT_APMRESUMESUSPEND = 0x07;

    private static readonly WndProc Proc = WindowProc; // делегат живёт, пока работает окно
    private static nint _handle;

    /// <summary>
    /// Мониторы изменились: подключили, отключили, сменили разрешение или масштаб, передвинули панель задач
    /// (поток интерфейса; как DisplaySettingsChanged в WPF-версии).
    /// </summary>
    public static event Action? DisplayChanged;

    /// <summary>Компьютер проснулся (поток интерфейса).</summary>
    public static event Action? Resumed;

    /// <summary>Окно (создаётся при первом обращении, в потоке интерфейса).</summary>
    public static nint Handle
    {
        get
        {
            if (_handle != 0) return _handle;
            var cls = new WNDCLASS { lpfnWndProc = Proc, hInstance = GetModuleHandle(null), lpszClassName = "MyBrowserSystem" };
            RegisterClass(ref cls);
            // Обычное окно верхнего уровня нулевого размера, не показывается: нужен только дескриптор
            // (как скрытый HwndSource у WPF-версии; медиапанель Windows не берёт окна со стилем WS_POPUP).
            _handle = CreateWindowEx(0, "MyBrowserSystem", "MyBrowser", 0, 0, 0, 0, 0, 0, 0, cls.hInstance, 0);
            if (_handle == 0) Journal.Log(new Exception("Скрытое системное окно не создано, код " + Marshal.GetLastWin32Error()));
            return _handle;
        }
    }

    private static nint WindowProc(nint hwnd, uint msg, nint wParam, nint lParam)
    {
        if (msg == WM_POWERBROADCAST && ((int)wParam is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND))
            UiThread.Post(() => Resumed?.Invoke());
        if (msg == WM_DISPLAYCHANGE || (msg == WM_SETTINGCHANGE && (int)wParam == SPI_SETWORKAREA))
            UiThread.Post(() => DisplayChanged?.Invoke());
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }
}
