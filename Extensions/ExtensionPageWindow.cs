using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

public enum ExtensionPageKind { Popup, Options, SidePanel }

/// <summary>
/// Страница расширения в своём окне: попап значка (под кнопкой, размер по содержимому, закрывается, когда
/// уходит фокус), страница настроек (окно по центру) или боковая панель (справа в окне браузера).
/// </summary>
public sealed class ExtensionPageWindow : Window
{
    private const string SizeScript = """
        (() => {
          if (window.top !== window || !window.chrome || !chrome.webview) return;
          let last = '';
          function measure() {
            const de = document.documentElement, b = document.body;
            if (!b) return;
            const pw = de.style.width, ph = de.style.height;
            de.style.width = 'max-content';
            let w = Math.ceil(de.getBoundingClientRect().width);
            w = Math.max(25, Math.min(800, w));
            de.style.width = w + 'px';
            de.style.height = 'auto';
            const h = Math.ceil(Math.max(de.scrollHeight, b.scrollHeight, de.getBoundingClientRect().height));
            de.style.width = pw; de.style.height = ph;
            const s = w + '|' + Math.max(25, Math.min(600, h));
            if (s !== last) { last = s; chrome.webview.postMessage('mbsize|' + s); }
          }
          // Пачка правок страницы — один замер, когда она улеглась (без дрожания размера окна).
          let timer = 0;
          const later = () => { clearTimeout(timer); timer = setTimeout(measure, 50); };
          document.addEventListener('DOMContentLoaded', () => {
            measure();
            try { new ResizeObserver(later).observe(document.body); } catch (e) { }
            try { new MutationObserver(later).observe(document.body, { childList: true, subtree: true }); } catch (e) { }
          });
          window.addEventListener('load', () => { measure(); setTimeout(measure, 150); setTimeout(measure, 600); });
        })();
        """;

    private const double Frame = 1;

    private readonly ExtensionPageKind _kind;
    private readonly WebView2 _view = new();
    private readonly FrameworkElement? _anchor;
    private readonly Window? _ownerWindow;
    private readonly TextBlock _title = new();
    private bool _sized;
    private bool _closing;

    public string ExtensionId { get; }
    public ExtensionPageKind Kind => _kind;

    /// <summary>Окно движка страницы стало известно (для chrome.tabs: попап — не вкладка).</summary>
    public event Action<int>? EngineWindow;
    /// <summary>Ссылка из страницы, которую нужно открыть во вкладке.</summary>
    public event Action<string>? OpenInTab;

