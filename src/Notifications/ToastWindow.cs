using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;
using WinUIEx;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Window of one notification at the bottom right corner of the screen (like ToastWindow of the WPF version). Takes no focus, leaves by itself after
/// the set time (while the cursor is over it, it waits). Click opens the app, the cross closes. The gear opens
/// the "Do not disturb" menu (the same items and value as in the browser notification settings): while the menu is open
/// the notification does not leave, and a click outside the notification and menu removes it at once.
/// </summary>
public sealed class ToastWindow : Window
{
    private const double CardWidth = 356, Margin = 12;
    private static readonly Color CardBg = Color.FromArgb(255, 0x2B, 0x2B, 0x2B);
    private static readonly Color Soft = Color.FromArgb(255, 0xA8, 0xA8, 0xA8);

    private readonly nint _hwnd;
    private readonly Grid _root;
    private readonly Border _card;
    private readonly WindowGlass? _glass = Glass.On ? new() : null;
    private readonly Grid _gear;
    /// <summary>The gear menu is open: the notification does not expire.</summary>
    private bool _menuOpen;
    /// <summary>While the menu is open, watches for clicks outside the notification.</summary>
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _outside;
    private bool _wasDown;
    private Flyout? _menu;
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _life;
    private bool _closing, _hover, _placed;
    private Native.Monitor? _monitor;
    private int _bottom, _left;

    public event Action? Clicked;
    /// <summary>The notification left the screen (by time, cross or click).</summary>
    public event Action<ToastWindow>? Gone;
    /// <summary>In the gear menu a "do not disturb until" time was chosen (null: "Off").</summary>
    public event Action<DateTime?>? DndChosen;

    public bool IsClosing => _closing;
    /// <summary>Window height in screen pixels (after showing).</summary>
    public int PixelHeight { get; private set; }

