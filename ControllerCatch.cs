using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using WinRT;

namespace MyBrowser.Next;

/// <summary>
/// Page controller: only it has the zoom (<c>ZoomFactor</c>), while <c>WebView2</c> from WinUI creates it and gives it to nobody.
/// WinUI asks for the controller from the engine environment that we provide, so the creation function is swapped on this one object:
/// it calls the real one and remembers what it returned. If that fails, everything works as usual, just without the controller (docs/ARCHITECTURE.md, item 59).
/// </summary>
internal static class ControllerCatch
{
    // ICoreWebView2Environment_Manual: IInspectable (0–5), CreateCoreWebView2ControllerAsync (6), CreateCoreWebView2CompositionControllerAsync (7), both with parameters.
    private static readonly Guid Iid = new("f51cfabe-73ad-5635-a935-6386aef9238e");
    private const int Slot = 7, Slots = 8;

    private static readonly List<CoreWebView2CompositionController> Fresh = [];
    private static readonly HashSet<nint> Patched = [];
    private static unsafe delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int> _create;

    /// <summary>Call once for a new environment, before the first page.</summary>
    public static unsafe void Watch(CoreWebView2Environment env)
    {
        try
        {
            using var face = ((IWinRTObject)env).NativeObject.As<WinRT.Interop.IUnknownVftbl>(Iid);
            var self = (nint**)face.ThisPtr;
            var old = *self;
            if (Patched.Contains((nint)old)) return;
            var table = (nint*)NativeMemory.Alloc(Slots, (nuint)sizeof(nint)); // lives until the program ends
            for (var i = 0; i < Slots; i++) table[i] = old[i];
            _create = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)old[Slot];
            table[Slot] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)&Create;
            Patched.Add((nint)table);
            *self = table;
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Controller of the page just attached; null means not caught.</summary>
    public static CoreWebView2Controller? Take(CoreWebView2 page)
    {
        // CoreWebView2 of a controller is a new object each time, only the number can be compared; each engine has its own numbers.
        var (id, engine) = (page.FrameId, page.BrowserProcessId);
        lock (Fresh)
        {
            for (var i = 0; i < Fresh.Count; i++)
            {
                var c = Fresh[i];
                try { if (c.CoreWebView2.FrameId != id || c.CoreWebView2.BrowserProcessId != engine) continue; }
                catch { Fresh.RemoveAt(i--); continue; } // the page was closed before it attached
                Fresh.RemoveAt(i);
                return c;
            }
        }
        return null;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static unsafe int Create(nint self, nint window, nint options, nint* result)
    {
        var hr = _create(self, window, options, result);
        if (hr < 0 || result == null || *result == 0) return hr;
        try
        {
            // The operation result can be taken only once, so WinUI gets ours: it waits for the real one and returns the same.
            var real = MarshalInterface<IAsyncOperation<CoreWebView2CompositionController>>.FromAbi(*result);
            var ours = MarshalInterface<IAsyncOperation<CoreWebView2CompositionController>>.FromManaged(KeepAsync(real).AsAsyncOperation());
            Marshal.Release(*result);
            *result = ours;
        }
        catch (Exception ex) { Journal.Log(ex); }
        return hr;
    }

    private static async Task<CoreWebView2CompositionController> KeepAsync(IAsyncOperation<CoreWebView2CompositionController> real)
    {
        var controller = await real;
        lock (Fresh) Fresh.Add(controller);
        return controller;
    }
}
