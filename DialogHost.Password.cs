using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Окно пароля профиля (PasswordDialog WPF-версии): ввести пароль или задать новый (дважды).
public sealed partial class DialogHost
{
    /// <summary>Спрашивает пароль; <paramref name="check"/> возвращает текст ошибки или null, если подошёл (считается в фоне).</summary>
    public Task<string?> AskPassword(string heading, string hint, Func<string, string?> check) => PasswordInput(heading, hint, false, check);

    /// <summary>Спрашивает новый пароль дважды (не короче 4 символов).</summary>
    public Task<string?> AskNewPassword(string heading, string hint) => PasswordInput(heading, hint, true, null);

    private static PasswordBox PasswordField(Panel parent, string label)
    {
        parent.Children.Add(Label(label));
        var box = PasswordBoxOf();
        parent.Children.Add(new Border { Margin = new Thickness(0, 0, 0, 12), Child = box });
        return box;
    }

    /// <summary>Поле пароля в оформлении программы.</summary>
    internal static PasswordBox PasswordBoxOf()
    {
        var box = new PasswordBox { FontSize = 13, Padding = new Thickness(8, 6, 8, 6), CornerRadius = new CornerRadius(6), SelectionHighlightColor = Look.Brush(Look.SelectionColor) };
        var fill = new SolidColorBrush(Color.FromArgb(255, 0x12, 0x12, 0x12));
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            box.Resources["TextControlBackground" + state] = fill;
            box.Resources["TextControlBorderBrush" + state] = new SolidColorBrush(state == "Focused" ? Look.Muted : Look.Line2);
            box.Resources["TextControlForeground" + state] = new SolidColorBrush(Look.Text);
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1);
        return box;
    }

    private Task<string?> PasswordInput(string heading, string hint, bool isNew, Func<string, string?>? check)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(heading));
        if (hint.Length > 0)
            stack.Children.Add(new TextBlock
            {
                Text = hint, FontSize = 12.5, Margin = new Thickness(0, -6, 0, 14), TextWrapping = TextWrapping.Wrap,
                Foreground = new SolidColorBrush(Look.Muted), FontFamily = Look.UiFont,
            });
        var first = PasswordField(stack, isNew ? L.T("password.new") : L.T("password.password"));
        var second = isNew ? PasswordField(stack, L.T("password.again")) : null;
        var error = new TextBlock
        {
            FontSize = 12.5, Margin = new Thickness(0, -4, 0, 10), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE5, 0x48, 0x4D)), FontFamily = Look.UiFont,
        };
        stack.Children.Add(error);

        var busy = false;
        FrameworkElement submit = null!, cancel = null!;
        async void Submit()
        {
            if (busy) return;
            var text = first.Password;
            string? problem = null;
            if (second != null)
            {
                if (text.Length < 4) problem = L.T("password.too_short");
                else if (text != second.Password) problem = L.T("password.mismatch");
            }
            else if (text.Length == 0) problem = L.T("password.empty");
            if (problem == null && check != null)
            {
                // Проверка долгая (сотни тысяч повторов) — в фоне; окно не закрывается, пока она идёт.
                // Кнопки гаснут, окно не закрывается ни Esc, ни «Отменой» (как PasswordDialog WPF-версии).
                busy = true;
                first.IsEnabled = false;
                foreach (var b in new[] { submit, cancel }) { b.IsHitTestVisible = false; b.Opacity = 0.4; }
                try { problem = await Task.Run(() => check(text)); }
                catch (Exception ex) { Journal.Log(ex); problem = L.T("password.check_failed", ("error", ex.Message)); }
                finally
                {
                    first.IsEnabled = true;
                    busy = false;
                    foreach (var b in new[] { submit, cancel }) { b.IsHitTestVisible = true; b.Opacity = 1; }
                }
            }
            if (problem != null)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
                first.SelectAll();
                first.Focus(FocusState.Programmatic);
                return;
            }
            Finish(text, stack); // своё окно: за время проверки поверх могло встать другое
        }
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        submit = ButtonOf(isNew ? L.T("common.save") : L.T("password.sign_in_button"), true, Submit);
        cancel = ButtonOf(L.T("common.cancel"), false, () => { if (!busy) Finish(null, stack); });
        buttons.Children.Add(submit);
        buttons.Children.Add(cancel);
        stack.Children.Add(buttons);
        foreach (var box in new[] { first, second }.OfType<PasswordBox>())
            box.KeyDown += (_, e) =>
            {
                if (e.Key != VirtualKey.Enter) return;
                e.Handled = true;
                Submit();
            };
        _nextWidth = 420;
        return Run(stack, _ => { }, () => (object?)null, first, canCancel: () => !busy)
            .ContinueWith(t => t.Result as string, TaskScheduler.FromCurrentSynchronizationContext());
    }
}
