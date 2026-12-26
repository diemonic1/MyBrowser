using System.Runtime.InteropServices;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using WinRT;

namespace MyBrowser.Next;

/// <summary>
/// Контроллер страницы: масштаб (<c>ZoomFactor</c>) есть только у него, а <c>WebView2</c> из WinUI его создаёт и никому не отдаёт.
/// WinUI просит контроллер у окружения движка, которое даём мы, — у этого одного объекта и подменяется функция создания:
/// она зовёт настоящую и запоминает, что та вернула. Не вышло — всё работает как обычно, только без контроллера (docs/ARCHITECTURE.md, п. 59).
/// </summary>
internal static class ControllerCatch
{
    // ICoreWebView2Environment_Manual: IInspectable (0–5), CreateCoreWebView2ControllerAsync (6), CreateCoreWebView2CompositionControllerAsync (7) — обе с параметрами.
    private static readonly Guid Iid = new("f51cfabe-73ad-5635-a935-6386aef9238e");
    private const int Slot = 7, Slots = 8;

    private static readonly List<CoreWebView2CompositionController> Fresh = [];
    private static readonly HashSet<nint> Patched = [];
    private static unsafe delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int> _create;

    /// <summary>Вызывать один раз для нового окружения, до первой страницы.</summary>
    public static unsafe void Watch(CoreWebView2Environment env)
    {
        try
        {
            using var face = ((IWinRTObject)env).NativeObject.As<WinRT.Interop.IUnknownVftbl>(Iid);
            var self = (nint**)face.ThisPtr;
            var old = *self;
            if (Patched.Contains((nint)old)) return;
            var table = (nint*)NativeMemory.Alloc(Slots, (nuint)sizeof(nint)); // живёт до конца программы
            for (var i = 0; i < Slots; i++) table[i] = old[i];
            _create = (delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)old[Slot];
            table[Slot] = (nint)(delegate* unmanaged[Stdcall]<nint, nint, nint, nint*, int>)&Create;
            Patched.Add((nint)table);
            *self = table;
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Контроллер только что подключённой страницы; null — не поймали.</summary>
    public static CoreWebView2Controller? Take(CoreWebView2 page)
    {
        // CoreWebView2 у контроллера — каждый раз новый объект, сравнивать можно только номер; у каждого движка номера свои.
        var (id, engine) = (page.FrameId, page.BrowserProcessId);
        lock (Fresh)
        {
            for (var i = 0; i < Fresh.Count; i++)
            {
                var c = Fresh[i];
                try { if (c.CoreWebView2.FrameId != id || c.CoreWebView2.BrowserProcessId != engine) continue; }
                catch { Fresh.RemoveAt(i--); continue; } // страницу закрыли раньше, чем она подключилась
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
            // Ответ операции можно забрать только один раз, поэтому WinUI получает нашу: она ждёт настоящую и отдаёт то же самое.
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
