using System.Windows;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Страница (WebView2), которая сообщает движку своё место, только когда оно на самом деле изменилось.
/// WPF (HwndHost) зовёт OnWindowPositionChanged после ЛЮБОЙ перекладки окна — добавилась вкладка, сменилась ширина
/// вкладок, у фоновой вкладки пришли заголовок или иконка, — даже если страница не сдвинулась ни на пиксель.
/// WebView2 на каждый такой вызов заново задаёт движку размер и зовёт NotifyParentWindowPositionChanged, и движок
/// изредка пропускает при этом кадр: открытая страница мигала (белым или чёрным — цветом окна под ней).
/// </summary>
public sealed class PageView : WebView2
{
    /// <summary>Что сообщили движку в прошлый раз: место внутри окна и где окно на экране.</summary>
    private (Rect Box, Point Screen)? _last;

    public PageView()
    {
        // Страницу показали после скрытия или перенесли в другое окно (то же место внутри нового окна —
        // это другое место на экране): следующее место сообщаем движку обязательно.
        IsVisibleChanged += (_, _) =>
        {
            _last = null;
            EnsureCorner();
            if (IsVisible) QueueCornerCheck(); // окно страницы показывается асинхронно — интерфейс под углом дорисуем после
        };
        PresentationSource.AddSourceChangedHandler(this, (_, _) => _last = null);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        EnsureCorner();
        // Страницы движка ещё нет: сообщать некому — запоминать нечего (при её создании место сообщается заново).
        if (!HasPage)
        {
            _last = null;
            base.OnWindowPositionChanged(rcBoundingBox);
            return;
        }
        Point screen;
        try { screen = PointToScreen(new Point(0, 0)); }
        catch (InvalidOperationException) { screen = new Point(double.NaN, double.NaN); } // не в окне — сообщаем всегда
        var now = (rcBoundingBox, screen);
        if (_last == now) return;
        _last = now;
        base.OnWindowPositionChanged(rcBoundingBox);
    }

    // ───────────── скруглённый левый верхний угол ─────────────

    private int? _cornerSet; // диаметр скругления в пикселях экрана, 0 — без скругления; null — ещё не задавали
    private bool _cornerQueued;

    /// <summary>
    /// Последнее скругление, заданное странице в браузере. Новая страница получает его сразу, при создании своего
    /// окна, — ещё до первого показа: иначе на кадр-другой угол был прямым и залитым тёмным, а скругление
    /// появлялось у всех на глазах.
    /// </summary>
    private static int _defaultCorner;

    private int _corner => _cornerSet ?? _defaultCorner;

    /// <summary>Скруглить левый верхний угол страницы (диаметр в пикселях экрана; 0 — прямой угол).</summary>
    public void SetCorner(int diameter)
    {
        _cornerSet = diameter;
        if (diameter != 0) _defaultCorner = diameter;
        EnsureCorner();
    }

    /// <summary>
    /// Поставить окну страницы нужную форму, если сейчас у него другая. Форму окна сбрасывают и без нас (WPF при
    /// показе и перекладке, движок) — раньше запомненное «уже стоит» после этого врало, и при переключении вкладок
    /// угол пропадал. Поэтому сверяем с настоящей формой окна; если она уже такая — не трогаем: SetWindowRgn
    /// перерисовывает окно страницы целиком, и страница мигала бы.
    /// </summary>
    private void EnsureCorner()
    {
        var hwnd = Handle;
        if (hwnd == IntPtr.Zero) return;
        var current = CreateRectRgn(0, 0, 0, 0);
        try
        {
            var has = GetWindowRgn(hwnd, current) != 0; // 0 (ERROR) — формы нет, окно прямоугольное
            var redraw = IsVisible; // скрытая страница перерисуется сама, когда её покажут
            if (_corner == 0)
            {
                if (has) SetWindowRgn(hwnd, IntPtr.Zero, redraw);
                return;
            }
            var want = CreateRoundRectRgn(0, 0, 32000, 32000, _corner, _corner);
            if (has && EqualRgn(current, want)) { DeleteObject(want); return; }
            SetWindowRgn(hwnd, want, redraw); // регион теперь принадлежит окну
            if (redraw) RepaintUnderCorner();
        }
        finally { DeleteObject(current); }
    }

