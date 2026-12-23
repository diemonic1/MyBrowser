using Microsoft.UI.Windowing;

namespace MyBrowser.Next;

/// <summary>
/// Полный экран (видео) — ровно на весь монитор, где стояло окно. Сам <c>FullScreenPresenter</c> этого не гарантирует: на втором мониторе
/// окно теряло рамку, но оставалось размера «по умолчанию» (1440×753 с отступом 130). Поэтому монитор запоминается до перехода, а первые
/// секунды после него место окна сверяется и, если оно другое, ставится точно. Дальше окно не держим: его могут перенести (Win+Shift+стрелка).
/// </summary>
internal sealed class FullScreenGuard
{
    private readonly AppWindow _window;
    private readonly nint _hwnd;
    private Native.RECT? _bounds;
    private DateTime _until;

    public FullScreenGuard(AppWindow window, nint hwnd)
    {
        _window = window;
        _hwnd = hwnd;
        window.Changed += (_, e) =>
        {
            // Не прямо здесь, а следом: переход ещё идёт, и окно могут двигать дальше.
            if (_bounds != null && (e.DidPositionChange || e.DidSizeChange || e.DidPresenterChange)) UiThread.Post(Check);
        };
    }

    public void Enter()
    {
        _bounds = Native.MonitorOf(_hwnd)?.Bounds; // до перехода: во время него окно может оказаться на другом мониторе
        _until = DateTime.UtcNow.AddSeconds(2);
        _window.SetPresenter(AppWindowPresenterKind.FullScreen);
        Check();
        UiThread.Post(Check);
    }

    public void Leave(OverlappedPresenter presenter)
    {
        _bounds = null;
        _window.SetPresenter(presenter);
    }

    private void Check()
    {
        try
        {
            if (_bounds is not { } r || DateTime.UtcNow > _until || !_window.IsVisible || _window.Position.X <= -30000 /* свёрнуто */) return;
            if (!Native.GetWindowRect(_hwnd, out var now)) return;
            if (now.Left == r.Left && now.Top == r.Top && now.Width == r.Width && now.Height == r.Height) return;
            DebugLog.Write($"FULLSCREEN fix {now.Left},{now.Top} {now.Width}x{now.Height} -> {r.Left},{r.Top} {r.Width}x{r.Height}");
            DpiGuard.Recheck(_hwnd, r);
        }
        catch (Exception ex) { Journal.Log(ex); } // окно закрывается
    }
}
