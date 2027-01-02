using System.IO;
using System.Runtime.InteropServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;

namespace MyBrowser.Next;

/// <summary>
/// Video taken out of a page into a separate window: always on top, no header, aspect ratio of the video. The button over the video, the placeholder
/// in its place and the controls are drawn by the page script (Assets/video-window.js), which also moves the video itself here; here are the window position and size, its
/// dragging and "back to tab". There is one window: taking out another video returns the previous one to its page.
/// </summary>
public sealed class VideoWindow : Window
{
    /// <summary>Mark of this launch: it tells the window opened by our script from site windows.</summary>
    private static readonly string Prefix = "mbvideo-" + Guid.NewGuid().ToString("N");
    private static readonly string Script = Load();
    private static readonly string Texts = L.Page("video_window.");
    private static VideoWindow? _open;
    /// <summary>The script is about to move a video into a "picture in picture" window, which the engine reports without a name or size.</summary>
    private static (double Width, double Height, long At)? _promise;
    /// <summary>Where and at what size the window was left last time (while the program runs).</summary>
    private static Native.RECT? _last;

    private const double MinWidth = 240, MinHeight = 120;
    private const int Left = 1, Right = 2, Top = 3, TopLeft = 4, TopRight = 5, Bottom = 6, BottomLeft = 7, BottomRight = 8; // WMSZ_*

    private delegate nint SubclassProc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool SetWindowSubclass(nint hwnd, SubclassProc proc, nuint id, nuint data);
    [DllImport("comctl32.dll")] private static extern bool RemoveWindowSubclass(nint hwnd, SubclassProc proc, nuint id);
    [DllImport("comctl32.dll")] private static extern nint DefSubclassProc(nint hwnd, uint msg, nint wParam, nint lParam);

    private readonly PageView _view;
    private readonly Grid _root = new() { Background = Look.Brush(Look.ContentBg) };
    private readonly WebView2 _opener;
    private readonly Action? _back;
    private readonly nint _hwnd;
    private readonly FullScreenGuard _fullScreenGuard;
    private readonly SubclassProc _proc;
    private readonly TaskCompletionSource<bool> _loaded = new();
    private CoreWebView2? _page;
    private DispatcherQueueTimer? _drag;
    private Native.RECT? _placing;
    private double _ratio;
    private bool _fullScreen, _closed, _ready;
    /// <summary>For the log, if the window of a moved video closes at once: what tried to load in it and who closed it.</summary>
    private readonly List<string> _loads = [];
    private readonly long _born = Environment.TickCount64;
    private string? _closeBy;
    /// <summary>The video itself is in the window, not its copy on a canvas.</summary>
    private readonly bool _moved;

    // ───────────────────────────── page ─────────────────────────────

    /// <summary>Attaches the button over video to a page (and all its frames). Call before the first navigation.</summary>
    public static void Attach(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(Script + $"('{Prefix["mbvideo-".Length..]}', {Texts});");
        cw.WebMessageReceived += (_, e) =>
        {
            string? m = null;
            try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
            if (m == null) return;
            if (m.StartsWith("mbvideo-open|", StringComparison.Ordinal))
            {
                var p = m.Split('|');
                if (p.Length == 4 && "mbvideo-" + p[1] == Prefix && double.TryParse(p[2], out var w) && double.TryParse(p[3], out var h) && w > 0 && h > 0)
                    _promise = (w, h, Environment.TickCount64);
            }
            else if (m.StartsWith("mbvideo-log|", StringComparison.Ordinal)) Journal.Log(new Exception(m["mbvideo-log|".Length..]));
        };
    }

