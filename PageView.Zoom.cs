using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace MyBrowser.Next;

/// <summary>Масштаб страницы — для плашки <see cref="ZoomPopup"/>. Держит его контроллер страницы (<see cref="ControllerCatch"/>).</summary>
public partial class PageView
{
    [DllImport("user32.dll")] private static extern short GetKeyState(int key);

    private CoreWebView2Controller? _controller;
    private ZoomPopup? _zoomPopup;
    private bool _zoomSet;

    /// <summary>Масштаб страницы в процентах.</summary>
    internal int Zoom { get; private set; } = 100;

    /// <summary>На странице что-то развёрнуто во весь экран (видео).</summary>
    internal bool FullScreenElement { get; private set; }

    /// <summary>
    /// Сказать движку, в каком окне теперь страница: от него он отсчитывает место выпадающих списков, выбора даты и подсказок.
    /// WebView2 из WinUI при переносе этого не делает, и список открывался над прежним окном (docs/ARCHITECTURE.md, п. 42).
    /// </summary>
    internal void SetParentWindow(nint window)
    {
        if (_controller is not { } controller) return; // ещё подключается — создастся сразу в нужном или перенесут после (EngineHost.AttachAsync)
        try
        {
            if (controller.ParentWindow?.WindowHandle != (ulong)window)
                controller.ParentWindow = CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)window);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void AttachZoom(CoreWebView2 cw)
    {
        try { _controller = ControllerCatch.Take(cw); }
        catch (Exception ex) { Journal.Log(ex); }
        if (_controller is not { } controller)
        {
            Journal.Log(new Exception("Контроллер страницы не пойман — плашки масштаба не будет"));
            return;
        }
        controller.ZoomFactorChanged += (_, _) => ReadZoom();
        controller.AcceleratorKeyPressed += (_, e) =>
        {
            // Поставленное слайдером движок считает обычным масштабом страницы, и его Ctrl+0 возвращал бы туда, а не к 100 %.
            if (!_zoomSet || e.KeyEventKind != CoreWebView2KeyEventKind.KeyDown || GetKeyState(0x11) >= 0) return;
            if ((VirtualKey)e.VirtualKey is not (VirtualKey.Number0 or VirtualKey.NumberPad0)) return;
            e.Handled = true;
            SetZoom(100);
        };
        // Накрученное колесом движок сбрасывает при переходе на другую страницу, поставленное нами — нет; пусть будет одинаково.
        cw.ContentLoading += (_, _) => { if (_zoomSet) SetZoom(100); else ReadZoom(); };
        cw.NavigationCompleted += (_, _) => ReadZoom();
        cw.ContainsFullScreenElementChanged += (_, _) => { FullScreenElement = cw.ContainsFullScreenElement; SyncZoomPopup(); };
        // Открыли, спрятали, перенесли в другое окно. Позже — потому что страницы в окне меняются в несколько действий.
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
        catch (Exception ex) { Journal.Log(ex); return; } // страницу закрыли
        Zoom = percent;
        SyncZoomPopup();
    }

    private void ReadZoom()
    {
        try { Zoom = (int)Math.Round(_controller!.ZoomFactor * 100); }
        catch { return; } // страницу закрыли
        SyncZoomPopup();
    }

    private void SyncZoomPopup()
    {
        var now = ZoomPopup.Of(this);
        if (_zoomPopup != now) _zoomPopup?.Sync(); // из прежнего окна страница ушла
        _zoomPopup = now;
        now?.Sync();
    }
}
