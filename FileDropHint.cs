using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MyBrowser;

/// <summary>
/// Подсказка «Открыть в …» у курсора, пока файлы тащат над иконкой приложения (на всплывающей или на боковой панели).
/// Показывает её опрос мыши в EdgeController (DragTick) — тот же, что открывает приложение по задержке.
/// Сами иконки файлы не принимают (курсор над ними — «нельзя»): если бы принимали, Windows рисовала бы над панелью
/// картинку перетаскивания (белый квадрат), загораживающую её. Курсор при перетаскивании задаёт программа, откуда
/// тащат, — поменять его нельзя, поэтому значок «откроется» — в самой подсказке.
/// Окно подсказки пропускает мышь и перетаскивание насквозь и стоит не под курсором.
/// </summary>
public static class FileDropHint
{
    /// <summary>Подсказка правее и ниже курсора — не под ним.</summary>
    private const int OffsetX = 18, OffsetY = 22;

    private static Window? _hint;
    private static System.Windows.Documents.Run? _app;
    private static bool _shown;

    /// <summary>Монитор, где подсказка появилась (перечитывается при каждом появлении, а не на каждое движение).</summary>
    private static Native.Monitor? _monitor;

    public static void Show(string app)
    {
        var w = _hint ??= Create();
        if (_app!.Text != app)
        {
            _app.Text = app;
            w.UpdateLayout();
        }
        if (!_shown)
        {
            _shown = true;
            w.BeginAnimation(UIElement.OpacityProperty, null);
            w.Opacity = 0;
            if (!w.IsVisible) w.Show();
            w.UpdateLayout();
            var p = Native.Cursor();
            _monitor = Native.Monitors().FirstOrDefault(x => x.Bounds.Contains(p));
            // Поверх всех окон поднимаем один раз, при появлении; дальше только двигаем — без борьбы за место в стопке окон.
            Place(w, raise: true);
            w.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            return;
        }
        Place(w, raise: false);
    }

    /// <summary>Над подсказкой появилось новое окно (попап открытого приложения): поднять её снова поверх.</summary>
    public static void Raise()
    {
        if (_shown && _hint != null) Place(_hint, raise: true);
    }

    public static void Hide()
    {
        if (!_shown || _hint == null) return;
        _shown = false;
        _hint.BeginAnimation(UIElement.OpacityProperty, null);
        _hint.Opacity = 0;
        _hint.Hide();
    }

    /// <summary>Рядом с курсором, в пределах его монитора (у правого или нижнего края — по другую сторону курсора).</summary>
    private static void Place(Window w, bool raise)
    {
        var p = Native.Cursor();
        var m = _monitor is { } known && known.Bounds.Contains(p) ? known : null;
        var scale = m?.Scale ?? 1;
        var width = (int)Math.Ceiling(w.ActualWidth * scale);
        var height = (int)Math.Ceiling(w.ActualHeight * scale);
        var x = p.X + (int)(OffsetX * scale);
        var y = p.Y + (int)(OffsetY * scale);
        if (m != null)
        {
            if (x + width > m.Bounds.Right) x = p.X - (int)(OffsetX * scale) - width;
            if (y + height > m.Bounds.Bottom) y = p.Y - (int)(OffsetY * scale) - height;
        }
        if (raise) Native.MoveTopmost(w, x, y);
        else Native.MoveOnly(w, x, y);
    }

    private static Window Create()
    {
        var text = (Brush)Application.Current.FindResource("TextBrush");
        _app = new System.Windows.Documents.Run { FontWeight = FontWeights.SemiBold };
        var label = new TextBlock { Foreground = text, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
        label.Inlines.Add(new System.Windows.Documents.Run("Открыть в "));
        label.Inlines.Add(_app);
        // Значок «откроется» — вместо курсора, который поменять нельзя.
        var icon = new TextBlock
        {
            Text = "", // OpenFile
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 13,
            Foreground = new SolidColorBrush(Color.FromRgb(0x6C, 0xB6, 0xFF)),
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(icon);
        row.Children.Add(label);

        var w = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            Focusable = false,
            IsHitTestVisible = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            Left = -10000,
            Top = -10000,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Content = new Border
            {
                // Как подсказки (ToolTip) в программе.
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 5, 10, 5),
                Child = row,
            },
        };
        w.SourceInitialized += (_, _) => Native.MakeClickThrough(w);
        return w;
    }
}
