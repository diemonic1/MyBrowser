using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Короткие окна-вопросы в оформлении программы (вместо MessageBox).</summary>
public static class Dialogs
{
    /// <summary>Сообщение с кнопкой «Понятно».</summary>
    public static void Info(Window? owner, string title, string text) => Show(owner, title, text, ["Понятно"], false, null);

    /// <summary>Вопрос с кнопками и «Отмена»; возвращает номер нажатой или -1 (отмена, Esc).</summary>
    public static int Choose(Window? owner, string title, string text, params string[] buttons) =>
        Show(owner, title, text, buttons, true, null);

    /// <summary>Вопрос с одной кнопкой согласия и «Отмена»: true — согласились.</summary>
    public static bool Confirm(Window? owner, string title, string text, string ok) =>
        Show(owner, title, text, [ok], true, null) == 0;

    /// <summary>Вопрос с полем ввода: введённый текст или null (отмена, Esc).</summary>
    public static string? Prompt(Window? owner, string title, string text, string value)
    {
        var app = Application.Current;
        var box = new TextBox
        {
            Text = value, FontSize = 13, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 16),
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x12)), BorderThickness = new Thickness(1),
            Foreground = (Brush)app.FindResource("TextBrush"), CaretBrush = (Brush)app.FindResource("TextBrush"),
            BorderBrush = (Brush)app.FindResource("LineBrush"), SelectionBrush = (Brush)app.FindResource("AccentBrush"),
        };
        return Show(owner, title, text, ["ОК"], true, box) == 0 ? box.Text : null;
    }

    private static int Show(Window? owner, string title, string text, string[] buttons, bool withCancel, TextBox? input)
    {
        var w = Frame(owner, out var stack, 440);
        stack.Children.Add(new TextBlock
        {
            Text = title, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 10),
            Foreground = (Brush)w.FindResource("TextBrush"), TextWrapping = TextWrapping.Wrap,
        });
        stack.Children.Add(new TextBlock
        {
            Text = text, FontSize = 13, Margin = new Thickness(0, 0, 0, 16), LineHeight = 19,
            Foreground = (Brush)w.FindResource("MutedBrush"), TextWrapping = TextWrapping.Wrap,
            Visibility = string.IsNullOrEmpty(text) ? Visibility.Collapsed : Visibility.Visible,
        });
        if (input != null)
        {
            stack.Children.Add(input);
            w.Loaded += (_, _) => { input.Focus(); input.SelectAll(); };
        }
        var result = -1;
        var row = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right };
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i;
            var b = new Button
            {
                Style = (Style)w.FindResource(i == 0 ? "PrimaryButton" : "DialogButton"), Content = buttons[i],
                Margin = new Thickness(8, 0, 0, 0), IsDefault = i == 0,
            };
            b.Click += (_, _) => { result = index; w.DialogResult = true; };
            row.Children.Add(b);
        }
        if (withCancel)
        {
            var cancel = new Button { Style = (Style)w.FindResource("DialogButton"), Content = "Отмена", Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
            cancel.Click += (_, _) => w.DialogResult = false;
            row.Children.Add(cancel);
        }
        stack.Children.Add(row);
        w.ShowDialog();
        return result;
    }

    /// <summary>Окно без рамки со скруглённой карточкой (как у BookmarkDialog).</summary>
    public static Window Frame(Window? owner, out StackPanel stack, double width)
    {
        var w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize, ShowInTaskbar = false, SizeToContent = SizeToContent.WidthAndHeight,
            WindowStartupLocation = owner is { IsVisible: true } ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Title = "MyBrowser",
        };
        if (owner is { IsVisible: true }) w.Owner = owner;
        else
        {
            // Хозяина не видно (программа в трее): иначе окно-вопрос прячется за другими окнами без значка на панели задач,
            // а все окна программы ждут ответа — со стороны это выглядит как зависание.
            w.Topmost = true;
            w.ShowInTaskbar = true;
            w.Loaded += (_, _) => w.Activate();
        }
        stack = new StackPanel { Width = width };
        // Тень — у отдельной подложки под карточкой: наведение на кнопки и ввод текста не пересчитывают размытие.
        var bg = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E));
        var layers = new Grid();
        layers.Children.Add(new Border
        {
            Background = bg, CornerRadius = new CornerRadius(12), Margin = new Thickness(16),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.55 },
        });
        layers.Children.Add(new Border
        {
            Background = bg,
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20, 16, 20, 16), Margin = new Thickness(16),
            Child = stack,
        });
        w.Content = layers;
        w.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border) try { w.DragMove(); } catch { /* отпустили */ } };
        w.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; try { w.DialogResult = false; } catch { w.Close(); } } };
        return w;
    }
}
