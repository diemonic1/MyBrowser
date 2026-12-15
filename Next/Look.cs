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
    public static readonly Color Accent = C(0xFF, 0xD6, 0xF0);
    public static readonly Color Muted = C(0x88, 0x88, 0x88);
    public static readonly Color Line = C(0x2A, 0x2A, 0x2A);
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

    /// <summary>Кнопка с любым содержимым (картинка, свой значок) в том же оформлении.</summary>
    public static Grid Button(UIElement content, double width, double height, string tip, Action click, Color? hoverBackground = null)
    {
        var hover = new Border { CornerRadius = new CornerRadius(8), Background = Brush(hoverBackground ?? CardHover) };
        var press = new Border { CornerRadius = new CornerRadius(8), Background = Brush(ActiveCard), Opacity = 0 };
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
        return b;
    }

    /// <summary>Кнопка недоступна (назад, когда некуда): бледная и не нажимается.</summary>
    public static void SetEnabled(FrameworkElement button, bool enabled)
    {
        button.IsHitTestVisible = enabled;
        Motion.Fade(button, enabled ? 1f : 0.35f, Motion.HoverIn);
    }

    /// <summary>Пункт меню: текст и признак «выбрано» (галочка цвета акцента справа).</summary>
    public sealed record MenuItem(string Text, bool Checked, Action Click);

    /// <summary>
    /// Меню (стиль ContextMenu/MenuItem WPF-версии): фон #1E1E1E, рамка #333333, скругление 10, отступ 4;
    /// пункты — скругление 6, отступы 14,8, ширина от 190, шрифт 13, галочка справа.
    /// Появляется быстро (короткое проявление и сдвиг), а не стандартной анимацией WinUI.
    /// </summary>
    public static Flyout Menu(IEnumerable<MenuItem> items, Action? closed = null)
    {
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.BottomEdgeAlignedRight,
            AreOpenCloseAnimationsEnabled = false,
            ShouldConstrainToRootBounds = false,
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
        foreach (var item in items)
        {
            var hover = new Border { CornerRadius = new CornerRadius(6), Background = Brush(CardHover) };
            var row = new Grid { MinWidth = 190, Padding = new Thickness(14, 8, 14, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = item.Text, FontSize = 13, FontFamily = UiFont, Foreground = Brush(Text), VerticalAlignment = VerticalAlignment.Center });
            var check = new FontIcon
            {
                Glyph = "",
                FontFamily = IconFont,
                FontSize = 12,
                Foreground = Brush(Accent),
                Margin = new Thickness(16, 0, 0, 0),
                Visibility = item.Checked ? Visibility.Visible : Visibility.Collapsed,
            };
            Grid.SetColumn(check, 1);
            row.Children.Add(check);
            var cell = new HandGrid { Background = Brush(Colors.Transparent) };
            cell.Children.Add(hover);
            cell.Children.Add(row);
            Motion.AttachHover(cell, hover);
            Motion.AttachPress(row);
            cell.Tapped += (_, _) =>
            {
                flyout.Hide();
                item.Click();
            };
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
        if (closed != null) flyout.Closed += (_, _) => closed();
        return flyout;
    }
}

/// <summary>Область, по которой можно нажать: курсор над ней — «рука», как над ссылкой.</summary>
public partial class HandGrid : Grid
{
    public HandGrid() => ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand);
}
