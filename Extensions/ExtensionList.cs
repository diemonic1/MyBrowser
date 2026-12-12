using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>
/// Строки списка расширений: профессиональный вид (как в D!EMONIC Extension Manager) — в менеджере и в настройках,
/// компактный (как в Яндекс Браузере) — в менеджере.
/// </summary>
public static class ExtensionList
{
    public static readonly Brush Bg = Brush(0x1F, 0x1F, 0x1F);
    public static readonly Brush RowBg = Brush(0x27, 0x27, 0x27);
    public static readonly Brush RowHover = Brush(0x32, 0x32, 0x32);
    public static readonly Brush ButtonBg = Brush(0x3A, 0x3A, 0x3A);
    public static readonly Brush ButtonHover = Brush(0x4A, 0x4A, 0x4A);
    public static readonly Brush DevBadge = Brush(0x8D, 0x23, 0x59);
    public static readonly Brush ToggleOn = Brush(0x07, 0x7B, 0x10);
    public static readonly Brush ToggleOff = Brush(0x55, 0x55, 0x55);
    public static readonly Brush Text = Brush(0xE8, 0xE8, 0xE8);
    public static readonly Brush Muted = Brush(0x9A, 0x9A, 0x9A);
    public static readonly Brush Divider = Brush(0x3A, 0x3A, 0x3A);

    private static SolidColorBrush Brush(byte r, byte g, byte b)
    {
        var br = new SolidColorBrush(Color.FromRgb(r, g, b));
        br.Freeze();
        return br;
    }

    /// <summary>Что делать с окном, где лежит список, пока открыт вопрос (попап менеджера не должен закрыться).</summary>
    public sealed class Context
    {
        public Window? Owner { get; init; }
        /// <summary>Выполнить действие с окном-вопросом (менеджер на это время не закрывается сам).</summary>
        public Func<Func<Task>, Task> Modal { get; init; } = f => f();
        /// <summary>Перед тем как открыть попап расширения или карточку (менеджер закрывается).</summary>
        public Action BeforeLeave { get; init; } = () => { };
        /// <summary>Карточка «i»: по умолчанию — над окном браузера; менеджер показывает её над собой и не закрывается.</summary>
        public Action<ExtensionEntry> ShowInfo { get; init; } = e => ExtensionInfoCard.Show(e, ExtensionsHub.ActiveWindow());
        public bool ShowNumbers { get; init; } = true;
    }

    /// <summary>Закрепить/открепить; сообщение «закреплено уже 10» — как окно-вопрос, чтобы менеджер не закрылся под ним.</summary>
    private static void TogglePin(ExtensionEntry e, Context ctx) =>
        _ = ctx.Modal(() => { ExtensionsHub.TogglePinWithMessage(e.Id, ctx.Owner); return Task.CompletedTask; });

    // ───────────────────────────── весь список ─────────────────────────────

