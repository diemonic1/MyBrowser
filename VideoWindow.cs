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
/// Видео, вынесенное со страницы в отдельное окно: поверх всех, без шапки, соотношение сторон — как у видео. Кнопку над видео, заглушку
/// на его месте, картинку и элементы управления рисует скрипт страницы (Assets/video-window.js); здесь — место и размер окна, его
/// перетаскивание и «вернуться на вкладку». Окно одно: вынесли другое видео — прежнее возвращается на свою страницу.
/// </summary>
public sealed class VideoWindow : Window
{
    /// <summary>Метка этого запуска: по ней окно, которое открыл наш скрипт, отличается от окон сайта.</summary>
    private static readonly string Prefix = "mbvideo-" + Guid.NewGuid().ToString("N");
    private static readonly string Script = Load();
    private static readonly string Texts = L.Page("video_window.");
    private static VideoWindow? _open;
    /// <summary>Где и какого размера окно оставили в прошлый раз (пока работает программа).</summary>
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

    // ───────────────────────────── страница ─────────────────────────────

    /// <summary>Подключает кнопку над видео к странице (и ко всем её кадрам). Вызывать до первого перехода.</summary>
    public static void Attach(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(Script + $"('{Prefix["mbvideo-".Length..]}', {Texts});");
        cw.WebMessageReceived += (_, e) =>
        {
            string? m = null;
            try { m = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
            if (m != null && m.StartsWith("mbvideo-log|", StringComparison.Ordinal)) Journal.Log(new Exception(m["mbvideo-log|".Length..]));
        };
    }

    private static string Load()
    {
        using var stream = typeof(VideoWindow).Assembly.GetManifestResourceStream("video-window.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd().TrimEnd();
    }

    /// <summary>Это окно открывает наш скрипт — забрать его себе. false — обычное окно сайта.</summary>
    /// <param name="near">Окно, на мониторе которого показать видео.</param>
    /// <param name="back">Показать страницу с видео (окно, вкладка); null — некуда.</param>
    /// <param name="failed">Окно не открылось: сказать об этом.</param>
    public static bool TryOpen(CoreWebView2NewWindowRequestedEventArgs e, TabContext context, WebView2? opener, nint near, Action? back, Action<Exception> failed)
    {
        if (opener == null || e.Name?.StartsWith(Prefix, StringComparison.Ordinal) != true) return false;
        e.Handled = true;
        _ = OpenAsync(e, context, opener, near, back, failed);
        return true;
    }

    private static async Task OpenAsync(CoreWebView2NewWindowRequestedEventArgs e, TabContext context, WebView2 opener, nint near, Action? back, Action<Exception> failed)
    {
        var deferral = e.GetDeferral();
        VideoWindow? window = null;
        try
        {
            _open?.Close();
            var (w, h) = e.WindowFeatures is { HasSize: true, Width: > 0, Height: > 0 } f ? (f.Width, f.Height) : (480u, 270u);
            window = new VideoWindow(context, opener, back, near, w, h);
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
        // Сайт запретил своим окнам связь со страницей — скрипт в окно не попал, оно осталось бы чёрным.
        await Task.Delay(6000);
        if (!window._ready) window.Close();
    }

    // ───────────────────────────── окно ─────────────────────────────

    private VideoWindow(TabContext context, WebView2 opener, Action? back, nint near, double width, double height)
    {
        _open = this;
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
        AppWindow.Show(false); // клавиатуру у того, с чем работают, не отбирает
        // Пока содержимое окна не загружено, WebView2 в него не добавляется (0x800F1000).
        if (!await _loaded.Task) return false;
        _root.Children.Add(_view);
        PageHost.MoveTo(_view, _hwnd);
        await _view.Context.Engine.AttachAsync(_view);
        if (_closed || _view.CoreWebView2 is not { } cw) return false;
        _page = cw;
        cw.Settings.IsStatusBarEnabled = false;
        cw.Settings.AreDefaultContextMenusEnabled = false;
        cw.Settings.AreBrowserAcceleratorKeysEnabled = false; // F5 стёр бы содержимое окна
        cw.Settings.IsZoomControlEnabled = false;
        cw.WebMessageReceived += (_, e) =>
        {
            string? m = null;
            try { m = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
            if (m != null && m.StartsWith("mbvid|", StringComparison.Ordinal)) OnMessage(m[6..]);
        };
        cw.WindowCloseRequested += (_, _) => DispatcherQueue.TryEnqueue(CloseOnce);
        cw.ContainsFullScreenElementChanged += (_, _) => DispatcherQueue.TryEnqueue(() => SetFullScreen(cw.ContainsFullScreenElement));
        cw.NewWindowRequested += (_, e) => e.Handled = true;
        if (Opener is { } page)
        {
            page.DocumentTitleChanged += OnOpenerChanged;
            page.SourceChanged += OnOpenerChanged;
        }
        return true;
    }

    private CoreWebView2? Opener
    {
        get { try { return _opener.CoreWebView2; } catch { return null; } } // страницу закрыли
    }

    private void OnClosed()
    {
        _closed = true;
        if (_open == this) _open = null;
        _loaded.TrySetResult(false);
        _drag?.Stop();
        try
        {
            if (Opener is { } page)
            {
                page.DocumentTitleChanged -= OnOpenerChanged;
                page.SourceChanged -= OnOpenerChanged;
            }
        }
        catch { /* страница уже закрыта */ }
        try { _view.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }

    private void CloseOnce()
    {
        if (!_closed) Close();
    }

    /// <summary>Страница с видео закрывается или уходит на другую — показывать больше нечего.</summary>
    public static void CloseOf(WebView2 opener)
    {
        if (_open?._opener == opener) _open.CloseOnce();
    }

    /// <summary>Профиль закрывается или программа завершается.</summary>
    /// <param name="of">Только видео со страницы этого владельца; null — любое.</param>
    public static void CloseAll(TabContext? of = null)
    {
        try { if (of == null || _open?._view.Context == of) _open?.CloseOnce(); } catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── сообщения скрипта ─────────────────────────────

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
            case "close": DispatcherQueue.TryEnqueue(CloseOnce); break;
            case "back":
                DispatcherQueue.TryEnqueue(() =>
                {
                    CloseOnce();
                    try { _back?.Invoke(); } catch (Exception ex) { Journal.Log(ex); }
                });
                break;
        }
    }

    /// <summary>Видео со страницы инкогнито: название страницы — не в заголовок окна.</summary>
    private bool Hidden => _view.Context.Kind == PageOwnerKind.Incognito;

    private void OnOpenerChanged(CoreWebView2 sender, object e) => ShowState();

    /// <summary>Название страницы — в окно с видео.</summary>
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

    // ───────────────────────────── место и размер ─────────────────────────────

    /// <summary>Невидимые поля окна (за них тянут размер): размер видео — это размер содержимого, без них.</summary>
    private (int X, int Y) Margins() => (Math.Max(0, AppWindow.Size.Width - AppWindow.ClientSize.Width), Math.Max(0, AppWindow.Size.Height - AppWindow.ClientSize.Height));

    /// <summary>Правый нижний угол монитора или прежнее место. Площадь окна прежняя, форма — по видео.</summary>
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
        // Сначала — на нужный монитор: поля окна зависят от масштаба.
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

    /// <summary>Размер содержимого по ширине: не мельче наименьшего и не больше рабочей области, соотношение сторон сохраняется.</summary>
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

    /// <summary>У видео другая форма (следующий ролик, реклама): площадь та же, ближний к краю экрана угол остаётся на месте.</summary>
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

    /// <summary>Размер, который задают мышью, — в пропорциях видео. Противоположный край остаётся на месте.</summary>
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
    /// Окно едет (<paramref name="edge"/> = 0) или тянется за мышью, пока зажата кнопка. Не средствами Windows (SC_MOVE): те забирают мышь,
    /// и страница не узнаёт, что кнопку отпустили.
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
            _placing = r; // переехали на монитор с другим масштабом — размер остаётся тем, что задан здесь
            Put(r);
        };
        timer.Start();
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
        Reshape(); // пока видео было на весь экран, мог начаться ролик другой формы
    }

    /// <summary>Тянут за рамку самой Windows (она чуть шире окна) — пропорции те же.</summary>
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