    private static string Load()
    {
        using var stream = typeof(VideoWindow).Assembly.GetManifestResourceStream("video-window.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().TrimEnd();
    }

    /// <summary>This window is opened by our script: take it. false: an ordinary site window.</summary>
    /// <param name="near">Window on whose monitor to show the video.</param>
    /// <param name="back">Show the page with the video (window, tab); null: nowhere.</param>
    /// <param name="failed">The window did not open: report it.</param>
    public static bool TryOpen(CoreWebView2NewWindowRequestedEventArgs e, TabContext context, WebView2? opener, nint near, Action? back, Action<Exception> failed)
    {
        if (opener == null) return false;
        var moved = TakePromise(e);
        if (moved == null && e.Name?.StartsWith(Prefix, StringComparison.Ordinal) != true) return false;
        e.Handled = true;
        _ = OpenAsync(e, context, opener, near, back, failed, moved);
        return true;
    }

    private static (double Width, double Height)? TakePromise(CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (_promise is not { } p || e.Name is { Length: > 0 } || e.Uri is { Length: > 0 } url && url != "about:blank") return null;
        _promise = null;
        return Environment.TickCount64 - p.At > 2000 ? null : (p.Width, p.Height);
    }

    private static async Task OpenAsync(CoreWebView2NewWindowRequestedEventArgs e, TabContext context, WebView2 opener, nint near, Action? back, Action<Exception> failed,
        (double Width, double Height)? moved)
    {
        var deferral = e.GetDeferral();
        VideoWindow? window = null;
        try
        {
            _open?.Close();
            var (w, h) = moved ?? (e.WindowFeatures is { HasSize: true, Width: > 0, Height: > 0 } f ? (f.Width, f.Height) : (480, 270));
            window = new VideoWindow(context, opener, back, near, w, h, moved != null);
            if (await window.StartAsync() && window._page is { } page) e.NewWindow = page;
            else window.Close();
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            window?.Close();
            failed(ex);
        }
        finally { deferral.Complete(); }
        if (window == null || window._closed) return;
        // The site forbade its windows to talk to the page: the script did not get into the window, it would stay black.
        await Task.Delay(6000);
        if (!window._ready) window.Close();
    }

    // ───────────────────────────── window ─────────────────────────────

    private VideoWindow(TabContext context, WebView2 opener, Action? back, nint near, double width, double height, bool moved)
    {
        _open = this;
        _moved = moved;
        _view = new PageView(context) { AllowDrop = false, AlwaysDark = true };
        _opener = opener;
        _back = back;
        _ratio = width / height;
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        var presenter = OverlappedPresenter.Create();
        presenter.SetBorderAndTitleBar(true, false);
        presenter.IsAlwaysOnTop = true;
        presenter.IsMinimizable = presenter.IsMaximizable = false;
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;
        Title = Hidden ? MainWindow.IncognitoTitle : L.T("video_window.title");
        _fullScreenGuard = new FullScreenGuard(_hwnd);
        DpiGuard.Attach(_hwnd, () => _placing);
        Native.DarkFrame(_hwnd, 0x00333333);
        _proc = Proc;
        SetWindowSubclass(_hwnd, _proc, 0x4D56, 0);
        Content = _root;
        _root.Loaded += (_, _) => _loaded.TrySetResult(true);
        Closed += (_, _) => OnClosed();
        Place(near, width, height);
    }

    private async Task<bool> StartAsync()
    {
        AppWindow.Show(false); // does not take the keyboard from what is being worked with
        // Until the window content is loaded, WebView2 cannot be added to it (0x800F1000).
        if (!await _loaded.Task) return false;
        _root.Children.Add(_view);
        PageHost.MoveTo(_view, _hwnd);
        await _view.Context.Engine.AttachAsync(_view);
        if (_closed || _view.CoreWebView2 is not { } cw) return false;
        _page = cw;
        cw.Settings.IsStatusBarEnabled = false;
        cw.Settings.AreDefaultContextMenusEnabled = false;
        cw.Settings.AreBrowserAcceleratorKeysEnabled = false; // F5 would erase the window content
        cw.Settings.IsZoomControlEnabled = false;
        cw.WebMessageReceived += (_, e) =>
        {
            string? m = null;
            try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
            if (m != null && m.StartsWith("mbvid|", StringComparison.Ordinal)) OnMessage(m[6..]);
        };
        cw.WindowCloseRequested += (_, _) => { _closeBy ??= "the engine"; DispatcherQueue.TryEnqueue(CloseOnce); };
        // A "picture in picture" window lives only as long as its first document: loading even the same about:blank again closes it, and the video falls back
        // to the canvas, which stutters. The script draws everything itself, so this window never has anything to load (docs/ARCHITECTURE.md, item 57).
        if (_moved)
            cw.NavigationStarting += (_, e) =>
            {
                e.Cancel = true;
                _loads.Add($"{e.NavigationKind}{(e.IsUserInitiated ? " by user" : "")} at {Environment.TickCount64 - _born} ms");
            };
        cw.ContainsFullScreenElementChanged += (_, _) => DispatcherQueue.TryEnqueue(() => SetFullScreen(cw.ContainsFullScreenElement));
        cw.NewWindowRequested += (_, e) => e.Handled = true;
        if (Opener is { } page)
        {
            page.DocumentTitleChanged += OnOpenerChanged;
            page.SourceChanged += OnOpenerChanged;
            if (_moved) KeepShown(page, true);
        }
        return true;
    }

    /// <summary>
    /// The moved video still belongs to the player of its page: with the tab hidden or the browser minimized the engine stops showing its frames.
    /// So while the window is open the engine considers that page visible.
    /// </summary>
    private static async void KeepShown(CoreWebView2 page, bool on)
    {
        try { await page.CallDevToolsProtocolMethodAsync("Emulation.setFocusEmulationEnabled", on ? "{\"enabled\":true}" : "{\"enabled\":false}"); }
        catch (Exception ex) { if (on) Journal.Log(ex); } // off: the page may be closed already
    }

    private CoreWebView2? Opener
    {
        get { try { return _opener.CoreWebView2; } catch { return null; } } // the page was closed
    }

    private void OnClosed()
    {
        _closed = true;
        if (_open == this) _open = null;
        if (_moved && _closeBy != "the script" && Environment.TickCount64 - _born < 3000)
            Journal.Log(new Exception($"The window of a moved video was closed {Environment.TickCount64 - _born} ms after opening by {_closeBy ?? "the program"}; loads cancelled: {(_loads.Count == 0 ? "none" : string.Join(", ", _loads))}"));
        _loaded.TrySetResult(false);
        _drag?.Stop();
        try
        {
            if (Opener is { } page)
            {
                page.DocumentTitleChanged -= OnOpenerChanged;
                page.SourceChanged -= OnOpenerChanged;
                if (_moved) KeepShown(page, false);
            }
        }
        catch { /* the page is already closed */ }
        try { _view.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }

    private void CloseOnce()
    {
        if (!_closed) Close();
    }

    internal static bool IsOf(WebView2 opener) => _open?._opener == opener;

    /// <summary>The page with the video is closing or navigating away: nothing left to show.</summary>
    public static void CloseOf(WebView2 opener)
    {
        if (_open?._opener == opener) _open.CloseOnce();
    }

    /// <summary>The profile is closing or the program is exiting.</summary>
    /// <param name="of">Only video from this owner's page; null: any.</param>
    public static void CloseAll(TabContext? of = null)
    {
        try { if (of == null || _open?._view.Context == of) _open?.CloseOnce(); } catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── script messages ─────────────────────────────

    private void OnMessage(string m)
    {
        if (_closed) return;
        var p = m.Split('|');
        switch (p[0])
        {
            case "ready": _ready = true; ShowState(); break;
            case "ratio" when p.Length == 3 && double.TryParse(p[1], out var w) && double.TryParse(p[2], out var h) && w > 0 && h > 0: SetRatio(w / h); break;
            case "move": Drag(0); break;
            case "size" when p.Length == 2: Drag(EdgeOf(p[1])); break;
            case "full" when p.Length == 2: DispatcherQueue.TryEnqueue(() => StretchMoved(p[1] == "1")); break;
            case "close": _closeBy = "the script"; DispatcherQueue.TryEnqueue(CloseOnce); break;
            case "back":
                _closeBy = "the script";
                DispatcherQueue.TryEnqueue(() =>
                {
                    CloseOnce();
                    try { _back?.Invoke(); } catch (Exception ex) { Journal.Log(ex); }
                });
                break;
        }
    }

    /// <summary>Video from an incognito page: the page title does not go into the window title.</summary>
    private bool Hidden => _view.Context.Kind == PageOwnerKind.Incognito;

    private void OnOpenerChanged(CoreWebView2 sender, object e) => ShowState();

    /// <summary>Page title into the video window.</summary>
    private void ShowState()
    {
        if (_closed || !_ready) return;
        try
        {
            if (_page is not { } page || Opener is not { } from) return;
            var title = from.DocumentTitle ?? "";
            if (title.Length > 0 && !Hidden) Title = title + " - MyBrowser";
            page.PostWebMessageAsString("title|" + title);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── position and size ─────────────────────────────

    /// <summary>Invisible window margins (used for resizing): the video size is the content size without them.</summary>
    private (int X, int Y) Margins() => (Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width), Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height));

    /// <summary>Bottom right corner of the monitor or the former place. The window area stays, the shape follows the video.</summary>
    private void Place(nint near, double width, double height)
    {
        if (Native.MonitorOf(near) is not { } m) return;
        double w = width * m.Scale;
        int? x = null, y = null;
        if (_last is { } last && Native.Monitors().FirstOrDefault(o => o.Work.Contains(new Native.POINT { X = (last.Left + last.Right) / 2, Y = (last.Top + last.Bottom) / 2 })) is { } there)
        {
            m = there;
            w = Math.Sqrt((double)last.Width * last.Height * _ratio);
            (x, y) = (last.Left, last.Top);
        }
        // First to the right monitor: window margins depend on the scale.
        _placing = new Native.RECT { Left = m.Work.Left, Top = m.Work.Top, Right = m.Work.Left + 480, Bottom = m.Work.Top + 270 };
        Put(_placing.Value);
        var (fx, fy) = Margins();
        var (cw, ch) = Limit(w, m);
        int pw = cw + fx, ph = ch + fy, gap = (int)(16 * m.Scale);
        var left = Math.Clamp(x ?? m.Work.Right - pw - gap, m.Work.Left - fx / 2, Math.Max(m.Work.Left - fx / 2, m.Work.Right - pw + fx / 2));
        var top = Math.Clamp(y ?? m.Work.Bottom - ph - gap, m.Work.Top, Math.Max(m.Work.Top, m.Work.Bottom - ph + fy));
        Put(new Native.RECT { Left = left, Top = top, Right = left + pw, Bottom = top + ph });
        Remember();
        _placing = null;
    }

    /// <summary>Content size by width: not below the minimum and not above the work area, aspect ratio kept.</summary>
    private (int W, int H) Limit(double width, Native.Monitor m)
    {
        var most = Math.Min(m.Work.Width, m.Work.Height * _ratio);
        var least = Math.Min(most, Math.Max(MinWidth * m.Scale, MinHeight * m.Scale * _ratio));
        var w = Math.Clamp(width, least, most);
        return ((int)Math.Round(w), (int)Math.Round(w / _ratio));
    }

    private void Put(Native.RECT r) => AppWindow.MoveAndResize(new RectInt32(r.Left, r.Top, r.Width, r.Height));

    private void Remember()
    {
        if (!_fullScreen && Native.GetWindowRect(_hwnd, out var r)) _last = r;
    }

    /// <summary>The video has another shape (next clip, ad): same area, the corner nearest the screen edge stays in place.</summary>
    private void SetRatio(double ratio)
    {
        if (Math.Abs(ratio / _ratio - 1) < 0.01) return;
        _ratio = ratio;
        if (!_fullScreen) Reshape();
    }

    private void Reshape()
    {
        if (Native.MonitorOf(_hwnd) is not { } m || !Native.GetWindowRect(_hwnd, out var r)) return;
        var (fx, fy) = Margins();
        double w = r.Width - fx, h = r.Height - fy;
        if (w <= 0 || h <= 0 || Math.Abs(w / _ratio - h) < 1.5) return;
        var (nw, nh) = Limit(Math.Sqrt(w * h * _ratio), m);
        var right = r.Left + r.Right > m.Work.Left + m.Work.Right;
        var bottom = r.Top + r.Bottom > m.Work.Top + m.Work.Bottom;
        Put(Anchor(r, nw + fx, nh + fy, right, bottom));
        Remember();
    }

    private static Native.RECT Anchor(Native.RECT r, int w, int h, bool right, bool bottom)
    {
        if (right) r.Left = r.Right - w; else r.Right = r.Left + w;
        if (bottom) r.Top = r.Bottom - h; else r.Bottom = r.Top + h;
        return r;
    }

    /// <summary>A size set with the mouse is in the video's proportions. The opposite edge stays in place.</summary>
    private Native.RECT Fit(Native.RECT r, int edge)
    {
        if (Native.MonitorOf(_hwnd) is not { } m) return r;
        var (fx, fy) = Margins();
        double byWidth = r.Width - fx, byHeight = (r.Height - fy) * _ratio;
        var (w, h) = Limit(edge is Left or Right ? byWidth : edge is Top or Bottom ? byHeight : Math.Max(byWidth, byHeight), m);
        return Anchor(r, w + fx, h + fy, edge is Left or TopLeft or BottomLeft, edge is Top or TopLeft or TopRight);
    }

    private static int EdgeOf(string name) => name switch
    {
        "left" => Left, "right" => Right, "top" => Top, "bottom" => Bottom,
        "topleft" => TopLeft, "topright" => TopRight, "bottomleft" => BottomLeft, _ => BottomRight,
    };

    /// <summary>
    /// The window moves (<paramref name="edge"/> = 0) or stretches after the mouse while the button is held. Not by Windows means (SC_MOVE): they take the mouse,
    /// and the page does not learn the button was released.
    /// </summary>
    private void Drag(int edge)
    {
        if (_fullScreen || !Native.MouseButtonDown() || !Native.GetWindowRect(_hwnd, out var start)) return;
        var from = Native.Cursor();
        _drag?.Stop();
        var timer = _drag = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(8);
        timer.Tick += (_, _) =>
        {
            if (_closed || _fullScreen || !Native.MouseButtonDown())
            {
                timer.Stop();
                _placing = null;
                if (!_closed) Remember();
                return;
            }
            var now = Native.Cursor();
            int dx = now.X - from.X, dy = now.Y - from.Y;
            var r = start;
            if (edge == 0) (r.Left, r.Right, r.Top, r.Bottom) = (r.Left + dx, r.Right + dx, r.Top + dy, r.Bottom + dy);
            else
            {
                if (edge is Left or TopLeft or BottomLeft) r.Left += dx;
                if (edge is Right or TopRight or BottomRight) r.Right += dx;
                if (edge is Top or TopLeft or TopRight) r.Top += dy;
                if (edge is Bottom or BottomLeft or BottomRight) r.Bottom += dy;
                r = Fit(r, edge);
            }
            if (_placing is { } was && was.Left == r.Left && was.Top == r.Top && was.Right == r.Right && was.Bottom == r.Bottom) return;
            _placing = r; // moved to a monitor with another scale: the size stays as set here
            Put(r);
        };
        timer.Start();
    }

    /// <summary>The engine does not let "picture in picture" go full screen: only the window stretches, and the script learns of it.</summary>
    private void StretchMoved(bool on)
    {
        if (_closed || !_moved) return;
        SetFullScreen(on);
        try { _page?.PostWebMessageAsString(_fullScreen ? "full|1" : "full|0"); } catch (Exception ex) { Journal.Log(ex); }
    }

    private void SetFullScreen(bool on)
    {
        if (_closed || on == _fullScreen) return;
        if (on)
        {
            Remember();
            _fullScreen = true;
            _fullScreenGuard.Enter();
            return;
        }
        _fullScreenGuard.Leave();
        _fullScreen = false;
        Reshape(); // while the video was full screen a clip of another shape may have started
    }

    /// <summary>The Windows border itself is dragged (slightly wider than the window): same proportions.</summary>
    private nint Proc(nint hwnd, uint msg, nint wParam, nint lParam, nuint id, nuint data)
    {
        const uint WM_NCDESTROY = 0x0082, WM_SIZING = 0x0214, WM_EXITSIZEMOVE = 0x0232;
        try
        {
            if (msg == WM_NCDESTROY) RemoveWindowSubclass(hwnd, _proc, 0x4D56);
            else if (msg == WM_SIZING && !_fullScreen)
            {
                Marshal.StructureToPtr(Fit(Marshal.PtrToStructure<Native.RECT>(lParam), (int)wParam), lParam, false);
                return 1;
            }
            else if (msg == WM_EXITSIZEMOVE) Remember();
        }
        catch (Exception ex) { Journal.Log(ex); }
        return DefSubclassProc(hwnd, msg, wParam, lParam);
    }
}
