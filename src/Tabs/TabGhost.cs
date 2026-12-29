using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinRT.Interop;
using WinUIEx;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// A copy of a tab pulled out of the strip: follows the cursor both over the window and outside it (like TabGhost of the WPF version).
/// The caption under it says what happens on release: "Open in new window" or "Move to this window".
/// The window lets the mouse through and takes no focus; one per program, hidden between drags.
/// </summary>
public static class TabGhost
{
    private static GhostWindow? _window;
    private static bool _shown;

    /// <param name="grab">Where the tab was grabbed, from its left edge (in layout pixels).</param>
    public static void Show(BrowserTab tab, double width, double grab, string? hint, double textSize, TabOwner? owner, SpecialTabStyle style)
    {
        var w = _window ??= new GhostWindow();
        w.Set(tab, width, hint, textSize, owner, style);
        var p = Native.Cursor();
        var m = Native.Monitors().FirstOrDefault(x => x.Bounds.Contains(p));
        var scale = m?.Scale ?? 1;
        var (pw, ph) = w.PixelSize(scale);
        // The copy sits relative to the cursor as the grabbed tab did (the window frame is 8 pixels around).
        w.MoveTo(p.X - (int)((grab + 8) * scale), p.Y - (int)(27 * scale), pw, ph);
        if (!_shown)
        {
            _shown = true;
            w.Reveal();
        }
    }

    /// <summary>Creates the copy window in advance (when idle): creating a window in mid-drag is a noticeable hitch.</summary>
    public static void Prepare() => _window ??= new GhostWindow();

    public static void Hide()
    {
        if (!_shown || _window == null) return;
        _shown = false;
        _window.Conceal();
    }

    public static void Close()
    {
        try { _window?.Close(); } catch { /* exit */ }
        _window = null;
        _shown = false;
    }

    private sealed class GhostWindow : Window
    {
        private readonly nint _hwnd;
        private readonly StackPanel _stack;
        private readonly Border _pill, _hintBox;
        private const double PillHeight = 30, PillRadius = 8;
        private readonly TabOwnerFrame _frame = new();
        private readonly Grid _row;
        private readonly Image _icon = new() { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        private readonly TextBlock _title = new()
        {
            Foreground = Look.Brush(Colors.White), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, FontFamily = Look.UiFont,
        };
        private readonly TextBlock _hint = new() { FontSize = 11.5, Foreground = Look.Brush(Colors.White), FontFamily = Look.UiFont };
        private Size _size;
        private int _version;

        public GhostWindow()
        {
            Title = L.T("tabs.drag_window_title");
            SystemBackdrop = new TransparentTintBackdrop();
            var row = _row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.Children.Add(_icon);
            Grid.SetColumn(_title, 1);
            row.Children.Add(_title);
            var body = new Grid();
            body.Children.Add(_frame);
            body.Children.Add(row);
            _pill = new Border
            {
                Height = PillHeight, CornerRadius = new CornerRadius(PillRadius), Child = body,
                Background = Look.Brush(Color.FromArgb(0xF2, 0x3A, 0x3C, 0x46)),
                BorderBrush = Look.Brush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Left,
            };
            _hintBox = new Border
            {
                Child = _hint, CornerRadius = new CornerRadius(6), Padding = new Thickness(8, 3, 8, 4), Margin = new Thickness(0, 6, 0, 0),
                HorizontalAlignment = HorizontalAlignment.Left, Background = Look.Brush(Color.FromArgb(0xE6, 0x24, 0x26, 0x30)),
                Visibility = Visibility.Collapsed,
            };
            _stack = new StackPanel { Margin = new Thickness(8), HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
            _stack.Children.Add(_pill);
            _stack.Children.Add(_hintBox);
            var root = new Grid { Background = Look.Brush(Colors.Transparent), IsHitTestVisible = false };
            root.Children.Add(_stack);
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
            Motion.SetOpacity(_stack, 0);
        }

        public void Set(BrowserTab tab, double width, string? hint, double textSize, TabOwner? owner, SpecialTabStyle style)
        {
            _icon.Source = tab.Icon.Source;
            _icon.Visibility = tab.Icon.Source != null || owner != null ? Visibility.Visible : Visibility.Collapsed;
            _title.Text = tab.TitleText.Text;
            _title.FontSize = textSize;
            _pill.Width = Math.Max(120, width - 6);
            // A special tab has the owner's look instead of the gray border, as in the strip.
            _pill.BorderThickness = new Thickness(owner == null ? 1 : 0);
            if (owner == null) _frame.Hide();
            var left = owner == null ? 10 : _frame.Show(owner, style, _pill.Width, PillHeight, PillRadius, 16, tab.Icon.Source != null).IconLeft;
            _row.Margin = new Thickness(left, 0, 10, 0);
            _hint.Text = hint ?? "";
            _hintBox.Visibility = hint == null ? Visibility.Collapsed : Visibility.Visible;
            _stack.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            _size = new Size(_stack.DesiredSize.Width + 16, _stack.DesiredSize.Height + 16);
        }

        public (int W, int H) PixelSize(double scale) => ((int)Math.Ceiling(_size.Width * scale), (int)Math.Ceiling(_size.Height * scale));

        public void MoveTo(int x, int y, int w, int h) => Native.PlaceTopmost(_hwnd, x, y, w, h);

        public void Reveal()
        {
            _version++;
            Native.Cloak(_hwnd, false);
            Motion.Fade(_stack, 0.92f, TimeSpan.FromMilliseconds(100));
        }

        public void Conceal()
        {
            var v = ++_version;
            Motion.Fade(_stack, 0, TimeSpan.FromMilliseconds(70), () =>
            {
                if (v == _version) Native.Cloak(_hwnd, true);
            });
        }
    }
}
