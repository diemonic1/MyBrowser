using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Окно ввода пароля профиля (в стиле окна закладки): ввести пароль или задать новый (дважды).</summary>
public sealed class PasswordDialog : Window
{
    private readonly PasswordBox _first;
    private readonly PasswordBox? _second;
    private readonly TextBlock _error;
    private readonly Func<string, string?>? _check;
    private Button _ok = null!;
    private Button _cancel = null!;
    /// <summary>Идёт проверка пароля (она долгая — сотни тысяч повторов): окно не закрывается, кнопки выключены.</summary>
    private bool _busy;

    public string Password { get; private set; } = "";

    private PasswordDialog(Window? owner, string heading, string hint, bool isNew, Func<string, string?>? check)
    {
        _check = check;
        if (owner is { IsVisible: true }) { Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else { WindowStartupLocation = WindowStartupLocation.CenterScreen; Topmost = true; }
        Title = heading;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = Owner == null;
        SizeToContent = SizeToContent.WidthAndHeight;

        var stack = new StackPanel { Width = 380 };
        stack.Children.Add(new TextBlock
        {
            Text = heading, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 6),
            Foreground = (Brush)FindResource("TextBrush"), TextWrapping = TextWrapping.Wrap,
        });
        if (hint.Length > 0)
            stack.Children.Add(new TextBlock
            {
                Text = hint, FontSize = 12.5, Margin = new Thickness(0, 0, 0, 14), TextWrapping = TextWrapping.Wrap,
                Foreground = (Brush)FindResource("MutedBrush"),
            });

        _first = Field(stack, isNew ? "Новый пароль" : "Пароль");
        if (isNew) _second = Field(stack, "Ещё раз");
        _error = new TextBlock
        {
            FontSize = 12.5, Margin = new Thickness(0, -4, 0, 10), TextWrapping = TextWrapping.Wrap,
            Foreground = (Brush)FindResource("DangerBrush"), Visibility = Visibility.Collapsed,
        };
        stack.Children.Add(_error);

        var buttons = new DockPanel { Margin = new Thickness(0, 4, 0, 0), LastChildFill = false };
        var ok = _ok = new Button { Style = (Style)FindResource("DialogButton"), Content = isNew ? "Сохранить" : "Войти", IsDefault = true };
        ok.Click += (_, _) => Submit();
        var cancel = _cancel = new Button { Style = (Style)FindResource("DialogButton"), Content = "Отмена", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(ok, Dock.Right);
        buttons.Children.Add(cancel);
        buttons.Children.Add(ok);
        stack.Children.Add(buttons);

        Content = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(20, 16, 20, 16),
            Margin = new Thickness(16),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 3, Opacity = 0.55 },
            Child = stack,
        };
        MouseLeftButtonDown += (_, e) => { if (e.OriginalSource is Border) DragMove(); };
        Loaded += (_, _) => { Activate(); _first.Focus(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape && !_busy) DialogResult = false; };
        Closing += (_, e) => { if (_busy) e.Cancel = true; };
    }

    private async void Submit()
    {
        if (_busy) return;
        var text = _first.Password;
        string? error = null;
        if (_second != null)
        {
            if (text.Length < 4) error = "Пароль — не короче 4 символов.";
            else if (text != _second.Password) error = "Пароли не совпадают.";
        }
        else if (text.Length == 0) error = "Введите пароль.";
        if (error == null && _check != null)
        {
            // Проверка — в фоне: окно и программа не замирают на время расчёта ключа.
            _busy = true;
            _ok.IsEnabled = _cancel.IsEnabled = _first.IsEnabled = false;
            Mouse.OverrideCursor = Cursors.Wait;
            try { error = await Task.Run(() => _check(text)); }
            catch (Exception ex) { App.Log(ex); error = "Не удалось проверить пароль: " + ex.Message; }
            finally
            {
                Mouse.OverrideCursor = null;
                _ok.IsEnabled = _cancel.IsEnabled = _first.IsEnabled = true;
                _busy = false;
            }
        }
        if (error != null)
        {
            _error.Text = error;
            _error.Visibility = Visibility.Visible;
            _first.SelectAll();
            _first.Focus();
            return;
        }
        Password = text;
        DialogResult = true;
    }

    private PasswordBox Field(Panel parent, string label)
    {
        parent.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12, Margin = new Thickness(0, 0, 0, 4),
            Foreground = (Brush)FindResource("MutedBrush"),
        });
        var box = new PasswordBox
        {
            FontSize = 13, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 12),
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x12)),
            Foreground = (Brush)FindResource("TextBrush"),
            CaretBrush = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"),
            SelectionBrush = (Brush)FindResource("AccentBrush"),
            BorderThickness = new Thickness(1),
        };
        parent.Children.Add(box);
        return box;
    }

    /// <summary>Спрашивает пароль; <paramref name="check"/> возвращает текст ошибки или null, если пароль подошёл.</summary>
    public static string? Ask(Window? owner, string heading, string hint, Func<string, string?> check)
    {
        var d = new PasswordDialog(owner, heading, hint, isNew: false, check);
        return d.ShowDialog() == true ? d.Password : null;
    }

    /// <summary>Спрашивает новый пароль дважды.</summary>
    public static string? AskNew(Window? owner, string heading, string hint)
    {
        var d = new PasswordDialog(owner, heading, hint, isNew: true, null);
        return d.ShowDialog() == true ? d.Password : null;
    }
}
