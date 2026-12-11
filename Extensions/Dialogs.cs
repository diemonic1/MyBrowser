using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Короткие окна-вопросы в оформлении программы (вместо MessageBox).</summary>
public static class Dialogs
{
    /// <summary>Сообщение с кнопкой «Понятно».</summary>
    public static void Info(Window? owner, string title, string text) => Choose(owner, title, text, "Понятно");

    /// <summary>Вопрос с кнопками; возвращает номер нажатой или -1 (отмена, Esc).</summary>
    public static int Choose(Window? owner, string title, string text, params string[] buttons)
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
        });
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
        if (buttons.Length > 1)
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
            WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen,
            Title = "MyBrowser",
        };
        if (owner is { IsVisible: true }) w.Owner = owner;
        stack = new StackPanel { Width = width };
        w.Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20, 16, 20, 16), Margin = new Thickness(16),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.55 },
            Child = stack,
        };
        w.MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border) try { w.DragMove(); } catch { /* отпустили */ } };
        w.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; try { w.DialogResult = false; } catch { w.Close(); } } };
        return w;
    }
}
