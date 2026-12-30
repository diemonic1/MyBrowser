using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace MyBrowser.Next;

/// <summary>Page zoom, for the <see cref="ZoomPopup"/> label. The page controller holds it (<see cref="ControllerCatch"/>).</summary>
public partial class PageView
{
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);

    private CoreWebView2Controller? _controller;
    private ZoomPopup? _zoomPopup;

    /// <summary>What the engine draws the page through, for <see cref="PageGlass"/>; null: not caught.</summary>
    internal CoreWebView2CompositionController? Compositing => _controller as CoreWebView2CompositionController;
    private bool _zoomSet;

    /// <summary>Page zoom in percent.</summary>
    internal int Zoom { get; private set; } = 100;

    /// <summary>Something on the page is full screen (video).</summary>
    internal bool FullScreenElement { get; private set; }

    /// <summary>
    /// Tell the engine which window the page is in now: it positions drop-down lists, date pickers and tooltips from it.
    /// WebView2 from WinUI does not do this on a move, and the list opened over the old window (docs/ARCHITECTURE.md, item 42).
    /// </summary>
    internal void SetParentWindow(nint window)
    {
        if (_controller is not { } controller) return; // still attaching: it is created in the right window or moved afterwards (EngineHost.AttachAsync)
        try
        {
            if (controller.ParentWindow?.WindowHandle != (ulong)window)
                controller.ParentWindow = CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)window);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>A key without Ctrl, Alt and Shift pressed in the page (only those that type nothing: F1…F12, Esc). true: the page will not get it.</summary>
    internal Func<VirtualKey, bool>? PlainKey { get; set; }

    private void AttachZoom(CoreWebView2 cw)
    {
        try { _controller = ControllerCatch.Take(cw); }
        catch (Exception ex) { Journal.Log(ex); }
        if (_controller is not { } controller)
        {
            Journal.Log(new Exception("Page controller not caught, there will be no zoom labels"));
            return;
        }
        controller.ZoomFactorChanged += (_, _) => ReadZoom();
        controller.AcceleratorKeyPressed += (_, e) =>
        {
            if (e.KeyEventKind == CoreWebView2KeyEventKind.KeyDown && PlainKey is { } plain
                && GetKeyState(0x10) >= 0 && GetKeyState(0x11) >= 0 && GetKeyState(0x12) >= 0 && plain((VirtualKey)e.VirtualKey))
            {
                e.Handled = true;
                return;
            }
            // The engine treats a slider-set zoom as the page's normal one, and its Ctrl+0 would return there instead of 100%.
            if (!_zoomSet || e.KeyEventKind != CoreWebView2KeyEventKind.KeyDown || GetKeyState(0x11) >= 0) return;
            if ((VirtualKey)e.VirtualKey is not (VirtualKey.Number0 or VirtualKey.NumberPad0)) return;
            e.Handled = true;
            SetZoom(100);
        };
        // The engine resets wheel zoom on moving to another page, but not ours; keep them the same.
        cw.ContentLoading += (_, _) => { if (_zoomSet) SetZoom(100); else ReadZoom(); };
        cw.NavigationCompleted += (_, _) => ReadZoom();
        cw.ContainsFullScreenElementChanged += (_, _) => { FullScreenElement = cw.ContainsFullScreenElement; SyncZoomPopup(); };
        // Opened, hidden, moved to another window. Later, because pages in a window change in several steps.
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => DispatcherQueue.TryEnqueue(SyncZoomPopup));
        Loaded += (_, _) => DispatcherQueue.TryEnqueue(SyncZoomPopup);
        Unloaded += (_, _) => DispatcherQueue.TryEnqueue(SyncZoomPopup);
    }

    internal void SetZoom(int percent)
    {
        if (_controller is not { } controller) return;
        try
        {
            controller.ZoomFactor = percent / 100.0;
            _zoomSet = percent != 100;
        }
        catch (Exception ex) { Journal.Log(ex); return; } // the page was closed
        Zoom = percent;
        SyncZoomPopup();
    }

    private void ReadZoom()
    {
        try { Zoom = (int)Math.Round(_controller!.ZoomFactor * 100); }
        catch { return; } // the page was closed
        SyncZoomPopup();
    }

    private void SyncZoomPopup()
    {
        var now = ZoomPopup.Of(this);
        if (_zoomPopup != now) _zoomPopup?.Sync(); // the page left the previous window
        _zoomPopup = now;
        now?.Sync();
    }
}
