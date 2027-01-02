using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// The page is about to open "picture-in-picture" (documentPictureInPicture, the small Google Meet call window). The engine reports
/// it as an empty tab without a size, so a page script sends "pip|width|height" beforehand.
/// </summary>
internal sealed class PictureHint
{
    private const string Script = """
        (function () {
          if (!window.DocumentPictureInPicture) return;
          // A nested frame has its own copy of the function, the page may call that one too; window.top is inaccessible to a foreign site.
          var P = DocumentPictureInPicture.prototype, request = P.requestWindow;
          P.requestWindow = function (o) {
            try { window.top.chrome.webview.postMessage('pip|' + ((o && o.width) | 0) + '|' + ((o && o.height) | 0)); } catch (e) {}
            return request.apply(this, arguments);
          };
        })();
        """;

    private (int Width, int Height) _size;
    private long _at;

    public PictureHint(CoreWebView2 cw)
    {
        cw.WebMessageReceived += (_, e) =>
        {
            string? m = null;
            try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
            if (m == null || !m.StartsWith("pip|", StringComparison.Ordinal)) return;
            var p = m.Split('|');
            // The size is optional (Google Meet does not give it): the message itself matters more than the numbers.
            _size = (p.Length > 1 && int.TryParse(p[1], out var w) ? w : 0, p.Length > 2 && int.TryParse(p[2], out var h) ? h : 0);
            _at = Environment.TickCount64;
        };
        _ = AddAsync(cw);
    }

    private static async Task AddAsync(CoreWebView2 cw)
    {
        try { await cw.AddScriptToExecuteOnDocumentCreatedAsync(Script); }
        catch { /* the page was closed */ }
    }

    /// <summary>This window is the promised "picture-in-picture": its size (0 if the page gave none). A promise works once.</summary>
    public (int Width, int Height)? Take(CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (_at == 0 || Environment.TickCount64 - _at > 2000 || e.Uri is { Length: > 0 } url && url != "about:blank" || e.Name is { Length: > 0 }) return null;
        _at = 0;
        return _size;
    }
}

/// <summary>
/// A window opened by a site: a popup (Google sign-in, payment: window.open with a size or "popup") or "picture-in-picture"
/// (<see cref="IsPicture"/>: always on top, in a screen corner, without focus). As in Chrome, its URL cannot be changed, but the site is always shown in the header.
/// Closed with the cross or by the page itself (window.close()).
/// </summary>
public sealed class PageWindow : Window
{
    private const double HeaderHeight = 34;
    private static readonly List<PageWindow> Open = new();
    /// <summary>Where and at what size the "picture-in-picture" was left last time (while the program runs).</summary>
    private static RectInt32? _pictureRect;

    private readonly OverlappedPresenter _presenter;
    private readonly FullScreenGuard _fullScreenGuard;
    private readonly Grid _root = new() { Background = Look.Brush(Look.ContentBg) };
    private readonly Grid _header = new() { Background = Look.Brush(Look.Bar) };
    private readonly StackPanel _buttons = new() { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _site = Label(Look.Text), _title = Label(Look.Muted);
    private readonly string _openerSite;
    private readonly TaskCompletionSource<bool> _loaded = new();
    private FontIcon? _maxGlyph;
    private Native.RECT? _placing;
    private nint _taskbarIcon;
    private bool _fullScreen;

    public PageView View { get; }
    public DialogHost Dialogs { get; } = new();
    /// <summary>The page's place (for the link URL label).</summary>
    public Grid Host { get; } = new() { Background = Look.Brush(Look.ContentBg) };
    public nint Hwnd { get; }
    public bool IsPicture { get; }
    public bool IsClosed { get; private set; }
    public bool IsActive { get; private set; }
    /// <summary>The element of the page that opened the window: "picture-in-picture" closes with it.</summary>
    public WebView2? Opener { get; }
    /// <summary>Numbers for extensions: this page's engine window and the window number in chrome.windows.</summary>
    public int EngineWindow { get; set; }
    public int Vw { get; }

    public event Action? ActiveChanged;

    public static IReadOnlyList<PageWindow> All => Open;

    /// <param name="view">The window's page: new or already created.</param>
    /// <param name="near">Window to open next to.</param>
    /// <param name="back">"Back to tab", the button of "picture-in-picture"; null: nowhere to return.</param>
    public PageWindow(PageView view, bool picture, int width, int height, nint near, WebView2? opener, string openerSite, int vw, Action? back)
    {
        View = view;
        IsPicture = picture;
        Opener = opener;
        Vw = vw;
        _openerSite = openerSite;
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        _presenter = OverlappedPresenter.Create();
        _presenter.SetBorderAndTitleBar(true, false);
        _presenter.IsAlwaysOnTop = picture;
        _presenter.IsMinimizable = _presenter.IsMaximizable = !picture;
        AppWindow.SetPresenter(_presenter);
        _fullScreenGuard = new FullScreenGuard(Hwnd);
        DpiGuard.Attach(Hwnd, () => _placing);
        Native.DarkFrame(Hwnd, 0x00333333);
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); }
        catch (Exception ex) { Journal.Log(ex); }

