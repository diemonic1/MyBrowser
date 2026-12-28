using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Элементы в оформлении WPF-версии (App.xaml): кнопки-значки и меню. Стандартный вид WinUI не используем.
/// Отклик — как договорились: наведение и нажатие видны сразу, но быстрыми анимациями.
/// </summary>
public static class Look
{
    public static readonly Color ContentBg = C(0x16, 0x16, 0x16);
    public static readonly Color Bar = C(0x11, 0x11, 0x11);
    public static readonly Color Text = C(0xE8, 0xE8, 0xE8);
    public static readonly Color CardHover = C(0x2A, 0x2A, 0x2A);
    public static readonly Color ActiveCard = C(0x33, 0x33, 0x33);
    /// <summary>Цвет акцента из настроек (кнопки, выбранное); подхватывается при построении элементов.</summary>
    public static Color Accent => ColorText.Parse(Session.Ui.AccentColor, C(0xFF, 0xD6, 0xF0));
    public static readonly Color Muted = C(0x88, 0x88, 0x88);
    public static readonly Color Line = C(0x2A, 0x2A, 0x2A);
    /// <summary>Фон выделенного текста во всех полях: непрозрачный серый (полупрозрачный белый WinUI рисует белым — текст не виден).</summary>
    public static readonly Color SelectionColor = C(0x5A, 0x5F, 0x6B);
    /// <summary>Ставит выделению текста серый цвет, и когда поле не в фокусе.</summary>
    public static void SetSelection(TextBox box)
    {
        box.SelectionHighlightColor = Brush(SelectionColor);
        box.SelectionHighlightColorWhenNotFocused = Brush(SelectionColor);
    }
    public static readonly Color Line2 = C(0x33, 0x33, 0x33);
    public static readonly Color MenuBg = C(0x1E, 0x1E, 0x1E);
    public static readonly Color MenuBorder = C(0x33, 0x33, 0x33);

    public static readonly FontFamily IconFont = new("Segoe Fluent Icons,Segoe MDL2 Assets");
    public static readonly FontFamily UiFont = new("Segoe UI Variable Text,Segoe UI");

    private static Color C(byte r, byte g, byte b) => Color.FromArgb(255, r, g, b);

    public static SolidColorBrush Brush(Color c) => new(c);