    public static Panel Build(bool pro, Context ctx, string? filter = null)
    {
        var panel = new StackPanel();
        var sections = ExtensionsHub.Sections(filter);
        var number = 0;
        for (var s = 0; s < sections.Count; s++)
        {
            var (title, items) = sections[s];
            if (title != null) panel.Children.Add(SectionLine(title, pro, first: s == 0));
            else if (s > 0) panel.Children.Add(new Border { Height = 1, Background = Divider, Margin = new Thickness(6, pro ? 6 : 4, 6, pro ? 10 : 6) });
            foreach (var e in items)
            {
                number++;
                panel.Children.Add(pro ? ProRow(e, number, ctx) : CompactRow(e, ctx));
            }
        }
        if (number == 0)
            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(filter) ? "Расширений пока нет. Добавьте из Chrome Web Store или загрузите распакованное." : "Ничего не нашлось.",
                Foreground = Muted, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 12, 8, 12),
                HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            });
        return panel;
    }

    /// <summary>Разделитель групп: линия, посередине которой мелко написано название группы.</summary>
    private static FrameworkElement SectionLine(string title, bool pro, bool first)
    {
        var grid = new Grid { Margin = new Thickness(6, first ? 2 : (pro ? 6 : 4), 6, pro ? 8 : 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        var left = new Border { Height = 1, Background = Divider, VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock
        {
            Text = title, Foreground = Muted, FontSize = 10.5, Margin = new Thickness(10, 0, 10, 1), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260,
        };
        var right = new Border { Height = 1, Background = Divider, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(text);
        grid.Children.Add(right);
        return grid;
    }

    // ───────────────────────────── строки ─────────────────────────────

    private static Border RowFrame(UIElement child, double height, Thickness padding, Thickness margin)
    {
        var row = new Border
        {
            Background = RowBg, CornerRadius = new CornerRadius(10), MinHeight = height, Padding = padding, Margin = margin,
            Child = child, Cursor = Cursors.Hand,
        };
        row.MouseEnter += (_, _) => row.Background = RowHover;
        row.MouseLeave += (_, _) => row.Background = RowBg;
        return row;
    }

    private static FrameworkElement IconOf(ExtensionEntry e, double size)
    {
        var src = ExtensionsHub.Icon(e, (int)Math.Max(16, size * 2));
        if (src != null)
        {
            var img = new Image { Source = src, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            return img;
        }
        var name = ExtensionsHub.DisplayName(e);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 4), Background = ButtonBg, VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?", Foreground = Text, FontSize = size * 0.5, FontWeight = FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    public static Button SmallButton(object glyph, string tip, Action click, double fontSize = 13)
    {
        var b = new Button
        {
            Content = glyph, ToolTip = tip, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = fontSize, Foreground = Text,
            Cursor = Cursors.Hand, Focusable = false, Margin = new Thickness(4, 0, 0, 0),
            Template = ButtonTemplate(),
        };
        b.Click += (_, ev) => { ev.Handled = true; click(); };
        return b;
    }

    private static ControlTemplate? _buttonTemplate;

    private static ControlTemplate ButtonTemplate()
    {
        if (_buttonTemplate != null) return _buttonTemplate;
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetValue(Border.BackgroundProperty, ButtonBg);
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        bd.SetValue(FrameworkElement.WidthProperty, 30.0);
        bd.SetValue(FrameworkElement.HeightProperty, 28.0);
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        t.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, ButtonHover, "Bd"));
        t.Triggers.Add(hover);
        var off = new Trigger { Property = UIElement.IsEnabledProperty, Value = false };
        off.Setters.Add(new Setter(UIElement.OpacityProperty, 0.35));
        t.Triggers.Add(off);
        t.Seal();
        return _buttonTemplate = t;
    }

    /// <summary>Переключатель вкл/выкл (зелёный, как в Extension Manager).</summary>
    public static FrameworkElement Toggle(bool on, Action<bool> set)
    {
        var knob = new Border { Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = Brushes.White, HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = new Thickness(3, 0, 3, 0) };
        var track = new Border
        {
            Width = 36, Height = 20, CornerRadius = new CornerRadius(10), Background = on ? ToggleOn : ToggleOff, Child = knob,
            Cursor = Cursors.Hand, Margin = new Thickness(10, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
            ToolTip = on ? "Выключить" : "Включить",
        };
        track.MouseLeftButtonDown += (_, e) => e.Handled = true;
        track.MouseLeftButtonUp += (_, e) =>
        {
            e.Handled = true;
            on = !on;
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            track.Background = on ? ToggleOn : ToggleOff;
            set(on);
        };
        return track;
    }

    private static FrameworkElement DevMark() => new Border
    {
        Background = DevBadge, CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 1, 6, 2), Margin = new Thickness(8, 0, 0, 0),
        VerticalAlignment = VerticalAlignment.Center,
        Child = new TextBlock { Text = "dev", Foreground = Brushes.White, FontSize = 11, FontWeight = FontWeights.SemiBold },
        ToolTip = "Распакованное расширение: правки в его папке подхватываются сами",
    };

    /// <summary>Иголка: контур — не закреплено; закреплено — залитая (заливка и поверх контур, иначе у залитой нет палочки).</summary>
    public static object PinGlyph(bool pinned)
    {
        if (!pinned) return "\uE718";
        var g = new Grid();
        g.Children.Add(new TextBlock { Text = "\uE841" });
        g.Children.Add(new TextBlock { Text = "\uE718" });
        return g;
    }

    /// <summary>Строка профессионального вида: номер, значок, имя, версия, dev, кнопки и переключатель.</summary>
    public static FrameworkElement ProRow(ExtensionEntry e, int number, Context ctx)
    {
        var enabled = ExtensionsHub.IsEnabled(e.Id);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var col = 0;
        if (ctx.ShowNumbers)
        {
            var num = new TextBlock { Text = number.ToString(), Foreground = Muted, FontSize = 11, MinWidth = 22, VerticalAlignment = VerticalAlignment.Center, TextAlignment = TextAlignment.Right, Margin = new Thickness(0, 0, 10, 0) };
            Grid.SetColumn(num, col);
            grid.Children.Add(num);
        }
        col++;
        var icon = IconOf(e, 30);
        icon.Margin = new Thickness(0, 0, 12, 0);
        icon.Opacity = enabled ? 1 : 0.5;
        Grid.SetColumn(icon, col++);
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Opacity = enabled ? 1 : 0.6 };
        var nameRow = new StackPanel { Orientation = Orientation.Horizontal };
        nameRow.Children.Add(new TextBlock { Text = ExtensionsHub.DisplayName(e), Foreground = Text, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
        if (e.IsDev) nameRow.Children.Add(DevMark());
        text.Children.Add(nameRow);
        text.Children.Add(new TextBlock { Text = "Версия " + e.Version, Foreground = Muted, FontSize = 11, Margin = new Thickness(0, 2, 0, 0) });
        Grid.SetColumn(text, col++);
        grid.Children.Add(text);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var pinned = ExtensionsHub.IsPinned(e.Id);
        buttons.Children.Add(SmallButton(PinGlyph(pinned), pinned ? "Открепить от панели" : "Закрепить на панели у строки адреса",
            () => TogglePin(e, ctx)));
        buttons.Children.Add(SmallButton("", "О расширении", () => ctx.ShowInfo(e)));
        var options = SmallButton("", "Параметры расширения", () => { ctx.BeforeLeave(); ExtensionsHub.OpenOptions(e.Id); });
        options.IsEnabled = enabled && ExtensionsHub.HasOptions(e);
        buttons.Children.Add(options);
        Button? download = null;
        download = SmallButton("", "Скачать (CRX или ZIP)", () => DownloadMenu(e, download!, ctx));
        buttons.Children.Add(download);
        buttons.Children.Add(Toggle(enabled, on => _ = ExtensionsHub.SetEnabledAsync(e.Id, on)));
        Grid.SetColumn(buttons, col);
        grid.Children.Add(buttons);

        var row = RowFrame(grid, 50, new Thickness(10, 8, 10, 8), new Thickness(0, 0, 0, 6));
        row.ToolTip = enabled ? (ExtensionsHub.HasPopup(e) ? "Открыть" : null) : "Выключено";
        row.MouseLeftButtonUp += (_, ev) =>
        {
            if (ev.Handled || !enabled) return;
            ctx.BeforeLeave();
            ExtensionsHub.OpenExtensionPopup(e.Id, null);
        };
        row.MouseRightButtonUp += (_, ev) => { ev.Handled = true; MoreMenu(e, row, ctx); };
        return row;
    }

    /// <summary>
    /// Строка компактного вида: значок и имя на всю ширину; иголка и «⋯» появляются поверх конца строки при наведении
    /// (иголка закреплённого видна всегда).
    /// </summary>
    public static FrameworkElement CompactRow(ExtensionEntry e, Context ctx)
    {
        var enabled = ExtensionsHub.IsEnabled(e.Id);
        var pinned = ExtensionsHub.IsPinned(e.Id);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = IconOf(e, 20);
        icon.Margin = new Thickness(0, 0, 10, 0);
        icon.Opacity = enabled ? 1 : 0.45;
        grid.Children.Add(icon);

        // Имя и плашки: имя сокращается многоточием только если не помещается вместе с плашками.
        var name = new TextBlock { Text = ExtensionsHub.DisplayName(e), Foreground = Text, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
        var marks = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (e.IsDev) marks.Children.Add(DevMark());
        if (!enabled) marks.Children.Add(new TextBlock { Text = "выключено", Foreground = Muted, FontSize = 11, Margin = new Thickness(8, 1, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        var line = new Grid { Opacity = enabled ? 1 : 0.55, VerticalAlignment = VerticalAlignment.Center, ClipToBounds = true };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(name);
        Grid.SetColumn(marks, 1);
        line.Children.Add(marks);
        line.SizeChanged += (_, _) =>
        {
            marks.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            name.MaxWidth = Math.Max(20, line.ActualWidth - marks.DesiredSize.Width);
        };
        Grid.SetColumn(line, 1);
        grid.Children.Add(line);

        // Кнопки — поверх конца строки, на фоне строки (слева — плавный переход, чтобы текст не обрывался резко).
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var pin = FlatButton(PinGlyph(pinned), pinned ? "Открепить" : "Закрепить", () => TogglePin(e, ctx));
        Button? more = null;
        more = FlatButton("\uE712", "Ещё", () => MoreMenu(e, more!, ctx));
        buttons.Children.Add(pin);
        buttons.Children.Add(more);
        var cover = new Border { Child = buttons, Padding = new Thickness(0, 0, 0, 0) };
        var fade = new Border { Width = 18 };
        var overlay = new DockPanel { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, -4, -6, -4) };
        DockPanel.SetDock(fade, Dock.Left);
        overlay.Children.Add(fade);
        overlay.Children.Add(cover);
        Grid.SetColumn(overlay, 1);
        grid.Children.Add(overlay);

        var row = RowFrame(grid, 38, new Thickness(10, 4, 6, 4), new Thickness(0, 0, 0, 2));
        void Paint(bool hover)
        {
            var bg = hover ? RowHover : Bg;
            row.Background = hover ? RowHover : Brushes.Transparent;
            cover.Background = bg;
            var c = ((SolidColorBrush)bg).Color;
            fade.Background = new LinearGradientBrush(Color.FromArgb(0, c.R, c.G, c.B), c, 0);
            more.Visibility = hover ? Visibility.Visible : Visibility.Collapsed;
            overlay.Visibility = hover || pinned ? Visibility.Visible : Visibility.Collapsed;
        }
        Paint(false);
        row.MouseEnter += (_, _) => Paint(true);
        row.MouseLeave += (_, _) => Paint(false);
        row.MouseLeftButtonUp += (_, ev) =>
        {
            if (ev.Handled) return;
            if (!enabled) { _ = ExtensionsHub.SetEnabledAsync(e.Id, true); return; }
            ctx.BeforeLeave();
            ExtensionsHub.OpenExtensionPopup(e.Id, null);
        };
        row.MouseRightButtonUp += (_, ev) => { ev.Handled = true; MoreMenu(e, row, ctx); };
        return row;
    }

    private static Button FlatButton(object glyph, string tip, Action click)
    {
        var b = new Button
        {
            Content = glyph, ToolTip = tip, FontFamily = new FontFamily("Segoe MDL2 Assets"), FontSize = 13, Foreground = Text,
            Width = 30, Height = 28, Cursor = Cursors.Hand, Focusable = false, Margin = new Thickness(2, 0, 0, 0),
        };
        var t = new ControlTemplate(typeof(Button));
        var bd = new FrameworkElementFactory(typeof(Border), "Bd");
        bd.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        bd.SetValue(Border.CornerRadiusProperty, new CornerRadius(7));
        var cp = new FrameworkElementFactory(typeof(ContentPresenter));
        cp.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        cp.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        bd.AppendChild(cp);
        t.VisualTree = bd;
        var hover = new Trigger { Property = UIElement.IsMouseOverProperty, Value = true };
        hover.Setters.Add(new Setter(Border.BackgroundProperty, ButtonBg, "Bd"));
        t.Triggers.Add(hover);
        b.Template = t;
        b.Click += (_, ev) => { ev.Handled = true; click(); };
        return b;
    }

    // ───────────────────────────── меню ─────────────────────────────

    private static MenuItem Item(string header, Action click, bool enabled = true)
    {
        var m = new MenuItem { Header = header, IsEnabled = enabled };
        m.Click += (_, _) => click();
        return m;
    }

    private static void DownloadMenu(ExtensionEntry e, FrameworkElement target, Context ctx)
    {
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        menu.Items.Add(Item("Скачать CRX", () => _ = ctx.Modal(() => ExtensionsHub.DownloadPackageAsync(e, true, ctx.Owner))));
        menu.Items.Add(Item("Скачать ZIP", () => _ = ctx.Modal(() => ExtensionsHub.DownloadPackageAsync(e, false, ctx.Owner))));
        menu.IsOpen = true;
    }

    /// <summary>Меню «⋯» (и правая кнопка по строке): включить/выключить, параметры, о расширении, удалить.</summary>
    public static void MoreMenu(ExtensionEntry e, FrameworkElement target, Context ctx)
    {
        var enabled = ExtensionsHub.IsEnabled(e.Id);
        var pinned = ExtensionsHub.IsPinned(e.Id);
        var menu = new ContextMenu { PlacementTarget = target, Placement = PlacementMode.Bottom };
        // Пункты, которые расширение добавило в меню своего значка (chrome.contextMenus, contexts «action»).
        var (tw, url) = ExtensionsHub.ActiveWindow() is MainWindow mw ? mw.ActiveTabForExtensions() : (null, null);
        if (enabled && ExtensionMenus.AddActionItems(menu, e.Id, tw, url)) menu.Items.Add(new Separator());
        menu.Items.Add(Item(enabled ? "Выключить" : "Включить", () => _ = ExtensionsHub.SetEnabledAsync(e.Id, !enabled)));
        menu.Items.Add(Item(pinned ? "Открепить" : "Закрепить", () => TogglePin(e, ctx)));
        menu.Items.Add(Item("Параметры", () => { ctx.BeforeLeave(); ExtensionsHub.OpenOptions(e.Id); }, enabled && ExtensionsHub.HasOptions(e)));
        menu.Items.Add(Item("О расширении", () => ctx.ShowInfo(e)));
        menu.Items.Add(new Separator());
        menu.Items.Add(Item("Удалить…", () => _ = ctx.Modal(() => ExtensionsHub.AskRemoveAsync(e, ctx.Owner))));
        menu.IsOpen = true;
    }
}
