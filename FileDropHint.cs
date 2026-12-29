using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Windows.Foundation;
using WinRT.Interop;
using WinUIEx;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// The "Open in …" tooltip at the cursor while files are dragged over an app icon (on either panel). It is shown by the mouse polling
/// in EdgeController (the same that opens the app after a delay). The icons themselves do not accept files (the cursor over them says "no"):
/// if they did, Windows would draw the drag picture over the panel, hiding it. The cursor during a drag
/// is set by the program dragged from and cannot be changed, so the "will open" icon is in the tooltip itself.
/// The tooltip window lets mouse and drag through and does not stand under the cursor.
/// </summary>
public static class FileDropHint
{
    /// <summary>The tooltip is to the right of and below the cursor, not under it.</summary>
    private const int OffsetX = 18, OffsetY = 22;

    private static HintWindow? _window;
    private static bool _shown;
    private static Native.Monitor? _monitor;

    public static void Show(string app)
    {
        var w = _window ??= new HintWindow();
        w.SetApp(app);
        if (!_shown)
        {
            _shown = true;
            _monitor = Native.Monitors().FirstOrDefault(x => x.Bounds.Contains(Native.Cursor()));
            w.Reveal();
        }
        Place(w);
    }

    /// <summary>A new window appeared above the tooltip (popup of the opened app): raise it above again.</summary>
    public static void Raise()
    {
        if (_shown && _window != null) Place(_window, raise: true);
    }

    public static void Hide()
    {
        if (!_shown || _window == null) return;
        _shown = false;
        _window.Conceal();
    }

    public static void Close()
    {
        try { _window?.Close(); } catch { /* exiting */ }
        _window = null;
        _shown = false;
    }

    /// <summary>Next to the cursor, within its monitor (at the right or bottom edge, on the other side of the cursor).</summary>
    private static void Place(HintWindow w, bool raise = false)
    {
        var p = Native.Cursor();
        var m = _monitor is { } known && known.Bounds.Contains(p) ? known : null;
        var scale = m?.Scale ?? 1;
        var (width, height) = w.PixelSize(scale);
        var x = p.X + (int)(OffsetX * scale);
        var y = p.Y + (int)(OffsetY * scale);
        if (m != null)
        {
            if (x + width > m.Bounds.Right) x = p.X - (int)(OffsetX * scale) - width;
            if (y + height > m.Bounds.Bottom) y = p.Y - (int)(OffsetY * scale) - height;
        }
        w.MoveTo(x, y, width, height, raise);
    }

    private sealed class HintWindow : Window
    {
        private readonly nint _hwnd;
        private readonly Border _box;
        private readonly Run _app = new() { FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
        private Size _size;
        private int _version;

        public HintWindow()
        {
            Title = L.T("file_drop.window_title");
            SystemBackdrop = new TransparentTintBackdrop();
            var label = new TextBlock { FontSize = 12, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Text), VerticalAlignment = VerticalAlignment.Center };
            var (before, after) = L.Split("file_drop.open_in", "app");
            label.Inlines.Add(new Run { Text = before });
            label.Inlines.Add(_app);
            if (after.Length > 0) label.Inlines.Add(new Run { Text = after });
            var icon = new FontIcon
            {
                Glyph = "", FontFamily = Look.IconFont, FontSize = 13, Margin = new Thickness(0, 0, 7, 0),
                Foreground = Look.Brush(Color.FromArgb(255, 0x6C, 0xB6, 0xFF)), VerticalAlignment = VerticalAlignment.Center,
            };
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            row.Children.Add(icon);
            row.Children.Add(label);
            _box = new Border
            {
                Background = Look.Brush(Look.MenuBg), BorderBrush = Look.Brush(Look.MenuBorder), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 5, 10, 5),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Child = row,
            };
            var root = new Grid { Background = Look.Brush(Colors.Transparent), IsHitTestVisible = false };
            root.Children.Add(_box);
            Content = root;
            _hwnd = WindowNative.GetWindowHandle(this);
            AppWindow.IsShownInSwitchers = false;
            if (AppWindow.Presenter is OverlappedPresenter op)
            {
                op.SetBorderAndTitleBar(false, false);
                op.IsResizable = false;
                op.IsAlwaysOnTop = true;
            }
            Native.MakeOverlay(_hwnd, noActivate: true);
            Native.SetClickThrough(_hwnd, true);
            AppWindow.Show(false);
            Native.Cloak(_hwnd, true);
            Motion.SetOpacity(_box, 0);
        }

        public void SetApp(string app)
        {
            if (_app.Text == app) return;
            _app.Text = app;
            _box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _size = _box.DesiredSize;
        }

        public (int W, int H) PixelSize(double scale) => ((int)Math.Ceiling(_size.Width * scale), (int)Math.Ceiling(_size.Height * scale));

        public void MoveTo(int x, int y, int w, int h, bool raise)
        {
            if (raise) Native.RaiseTopmost(_hwnd);
            Native.PlaceTopmost(_hwnd, x, y, w, h);
        }

        public void Reveal()
        {
            _version++;
            Native.Cloak(_hwnd, false);
            Motion.Fade(_box, 1, TimeSpan.FromMilliseconds(120));
        }

        public void Conceal()
        {
            var v = ++_version;
            Motion.Fade(_box, 0, TimeSpan.FromMilliseconds(70), () =>
            {
                if (v == _version) Native.Cloak(_hwnd, true);
            });
        }
    }
}
