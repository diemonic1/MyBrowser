using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Right button on the window title bar: instead of the Windows system menu (WM_NCRBUTTONUP over the caption) our own handler is called.
/// Window subclass via comctl32; the delegate lives as long as the object.
/// </summary>
internal sealed class CaptionMenuHook
{
    private delegate nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref POINT p);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

    private const uint WM_NCRBUTTONDOWN = 0x00A4, WM_NCRBUTTONUP = 0x00A5;
    private const int HTCAPTION = 2;

    private readonly SubclassProc _proc;
    private readonly nint _hwnd;

    /// <param name="onRightClick">Click point in window client area pixels.</param>
    /// <param name="onAltSpace">Alt+Space: window system menu at the top left corner.</param>
    public CaptionMenuHook(nint hwnd, Action<int, int> onRightClick, Action? onAltSpace = null)
    {
        _hwnd = hwnd;
        _proc = (h, msg, w, l, id, data) =>
        {
            if ((msg == WM_NCRBUTTONDOWN || msg == WM_NCRBUTTONUP) && (int)w == HTCAPTION)
            {
                if (msg == WM_NCRBUTTONUP)
                {
                    var p = new POINT { X = (short)(l.ToInt64() & 0xFFFF), Y = (short)((l.ToInt64() >> 16) & 0xFFFF) };
                    ScreenToClient(_hwnd, ref p);
                    onRightClick(p.X, p.Y);
                }
                return 0; // do not show the system menu
            }
            // Alt+Space: WM_SYSCOMMAND / SC_KEYMENU, lParam is space.
            if (msg == 0x0112 && ((int)w & 0xFFF0) == 0xF100 && l.ToInt64() == 0x20 && onAltSpace != null)
            {
                onAltSpace();
                return 0;
            }
            return DefSubclassProc(h, msg, w, l);
        };
        SetWindowSubclass(hwnd, _proc, 1, 0);
    }
}