    public ToastWindow(string app, Microsoft.UI.Xaml.Media.ImageSource? appIcon, string title, string body,
        Microsoft.UI.Xaml.Media.ImageSource? avatar, TimeSpan life)
    {
        Title = L.T("notifications.window_title");
        SystemBackdrop = (TransparentTintBackdrop?)_glass ?? new TransparentTintBackdrop();

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (appIcon != null) name.Children.Add(new Image { Source = appIcon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) });
        name.Children.Add(new TextBlock { Text = app, Foreground = new SolidColorBrush(Soft), FontSize = 13, FontFamily = Look.UiFont, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(name);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(buttons, 1);
        var gear = _gear = Look.IconButton("", 24, 24, 11, "", ShowDndMenu);
        var close = Look.IconButton("", 24, 24, 9, "", () => Dismiss());
        close.Margin = new Thickness(2, 0, 0, 0);
        buttons.Children.Add(gear);
        buttons.Children.Add(close);
        head.Children.Add(buttons);
        Hint.Attach(gear, L.T("notifications.mute_tip"), this, HintSide.Above);
        Hint.Attach(close, L.T("common.close"), this, HintSide.Above);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 12, 0) };
        if (!string.IsNullOrWhiteSpace(title))
            text.Children.Add(new TextBlock
            {
                Text = title, Foreground = new SolidColorBrush(Colors.White), FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Look.UiFont,
            });
        if (!string.IsNullOrWhiteSpace(body))
            text.Children.Add(new TextBlock
            {
                Text = body, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE6, 0xE6, 0xE6)), FontSize = 13.5, Margin = new Thickness(0, 3, 0, 0),
                TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 58, FontFamily = Look.UiFont,
            });
        var lower = new Grid { Margin = new Thickness(0, 8, 0, 0) };
        lower.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        lower.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        lower.Children.Add(text);
        if (avatar != null)
        {
            var box = new Border { Width = 56, Height = 56, CornerRadius = new CornerRadius(8), VerticalAlignment = VerticalAlignment.Center };
            box.Child = new Image { Source = avatar, Stretch = Stretch.UniformToFill };
            Grid.SetColumn(box, 1);
            lower.Children.Add(box);
        }

        var inner = new HandGrid { Padding = new Thickness(14, 10, 10, 14), Background = new SolidColorBrush(Colors.Transparent) };
        var column = new StackPanel();
        column.Children.Add(head);
        column.Children.Add(lower);
        inner.Children.Add(column);
        inner.Tapped += (_, e) => { if (!e.Handled) { Clicked?.Invoke(); Dismiss(); } };
        inner.PointerEntered += (_, _) => _hover = true;
        inner.PointerExited += (_, _) => { _hover = false; Restart(TimeSpan.FromSeconds(1.5)); };

        var shadow = new Border { IsHitTestVisible = false };
        PanelShadow.Attach(shadow, 10, CardBg, 16, 0.45f, 2).SetHollow(_glass != null);
        _card = new Border
        {
            Background = new SolidColorBrush(Glass.Fill(CardBg)), BorderBrush = Glass.Edge(new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x3A))), BorderThickness = new Thickness(1),
            BackgroundSizing = Glass.On ? BackgroundSizing.OuterBorderEdge : BackgroundSizing.InnerBorderEdge,
            CornerRadius = new CornerRadius(10), Child = inner,
        };
        _root = new Grid { Width = CardWidth + Margin * 2, Padding = new Thickness(Margin), Background = new SolidColorBrush(Colors.Transparent) };
        var stack = new Grid();
        stack.Children.Add(shadow);
        stack.Children.Add(_card);
        _root.Children.Add(stack);
        Content = _root;

        _hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.SetBorderAndTitleBar(false, false);
            op.IsResizable = false;
            op.IsAlwaysOnTop = true;
        }
        Native.MakeOverlay(_hwnd, noActivate: true);
        // The notification was shown on a monitor with another scale: put the window back to the computed place.
        DpiGuard.Attach(_hwnd, () => PlacedRect);
        AppWindow.Show(false);
        Native.Cloak(_hwnd, true);

        _life = DispatcherQueue.CreateTimer();
        _life.IsRepeating = false;
        _life.Interval = life;
        _life.Tick += (_, _) => { if (!_hover && !_menuOpen) Dismiss(); else Restart(TimeSpan.FromSeconds(1.5)); };
    }

    private void Restart(TimeSpan after)
    {
        if (_closing) return;
        _life.Stop();
        _life.Interval = after;
        _life.Start();
    }

    /// <summary>"Do not disturb" menu under the gear; the chosen item changes the common notification setting and removes the notification.</summary>
    private void ShowDndMenu()
    {
        if (_closing || _menuOpen) return;
        Hint.HideNow();
        var dnd = Session.Config.DndUntilUtc is { } u && u > DateTime.UtcNow;
        var items = MainWindow.DndOptions().Select(o => new Look.MenuItem(o.Text, o.Off && !dnd, () =>
        {
            DndChosen?.Invoke(o.Until());
            Dismiss();
        })).ToList();
        items.Insert(0, new Look.MenuItem(L.T("settings.notifications.dnd"), false, () => { }) { Enabled = false });
        items.Insert(1, Look.MenuItem.Separator);
        var menu = Look.Menu(items, () =>
        {
            _menuOpen = false;
            StopOutsideWatch();
            Restart(TimeSpan.FromSeconds(1.5));
        });
        _menuOpen = true;
        _menu = menu;
        menu.ShowAt(_gear);
        StartOutsideWatch();
    }

    /// <summary>
    /// While the menu is open, a click outside the notification and menu (in another program, on the desktop, in the browser) removes
    /// the notification at once. The notification window is not active, so the menu does not learn of such clicks; we watch the mouse button.
    /// </summary>
    private void StartOutsideWatch()
    {
        _wasDown = Native.MouseButtonDown() || Native.RightButtonDown();
        _outside ??= DispatcherQueue.CreateTimer();
        _outside.Interval = TimeSpan.FromMilliseconds(30);
        _outside.Tick -= OnOutsideTick;
        _outside.Tick += OnOutsideTick;
        _outside.Start();
    }

    private void StopOutsideWatch() => _outside?.Stop();

    private void OnOutsideTick(Microsoft.UI.Dispatching.DispatcherQueueTimer t, object o)
    {
        var down = Native.MouseButtonDown() || Native.RightButtonDown();
        var pressed = down && !_wasDown;
        _wasDown = down;
        if (!pressed || _closing) return;
        var p = Native.Cursor();
        // Own window and the menu windows (their owner is the notification window) are not "outside".
        if (Native.BelongsTo(Native.RootWindowAt(p), _hwnd)) return;
        StopOutsideWatch();
        _menuOpen = false;
        Dismiss();
    }

    /// <summary>Where the window should be (null: not shown yet).</summary>
    private Native.RECT? PlacedRect => _placed && _monitor is { } m
        ? new Native.RECT { Left = _left, Top = _bottom - PixelHeight, Right = _left + (int)Math.Round((CardWidth + Margin * 2) * m.Scale), Bottom = _bottom }
        : null;

    private int Measure(double scale)
    {
        _root.Measure(new Windows.Foundation.Size(CardWidth + Margin * 2, double.PositiveInfinity));
        return (int)Math.Ceiling(_root.DesiredSize.Height * scale);
    }

    /// <summary>Shows the window above point <paramref name="bottom"/> at the right edge of the monitor work area.</summary>
    public void ShowAt(Native.Monitor m, int bottom)
    {
        _monitor = m;
        var w = (int)Math.Round((CardWidth + Margin * 2) * m.Scale);
        PixelHeight = Measure(m.Scale);
        _left = m.Work.Right - w;
        _bottom = bottom;
        _placed = true;
        Native.PlaceTopmost(_hwnd, _left, bottom - PixelHeight, w, PixelHeight);
        if (PlacedRect is { } placed) DpiGuard.Recheck(_hwnd, placed);
        Motion.SetOpacity(_card, 0);
        Motion.SetTranslation(_card, new System.Numerics.Vector3(24, 0, 0));
        Native.Cloak(_hwnd, false);
        var k = m.Scale;
        _glass?.Place(new Windows.Foundation.Rect(Margin * k, Margin * k, CardWidth * k, PixelHeight - 2 * Margin * k), 10 * k);
        _glass?.Fade(1, TimeSpan.FromMilliseconds(220));
        _glass?.Shift(new System.Numerics.Vector3((float)(24 * k), 0, 0), System.Numerics.Vector3.Zero, TimeSpan.FromMilliseconds(220));
        Motion.Fade(_card, 1, TimeSpan.FromMilliseconds(220));
        Motion.Translate(_card, System.Numerics.Vector3.Zero, TimeSpan.FromMilliseconds(220));
        Restart(_life.Interval);
    }

    /// <summary>Moves the window (when the notification under it left).</summary>
    public void MoveTo(int bottom)
    {
        if (_monitor == null) return;
        _bottom = bottom;
        Native.PlaceTopmost(_hwnd, _left, bottom - PixelHeight, (int)Math.Round((CardWidth + Margin * 2) * _monitor.Scale), PixelHeight);
    }

    public void Dismiss()
    {
        if (_closing) return;
        _closing = true;
        _life.Stop();
        StopOutsideWatch();
        _menu?.Hide(); // the menu leaves with the notification instead of hanging while it moves away
        _glass?.Fade(0, TimeSpan.FromMilliseconds(180));
        _glass?.Shift(System.Numerics.Vector3.Zero, new System.Numerics.Vector3((float)(24 * (_monitor?.Scale ?? 1)), 0, 0), TimeSpan.FromMilliseconds(180));
        Motion.Fade(_card, 0, TimeSpan.FromMilliseconds(180));
        Motion.Translate(_card, new System.Numerics.Vector3(24, 0, 0), TimeSpan.FromMilliseconds(180), () =>
        {
            try { Close(); } catch { /* already */ }
            Gone?.Invoke(this);
        });
    }

    public void CloseNow()
    {
        _closing = true;
        _life.Stop();
        StopOutsideWatch();
        try { Close(); } catch { /* already */ }
    }
}
