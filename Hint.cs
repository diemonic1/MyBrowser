using System.Runtime.InteropServices;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using WinRT.Interop;
using WinUIEx;

namespace MyBrowser.Next;

/// <summary>Куда от элемента показывать подсказку.</summary>
public enum HintSide { Below, Right, Left, Above }

/// <summary>
/// Подсказка в оформлении WPF-версии (#1E1E1E, рамка #333333, скругление 6, шрифт 12).
/// Стандартная подсказка WinUI в окнах панели и попапа иногда рисовалась пустой белой плашкой и забирала щелчки
/// у кнопок под ней. Эта — своё окно, сквозное для мыши: под ней всё нажимается.
/// </summary>
public static class Hint
{
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(450);
    private static HintWindow? _window;
    private static Microsoft.UI.Dispatching.DispatcherQueueTimer? _timer;
    private static UIElement? _pending;
    private static Action? _show;

    /// <param name="side">Сторона, где подсказка; вычисляется при показе (у панели зависит от края экрана).</param>
    public static void Attach(FrameworkElement e, Func<string> text, Window owner, Func<HintSide> side)
    {
        e.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => Schedule(e, text, owner, side)), true);
        PointerEventHandler hide = (_, _) => HideFor(e);
        e.AddHandler(UIElement.PointerExitedEvent, hide, true);
        e.AddHandler(UIElement.PointerPressedEvent, hide, true);
        e.AddHandler(UIElement.PointerCanceledEvent, hide, true);
    }

    public static void Attach(FrameworkElement e, string text, Window owner, HintSide side = HintSide.Below) =>
        Attach(e, () => text, owner, () => side);

    /// <summary>
    /// Подсказка у курсора — для элементов, чьё окно неизвестно (пункты меню: меню живёт в своём всплывающем окне).
    /// </summary>
    public static void AttachAtCursor(FrameworkElement e, string text)
    {
        e.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => Schedule(e, () => text, null, () => HintSide.Below)), true);
        PointerEventHandler hide = (_, _) => HideFor(e);
        e.AddHandler(UIElement.PointerExitedEvent, hide, true);
        e.AddHandler(UIElement.PointerPressedEvent, hide, true);
        e.AddHandler(UIElement.PointerCanceledEvent, hide, true);
        e.Unloaded += (_, _) => HideFor(e);
    }

    private static void Schedule(FrameworkElement e, Func<string> text, Window? owner, Func<HintSide> side)
    {
        _pending = e;
        if (_timer == null)
        {
            _timer = e.DispatcherQueue.CreateTimer();
            _timer.IsRepeating = false;
            _timer.Tick += (_, _) => _show?.Invoke();
        }
        _timer.Stop();
        _timer.Interval = _window?.Showing == true ? TimeSpan.FromMilliseconds(60) : Delay; // уже показана — следующая сразу
        _show = Show;
        _timer.Start();

        void Show()
        {
            if (_pending != e || e.XamlRoot == null) return;
            try
            {
                _window ??= new HintWindow();
                if (owner == null) _window.ShowAtCursor(text());
                else _window.ShowNear(e, text(), owner, side());
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    private static void HideFor(UIElement e)
    {
        if (_pending == e) _pending = null;
        _timer?.Stop();
        _window?.HideHint();
    }

    public static void HideNow()
    {
        _pending = null;
        _timer?.Stop();
        _window?.HideHint();
    }

    public static void Close()
    {
        try { _window?.Close(); } catch { /* выход */ }
        _window = null;
    }

    private sealed class HintWindow : Window
    {
        private readonly nint _hwnd;
        private readonly Border _box;
        private readonly TextBlock _text = new() { FontSize = 12, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Text) };
        private int _version;
        private PixelFit _fit = null!;
        private Native.RECT _placed;

        public bool Showing { get; private set; }

        public HintWindow()
        {
            Title = L.T("hint.window_title");
            SystemBackdrop = new TransparentTintBackdrop();
            _box = new Border
            {
                Background = Look.Brush(Look.MenuBg),
                BorderBrush = Look.Brush(Look.MenuBorder),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 5, 9, 5),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top,
                Child = _text,
            };
            var root = new Grid { Background = new SolidColorBrush(Colors.Transparent), IsHitTestVisible = false };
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
            // Одна подсказка на все окна: переехала на монитор с другим масштабом — обратно на посчитанное место,
            // а текст — по масштабу этого монитора, даже пока WinUI не заметил переезд.
            _fit = new PixelFit(_box);
            DpiGuard.Attach(_hwnd, () => Showing ? _placed : null);
            AppWindow.Show(false);
            Native.Cloak(_hwnd, true);
            Motion.SetOpacity(_box, 0);
        }

        public void ShowNear(FrameworkElement e, string text, Window owner, HintSide side)
        {
            _version++;
            _text.Text = text;
            _box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = _box.DesiredSize;

            var ownerHwnd = WindowNative.GetWindowHandle(owner);
            var k = e.XamlRoot.RasterizationScale;
            var b = e.TransformToVisual(null).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));
            var origin = new POINT();
            ClientToScreen(ownerHwnd, ref origin);
            double l = origin.X + b.Left * k, t = origin.Y + b.Top * k, r = origin.X + b.Right * k, bt = origin.Y + b.Bottom * k;
            // Размер подсказки — по масштабу монитора, где элемент (окно подсказки могло стоять на другом).
            var monitor = Native.MonitorOf(ownerHwnd);
            var mk = monitor?.Scale ?? k;
            _fit.Set(1, mk);
            int w = (int)Math.Ceiling(size.Width * mk), h = (int)Math.Ceiling(size.Height * mk);
            var gap = 6 * mk;
            double x, y;
            switch (side)
            {
                case HintSide.Right: x = r + gap; y = (t + bt) / 2 - h / 2.0; break;
                case HintSide.Left: x = l - gap - w; y = (t + bt) / 2 - h / 2.0; break;
                case HintSide.Above: x = (l + r) / 2 - w / 2.0; y = t - gap - h; break;
                default: x = (l + r) / 2 - w / 2.0; y = bt + gap; break;
            }
            // Не за краем экрана.
            if (monitor is { } m)
            {
                x = Math.Clamp(x, m.Bounds.Left, Math.Max(m.Bounds.Left, m.Bounds.Right - w));
                y = Math.Clamp(y, m.Bounds.Top, Math.Max(m.Bounds.Top, m.Bounds.Bottom - h));
            }
            _placed = new Native.RECT { Left = (int)x, Top = (int)y, Right = (int)x + w, Bottom = (int)y + h };
            Showing = true;
            Native.PlaceTopmost(_hwnd, (int)x, (int)y, w, h);
            DpiGuard.Recheck(_hwnd, _placed);
            Native.Cloak(_hwnd, false);
            Motion.Fade(_box, 1, TimeSpan.FromMilliseconds(90));
        }

        /// <summary>Под курсором и чуть правее (как подсказка Windows), не за краем экрана.</summary>
        public void ShowAtCursor(string text)
        {
            _version++;
            _text.Text = text;
            _box.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            var size = _box.DesiredSize;
            var c = Native.Cursor();
            var monitor = Native.Monitors().FirstOrDefault(m => m.Bounds.Contains(c));
            var mk = monitor?.Scale ?? 1;
            _fit.Set(1, mk);
            int w = (int)Math.Ceiling(size.Width * mk), h = (int)Math.Ceiling(size.Height * mk);
            double x = c.X + 4 * mk, y = c.Y + 22 * mk;
            if (monitor is { } m)
            {
                if (y + h > m.Bounds.Bottom) y = c.Y - 6 * mk - h;
                x = Math.Clamp(x, m.Bounds.Left, Math.Max(m.Bounds.Left, m.Bounds.Right - w));
                y = Math.Clamp(y, m.Bounds.Top, Math.Max(m.Bounds.Top, m.Bounds.Bottom - h));
            }
            _placed = new Native.RECT { Left = (int)x, Top = (int)y, Right = (int)x + w, Bottom = (int)y + h };
            Showing = true;
            Native.PlaceTopmost(_hwnd, (int)x, (int)y, w, h);
            DpiGuard.Recheck(_hwnd, _placed);
            Native.Cloak(_hwnd, false);
            Motion.Fade(_box, 1, TimeSpan.FromMilliseconds(90));
        }

        public void HideHint()
        {
            if (!Showing) return;
            Showing = false;
            var v = ++_version;
            Motion.Fade(_box, 0, TimeSpan.FromMilliseconds(70), () =>
            {
                if (v == _version) Native.Cloak(_hwnd, true);
            });
        }

        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
        [DllImport("user32.dll")] private static extern bool ClientToScreen(nint hwnd, ref POINT p);
    }
}
