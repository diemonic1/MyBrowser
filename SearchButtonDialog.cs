using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MyBrowser;

/// <summary>Иконки кнопок поиска в строке адреса (и в настройках).</summary>
public static class SearchIcons
{
    private static readonly Dictionary<string, ImageSource?> Cache = new();

    /// <summary>Иконка кнопки размером <paramref name="size"/>: встроенный поиск — лупа, иначе картинка или буква.</summary>
    public static FrameworkElement Create(SearchButton b, double size)
    {
        if (b.Builtin)
        {
            var arrow = new TextBlock
            {
                Text = "", FontSize = size * 0.85, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            arrow.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            arrow.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            return arrow;
        }
        if (Image(b.Icon) is { } src)
        {
            var img = new Image { Source = src, Width = size, Height = size, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }
        var name = b.Name.Length > 0 ? b.Name : UrlUtil.HostOf(b.Url);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(Color.FromRgb(0x4A, 0x4A, 0x52)),
            Child = new TextBlock
            {
                Text = name.Length > 0 ? char.ToUpperInvariant(name[0]).ToString() : "?", FontSize = size * 0.6,
                FontWeight = FontWeights.SemiBold, Foreground = Brushes.White,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    public static ImageSource? Image(string? icon)
    {
        if (string.IsNullOrEmpty(icon)) return null;
        if (Cache.TryGetValue(icon, out var cached)) return cached;
        ImageSource? result = null;
        try
        {
            if (icon.StartsWith("res:"))
                result = new BitmapImage(new Uri($"pack://application:,,,/Assets/search-{icon[4..]}.png"));
            else if (icon.StartsWith("data:") && icon.IndexOf("base64,", StringComparison.Ordinal) is var i and >= 0)
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.StreamSource = new MemoryStream(Convert.FromBase64String(icon[(i + 7)..]));
                bmp.EndInit();
                bmp.Freeze();
                result = bmp;
            }
        }
        catch (Exception ex) { App.Log(ex); }
        return Cache[icon] = result;
    }

    /// <summary>Своя картинка для кнопки: файл, уменьшенный до <paramref name="max"/> пикселей, как PNG в data-адресе (хранится в настройках).</summary>
    public static string? FromFile(string file, int max = 64)
    {
        var src = new BitmapImage();
        src.BeginInit();
        src.CacheOption = BitmapCacheOption.OnLoad;
        src.UriSource = new Uri(file);
        src.EndInit();
        var scale = Math.Min(1, (double)max / Math.Max(src.PixelWidth, src.PixelHeight));
        BitmapSource bmp = scale < 1 ? new TransformedBitmap(src, new ScaleTransform(scale, scale)) : src;
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var ms = new MemoryStream();
        enc.Save(ms);
        return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
    }
}

/// <summary>Окно «Кнопка поиска»: название, подсказка, адрес поиска и иконка. Возвращает true, если нажали «Сохранить».</summary>
public sealed class SearchButtonDialog : Window
{
    private readonly SearchButton _b;
    private readonly TextBox _name;
    private readonly TextBox _hint;
    private readonly TextBox? _url;
    private readonly Border _preview = new() { Width = 28, Height = 28, Margin = new Thickness(0, 0, 12, 0) };

    /// <summary>Изменённая копия кнопки (после «Сохранить»).</summary>
    public SearchButton Result => _b;

    public SearchButtonDialog(Window? owner, SearchButton button, bool isNew)
    {
        _b = button.Copy();
        Owner = owner;
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        WindowStartupLocation = owner != null ? WindowStartupLocation.CenterOwner : WindowStartupLocation.CenterScreen;

        var stack = new StackPanel { Width = 440 };
        stack.Children.Add(new TextBlock
        {
            Text = isNew ? "Новая кнопка поиска" : "Кнопка поиска", FontSize = 16, FontWeight = FontWeights.SemiBold,
            Margin = new Thickness(0, 0, 0, 14), Foreground = (Brush)FindResource("TextBrush"),
        });
        _name = Field(stack, "Название", _b.Name);
        _hint = Field(stack, "Подсказка при наведении", _b.Hint);
        if (!_b.Builtin)
        {
            _url = Field(stack, "Адрес поиска — {q} заменится запросом, например https://site.com/search?q={q}", _b.Url);
            _url.LostKeyboardFocus += (_, _) => Redraw();

            Label(stack, "Иконка");
            var icons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 0, 12) };
            icons.Children.Add(_preview);
            var pick = new Button { Style = (Style)FindResource("DialogButton"), Content = "Своя картинка…" };
            pick.Click += (_, _) =>
            {
                var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Картинка для кнопки", Filter = "Картинки|*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.gif" };
                if (dialog.ShowDialog(this) != true) return;
                try { _b.Icon = SearchIcons.FromFile(dialog.FileName); Redraw(); }
                catch (Exception ex) { App.Log(ex); }
            };
            var none = new Button { Style = (Style)FindResource("DialogButton"), Content = "Без картинки", Margin = new Thickness(8, 0, 0, 0) };
            none.Click += (_, _) => { _b.Icon = null; Redraw(); };
            icons.Children.Add(pick);
            icons.Children.Add(none);
            stack.Children.Add(icons);
            Redraw();
        }

        var buttons = new DockPanel { Margin = new Thickness(0, 8, 0, 0), LastChildFill = false };
        var save = new Button { Style = (Style)FindResource("DialogButton"), Content = "Сохранить", IsDefault = true };
        save.Click += (_, _) =>
        {
            if (_url != null)
            {
                var url = UrlUtil.TryNormalizeSite(_url.Text.Trim().Replace("{q}", "QQQ"))?.Replace("QQQ", "{q}");
                if (url == null) { _url.BorderBrush = (Brush)FindResource("DangerBrush"); _url.Focus(); return; }
                _b.Url = url;
            }
            _b.Name = _name.Text.Trim();
            if (_b.Name.Length == 0) _b.Name = _b.Builtin ? "Поиск" : UrlUtil.HostOf(_b.Url);
            _b.Hint = _hint.Text.Trim();
            if (_b.Hint.Length == 0) _b.Hint = _b.Name;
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
        Loaded += (_, _) => { _name.Focus(); _name.SelectAll(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) DialogResult = false; };
    }

    private void Redraw()
    {
        if (_url != null) _b.Url = _url.Text.Trim();
        _preview.Child = SearchIcons.Create(_b, 24);
    }

    private void Label(Panel parent, string text) => parent.Children.Add(new TextBlock
    {
        Text = text, FontSize = 12, Margin = new Thickness(0, 0, 0, 4), TextWrapping = TextWrapping.Wrap,
        Foreground = (Brush)FindResource("MutedBrush"),
    });

    private TextBox Field(Panel parent, string label, string value)
    {
        Label(parent, label);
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