    /// <summary>
    /// Перерисовать интерфейс под скруглённым углом. Подложка страницы — обычное (не «прозрачное») окно, поэтому
    /// интерфейс под ней не рисуется; если она хоть на кадр закрыла угол (страницу только что показали, форму окна
    /// сбросили и вернули), там оставалась её тёмная заливка вместо боковой панели. Трогаем только угол в окне
    /// программы — саму страницу это не перерисовывает и не мигает.
    /// </summary>
    private void RepaintUnderCorner()
    {
        var hwnd = Handle;
        if (hwnd == IntPtr.Zero || _corner == 0 || !IsVisible) return;
        var parent = GetParent(hwnd);
        if (parent == IntPtr.Zero || !GetWindowRect(hwnd, out var r)) return;
        var pts = new RECT { Left = r.Left, Top = r.Top, Right = r.Left + _corner + 2, Bottom = r.Top + _corner + 2 };
        MapWindowPoints(IntPtr.Zero, parent, ref pts, 2);
        RedrawWindowRect(parent, ref pts, IntPtr.Zero, 0x1 | 0x100); // RDW_INVALIDATE | RDW_UPDATENOW, без дочерних окон
    }

    /// <summary>Форму окна сменили или окно показали — проверить угол и дорисовать интерфейс под ним.</summary>
    private void QueueCornerCheck()
    {
        if (_cornerQueued) return;
        _cornerQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _cornerQueued = false;
            EnsureCorner();
            RepaintUnderCorner();
        }, System.Windows.Threading.DispatcherPriority.Render);
        // Движок показывает свои окна чуть позже — ещё раз, когда всё уляжется.
        _ = Dispatcher.InvokeAsync(async () =>
        {
            await System.Threading.Tasks.Task.Delay(200);
            RepaintUnderCorner();
        });
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetParent(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int MapWindowPoints(IntPtr from, IntPtr to, ref RECT points, int count);
    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "RedrawWindow")] private static extern bool RedrawWindowRect(IntPtr hwnd, ref RECT rect, IntPtr region, int flags);

    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateRoundRectRgn(int left, int top, int right, int bottom, int w, int h);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateRectRgn(int left, int top, int right, int bottom);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool EqualRgn(IntPtr a, IntPtr b);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetWindowRgn(IntPtr hwnd, IntPtr region);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int SetWindowRgn(IntPtr hwnd, IntPtr region, bool redraw);

    /// <summary>Страница движка создана и жива (CoreWebView2 бросает исключение у закрытой страницы и после сбоя движка).</summary>
    private bool HasPage
    {
        get
        {
            try { return CoreWebView2 != null; }
            catch { return false; }
        }
    }

    /// <summary>
    /// Окно-подложка страницы, которое создаёт WebView2, — «прозрачное» (WS_EX_TRANSPARENT). Для такого дочернего окна
    /// Windows не вырезает его место из отрисовки родителя, и каждая перерисовка интерфейса программы (добавилась
    /// вкладка, сменилась ширина вкладок, навели на кнопку) рисовала и поверх страницы — движок закрашивал это своим
    /// кадром, но иногда не успевал: страница мигала цветом интерфейса (а пока подложка заливала себя сама — белым).
    /// Делаем её обычным окном, которое интерфейс не закрашивает.
    /// </summary>
    protected override System.Runtime.InteropServices.HandleRef BuildWindowCore(System.Runtime.InteropServices.HandleRef hwndParent)
    {
        var handle = base.BuildWindowCore(hwndParent);
        var ex = GetWindowLong(handle.Handle, GwlExStyle);
        if ((ex & WsExTransparent) != 0) SetWindowLong(handle.Handle, GwlExStyle, ex & ~WsExTransparent);
        // Окна движка рисуют страницу мимо обычной отрисовки окон Windows, поэтому под ними в картинке окна программы
        // остаётся пустое (прозрачное) место — его и видно дырой, когда движок на кадр не успевает показать страницу.
        // Подложка без WS_CLIPCHILDREN закрашивает и место под окнами движка — в такой кадр там будет её тёмный цвет.
        var style = GetWindowLong(handle.Handle, GwlStyle);
        if ((style & WsClipChildren) != 0) SetWindowLong(handle.Handle, GwlStyle, style & ~WsClipChildren);
        // Скругление — сразу, пока окно ещё не показано (см. _defaultCorner).
        if (_corner != 0) SetWindowRgn(handle.Handle, CreateRoundRectRgn(0, 0, 32000, 32000, _corner, _corner), false);
        Repaint(handle.Handle);
        return handle;
    }

    /// <summary>
    /// Место под страницей заливаем цветом фона страницы, непрозрачно. Окно программы учитывает прозрачность
    /// (своя рамка), а обычная заливка Windows пишет «прозрачный» цвет: если движок на кадр не успевал
    /// нарисовать страницу, на её месте была чёрная заливка или дыра насквозь в окна позади. Теперь в этот кадр
    /// видно ровный фон страницы.
    /// </summary>
    protected override IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmEraseBkgnd)
        {
            FillOpaque(hwnd, wParam);
            handled = true;
            return (IntPtr)1;
        }
        var result = base.WndProc(hwnd, msg, wParam, lParam, ref handled);
        if (msg == WmSize) Repaint(hwnd); // подложка выросла — закрашиваем и новое место под страницей
        // SetWindowRgn (кто бы его ни звал) и показ окна присылают WM_WINDOWPOSCHANGED — форма могла смениться.
        if (msg == WmWindowPosChanged && _corner != 0) QueueCornerCheck();
        return result;
    }

    /// <summary>Перерисовать фон подложки сразу, не трогая окна движка (их перерисовка и дала бы мигание).</summary>
    private static void Repaint(IntPtr hwnd) => RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, 0x1 | 0x4 | 0x40 | 0x200);

    private void FillOpaque(IntPtr hwnd, IntPtr hdc)
    {
        if (!GetClientRect(hwnd, out var rect) || rect.Right <= rect.Left || rect.Bottom <= rect.Top) return;
        var c = DefaultBackgroundColor;
        var brush = CreateSolidBrush(c.R | (c.G << 8) | (c.B << 16));
        try
        {
            if (!_paintReady) { BufferedPaintInit(); _paintReady = true; }
            var paint = BeginBufferedPaint(hdc, ref rect, 0, IntPtr.Zero, out var mem);
            if (paint == IntPtr.Zero) { FillRect(hdc, ref rect, brush); return; }
            FillRect(mem, ref rect, brush);
            DrawSnapshot(mem, rect);
            BufferedPaintSetAlpha(paint, IntPtr.Zero, 255); // заливка непрозрачная, а не «прозрачный чёрный»
            EndBufferedPaint(paint, true);
        }
        finally { DeleteObject(brush); }
    }

    private static bool _paintReady;

    // ───────────── снимок страницы на подложке (открытие новой вкладки, набор в строке адреса) ─────────────

    private IntPtr _snap; // картинка (HBITMAP) того, что сейчас на экране на месте страницы
    private int _snapW, _snapH, _snapGen;

    /// <summary>
    /// Скопировать с экрана то, что сейчас видно на месте страницы, и нарисовать это на подложке под ней. Если движок
    /// на кадр не успеет показать страницу, на её месте будет её же снимок, а не пустота. Копия с экрана занимает
    /// миллисекунды (снимок средствами движка — сотни, и вкладка заметно запаздывала). false — снять не удалось.
    /// </summary>
    public System.Threading.Tasks.Task<bool> FreezeAsync()
    {
        _snapGen++;
        if (_snap != IntPtr.Zero) return System.Threading.Tasks.Task.FromResult(true); // уже лежит (вкладки подряд)
        if (Handle == IntPtr.Zero || !IsVisible || !GetWindowRect(Handle, out var r)) return System.Threading.Tasks.Task.FromResult(false);
        int w = r.Right - r.Left, h = r.Bottom - r.Top;
        if (w <= 0 || h <= 0) return System.Threading.Tasks.Task.FromResult(false);
        var screen = GetDC(IntPtr.Zero);
        var mem = CreateCompatibleDC(screen);
        var bmp = CreateCompatibleBitmap(screen, w, h);
        var old = SelectObject(mem, bmp);
        var ok = BitBlt(mem, 0, 0, w, h, screen, r.Left, r.Top, 0x00CC0020);
        SelectObject(mem, old);
        DeleteDC(mem);
        ReleaseDC(IntPtr.Zero, screen);
        if (!ok) { DeleteObject(bmp); return System.Threading.Tasks.Task.FromResult(false); }
        _snap = bmp; _snapW = w; _snapH = h;
        Repaint(Handle);
        return System.Threading.Tasks.Task.FromResult(true);
    }

    /// <summary>Убрать снимок через <paramref name="delayMs"/> мс, если за это время его не попросили снова и не держат.</summary>
    public async void UnfreezeLater(int delayMs)
    {
        var gen = _snapGen;
        if (delayMs > 0) await System.Threading.Tasks.Task.Delay(delayMs);
        if (gen != _snapGen || _snap == IntPtr.Zero || _snapHeld) return;
        DeleteObject(_snap);
        _snap = IntPtr.Zero;
        if (Handle != IntPtr.Zero) Repaint(Handle);
    }

    private bool _snapHeld;

    /// <summary>
    /// Держать снимок, пока не отпустят (<see cref="ReleaseSnapshot"/>): на всё время, пока курсор в строке адреса.
    /// Набор текста перерисовывает строку и список подсказок над страницей, и движок изредка пропускал кадр —
    /// страница мигала. Снимок берётся в момент фокуса, пока списка подсказок над страницей ещё нет.
    /// Чужое <see cref="UnfreezeLater"/> (новая вкладка) удерживаемый снимок не убирает.
    /// </summary>
    public void HoldSnapshot()
    {
        _snapHeld = FreezeAsync().Result || _snap != IntPtr.Zero;
    }

    /// <summary>Отпустить снимок, взятый <see cref="HoldSnapshot"/>: убрать его через <paramref name="delayMs"/> мс.</summary>
    public void ReleaseSnapshot(int delayMs)
    {
        if (!_snapHeld) return;
        _snapHeld = false;
        UnfreezeLater(delayMs);
    }

    private void DrawSnapshot(IntPtr hdc, RECT rect)
    {
        if (_snap == IntPtr.Zero) return;
        var src = CreateCompatibleDC(hdc);
        var old = SelectObject(src, _snap);
        BitBlt(hdc, 0, 0, Math.Min(_snapW, rect.Right - rect.Left), Math.Min(_snapH, rect.Bottom - rect.Top), src, 0, 0, 0x00CC0020);
        SelectObject(src, old);
        DeleteDC(src);
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int w, int h);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool BitBlt(IntPtr dst, int x, int y, int w, int h, IntPtr src, int sx, int sy, int rop);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int FillRect(IntPtr hdc, ref RECT rect, IntPtr brush);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(int color);
    [System.Runtime.InteropServices.DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [System.Runtime.InteropServices.DllImport("uxtheme.dll")] private static extern int BufferedPaintInit();
    [System.Runtime.InteropServices.DllImport("uxtheme.dll")] private static extern IntPtr BeginBufferedPaint(IntPtr hdc, ref RECT target, int format, IntPtr parameters, out IntPtr memDc);
    [System.Runtime.InteropServices.DllImport("uxtheme.dll")] private static extern int BufferedPaintSetAlpha(IntPtr paint, IntPtr rect, byte alpha);
    [System.Runtime.InteropServices.DllImport("uxtheme.dll")] private static extern int EndBufferedPaint(IntPtr paint, bool update);

    private const int GwlExStyle = -20, WsExTransparent = 0x20, WmEraseBkgnd = 0x0014, WmSize = 0x0005, WmWindowPosChanged = 0x0047;
    private const int GwlStyle = -16, WsClipChildren = 0x02000000;
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool RedrawWindow(IntPtr hwnd, IntPtr rect, IntPtr region, int flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr hwnd, int index);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        _last = null;
        base.OnDpiChanged(oldDpi, newDpi);
    }
}
