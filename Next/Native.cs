using System.Runtime.InteropServices;
using Windows.Foundation;

namespace MyBrowser.Next;

/// <summary>Функции Windows, которых нет в WinUI.</summary>
internal static partial class Native
{
    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x80;
    private const long WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWCP_DONOTROUND = 1;
    private const uint DWMWA_COLOR_NONE = 0xFFFFFFFE;
    private const int WINDING = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [LibraryImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static partial nint GetWindowLongPtr(nint hWnd, int index);

    [LibraryImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static partial nint SetWindowLongPtr(nint hWnd, int index, nint value);

    [LibraryImport("user32.dll")]
    public static partial uint GetDpiForWindow(nint hWnd);

    [LibraryImport("user32.dll")]
    private static partial int SetWindowRgn(nint hWnd, nint hRgn, [MarshalAs(UnmanagedType.Bool)] bool redraw);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreatePolygonRgn([In] POINT[] points, int count, int fillMode);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateRectRgn(int left, int top, int right, int bottom);

    [LibraryImport("dwmapi.dll")]
    private static partial int DwmSetWindowAttribute(nint hWnd, int attribute, ref uint value, int size);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetForegroundWindow(nint hWnd);

    /// <summary>Окно-панель: не на панели задач, не забирает фокус при щелчке.</summary>
    public static void MakeToolNoActivate(nint hwnd)
    {
        var ex = (long)GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        SetWindowLongPtr(hwnd, GWL_EXSTYLE, (nint)(ex | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE));
    }

    /// <summary>Без скругления углов и рамки, которые Windows 11 рисует окнам сама.</summary>
    public static void NoSystemFrame(nint hwnd)
    {
        uint corner = DWMWCP_DONOTROUND, border = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corner, sizeof(uint));
        DwmSetWindowAttribute(hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(uint));
    }

    /// <summary>
    /// Окно видно и ловит мышь только внутри фигуры (точки — в единицах интерфейса, scale — масштаб экрана).
    /// Вне фигуры щелчки проходят насквозь к тому, что под окном.
    /// </summary>
    public static void SetShape(nint hwnd, IReadOnlyList<Point> points, double scale)
    {
        var pts = points.Select(p => new POINT { X = (int)Math.Round(p.X * scale), Y = (int)Math.Round(p.Y * scale) }).ToArray();
        var rgn = CreatePolygonRgn(pts, pts.Length, WINDING);
        SetWindowRgn(hwnd, rgn, true); // регион теперь принадлежит окну
    }

    /// <summary>Окно целиком пропускает мышь и ничего не показывает, оставаясь открытым (без мигания при показе).</summary>
    public static void SetEmptyShape(nint hwnd) => SetWindowRgn(hwnd, CreateRectRgn(0, 0, 0, 0), true);
}
