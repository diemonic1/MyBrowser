using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// Смена масштаба у окон, которые программа сама ставит в пикселях экрана (всплывающая панель, попап приложения,
/// список «⋯», уведомления, подсказки, отдельное окно при открытии).
///
/// Окно переехало на монитор с другим масштабом (или масштаб монитора сменили в Windows) — приходит WM_DPICHANGED,
/// и WinUI сам ставит окну «предложенный» Windows размер (старый, пересчитанный пропорцией масштабов), а свой масштаб
/// (<c>RasterizationScale</c>) меняет ещё позже. У этих окон размер уже посчитан под новый монитор, поэтому после
/// обработки сообщения окно возвращается туда, куда его поставила программа (<c>intended</c>; null — оставить как есть,
/// например, когда попап тащит пользователь). Так было и в WPF-версии: «Windows может подправить размер окна — ставим ещё раз».
/// </summary>
public sealed class DpiGuard
{
    private delegate nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);

    private const uint WM_DPICHANGED = 0x02E0;
    private const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;

    /// <summary>Защитники живут, пока живёт программа: Windows держит указатель на их обработчик.</summary>
    private static readonly List<DpiGuard> Alive = new();

    private readonly SubclassProc _proc;
    private readonly Func<Native.RECT?> _intended;
    private readonly Action<double>? _changed;

    private DpiGuard(nint hwnd, Func<Native.RECT?> intended, Action<double>? changed)
    {
        _intended = intended;
        _changed = changed;
        _proc = Proc;
        SetWindowSubclass(hwnd, _proc, 0x4D42 /* своё число, чтобы не спутать с другими подклассами */, 0);
    }

    /// <summary>
    /// Следить за сменой масштаба окна <paramref name="hwnd"/>. <paramref name="changed"/> получает новый масштаб
    /// монитора (1 = 100 %) уже после того, как окно поставлено на место.
    /// </summary>
    public static void Attach(nint hwnd, Func<Native.RECT?> intended, Action<double>? changed = null) =>
        Alive.Add(new DpiGuard(hwnd, intended, changed));

    private nint Proc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (msg != WM_DPICHANGED) return DefSubclassProc(hwnd, msg, wParam, lParam);
        var result = DefSubclassProc(hwnd, msg, wParam, lParam); // WinUI пересчитывает своё и ставит «предложенный» размер
        var scale = (wParam.ToInt64() & 0xFFFF) / 96.0;
        try
        {
            if (_intended() is { } r) Put(hwnd, r);
            _changed?.Invoke(scale);
        }
        catch (Exception ex) { Journal.Log(ex); }
        // WinUI может доделать смену масштаба позже, уже после сообщения: проверяем ещё раз, когда очередь дойдёт.
        UiThread.Post(() =>
        {
            try { if (_intended() is { } r) Recheck(hwnd, r); }
            catch (Exception ex) { Journal.Log(ex); }
        });
        return result;
    }

    /// <summary>Окно стоит не там (Windows или WinUI подправили) — ставим точно.</summary>
    public static void Recheck(nint hwnd, Native.RECT r)
    {
        if (!Native.GetWindowRect(hwnd, out var now) || now.Left != r.Left || now.Top != r.Top || now.Width != r.Width || now.Height != r.Height)
            Put(hwnd, r);
    }

    /// <summary>Проверить место окна ещё раз, когда до этого дойдёт очередь интерфейса (после переезда на другой монитор).</summary>
    public static void RecheckSoon(nint hwnd, Func<Native.RECT?> intended) => UiThread.Post(() =>
    {
        try { if (intended() is { } r) Recheck(hwnd, r); }
        catch (Exception ex) { Journal.Log(ex); }
    });

    private static void Put(nint hwnd, Native.RECT r) =>
        SetWindowPos(hwnd, 0, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
}

/// <summary>
/// Содержимое постоянного размера (в единицах интерфейса) в окне, которое программа ставит в пикселях:
/// единица интерфейса = <c>k × масштаб монитора</c> пикселей, какой бы масштаб ни считал своим WinUI.
/// Пока окно только переехало на монитор с другим масштабом, у WinUI ещё прежний — без поправки содержимое
/// было бы мельче или крупнее окна (так «ломалась» всплывающая панель на другом мониторе).
/// </summary>
public sealed class PixelFit
{
    private readonly FrameworkElement _e;
    private readonly CompositeTransform _t = new();
    private double _k = 1, _monitor = 1, _dx, _dy;
    private XamlRoot? _root;

    public PixelFit(FrameworkElement e)
    {
        _e = e;
        e.RenderTransform = _t;
        e.Loaded += (_, _) => Update();
    }

    /// <summary>Свой масштаб содержимого <paramref name="k"/> и масштаб монитора, под который посчитано окно.</summary>
    public void Set(double k, double monitorScale)
    {
        _k = k;
        _monitor = monitorScale > 0 ? monitorScale : 1;
        Update();
    }

    /// <summary>Сдвиг содержимого в пикселях экрана (окно обрезано с края, а содержимое должно остаться на месте).</summary>
    public void Offset(double dxPx, double dyPx)
    {
        _dx = dxPx;
        _dy = dyPx;
        Update();
    }

    public void Update()
    {
        var root = _e.XamlRoot;
        if (root != _root)
        {
            if (_root != null) _root.Changed -= OnRootChanged;
            _root = root;
            if (root != null) root.Changed += OnRootChanged;
        }
        var raster = root?.RasterizationScale is > 0 and var r ? r : _monitor;
        var f = _k * _monitor / raster;
        if (Math.Abs(_t.ScaleX - f) > 1e-6) _t.ScaleX = _t.ScaleY = f;
        // Сдвиг — в единицах окна (после масштаба): пиксели / масштаб WinUI.
        _t.TranslateX = _dx / raster;
        _t.TranslateY = _dy / raster;
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Update();
}
