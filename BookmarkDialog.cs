using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Окно «Закладка» / «Папка»: название и адрес. Возвращает true, если нажали «Сохранить».</summary>
public sealed class BookmarkDialog : Window
{
    private readonly TextBox _title;
    private readonly TextBox? _url;

    public string BookmarkTitle => _title.Text.Trim();
    public string? BookmarkUrl => _url?.Text.Trim();

    /// <summary>Нажали «Удалить» (кнопка есть, только если <c>canDelete</c>).</summary>
    public bool DeleteRequested { get; private set; }

    public BookmarkDialog(Window owner, string heading, string title, string? url, bool isFolder, bool canDelete = false)
    {
        Owner = owner;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;

        var stack = new StackPanel { Width = 420 };
        stack.Children.Add(new TextBlock
        {
            Text = heading, FontSize = 16, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 14),
            Foreground = (Brush)FindResource("TextBrush"),
        });

        _title = Field(stack, "Название", title);
        if (!isFolder) _url = Field(stack, "Адрес", url ?? "");

        var buttons = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
        if (canDelete)
        {
            var delete = new Button { Style = (Style)FindResource("DialogButton"), Content = "Удалить" };
            delete.Click += (_, _) => { DeleteRequested = true; DialogResult = false; };
            DockPanel.SetDock(delete, Dock.Left);
            buttons.Children.Add(delete);
        }
        var save = new Button { Style = (Style)FindResource("DialogButton"), Content = "Сохранить", IsDefault = true };
        save.Click += (_, _) =>
        {
            if (BookmarkTitle.Length == 0 && isFolder) { _title.Focus(); return; }
            if (_url != null && UrlUtil.NormalizeAddress(_url.Text.Trim()) is not { Length: > 0 }) { _url.Focus(); return; }
            DialogResult = true;
        };
        var cancel = new Button { Style = (Style)FindResource("DialogButton"), Content = "Отмена", IsCancel = true, Margin = new Thickness(8, 0, 0, 0) };
        DockPanel.SetDock(cancel, Dock.Right);
        DockPanel.SetDock(save, Dock.Right);
        buttons.Children.Add(cancel);
        buttons.Children.Add(save);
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
        // Окно тянут только за свою подложку: рамки внутри полей ввода тоже Border, но за них не тянуть.
        MouseLeftButtonDown += (_, e) => { if (ReferenceEquals(e.OriginalSource, Content)) DragMove(); };
        Loaded += (_, _) => { _title.Focus(); _title.SelectAll(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) DialogResult = false; };
    }

    private TextBox Field(Panel parent, string label, string value)
    {
        parent.Children.Add(new TextBlock
        {
            Text = label, FontSize = 12, Margin = new Thickness(0, 0, 0, 4),
            Foreground = (Brush)FindResource("MutedBrush"),
        });
        var box = new TextBox
        {
            Text = value, FontSize = 13, Padding = new Thickness(8, 6, 8, 6), Margin = new Thickness(0, 0, 0, 12),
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
}
