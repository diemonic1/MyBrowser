using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace MyBrowser.Next;

/// <summary>Какой у страницы масштаб — для плашки <see cref="ZoomPopup"/>.</summary>
public partial class PageView
{
    // Точка экрана в странице изменилась — сменился масштаб. Само число спрашиваем у движка: сюда входит и масштаб монитора.
    private const string ZoomScript = """
        (function () {
          var wv = window.chrome && window.chrome.webview;
          if (window.top !== window || !wv) return;
          var ratio = window.devicePixelRatio;
          window.addEventListener('resize', function () {
            if (window.devicePixelRatio === ratio) return;
            ratio = window.devicePixelRatio;
            wv.postMessage('mb:zoom');
          });
        })();
        """;

    private ZoomPopup? _zoomPopup;
    private Task? _zoomRead;

    /// <summary>Масштаб страницы в процентах.</summary>
    internal int Zoom { get; private set; } = 100;

    /// <summary>На странице что-то развёрнуто во весь экран (видео).</summary>
    internal bool FullScreenElement { get; private set; }

    private void AttachZoom(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(ZoomScript);
        cw.WebMessageReceived += async (_, e) =>
        {
            string? m = null;
            try { m = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
            if (m == "mb:zoom") await RefreshZoomAsync();
        };
        // У другого сайта свой масштаб.
        cw.ContentLoading += (_, _) => _ = RefreshZoomAsync();
        cw.NavigationCompleted += (_, _) => _ = RefreshZoomAsync();
        cw.ContainsFullScreenElementChanged += (_, _) => { FullScreenElement = cw.ContainsFullScreenElement; SyncZoomPopup(); };
        // Где скрипты не работают (страница ошибки, PDF), смену видно только по самому колесу.
        PointerWheelChanged += async (_, e) =>
        {
            if (!e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control)) return;
            await Task.Delay(60);
            await RefreshZoomAsync();
        };
        // Открыли, спрятали, перенесли в другое окно. Позже — потому что страницы в окне меняются в несколько действий.
        RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => DispatcherQueue.TryEnqueue(ZoomPlaceChanged));
        Loaded += (_, _) => DispatcherQueue.TryEnqueue(ZoomPlaceChanged);
        Unloaded += (_, _) => DispatcherQueue.TryEnqueue(ZoomPlaceChanged);
    }

    private void ZoomPlaceChanged()
    {
        SyncZoomPopup();
        if (Visibility == Visibility.Visible && IsLoaded) _ = RefreshZoomAsync(); // тот же сайт могли увеличить в другой вкладке
    }

    private void SyncZoomPopup()
    {
        var now = ZoomPopup.Of(this);
        if (_zoomPopup != now) _zoomPopup?.Sync(); // из прежнего окна страница ушла
        _zoomPopup = now;
        now?.Sync();
    }

    /// <summary>Спрашивает масштаб у движка. Одновременные вызовы ждут один ответ.</summary>
    internal async Task RefreshZoomAsync()
    {
        if (_zoomRead is { IsCompleted: false } running) { await running; }
        await (_zoomRead is { IsCompleted: false } next ? next : _zoomRead = ReadZoomAsync());
    }

    private async Task ReadZoomAsync()
    {
        try
        {
            if (CoreWebView2 is not { } cw) return;
            using var answer = JsonDocument.Parse(await cw.CallDevToolsProtocolMethodAsync("Page.getLayoutMetrics", "{}"));
            if (!answer.RootElement.GetProperty("cssVisualViewport").TryGetProperty("zoom", out var zoom) || zoom.GetDouble() <= 0) return;
            var percent = (int)Math.Round(zoom.GetDouble() * 100);
            if (percent == Zoom) return;
            Zoom = percent;
            SyncZoomPopup();
        }
        catch { /* страницу закрыли или она не отвечает — остаётся прежнее */ }
    }
}