    /// <summary>
    /// Кнопка-значок (стиль IconButton WPF-версии): прозрачная, под курсором — #2A2A2A, нажата — #333333, скругление 8.
    /// Подложка проявляется и гаснет быстро, значок при нажатии чуть сжимается.
    /// </summary>
    public static Grid IconButton(string glyph, double width, double height, double fontSize, string tip, Action click,
        Color? foreground = null, Color? hoverBackground = null, Color? hoverForeground = null)
    {
        var icon = new FontIcon
        {
            Glyph = glyph,
            FontFamily = IconFont,
            FontSize = fontSize,
            Foreground = Brush(foreground ?? Text),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var b = Button(icon, width, height, tip, click, hoverBackground);
        if (hoverForeground is { } hf)
        {
            var normal = foreground ?? Text;
            b.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => icon.Foreground = Brush(hf)), true);
            b.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => icon.Foreground = Brush(normal)), true);
        }
        return b;
    }

    /// <summary>
    /// Расширяет область нажатия кнопки вверх и вправо, не меняя вида: подсветка и значок остаются прежнего размера.
    /// Для крестика в углу окна — курсор, упёртый в угол экрана, попадает по нему. Отступ до края окна у родителя убрать.
    /// </summary>
    public static Grid ExtendToCorner(Grid button, double top, double right)
    {
        foreach (var part in button.Children.OfType<FrameworkElement>()) part.Margin = new Thickness(0, top, right, 0);
        button.Width += right;
        button.Height += top;
        return button;
    }

    /// <summary>Кнопка с любым содержимым (картинка, свой значок) в том же оформлении.</summary>
    public static Grid Button(UIElement content, double width, double height, string tip, Action click, Color? hoverBackground = null)
    {
        var hover = new Border { CornerRadius = new CornerRadius(8), Background = Brush(hoverBackground ?? CardHover) };
        var press = new Border { CornerRadius = new CornerRadius(8), Background = Brush(ActiveCard) }; // прячет Motion.SetOpacity ниже
        var b = new HandGrid { Width = width, Height = height, Background = Brush(Colors.Transparent) };
        b.Children.Add(hover);
        b.Children.Add(press);
        b.Children.Add(content);
        b.Tag = tip; // подсказку вешает окно кнопки (Hint.Attach): ей нужно знать окно
        Motion.AttachHover(b, hover);
        Motion.SetOpacity(press, 0);
        b.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) return;
            Motion.Fade(press, 1, Motion.PressIn);
            Motion.Scale(content, 0.86f, Motion.PressIn);
            b.CapturePointer(e.Pointer);
            e.Handled = true; // нажатие кнопки не начинает перетаскивание вкладки или окна
        }), true);
        PointerEventHandler up = (_, e) =>
        {
            Motion.Fade(press, 0, Motion.PressOut);
            Motion.Scale(content, 1, Motion.PressOut);
        };
        b.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((s, e) =>
        {
            var p = e.GetCurrentPoint(b).Position;
            var inside = p.X >= 0 && p.Y >= 0 && p.X < b.ActualWidth && p.Y < b.ActualHeight;
            var wasPressed = b.PointerCaptures?.Count > 0;
            up(s, e);
            b.ReleasePointerCaptures();
            e.Handled = true;
            if (inside && wasPressed) click();
        }), true);
        b.AddHandler(UIElement.PointerCaptureLostEvent, up, true);
        b.AddHandler(UIElement.PointerCanceledEvent, up, true);
        // Щелчок по кнопке — только её: строка под ней (загрузка, уведомление) не срабатывает заодно
        b.Tapped += (_, e) => e.Handled = true;
        b.DoubleTapped += (_, e) => e.Handled = true;
        return b;
    }

    /// <summary>
    /// Поле ввода без оформления WinUI: прозрачное, без рамки и подложки при наведении и фокусе, без крестика «очистить».
    /// Для строки адреса и поиска по истории — они стоят в своей «пилюле».
    /// </summary>
    public static void BareTextBox(TextBox box)
    {
        SetSelection(box);
        var clear = Brush(Colors.Transparent);
        var text = Brush(Text);
        var hint = Brush(Color.FromArgb(0x8C, 0xFF, 0xFF, 0xFF));
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            box.Resources["TextControlBackground" + state] = clear;
            box.Resources["TextControlBorderBrush" + state] = clear;
            box.Resources["TextControlForeground" + state] = text;
            box.Resources["TextControlPlaceholderForeground" + state] = hint;
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(0);
        box.Resources["TextControlThemeMinHeight"] = 0.0;
        box.Loaded += (_, _) =>
        {
            if (FindChild(box, "DeleteButton") is FrameworkElement del)
            {
                del.Width = 0;
                del.MinWidth = 0;
                del.Opacity = 0;
                del.IsHitTestVisible = false;
            }
        };
    }

    private static DependencyObject? FindChild(DependencyObject parent, string name)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var c = VisualTreeHelper.GetChild(parent, i);
            if (c is FrameworkElement { Name: var n } && n == name) return c;
            if (FindChild(c, name) is { } found) return found;
        }
        return null;
    }

    /// <summary>Кнопка недоступна (назад, когда некуда): бледная и не нажимается.</summary>
    public static void SetEnabled(FrameworkElement button, bool enabled)
    {
        button.IsHitTestVisible = enabled;
        Motion.Fade(button, enabled ? 1f : 0.35f, Motion.HoverIn);
    }

    /// <summary>
    /// Пункт меню: текст и признак «выбрано» (галочка цвета акцента справа). Со значком слева (<see cref="Glyph"/> или
    /// <see cref="Icon"/>) меню — как меню вкладок и профилей WPF-версии (BookmarkMenu). Пустой текст — черта.
    /// </summary>
    public sealed record MenuItem(string Text, bool Checked, Action Click)
    {
        public static MenuItem Separator => new("", false, () => { });
        public string? Glyph { get; init; }
        public FrameworkElement? Icon { get; init; }
        /// <summary>Сочетание клавиш справа.</summary>
        public string? Keys { get; init; }
        /// <summary>Серый значок справа (замок у профиля с паролем).</summary>
        public string? Mark { get; init; }
        public bool Enabled { get; init; } = true;
        /// <summary>Правая кнопка по пункту: меню закрывается; своё меню показывать, когда оно уже закрылось.</summary>
        public Action? RightClick { get; init; }
        /// <summary>Пояснение при наведении (подсказка у курсора).</summary>
        public string? Tip { get; init; }
        /// <summary>Вложенные пункты: справа стрелка, подменю открывается наведением или щелчком.</summary>
        public IReadOnlyList<MenuItem>? Sub { get; init; }
        /// <summary>Вместо пункта — своя строка (смайлики вкладки); получает действие «закрыть меню».</summary>
        public Func<Action, FrameworkElement>? Row { get; init; }
    }

    /// <summary>Пункт и все его вложенные: щелчок сначала закрывает меню выше (<paramref name="close"/>).</summary>
    private static MenuItem WithClose(MenuItem m, Action close) => m with
    {
        Click = () => { close(); m.Click(); },
        Sub = m.Sub?.Select(s => WithClose(s, close)).ToList(),
    };

    /// <summary>Открытое подменю этого меню: при наведении на другой пункт оно закрывается.</summary>
    private sealed class SubState { public Flyout? Open; }

    /// <summary>Подменю пункта: наведение и щелчок открывают его справа от строки, родительское меню остаётся.</summary>
    private static void WireSub(FrameworkElement cell, MenuItem item, Flyout flyout, SubState state)
    {
        void Open()
        {
            if (item.Sub == null || state.Open is { IsOpen: true } o && o.Target == cell) return;
            state.Open?.Hide();
            var menu = Menu(item.Sub.Select(s => WithClose(s, flyout.Hide)));
            // Подменю не забирает фокус и не перекрывает родительское меню слоем «щелчок мимо — закрыть»:
            // иначе пункты родителя перестают подсвечиваться под курсором, пока не щёлкнешь.
            if (flyout.Content is UIElement parent) menu.OverlayInputPassThroughElement = parent;
            state.Open = menu;
            menu.ShowAt(cell, new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient, Placement = FlyoutPlacementMode.RightEdgeAlignedTop });
        }
        cell.PointerEntered += (_, _) =>
        {
            if (item.Sub != null) Open();
            else { state.Open?.Hide(); state.Open = null; }
        };
        flyout.Closed += (_, _) => { state.Open?.Hide(); state.Open = null; };
        if (item.Sub != null) cell.Tapped += (_, e) => { e.Handled = true; Open(); };
    }

    /// <summary>
    /// Меню (стиль ContextMenu/MenuItem WPF-версии): фон #1E1E1E, рамка #333333, скругление 10, отступ 4;
    /// пункты — скругление 6, отступы 14,8, ширина от 190, шрифт 13, галочка справа.
    /// Появляется быстро (короткое проявление и сдвиг), а не стандартной анимацией WinUI.
    /// <para><paramref name="inside"/> — меню внутри окна, а не отдельным окном: только так над пунктами виден курсор-рука
    /// (docs/ARCHITECTURE.md, п. 38). Годится, когда меню заведомо помещается в окно.</para>
    /// </summary>
    public static Flyout Menu(IEnumerable<MenuItem> items, Action? closed = null, bool inside = false)
    {
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            AreOpenCloseAnimationsEnabled = false,
            ShouldConstrainToRootBounds = inside,
        };
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Brush(MenuBg)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Brush(MenuBorder)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(4)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0d));
        style.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
        flyout.FlyoutPresenterStyle = style;

        var list = new StackPanel();
        var subs = new SubState();
        foreach (var item in items)
        {
            if (item.Row != null)
            {
                var own = item.Row(flyout.Hide);
                own.PointerEntered += (_, _) => { subs.Open?.Hide(); subs.Open = null; };
                list.Children.Add(own);
                continue;
            }
            if (item.Text.Length == 0)
            {
                list.Children.Add(new Border { Height = 1, Background = Brush(MenuBorder), Margin = new Thickness(8, 4, 8, 4) });
                continue;
            }
            if (item.Glyph != null || item.Icon != null)
            {
                list.Children.Add(IconRow(item, flyout, subs));
                continue;
            }
            var hover = new Border { CornerRadius = new CornerRadius(6), Background = Brush(CardHover) };
            var row = new Grid { MinWidth = 190, Padding = new Thickness(14, 8, 14, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = item.Text, FontSize = 13, FontFamily = UiFont, Foreground = Brush(Text), VerticalAlignment = VerticalAlignment.Center });
            var check = new FontIcon
            {
                Glyph = item.Sub != null ? "\uE76C" : "",
                FontFamily = IconFont,
                FontSize = item.Sub != null ? 10 : 12,
                Foreground = Brush(item.Sub != null ? Muted : Accent),
                Margin = new Thickness(16, 0, 0, 0),
                Visibility = item.Checked || item.Sub != null ? Visibility.Visible : Visibility.Collapsed,
            };
            Grid.SetColumn(check, 1);
            row.Children.Add(check);
            if (!item.Enabled) row.Opacity = 0.5;
            var cell = new HandGrid { Background = Brush(Colors.Transparent), IsHitTestVisible = item.Enabled };
            cell.Children.Add(hover);
            cell.Children.Add(row);
            Motion.AttachHover(cell, hover);
            if (item.Sub == null) Motion.AttachPress(row);
            if (item.Tip != null) Hint.AttachAtCursor(cell, item.Tip);
            WireSub(cell, item, flyout, subs);
            cell.Tapped += (_, e) =>
            {
                if (item.Sub != null) return; // открывает подменю (WireSub)
                flyout.Hide();
                item.Click();
            };
            WireRightClick(cell, item, flyout);
            list.Children.Add(cell);
        }
        flyout.Content = list;
        flyout.Opening += (_, _) =>
        {
            Motion.SetOpacity(list, 0);
            Motion.SetTranslation(list, new System.Numerics.Vector3(0, -6, 0));
            Motion.Fade(list, 1, Motion.Show);
            Motion.Translate(list, System.Numerics.Vector3.Zero, Motion.Show);
        };
        flyout.Closed += (_, _) => Hint.HideNow(); // пояснение пункта не остаётся висеть после выбора
        if (closed != null) flyout.Closed += (_, _) => closed();
        return flyout;
    }

    /// <summary>Пункт со значком слева (стиль BookmarkMenuItem WPF-версии).</summary>
    private static FrameworkElement IconRow(MenuItem item, Flyout flyout, SubState subs)
    {
        var row = new Grid { MinWidth = 220, MaxWidth = 380, Padding = new Thickness(10, 6, 10, 6), Opacity = item.Enabled ? 1 : 0.5 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 3; i++) row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FontIcon Symbol(string glyph, double size, Color color, double left) => new()
        {
            Glyph = glyph, FontFamily = IconFont, FontSize = size, Foreground = Brush(color), Margin = new Thickness(left, 0, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        void Put(FrameworkElement e, int column)
        {
            Grid.SetColumn(e, column);
            row.Children.Add(e);
        }

        var icon = new Grid { MinWidth = 16, MinHeight = 16, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        icon.Children.Add(item.Icon ?? Symbol(item.Glyph!, 13, Muted, 0));
        Put(icon, 0);
        Put(new TextBlock
        {
            Text = item.Text, FontSize = 13, FontFamily = UiFont, Foreground = Brush(Text),
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        }, 1);
        if (item.Keys != null)
        {
            Put(new TextBlock
            {
                Text = item.Keys, FontSize = 12, FontFamily = UiFont, Foreground = Brush(Muted),
                Margin = new Thickness(24, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            }, 2);
        }
        if (item.Mark != null) Put(Symbol(item.Mark, 12, Muted, 12), 3);
        if (item.Checked) Put(Symbol("\uE73E", 12, Accent, 12), 4);
        else if (item.Sub != null) Put(Symbol("\uE76C", 10, Muted, 12), 4);

        var hover = new Border { CornerRadius = new CornerRadius(6), Background = Brush(CardHover) };
        var cell = new HandGrid { Background = Brush(Colors.Transparent), IsHitTestVisible = item.Enabled };
        cell.Children.Add(hover);
        cell.Children.Add(row);
        Motion.AttachHover(cell, hover);
        if (item.Enabled && item.Sub == null) Motion.AttachPress(row);
        if (item.Tip != null) Hint.AttachAtCursor(cell, item.Tip);
        WireSub(cell, item, flyout, subs);
        cell.Tapped += (_, _) =>
        {
            if (item.Sub != null) return; // открывает подменю (WireSub)
            flyout.Hide();
            item.Click();
        };
        WireRightClick(cell, item, flyout);
        return cell;
    }

    private static void WireRightClick(FrameworkElement cell, MenuItem item, Flyout flyout)
    {
        if (item.RightClick is not { } click) return;
        cell.RightTapped += (_, e) =>
        {
            e.Handled = true;
            flyout.Hide();
            click();
        };
    }
}

/// <summary>Область с заданным курсором (ручки изменения размера и т. п.).</summary>
public partial class CursorGrid : Grid
{
    public CursorGrid(Microsoft.UI.Input.InputSystemCursorShape shape)
    {
        ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(shape);
        Background = new SolidColorBrush(Colors.Transparent);
    }

    /// <summary>
    /// Перетаскивание за эту область: <paramref name="start"/> при нажатии, <paramref name="move"/> — сдвиг от точки нажатия
    /// (в координатах окна, поэтому не зависит от того, что элемент сам двигается), <paramref name="end"/> — когда отпустили.
    /// </summary>
    public void OnDrag(Action start, Action<double, double> move, Action end)
    {
        Windows.Foundation.Point? from = null;
        PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            from = e.GetCurrentPoint(null).Position;
            CapturePointer(e.Pointer);
            start();
        };
        PointerMoved += (_, e) =>
        {
            if (from is not { } f) return;
            var p = e.GetCurrentPoint(null).Position;
            move(p.X - f.X, p.Y - f.Y);
        };
        void Stop()
        {
            if (from == null) return;
            from = null;
            end();
        }
        PointerReleased += (_, e) => { e.Handled = true; ReleasePointerCaptures(); Stop(); };
        PointerCaptureLost += (_, _) => Stop();
    }
}

/// <summary>Область, по которой можно нажать: курсор над ней — «рука», как над ссылкой.</summary>
public partial class HandGrid : Grid
{
    public HandGrid() => ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand);
}
