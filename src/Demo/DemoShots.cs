using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using WinRT;

namespace MyBrowser.Next;

public sealed partial class MainWindow
{
    /// <summary>For the screenshots: the start page without the cursor in the address bar.</summary>
    internal void DemoHome() => Activate(null);

    /// <summary>The frame has taken its color from the start page; that waits until the page stops changing, up to 12 s.</summary>
    internal bool DemoFrameReady => _frameLocked && _framePicture != null && !_frameLight;

    /// <summary>The capsule with the name of this device, as when sync has found tabs of another one; null: without it. The demo itself has no sync.</summary>
    internal void DemoDevice(string? name)
    {
        _deviceName.Text = name ?? "";
        _deviceButton.Visibility = name == null ? Visibility.Collapsed : Visibility.Visible;
        QueueCaption();
    }

    internal void DemoBell() => ToggleNotifyPanel();

    /// <summary>Leaves the first tab and opens one of every other owner after it: other profiles and incognito.</summary>
    internal void DemoSpecialTabs()
    {
        foreach (var tab in _strip.Tabs.Skip(1).ToList()) RemoveTab(tab);
        foreach (var (id, page) in DemoMode.SpecialTabs)
        {
            if (id == null) OpenInIncognitoTab(page.Url, _strip.Tabs[^1]);
            else OpenInOtherProfile(page.Url, Session.Config.Profiles.First(p => p.Id == id), _strip.Tabs[^1]);
        }
    }

    internal void DemoProfileMenu() => ShowProfileMenu();

    internal void DemoLastTab() => Activate(_strip.Tabs[^1]);

    internal bool DemoTabsReady(int count) =>
        _strip.Tabs.Count == count && _strip.Tabs.All(t => t.View?.CoreWebView2?.DocumentTitle is { Length: > 0 });
}

/// <summary>
/// Goes through the screens and saves them as SK1.png…SK6.png. Only the program's own windows are captured, each by itself (Windows.Graphics.Capture),
/// and then laid over each other as on screen, so nothing else that is open on the computer gets into a picture.
/// </summary>
internal static class DemoShots
{
    public static async Task RunAsync(MainWindow main, EdgeController edge)
    {
        try
        {
            await ShootAsync(main, edge);
            File.WriteAllText(Path.Combine(DemoMode.Out, "done"), "");
        }
        catch (Exception ex) { DemoMode.Fail(ex); }
    }

    private static async Task ShootAsync(MainWindow main, EdgeController edge)
    {
        await MainWindow.FirstPageShown;
        await MainWindow.RestLoaded;
        var monitor = Native.Monitors().First(m => m.IsPrimary);
        using var desktop = await DesktopAsync(main.WindowHandle, monitor);
        foreach (var tab in DemoMode.Tabs) main.OpenUrl(tab.Url);
        await UntilAsync(() => main.DemoTabsReady(DemoMode.Tabs.Length), "the tabs did not open");
        var telegram = Apps.All.First(s => s.StartUrl == DemoMode.TelegramUrl);
        await UntilAsync(() => Apps.All.Where(s => s.Preload).All(s => s.Badge > 0), "no unread counters on the sidebar");

        main.DemoHome();
        await UntilAsync(() => main.DemoFrameReady, "the window frame was not tinted by the start page");
        await Task.Delay(1000); // the tint fades in
        await SaveAsync("SK1", null, main.WindowHandle);

        main.DemoDevice("My PC");
        main.DemoBell();
        await Task.Delay(1500);
        await SaveAsync("SK5", null, main.WindowHandle);
        main.DemoBell();
        main.DemoDevice(null);

        main.DemoLastTab();
        await Task.Delay(1500);
        edge.OpenFromSidebar(telegram);
        await UntilAsync(() => edge.OpenPopup != 0, "the app popup did not open from the sidebar");
        await Task.Delay(1500);
        await SaveAsync("SK2", null, [main.WindowHandle, .. OwnWindows(main.WindowHandle)]);
        edge.ClosePopup();

        main.DemoSpecialTabs();
        await UntilAsync(() => main.DemoTabsReady(1 + DemoMode.SpecialTabs.Length), "the tabs of other profiles and incognito did not open");
        main.DemoProfileMenu();
        await Task.Delay(1500);
        await SaveAsync("SK6", null, [main.WindowHandle, .. OwnWindows(main.WindowHandle)]);

        // The browser is hidden in the tray: the edge panel works over any other program.
        MainWindow.HideAll();
        edge.ApplySettings(preview: true); // the panel slides out for 2.5 s without the cursor at the edge
        await Task.Delay(1200);
        await SaveAsync("SK3", (desktop, monitor.Bounds), OwnWindows(main.WindowHandle));
        edge.OpenAnywhere(telegram, browserOnScreen: false);
        await UntilAsync(() => edge.OpenPopup != 0, "the app popup did not open from the edge panel");
        await telegram.View!.CoreWebView2.ExecuteScriptAsync("document.body.classList.add('open')");
        await Task.Delay(1500);
        await SaveAsync("SK4", (desktop, monitor.Bounds), OwnWindows(main.WindowHandle));
    }

