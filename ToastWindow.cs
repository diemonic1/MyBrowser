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
/// Окно одного уведомления у правого нижнего угла экрана (как ToastWindow WPF-версии). Не забирает фокус, само уходит через
/// заданное время (пока курсор над ним — ждёт). Щелчок — открыть приложение, крестик — закрыть. Шестерёнка раскрывает
/// строку «Не беспокоить» прямо на уведомлении.
/// </summary>
public sealed class ToastWindow : Window
{
    private const double CardWidth = 356, Margin = 12;
    private static readonly Color CardBg = Color.FromArgb(255, 0x2B, 0x2B, 0x2B);
    private static readonly Color Soft = Color.FromArgb(255, 0xA8, 0xA8, 0xA8);

    private readonly nint _hwnd;
    private readonly Grid _root;
    private readonly Border _card;
    private readonly StackPanel _extra = new() { Visibility = Visibility.Collapsed, Margin = new Thickness(0, 10, 0, 0) };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _life;
    private bool _closing, _hover, _placed;
    private Native.Monitor? _monitor;
    private int _bottom, _left;

    public event Action? Clicked;
    /// <summary>Уведомление ушло с экрана (по времени, крестиком или щелчком).</summary>
    public event Action<ToastWindow>? Gone;
    /// <summary>В строке шестерёнки выбрали, до какого времени не беспокоить.</summary>
    public event Action<DateTime?>? DndChosen;
    /// <summary>Высота изменилась (раскрыли строку шестерёнки) — стопка переставляется.</summary>
    public event Action? Resized;

    public bool IsClosing => _closing;
    /// <summary>Высота окна в пикселях экрана (после показа).</summary>
    public int PixelHeight { get; private set; }

    public ToastWindow(string app, Microsoft.UI.Xaml.Media.ImageSource? appIcon, string title, string body,
        Microsoft.UI.Xaml.Media.ImageSource? avatar, TimeSpan life)
    {
        Title = "MyBrowser — уведомление";
        SystemBackdrop = new TransparentTintBackdrop();

        var head = new Grid();
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var name = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (appIcon != null) name.Children.Add(new Image { Source = appIcon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0) });
        name.Children.Add(new TextBlock { Text = app, Foreground = new SolidColorBrush(Soft), FontSize = 13, FontFamily = Look.UiFont, VerticalAlignment = VerticalAlignment.Center });
        head.Children.Add(name);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(buttons, 1);
        var gear = Look.IconButton("", 24, 24, 11, "", ToggleExtra);
        var close = Look.IconButton("", 24, 24, 9, "", () => Dismiss());
        close.Margin = new Thickness(2, 0, 0, 0);
        buttons.Children.Add(gear);
        buttons.Children.Add(close);
        head.Children.Add(buttons);
        Hint.Attach(gear, "Отключить уведомления на время", this, HintSide.Above);
        Hint.Attach(close, "Закрыть", this, HintSide.Above);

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
        column.Children.Add(_extra);
        inner.Children.Add(column);
        inner.Tapped += (_, e) => { if (!e.Handled) { Clicked?.Invoke(); Dismiss(); } };
        inner.PointerEntered += (_, _) => _hover = true;
        inner.PointerExited += (_, _) => { _hover = false; Restart(TimeSpan.FromSeconds(1.5)); };

        var shadow = new Border { IsHitTestVisible = false };
        PanelShadow.Attach(shadow, 10, CardBg, 16, 0.45f, 2);
        _card = new Border
        {
            Background = new SolidColorBrush(CardBg), BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x3A)), BorderThickness = new Thickness(1),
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
        // Уведомление показали на мониторе с другим масштабом: окно — обратно на посчитанное место.
        DpiGuard.Attach(_hwnd, () => PlacedRect);
        AppWindow.Show(false);
        Native.Cloak(_hwnd, true);

        _life = DispatcherQueue.CreateTimer();
        _life.IsRepeating = false;
        _life.Interval = life;
        _life.Tick += (_, _) => { if (!_hover && _extra.Visibility != Visibility.Visible) Dismiss(); else Restart(TimeSpan.FromSeconds(1.5)); };
    }

    private void Restart(TimeSpan after)
    {
        if (_closing) return;
        _life.Stop();
        _life.Interval = after;
        _life.Start();
    }

    private void ToggleExtra()
    {
        if (_extra.Visibility == Visibility.Visible)
        {
            _extra.Visibility = Visibility.Collapsed;
            Relayout();
            return;
        }
        if (_extra.Children.Count == 0)
        {
            _extra.Children.Add(new TextBlock { Text = "Не беспокоить:", Foreground = new SolidColorBrush(Soft), FontSize = 12, FontFamily = Look.UiFont, Margin = new Thickness(0, 0, 0, 6) });
            var row = new StackPanel { Orientation = Orientation.Horizontal };
            foreach (var (text, until) in MainWindow.DndOptions())
            {
                if (until() == null) continue; // «Выкл.»: раз уведомление видно, режим и так выключен
                var label = new TextBlock { Text = text, FontSize = 12.5, Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont, VerticalAlignment = VerticalAlignment.Center };
                var chip = Look.Button(label, 10 + text.Length * 7.2, 26, "", () => { DndChosen?.Invoke(until()); Dismiss(); });
                chip.Margin = new Thickness(0, 0, 4, 0);
                row.Children.Add(chip);
            }
            _extra.Children.Add(row);
        }
        _extra.Visibility = Visibility.Visible;
        Relayout();
    }

    /// <summary>Содержимое изменилось: окно пересчитывает высоту, нижний край остаётся на месте.</summary>
    private void Relayout()
    {
        if (!_placed || _monitor == null) return;
        var h = Measure(_monitor.Scale);
        PixelHeight = h;
        Native.PlaceTopmost(_hwnd, _left, _bottom - h, (int)Math.Round((CardWidth + Margin * 2) * _monitor.Scale), h);
        Resized?.Invoke();
    }

    /// <summary>Где окно должно стоять (null — ещё не показано).</summary>
    private Native.RECT? PlacedRect => _placed && _monitor is { } m
        ? new Native.RECT { Left = _left, Top = _bottom - PixelHeight, Right = _left + (int)Math.Round((CardWidth + Margin * 2) * m.Scale), Bottom = _bottom }
        : null;

    private int Measure(double scale)
    {
        _root.Measure(new Windows.Foundation.Size(CardWidth + Margin * 2, double.PositiveInfinity));
        return (int)Math.Ceiling(_root.DesiredSize.Height * scale);
    }

    /// <summary>Показывает окно над точкой <paramref name="bottom"/> у правого края рабочей области монитора.</summary>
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
        Motion.Fade(_card, 1, TimeSpan.FromMilliseconds(220));
        Motion.Translate(_card, System.Numerics.Vector3.Zero, TimeSpan.FromMilliseconds(220));
        Restart(_life.Interval);
    }

    /// <summary>Переставляет окно (когда уведомление под ним ушло).</summary>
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
        Motion.Fade(_card, 0, TimeSpan.FromMilliseconds(180));
        Motion.Translate(_card, new System.Numerics.Vector3(24, 0, 0), TimeSpan.FromMilliseconds(180), () =>
        {
            try { Close(); } catch { /* уже */ }
            Gone?.Invoke(this);
        });
    }

    public void CloseNow()
    {
        _closing = true;
        _life.Stop();
        try { Close(); } catch { /* уже */ }
    }
}
