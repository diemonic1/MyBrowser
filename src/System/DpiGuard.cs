using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// Scale change for windows the program places itself in screen pixels (edge panel, app popup,
/// "⋯" list, notifications, tooltips, a separate window on opening).
///
/// A window moved to a monitor with a different scale (or the monitor scale was changed in Windows): WM_DPICHANGED arrives,
/// and WinUI itself gives the window the size "suggested" by Windows (the old one rescaled by the scale ratio), and changes its own scale
/// (<c>RasterizationScale</c>) even later. These windows already have a size computed for the new monitor, so after
/// the message is handled the window is put back where the program placed it (<c>intended</c>; null means leave as is,
/// for example while the user is dragging the popup). The WPF version did the same: "Windows may adjust the window size, set it again".
/// </summary>
public sealed class DpiGuard
{
    private delegate nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data);

    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int w, int h, uint flags);

    private const uint WM_DPICHANGED = 0x02E0;
    private const uint SWP_NOZORDER = 0x4, SWP_NOACTIVATE = 0x10, SWP_NOOWNERZORDER = 0x200;

    /// <summary>The guards live as long as the program: Windows holds a pointer to their handler.</summary>
    private static readonly List<DpiGuard> Alive = new();

    private readonly SubclassProc _proc;
    private readonly Func<Native.RECT?> _intended;
    private readonly Action<double>? _changed;

    private DpiGuard(nint hwnd, Func<Native.RECT?> intended, Action<double>? changed)
    {
        _intended = intended;
        _changed = changed;
        _proc = Proc;
        SetWindowSubclass(hwnd, _proc, 0x4D42 /* our own number, not to confuse with other subclasses */, 0);
    }

    /// <summary>
    /// Watch for scale changes of window <paramref name="hwnd"/>. <paramref name="changed"/> gets the new monitor
    /// scale (1 = 100 %) after the window has been put back in place.
    /// </summary>
    public static void Attach(nint hwnd, Func<Native.RECT?> intended, Action<double>? changed = null) =>
        Alive.Add(new DpiGuard(hwnd, intended, changed));

    private nint Proc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data)
    {
        if (msg != WM_DPICHANGED) return DefSubclassProc(hwnd, msg, wParam, lParam);
        var result = DefSubclassProc(hwnd, msg, wParam, lParam); // WinUI recalculates its own and sets the "suggested" size
        var scale = (wParam.ToInt64() & 0xFFFF) / 96.0;
        try
        {
            if (_intended() is { } r) Put(hwnd, r);
            _changed?.Invoke(scale);
        }
        catch (Exception ex) { Journal.Log(ex); }
        // WinUI may finish the scale change later, after the message: check once more when the queue gets to it.
        UiThread.Post(() =>
        {
            try { if (_intended() is { } r) Recheck(hwnd, r); }
            catch (Exception ex) { Journal.Log(ex); }
        });
        return result;
    }

    /// <summary>The window is in the wrong place (Windows or WinUI adjusted it): set it exactly.</summary>
    public static void Recheck(nint hwnd, Native.RECT r)
    {
        if (!Native.GetWindowRect(hwnd, out var now) || now.Left != r.Left || now.Top != r.Top || now.Width != r.Width || now.Height != r.Height)
            Put(hwnd, r);
    }

    /// <summary>Check the window position once more when the UI queue gets to it (after moving to another monitor).</summary>
    public static void RecheckSoon(nint hwnd, Func<Native.RECT?> intended) => UiThread.Post(() =>
    {
        try { if (intended() is { } r) Recheck(hwnd, r); }
        catch (Exception ex) { Journal.Log(ex); }
    });

    private static void Put(nint hwnd, Native.RECT r) =>
        SetWindowPos(hwnd, 0, r.Left, r.Top, r.Width, r.Height, SWP_NOZORDER | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
}

/// <summary>
/// Content of constant size (in interface units) in a window the program places in pixels:
/// one interface unit = <c>k × monitor scale</c> pixels, whatever scale WinUI considers its own.
/// While a window has just moved to a monitor with a different scale, WinUI still has the old one: without a correction the content
/// would be smaller or larger than the window (that is how the edge panel "broke" on another monitor).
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

    /// <summary>Own content scale <paramref name="k"/> and the monitor scale the window was computed for.</summary>
    public void Set(double k, double monitorScale)
    {
        _k = k;
        _monitor = monitorScale > 0 ? monitorScale : 1;
        Update();
    }

    /// <summary>Content shift in screen pixels (the window is cut at an edge, while the content must stay in place).</summary>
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
        // The shift is in window units (after scale): pixels / WinUI scale.
        _t.TranslateX = _dx / raster;
        _t.TranslateY = _dy / raster;
    }

    private void OnRootChanged(XamlRoot sender, XamlRootChangedEventArgs args) => Update();
}