    private static async Task UntilAsync(Func<bool> ready, string problem)
    {
        for (var i = 0; i < 200; i++, await Task.Delay(100)) if (ready()) return;
        throw new TimeoutException(problem);
    }

    /// <summary>The invented desktop (Demo/pages/desktop.html) as a picture of the monitor's size. The page is drawn only inside a window that is on screen.</summary>
    private static async Task<CanvasBitmap> DesktopAsync(nint parent, Native.Monitor m)
    {
        var page = await TabContext.Open.Engine.CreatePageAsync(parent);
        try
        {
            page.ShouldDetectMonitorScaleChanges = false;
            page.RasterizationScale = m.Scale;
            page.Bounds = new Rect(0, 0, m.Bounds.Width, m.Bounds.Height);
            page.IsVisible = true;
            var loaded = new TaskCompletionSource();
            page.CoreWebView2.NavigationCompleted += (_, _) => loaded.TrySetResult();
            page.CoreWebView2.Navigate(DemoPages.DesktopUrl);
            await loaded.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Task.Delay(300);
            using var stream = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            await page.CoreWebView2.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, stream).AsTask().WaitAsync(TimeSpan.FromSeconds(15));
            stream.Seek(0);
            return await CanvasBitmap.LoadAsync(CanvasDevice.GetSharedDevice(), stream, 96);
        }
        finally { page.Close(); }
    }

    /// <summary>Lays the windows (bottom first) over the background, or over each other in the frame of the first one.</summary>
    private static async Task SaveAsync(string name, (CanvasBitmap Picture, Native.RECT Frame)? background, params IReadOnlyList<nint> windows)
    {
        var shots = new List<(CanvasRenderTarget Picture, Native.RECT Frame)>();
        try
        {
            foreach (var w in windows) shots.Add((await WindowAsync(w), FrameOf(w)));
            var frame = background?.Frame ?? shots[0].Frame;
            using var target = new CanvasRenderTarget(CanvasDevice.GetSharedDevice(), frame.Width, frame.Height, 96);
            using (var ds = target.CreateDrawingSession())
            {
                ds.Clear(Microsoft.UI.Colors.Transparent);
                if (background is { } b) ds.DrawImage(b.Picture, new Rect(0, 0, frame.Width, frame.Height));
                foreach (var (picture, at) in shots) ds.DrawImage(picture, at.Left - frame.Left, at.Top - frame.Top);
            }
            await target.SaveAsync(Path.Combine(DemoMode.Out, name + ".png"), CanvasBitmapFileFormat.Png);
        }
        finally { foreach (var s in shots) s.Picture.Dispose(); }
    }

    private static async Task<CanvasRenderTarget> WindowAsync(nint hwnd)
    {
        var device = CanvasDevice.GetSharedDevice();
        var iid = new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760"); // IGraphicsCaptureItem
        var item = MarshalInterface<GraphicsCaptureItem>.FromAbi(GraphicsCaptureItem.As<ICaptureInterop>().CreateForWindow(hwnd, ref iid));
        using var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(device, DirectXPixelFormat.B8G8R8A8UIntNormalized, 1, item.Size);
        using var session = pool.CreateCaptureSession(item);
        session.IsCursorCaptureEnabled = false;
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pool.FrameArrived += (_, _) => arrived.TrySetResult();
        session.StartCapture();
        await arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        using var frame = pool.TryGetNextFrame();
        using var surface = CanvasBitmap.CreateFromDirect3D11Surface(device, frame.Surface, 96);
        var copy = new CanvasRenderTarget(device, surface.SizeInPixels.Width, surface.SizeInPixels.Height, 96);
        using (var ds = copy.CreateDrawingSession())
        {
            ds.Clear(Microsoft.UI.Colors.Transparent);
            ds.DrawImage(surface);
        }
        return copy;
    }

    [ComImport, Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ICaptureInterop { nint CreateForWindow(nint window, ref Guid iid); }

    /// <summary>Visible windows of this process except <paramref name="main"/>, bottom first: the edge panel and the app popup.</summary>
    private static List<nint> OwnWindows(nint main)
    {
        var found = new List<nint>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var pid);
            if (pid == Environment.ProcessId && h != main && IsWindowVisible(h) && !Native.IsCloaked(h) && FrameOf(h) is { Width: > 1, Height: > 1 }) found.Add(h);
            return true;
        }, 0);
        found.Reverse();
        return found;
    }

    private static Native.RECT FrameOf(nint hwnd)
    {
        Marshal.ThrowExceptionForHR(DwmGetWindowAttribute(hwnd, 9 /* DWMWA_EXTENDED_FRAME_BOUNDS */, out var r, Marshal.SizeOf<Native.RECT>()));
        return r;
    }

    private delegate bool EnumProc(nint hwnd, nint state);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc each, nint state);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Native.RECT value, int size);
}
