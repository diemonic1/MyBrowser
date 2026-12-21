using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Правая кнопка по заголовку окна: вместо системного меню Windows (WM_NCRBUTTONUP над заголовком) вызывается свой обработчик.
/// Подкласс окна через comctl32; делегат живёт, пока живёт объект.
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

    /// <param name="onRightClick">Точка щелчка в пикселях клиентской области окна.</param>
    /// <param name="onAltSpace">Alt+Пробел: системное меню окна у левого верхнего угла.</param>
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
                return 0; // системное меню не показываем
            }
            // Alt+Пробел: WM_SYSCOMMAND / SC_KEYMENU, lParam — пробел.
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