    public ExtensionPageWindow(ExtensionPageKind kind, string extId, string url, Window? owner, FrameworkElement? anchor,
        CoreWebView2Environment env)
    {
        _kind = kind;
        ExtensionId = extId;
        _anchor = anchor;
        _ownerWindow = owner;
        Title = ExtensionLibrary.Find(extId) is { } e ? ExtensionsHub.DisplayName(e) : "Расширение";
        WindowStyle = WindowStyle.None;
        ResizeMode = kind == ExtensionPageKind.Popup ? ResizeMode.NoResize : ResizeMode.CanResize;
        ShowInTaskbar = false;
        Background = new SolidColorBrush(Color.FromRgb(0x2A, 0x2A, 0x2A));
        if (owner is { IsVisible: true }) Owner = owner;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0, GlassFrameThickness = new Thickness(0), UseAeroCaptionButtons = false,
            ResizeBorderThickness = new Thickness(kind == ExtensionPageKind.Popup ? 0 : 6), CornerRadius = new CornerRadius(0),
        });

        // Настройки и боковая панель: пока страница грузится — тёмный фон окна, а не белая вспышка.
        // Попап до готовности не виден, ему фон белый, как в Chrome.
        _view.DefaultBackgroundColor = kind == ExtensionPageKind.Popup ? System.Drawing.Color.White : System.Drawing.Color.FromArgb(255, 0x2A, 0x2A, 0x2A);
        var root = new DockPanel { Margin = new Thickness(kind == ExtensionPageKind.Popup ? Frame : 5) };
        if (kind != ExtensionPageKind.Popup) root.Children.Add(Header());
        root.Children.Add(_view);
        Content = root;

        if (kind == ExtensionPageKind.Popup)
        {
            Width = 320; Height = 120;
            // Своё окно-вопрос страницы (alert, confirm) уводит фокус — попап под ним не закрывается.
            Deactivated += (_, _) => { if (OwnedWindows.Count == 0) SafeClose(); };
            PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; SafeClose(); } };
        }
        else if (kind == ExtensionPageKind.Options)
        {
            Width = 860; Height = 660;
            WindowStartupLocation = Owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;
        }
        else
        {
            Width = 400;
            if (owner != null)
            {
                Height = Math.Max(400, owner.ActualHeight - 110);
                Left = owner.Left + owner.ActualWidth - Width - 12;
                Top = owner.Top + 96;
            }
            else { Height = 700; WindowStartupLocation = WindowStartupLocation.CenterScreen; }
        }
        Place();
        if (kind == ExtensionPageKind.Popup) { Left = -32000; Top = -32000; } // пока не узнали размер — не мигаем пустым окном
        SourceInitialized += (_, _) => RoundCorners(new System.Windows.Interop.WindowInteropHelper(this).Handle);
        Loaded += async (_, _) => await StartAsync(env, url);
        Closed += (_, _) => { try { _view.Dispose(); } catch { /* уже */ } };
    }

    private FrameworkElement Header()
    {
        var grid = new Grid { Height = 34, Background = Brushes.Transparent };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (ExtensionLibrary.Find(ExtensionId) is { } e && ExtensionsHub.Icon(e, 16) is { } icon)
        {
            var img = new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(8, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            grid.Children.Add(img);
        }
        _title.Text = Title;
        _title.Foreground = (Brush)FindResource("TextBrush");
        _title.FontSize = 13;
        _title.VerticalAlignment = VerticalAlignment.Center;
        _title.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(_title, 1);
        grid.Children.Add(_title);
        var close = new Button { Style = (Style)FindResource("IconButton"), Content = "", FontSize = 10, Width = 32, Height = 28, ToolTip = "Закрыть" };
        close.Click += (_, _) => Close();
        Grid.SetColumn(close, 2);
        grid.Children.Add(close);
        grid.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is not Button && e.ClickCount == 1) try { DragMove(); } catch { /* отпустили */ } };
        DockPanel.SetDock(grid, Dock.Top);
        return grid;
    }

    private async Task StartAsync(CoreWebView2Environment env, string url)
    {
        try
        {
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = "main";
            await _view.EnsureCoreWebView2Async(env, options);
            var cw = _view.CoreWebView2;
            cw.WindowCloseRequested += (_, _) => SafeClose();
            ScriptDialogs.Attach(_view);
            cw.DocumentTitleChanged += (_, _) => { if (_kind != ExtensionPageKind.Popup && cw.DocumentTitle.Length > 0 && !cw.DocumentTitle.StartsWith("chrome-extension")) _title.Text = cw.DocumentTitle; };
            cw.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                var target = e.Uri;
                Dispatcher.BeginInvoke(() => OpenInTab?.Invoke(target));
                if (_kind == ExtensionPageKind.Popup) Dispatcher.BeginInvoke(SafeClose);
            };
            if (_kind == ExtensionPageKind.Popup)
            {
                await cw.AddScriptToExecuteOnDocumentCreatedAsync(SizeScript);
                cw.WebMessageReceived += OnMessage;
                cw.NavigationCompleted += (_, _) => Dispatcher.BeginInvoke(async () =>
                {
                    await Task.Delay(700);
                    if (!_sized && !_closing) Reveal(); // размер не пришёл — показываем как есть
                });
            }
            if (_kind != ExtensionPageKind.Popup)
                cw.DOMContentLoaded += async (_, _) =>
                {
                    // Страница без своего фона в Chrome белая: тёмный фон загрузки меняется на белый, если странице он не задан.
                    try
                    {
                        var bg = await cw.ExecuteScriptAsync("(() => { const t = (e) => !e || getComputedStyle(e).backgroundColor === 'rgba(0, 0, 0, 0)'; return t(document.documentElement) && t(document.body); })()");
                        if (bg == "true") _view.DefaultBackgroundColor = System.Drawing.Color.White;
                    }
                    catch { /* окно уже закрыли */ }
                };
            // Сначала адрес, затем номер окна движка: загрузка страницы не ждёт ответа DevTools.
            cw.Navigate(url);
            if (_kind != ExtensionPageKind.Popup) _view.Focus();
            try { if (await ExtensionRuntime.WindowIdAsync(cw) is { } w) EngineWindow?.Invoke(w); } catch { /* не важно */ }
        }
        catch (Exception ex)
        {
            App.Log(ex);
            SafeClose();
        }
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? m;
        try { m = e.TryGetWebMessageAsString(); } catch { return; }
        if (m == null || !m.StartsWith("mbsize|")) return;
        var parts = m.Split('|');
        if (parts.Length < 3 || !double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var w)
            || !double.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var h)) return;
        w += Frame * 2;
        h += Frame * 2;
        // Разница в пару пикселей — не повод двигать окно (иначе оно подрагивает от округлений).
        if (_sized && Math.Abs(w - _w) <= 2 && Math.Abs(h - _h) <= 2) return;
        _w = w;
        _h = h;
        if (_sized) Place();
        else if (!_revealQueued)
        {
            // Первые размеры приходят пачкой (страница дорисовывается): показываем, когда они улягутся, — без скачков.
            _revealQueued = true;
            Dispatcher.BeginInvoke(async () => { await Task.Delay(90); if (!_sized && !_closing) Reveal(); });
        }
    }

    private bool _revealQueued;
    /// <summary>Размер попапа по содержимому (DIP); применяется вместе с местом — одним SetWindowPos.</summary>
    private double _w = 320, _h = 120;

    private void Reveal()
    {
        _sized = true;
        var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var faded = h != IntPtr.Zero && BeginFade(h);
        Place();
        Activate();
        _view.Focus();
        if (faded) FadeIn(h);
    }

    // ── плавное появление: окно прозрачное (WS_EX_LAYERED + альфа) и за ~150 мс становится непрозрачным ──

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetWindowLong(IntPtr h, int index);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int SetWindowLong(IntPtr h, int index, int value);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr h, uint key, byte alpha, uint flags);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr h, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int value, int size);
    private const int GwlExStyle = -20, WsExLayered = 0x80000;
    private const uint LwaAlpha = 2;
    private const uint SwpNoZOrder = 0x0004, SwpNoActivate = 0x0010;

    private static bool BeginFade(IntPtr h)
    {
        try
        {
            SetWindowLong(h, GwlExStyle, GetWindowLong(h, GwlExStyle) | WsExLayered);
            return SetLayeredWindowAttributes(h, 0, 0, LwaAlpha);
        }
        catch { return false; }
    }

    private void FadeIn(IntPtr h)
    {
        var start = DateTime.UtcNow;
        var timer = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Render) { Interval = TimeSpan.FromMilliseconds(12) };
        timer.Tick += (_, _) =>
        {
            var t = Math.Min(1, (DateTime.UtcNow - start).TotalMilliseconds / 150);
            var eased = 1 - Math.Pow(1 - t, 3);
            try { SetLayeredWindowAttributes(h, 0, (byte)Math.Round(255 * eased), LwaAlpha); } catch { t = 1; }
            if (t < 1) return;
            timer.Stop();
            // Дальше окно обычное: прозрачность больше не нужна (и не тормозит страницу).
            try { SetWindowLong(h, GwlExStyle, GetWindowLong(h, GwlExStyle) & ~WsExLayered); } catch { /* останется прозрачным на 100% */ }
        };
        timer.Start();
    }

    /// <summary>Скруглённые углы окна (Windows 11; на Windows 10 остаются прямыми).</summary>
    private static void RoundCorners(IntPtr h)
    {
        try { var small = 3; DwmSetWindowAttribute(h, 33, ref small, 4); } catch { /* старая Windows */ }
    }

    /// <summary>Попап — под кнопкой, по её правому краю; не вылезает за экран.</summary>
    private void Place()
    {
        if (_kind != ExtensionPageKind.Popup || _anchor == null || !_anchor.IsVisible)
        {
            if (_kind == ExtensionPageKind.Popup && _ownerWindow != null)
                Move(_ownerWindow.Left + _ownerWindow.ActualWidth - _w - 16, _ownerWindow.Top + 80);
            return;
        }
        var source = PresentationSource.FromVisual(_anchor);
        if (source?.CompositionTarget == null) return;
        var toDip = source.CompositionTarget.TransformFromDevice;
        var tl = toDip.Transform(_anchor.PointToScreen(new Point(0, 0)));
        var br = toDip.Transform(_anchor.PointToScreen(new Point(_anchor.ActualWidth, _anchor.ActualHeight)));
        var work = SystemParameters.WorkArea;
        try
        {
            var px = _anchor.PointToScreen(new Point(0, 0));
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)px.X, (int)px.Y)).WorkingArea;
            var a = toDip.Transform(new Point(screen.Left, screen.Top));
            var b = toDip.Transform(new Point(screen.Right, screen.Bottom));
            work = new Rect(a, b);
        }
        catch { /* основной экран */ }
        var left = br.X - _w;
        var top = br.Y + 4;
        Move(Math.Max(work.Left, Math.Min(left, work.Right - _w)), top + _h > work.Bottom ? Math.Max(work.Top, tl.Y - _h - 4) : top);
    }

    /// <summary>Место и размер попапа сразу, одним SetWindowPos: без промежуточного кадра «размер новый, место старое».</summary>
    private void Move(double left, double top)
    {
        var h = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        var src = h == IntPtr.Zero ? null : PresentationSource.FromVisual(this);
        if (src?.CompositionTarget == null)
        {
            Width = _w; Height = _h; Left = left; Top = top;
            return;
        }
        var m = src.CompositionTarget.TransformToDevice;
        var a = m.Transform(new Point(left, top));
        var b = m.Transform(new Point(left + _w, top + _h));
        int x = (int)Math.Round(a.X), y = (int)Math.Round(a.Y);
        SetWindowPos(h, IntPtr.Zero, x, y, (int)Math.Round(b.X) - x, (int)Math.Round(b.Y) - y, SwpNoZOrder | SwpNoActivate);
    }

    private void SafeClose()
    {
        if (_closing) return;
        _closing = true;
        Dispatcher.BeginInvoke(() => { try { Close(); } catch { /* уже */ } });
    }
}
