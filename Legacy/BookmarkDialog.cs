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

    // ─────────── выбор иконки (у закладки в окне «Изменить») ───────────

    private WrapPanel? _icons;
    private TextBlock? _iconHint;
    private Border? _selected, _autoTile;
    private readonly Dictionary<int, Border> _iconTiles = new();

    /// <summary>Выбрана иконка — она закрепляется за адресом (null — не меняли или выбрали «Авто»).</summary>
    public byte[]? ChosenIcon { get; private set; }
    /// <summary>Выбрали «Авто»: иконка снова обновляется сама, со страниц сайта.</summary>
    public bool IconAuto { get; private set; }

    private void BuildIconPicker(Panel parent, bool pinned)
    {
        parent.Children.Add(new TextBlock
        {
            Text = "Иконка", FontSize = 12, Margin = new Thickness(0, 0, 0, 4), Foreground = (Brush)FindResource("MutedBrush"),
        });
        _icons = new WrapPanel { Margin = new Thickness(-3, 0, 0, 4) };
        parent.Children.Add(_icons);
        _iconHint = new TextBlock
        {
            Text = "Ищу иконки сайта…", FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12),
            Foreground = (Brush)FindResource("MutedBrush"),
        };
        parent.Children.Add(_iconHint);

        _autoTile = Tile(new TextBlock
        {
            Text = "Авто", FontSize = 12, Foreground = (Brush)FindResource("TextBrush"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        }, "", "Иконка обновляется сама — с открытых вами страниц сайта", () => { ChosenIcon = null; IconAuto = true; });
        var file = Tile(new TextBlock
        {
            Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 18, Foreground = (Brush)FindResource("MutedBrush"),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        }, "Файл", "Своя картинка с компьютера", null);
        file.MouseLeftButtonUp += (_, _) => PickFile();
        _icons.Children.Add(_autoTile);
        _icons.Children.Add(file);
        if (!pinned) Select(_autoTile);
    }

    /// <summary>Вариант иконки. <paramref name="current"/> — сейчас у закладки (выбран, если она закреплена).</summary>
    /// <returns>Плитка варианта (уже бывшая, если та же картинка пришла из другого источника); null — не картинка.</returns>
    public Border? AddIconChoice(byte[] png, string label, string tip, bool current = false, bool pinned = false)
    {
        if (_icons == null) return null;
        var h = new HashCode();
        h.AddBytes(png);
        var hash = h.ToHashCode();
        if (_iconTiles.TryGetValue(hash, out var same)) return same;
        ImageSource source;
        try { source = IconService.Decode(png); } catch { return null; }
        var image = new Image { Source = source, Width = 28, Height = 28, Stretch = Stretch.Uniform };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        var tile = Tile(image, label, tip, () => { ChosenIcon = png; IconAuto = false; });
        // «Авто» и «Файл» — в конце.
        _icons.Children.Insert(Math.Max(0, _icons.Children.Count - 2), tile);
        _iconTiles[hash] = tile;
        if (current && pinned) Select(tile);
        return tile;
    }

    /// <summary>Поиск закончен: подсказка, откуда ещё могут взяться иконки.</summary>
    public void IconSearchDone(string hint)
    {
        if (_iconHint != null) _iconHint.Text = hint;
    }

    private Border Tile(UIElement content, string label, string tip, Action? choose)
    {
        var stack = new StackPanel();
        var box = new Grid { Width = 34, Height = 34 };
        box.Children.Add(content);
        stack.Children.Add(box);
        stack.Children.Add(new TextBlock
        {
            Text = label, FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0),
            Foreground = (Brush)FindResource("MutedBrush"),
        });
        var tile = new Border
        {
            Child = stack, Width = 52, Padding = new Thickness(0, 6, 0, 4), Margin = new Thickness(3),
            CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1.5), BorderBrush = Brushes.Transparent,
            Background = new SolidColorBrush(Color.FromRgb(0x12, 0x12, 0x12)), Cursor = Cursors.Hand, ToolTip = tip,
        };
        if (choose != null)
            tile.MouseLeftButtonUp += (_, _) => { choose(); Select(tile); };
        return tile;
    }

    private void Select(Border tile)
    {
        if (_selected != null) _selected.BorderBrush = Brushes.Transparent;
        _selected = tile;
        tile.BorderBrush = (Brush)FindResource("AccentBrush");
    }

    private void PickFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Картинка для иконки", Filter = "Картинки|*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.gif" };
        if (dialog.ShowDialog(this) != true) return;
        byte[]? png = null;
        try { png = IconService.FromBytes(System.IO.File.ReadAllBytes(dialog.FileName))?.Png; }
        catch (Exception ex) { App.Log(ex); }
        if (png == null)
        {
            Dialogs.Info(this, "Картинка не открылась", "Этот файл не удалось прочитать как картинку. Попробуйте PNG.");
            return;
        }
        // Добавленная (или такая же, уже бывшая) картинка — выбрана.
        if (AddIconChoice(png, "Файл", System.IO.Path.GetFileName(dialog.FileName)) is not { } tile) return;
        ChosenIcon = png;
        IconAuto = false;
        Select(tile);
    }

    public BookmarkDialog(Window owner, string heading, string title, string? url, bool isFolder, bool canDelete = false,
        bool iconPicker = false, bool iconPinned = false)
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
        if (iconPicker && !isFolder) BuildIconPicker(stack, iconPinned);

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