        BuildHeader(back);
        _root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _root.Children.Add(_header);
        Grid.SetRow(Host, 1);
        _root.Children.Add(Host);
        ZoomPopup.Attach(Host, Host);
        Grid.SetRow(Dialogs, 1);
        _root.Children.Add(Dialogs);
        Content = _root;
        ShowTitle(null, null);
        MainWindow.AttachProfileHotkey(_root);

        _root.SizeChanged += (_, _) => UpdateCaption();
        _root.Loaded += (_, _) => { UpdateCaption(); _loaded.TrySetResult(true); };
        Activated += (_, e) =>
        {
            IsActive = e.WindowActivationState != WindowActivationState.Deactivated;
            ActiveChanged?.Invoke();
        };
        AppWindow.Changed += (_, e) =>
        {
            if (_maxGlyph != null && (e.DidSizeChange || e.DidPresenterChange))
                _maxGlyph.Glyph = _presenter.State == OverlappedPresenterState.Maximized ? "\uE923" : "\uE922";
            if (IsPicture && _placing == null && !_fullScreen && (e.DidPositionChange || e.DidSizeChange) && AppWindow.IsVisible)
                _pictureRect = new RectInt32(AppWindow.Position.X, AppWindow.Position.Y, AppWindow.Size.Width, AppWindow.Size.Height);
        };
        Closed += (_, _) =>
        {
            IsClosed = true;
            Open.Remove(this);
            _loaded.TrySetResult(false);
            try { View.Close(); } catch (Exception ex) { Journal.Log(ex); }
            if (_taskbarIcon != 0) Native.DestroyIcon(_taskbarIcon);
        };
        Open.Add(this);
        Place(width, height, near);
    }

    private static TextBlock Label(Color color) => new()
    {
        FontSize = 12.5, FontFamily = Look.UiFont, Foreground = Look.Brush(color),
        VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
    };

    /// <summary>Shows the window and attaches the page to the engine. false: the window was closed meanwhile.</summary>
    public async Task<bool> StartAsync()
    {
        if (IsPicture) AppWindow.Show(false); // a call does not steal the keyboard from what is being worked with
        else
        {
            Activate();
            Native.ForceForeground(Hwnd);
        }
        // Until the window content is loaded, WebView2 cannot be added to it (0x800F1000).
        if (!await _loaded.Task) return false;
        Host.Children.Add(View);
        PageHost.MoveTo(View, Hwnd);
        View.Visibility = Visibility.Visible;
        await View.Context.Engine.AttachAsync(View);
        if (!IsClosed && !IsPicture) View.Focus(FocusState.Programmatic);
        return !IsClosed;
    }

    private TextBlock? _waiting;

    /// <summary>The page has not attached yet but still may: the window stays and says so. null: it attached.</summary>
    public void ShowWaiting(string? text)
    {
        if (_waiting != null) Host.Children.Remove(_waiting);
        _waiting = null;
        if (text == null) return;
        _waiting = Label(Look.Muted);
        _waiting.Text = text;
        _waiting.TextWrapping = TextWrapping.Wrap;
        _waiting.TextAlignment = TextAlignment.Center;
        _waiting.HorizontalAlignment = HorizontalAlignment.Center;
        _waiting.MaxWidth = 420;
        _waiting.Margin = new Thickness(24);
        Host.Children.Add(_waiting);
    }

    // ───────────────────────────── placement ─────────────────────────────

    /// <summary>
    /// The size is what the site asks (the size of the page itself, in DIPs), at most the work area. A popup goes to the center
    /// of the opener window, "picture-in-picture" to the bottom right corner of its monitor or where it was left last time.
    /// </summary>
    private void Place(int width, int height, nint near)
    {
        if (Native.MonitorOf(near) is not { } m) return;
        var k = m.Scale;
        var work = m.Work;
        int workW = work.Right - work.Left, workH = work.Bottom - work.Top;
        var (w, h) = IsPicture ? (width > 0 ? width : 400, height > 0 ? height : 400) : (width > 0 ? width : 1000, height > 0 ? height : 720);
        var pw = Math.Min((int)(Math.Max(w, IsPicture ? 240 : 360) * k), IsPicture ? workW * 8 / 10 : workW);
        var ph = Math.Min((int)((Math.Max(h, IsPicture ? 120 : 260) + HeaderHeight) * k), IsPicture ? workH * 8 / 10 : workH);
        int x, y;
        var restored = false;
        if (IsPicture)
        {
            var gap = (int)(16 * k);
            (x, y) = (work.Right - pw - gap, work.Bottom - ph - gap);
            if (_pictureRect is { } last && Native.Monitors().Any(o => o.Work.Contains(new Native.POINT { X = last.X + last.Width / 2, Y = last.Y + 10 })))
                (x, y, pw, ph, restored) = (last.X, last.Y, last.Width, last.Height, true);
        }
        else
        {
            var over = Native.GetWindowRect(near, out var r) && r.Right - r.Left > 0 ? r : work;
            x = Math.Clamp(over.Left + (over.Right - over.Left - pw) / 2, work.Left, work.Right - pw);
            y = Math.Clamp(over.Top + (over.Bottom - over.Top - ph) / 2, work.Top, work.Bottom - ph);
        }
        _placing = new Native.RECT { Left = x, Top = y, Right = x + pw, Bottom = y + ph };
        AppWindow.MoveAndResize(new RectInt32(x, y, pw, ph));
        // The window has invisible margins (used for resizing): the page must get as much room as it asked for.
        int fx = AppWindow.Size.Width - AppWindow.ClientSize.Width, fy = AppWindow.Size.Height - AppWindow.ClientSize.Height;
        if (!restored && (fx > 0 || fy > 0))
        {
            _placing = new Native.RECT { Left = x - fx / 2, Top = y, Right = x + pw + fx - fx / 2, Bottom = y + ph + fy };
            AppWindow.MoveAndResize(new RectInt32(x - fx / 2, y, pw + fx, ph + fy));
        }
        _placing = null;
    }

    // ───────────────────────────── header ─────────────────────────────

    private void BuildHeader(Action? back)
    {
        _header.Height = HeaderHeight;
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        _header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _site.Margin = new Thickness(12, 0, 8, 0);
        _header.Children.Add(_site);
        Grid.SetColumn(_title, 1);
        _header.Children.Add(_title);

        void Add(string glyph, double size, string tip, Action click) => _buttons.Children.Add(Look.IconButton(glyph, 34, HeaderHeight, size, tip, click, Look.Muted));
        if (IsPicture)
        {
            if (back != null) Add("\uE8A7", 12, L.T("page_window.back_to_tab"), () => { Close(); back(); });
        }
        else
        {
            Add("\uE72C", 12, L.T("common.reload"), () => { try { View.CoreWebView2?.Reload(); } catch (Exception ex) { Journal.Log(ex); } });
            Add("\uE921", 10, L.T("common.minimize"), () => _presenter.Minimize());
            Add("\uE922", 10, L.T("common.maximize"), () => { if (_presenter.State == OverlappedPresenterState.Maximized) _presenter.Restore(); else _presenter.Maximize(); });
            _maxGlyph = ((Grid)_buttons.Children[^1]).Children.OfType<FontIcon>().LastOrDefault();
        }
        _buttons.Children.Add(Look.IconButton("\uE8BB", 38, HeaderHeight, 10, L.T("common.close"), Close, Look.Muted,
            Color.FromArgb(0x4D, 0xFF, 0x57, 0x57), Color.FromArgb(255, 0xFF, 0x8A, 0x8A)));
        foreach (var b in _buttons.Children.OfType<Grid>()) Hint.Attach(b, (string)b.Tag, this, HintSide.Below);
        Grid.SetColumn(_buttons, 2);
        _header.Children.Add(_buttons);
    }

    /// <summary>The header left of the buttons is the window title area: Windows does dragging and double click.</summary>
    private void UpdateCaption()
    {
        if (IsClosed || _root.XamlRoot is not { } xr || _buttons.ActualWidth <= 0) return;
        try
        {
            var k = xr.RasterizationScale;
            var left = Math.Max(0, _root.ActualWidth - _buttons.ActualWidth);
            _site.MaxWidth = Math.Max(0, left - 20); // the site matters more than the title: the title is trimmed first
            RectInt32[] zones = _fullScreen ? [] : [new RectInt32(0, 0, (int)Math.Round(left * k), (int)Math.Round(HeaderHeight * k))];
            Microsoft.UI.Input.InputNonClientPointerSource.GetForWindowId(AppWindow.Id)
                .SetRegionRects(Microsoft.UI.Input.NonClientRegionKind.Caption, zones);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Site and title in the header and on the taskbar. A blank page (filled by the opener) shows the opener's site.</summary>
    public void ShowTitle(string? url, string? title)
    {
        var host = IsPicture ? "" : UrlUtil.HostOf(url ?? "");
        _site.Text = host.Length > 0 ? host : _openerSite;
        var named = !string.IsNullOrWhiteSpace(title) && !title.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase);
        _title.Text = named ? title!.Trim() : "";
        Title = Hidden ? MainWindow.IncognitoTitle : (named ? title!.Trim() : _site.Text) + " - MyBrowser";
    }

    /// <summary>Window with an incognito page: on the taskbar and in Alt+Tab without site, title or icon.</summary>
    private bool Hidden => View.Context.Kind == PageOwnerKind.Incognito;

    /// <summary>Site icon on the taskbar and in Alt+Tab.</summary>
    public void ShowIcon(byte[] png)
    {
        if (IsClosed || Hidden || Native.IconFromPng(png) is not (var icon and not 0)) return;
        AppWindow.SetIcon(Win32Interop.GetIconIdFromIcon(icon));
        if (_taskbarIcon != 0) Native.DestroyIcon(_taskbarIcon);
        _taskbarIcon = icon;
    }

    /// <summary>Full screen video: the header hides, the window covers the whole monitor.</summary>
    public void SetFullScreen(bool on)
    {
        if (IsClosed || on == _fullScreen) return;
        _fullScreen = on;
        _header.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        if (on) _fullScreenGuard.Enter(); else _fullScreenGuard.Leave();
        UpdateCaption();
    }

    /// <summary>A page question (alert, confirm): the window must be visible.</summary>
    public void Reveal()
    {
        if (!IsClosed && _presenter.State == OverlappedPresenterState.Minimized) _presenter.Restore();
    }

    // ───────────────────────────── with the program ─────────────────────────────

    /// <summary>The opener page is closing or navigating away: its "picture-in-picture" closes, as in Chrome.</summary>
    public static void ClosePictureOf(WebView2 opener)
    {
        VideoWindow.CloseOf(opener);
        foreach (var w in Open.Where(w => w.IsPicture && w.Opener == opener).ToList()) w.Close();
    }

    /// <summary>The page holds a window: its video in a separate one, "picture in picture", a sign-in window.</summary>
    internal static bool HasOpenedBy(WebView2 opener) => VideoWindow.IsOf(opener) || Open.Any(w => w.Opener == opener);

    /// <summary>The profile is closing: none of its pages must remain.</summary>
    /// <param name="of">Only windows of this owner's pages; null: all.</param>
    public static void CloseAll(TabContext? of = null)
    {
        VideoWindow.CloseAll(of);
        foreach (var w in Open.Where(w => of == null || w.View.Context == of).ToList())
            try { w.Close(); } catch (Exception ex) { Journal.Log(ex); }
    }

    public static void HideAll()
    {
        VideoWindow.CloseAll();
        foreach (var w in Open.ToList())
            try { w.AppWindow.Hide(); } catch (Exception ex) { Journal.Log(ex); }
    }
}
