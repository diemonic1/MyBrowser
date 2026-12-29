using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Elements styled as in the WPF version (App.xaml): icon buttons and menus. The standard WinUI look is not used.
/// Feedback as agreed: hover and press are visible at once, but with fast animations.
/// </summary>
public static class Look
{
    public static readonly Color ContentBg = C(0x16, 0x16, 0x16);
    public static readonly Color Bar = C(0x11, 0x11, 0x11);
    public static readonly Color Text = C(0xE8, 0xE8, 0xE8);
    public static readonly Color CardHover = C(0x2A, 0x2A, 0x2A);
    /// <summary>Highlight of a row in a popup (<see cref="Glass"/>).</summary>
    public static Color RowHover => Glass.Veil(CardHover);
    public static readonly Color ActiveCard = C(0x33, 0x33, 0x33);
    /// <summary>Accent color from the settings (buttons, selection); picked up when elements are built.</summary>
    public static Color Accent => ColorText.Parse(Session.Ui.AccentColor, C(0xFF, 0xD6, 0xF0));
    public static readonly Color Muted = C(0x88, 0x88, 0x88);
    /// <summary>Secondary text in popups: lighter on glass, there may be a light page under it.</summary>
    public static Color PopupMuted => Glass.On ? C(0xB8, 0xB8, 0xB8) : Muted;
    public static readonly Color Line = C(0x2A, 0x2A, 0x2A);
    /// <summary>Selected text background in all fields: opaque gray (WinUI draws translucent white as white, the text becomes invisible).</summary>
    public static readonly Color SelectionColor = C(0x5A, 0x5F, 0x6B);
    /// <summary>Makes the text selection gray, also when the field is not focused.</summary>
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
    /// Icon button (IconButton style of the WPF version): transparent, #2A2A2A on hover, #333333 pressed, corner radius 8.
    /// The backing fades in and out fast, the icon shrinks slightly on press.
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
    /// Extends the button's hit area up and to the right without changing its look: highlight and icon keep their size.
    /// For the close cross in a window corner: a cursor pushed into the screen corner hits it. Remove the parent's margin to the window edge.
    /// </summary>
    public static Grid ExtendToCorner(Grid button, double top, double right)
    {
        foreach (var part in button.Children.OfType<FrameworkElement>()) part.Margin = new Thickness(0, top, right, 0);
        button.Width += right;
        button.Height += top;
        return button;
    }

    /// <summary>A button with any content (picture, custom icon) in the same style.</summary>
    public static Grid Button(UIElement content, double width, double height, string tip, Action click, Color? hoverBackground = null)
    {
        var hover = new Border { CornerRadius = new CornerRadius(8), Background = Brush(hoverBackground ?? CardHover) };
        var press = new Border { CornerRadius = new CornerRadius(8), Background = Brush(ActiveCard) }; // hidden by Motion.SetOpacity below
        var b = new HandGrid { Width = width, Height = height, Background = Brush(Colors.Transparent) };
        b.Children.Add(hover);
        b.Children.Add(press);
        b.Children.Add(content);
        b.Tag = tip; // the tooltip is attached by the button's window (Hint.Attach): it needs to know the window
        Motion.AttachHover(b, hover);
        Motion.SetOpacity(press, 0);
        b.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            if (!e.GetCurrentPoint(b).Properties.IsLeftButtonPressed) return;
            Motion.Fade(press, 1, Motion.PressIn);
            Motion.Scale(content, 0.86f, Motion.PressIn);
            b.CapturePointer(e.Pointer);
            e.Handled = true; // pressing the button does not start dragging the tab or window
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
        // A click on the button is for it alone: the row under it (download, notification) does not react as well
        b.Tapped += (_, e) => e.Handled = true;
        b.DoubleTapped += (_, e) => e.Handled = true;
        return b;
    }

    /// <summary>
    /// An input field without WinUI styling: transparent, no border or backing on hover and focus, no "clear" cross.
    /// For the address bar and history search, which sit in their own "pill".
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

    /// <summary>The button is disabled (Back with nowhere to go): pale and not clickable.</summary>
    public static void SetEnabled(FrameworkElement button, bool enabled)
    {
        button.IsHitTestVisible = enabled;
        Motion.Fade(button, enabled ? 1f : 0.35f, Motion.HoverIn);
    }

    /// <summary>
    /// A menu item: text and a "checked" flag (accent color check mark on the right). With an icon on the left (<see cref="Glyph"/> or
    /// <see cref="Icon"/>) the menu is like the tab and profile menus of the WPF version (BookmarkMenu). Empty text is a separator.
    /// </summary>
    public sealed record MenuItem(string Text, bool Checked, Action Click)
    {
        public static MenuItem Separator => new("", false, () => { });
        public string? Glyph { get; init; }
        public FrameworkElement? Icon { get; init; }
        /// <summary>Keyboard shortcut on the right.</summary>
        public string? Keys { get; init; }
        /// <summary>Gray icon on the right (the lock of a password-protected profile).</summary>
        public string? Mark { get; init; }
        public bool Enabled { get; init; } = true;
        /// <summary>The item's own menu: opens by a right click or when the mouse stays on the item for a second, pressed or not. This menu stays open.</summary>
        public IReadOnlyList<MenuItem>? Context { get; init; }
        /// <summary>Explanation on hover (tooltip at the cursor).</summary>
        public string? Tip { get; init; }
        /// <summary>Nested items: an arrow on the right, the submenu opens on hover or click.</summary>
        public IReadOnlyList<MenuItem>? Sub { get; init; }
        /// <summary>A custom row instead of an item (tab emojis); receives the "close the menu" action.</summary>
        public Func<Action, FrameworkElement>? Row { get; init; }
    }

    /// <summary>The item and all its nested ones: a click first closes the menu above (<paramref name="close"/>).</summary>
    private static MenuItem WithClose(MenuItem m, Action close) => m with
    {
        Click = () => { close(); m.Click(); },
        Sub = m.Sub?.Select(s => WithClose(s, close)).ToList(),
    };

    /// <summary>The open submenu or item's own menu of this menu: it closes when another item is hovered.</summary>
    private sealed class SubState { public Flyout? Open; }

    /// <summary>Submenu of an item: hover and click open it to the right of the row, the parent menu stays.</summary>
    private static void WireSub(FrameworkElement cell, MenuItem item, Flyout flyout, SubState state)
    {
        void Open()
        {
            if (item.Sub == null || state.Open is { IsOpen: true } o && o.Target == cell) return;
            ShowNext(cell, item, item.Sub, flyout, state, null);
        }
        cell.PointerEntered += (_, _) =>
        {
            if (item.Sub != null) Open();
            else if (item.Context != null && state.Open?.Target == cell) return; // the mouse came back from the item's own menu
            else { state.Open?.Hide(); state.Open = null; }
        };
        flyout.Closed += (_, _) => { state.Open?.Hide(); state.Open = null; };
        if (item.Sub != null) cell.Tapped += (_, e) => { e.Handled = true; Open(); };
    }

    /// <summary>One more menu next to an open one, which stays: to the right of the item or at the point <paramref name="at"/> of it.</summary>
    private static void ShowNext(FrameworkElement cell, MenuItem item, IReadOnlyList<MenuItem> items, Flyout flyout, SubState state, Windows.Foundation.Point? at)
    {
        state.Open?.Hide();
        // The item's own menu is where its parent is: inside the window the cursor over it is a hand. Not under glass: there a card inside the window
        // does not blur another one, and the items of the parent would show through.
        var menu = Menu(items.Select(s => WithClose(s, flyout.Hide)), inside: !Glass.On && items == item.Context && flyout.ShouldConstrainToRootBounds);
        // The second menu does not take focus and does not cover the parent menu with a "click outside to close" layer:
        // otherwise the parent items stop highlighting under the cursor until you click.
        if (flyout.Content is UIElement parent) menu.OverlayInputPassThroughElement = parent;
        state.Open = menu;
        var options = new FlyoutShowOptions { ShowMode = FlyoutShowMode.Transient, Placement = FlyoutPlacementMode.RightEdgeAlignedTop };
        if (at is { } point) (options.Position, options.Placement) = (point, FlyoutPlacementMode.BottomEdgeAlignedLeft);
        menu.ShowAt(cell, options);
    }

    /// <summary>
    /// The item's own menu (<see cref="MenuItem.Context"/>). Call before subscribing to the item's <c>Tapped</c>: a release after a long press is
    /// not a click, it comes there as handled.
    /// </summary>
    private static void WireContext(FrameworkElement cell, MenuItem item, Flyout flyout, SubState state)
    {
        if (item.Context is not { } items) return;
        var (isDown, isHeld, at) = (false, false, default(Windows.Foundation.Point));
        var timer = cell.DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(1);
        timer.IsRepeating = false;
        void Open(bool asked) // merely hovered: to the right, so as not to cover the next items
        {
            timer.Stop();
            if (!flyout.IsOpen || cell.XamlRoot == null) return;
            Hint.HideNow();
            ShowNext(cell, item, items, flyout, state, asked ? at : null);
        }
        void Wait(PointerRoutedEventArgs e)
        {
            at = e.GetCurrentPoint(cell).Position;
            timer.Stop();
            if (state.Open is not { IsOpen: true } o || o.Target != cell) timer.Start();
        }
        timer.Tick += (_, _) => { isHeld = isDown; Open(asked: isDown); };
        cell.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, e) => Wait(e)), true);
        cell.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) => at = e.GetCurrentPoint(cell).Position), true);
        cell.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            isHeld = false;
            isDown = e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed;
            if (isDown) Wait(e); else timer.Stop();
        }), true);
        cell.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => { isDown = false; timer.Stop(); }), true);
        PointerEventHandler leave = (_, _) => { isDown = false; timer.Stop(); };
        cell.AddHandler(UIElement.PointerExitedEvent, leave, true);
        cell.AddHandler(UIElement.PointerCanceledEvent, leave, true);
        cell.AddHandler(UIElement.PointerCaptureLostEvent, leave, true);
        flyout.Closed += (_, _) => timer.Stop();
        cell.RightTapped += (_, e) =>
        {
            e.Handled = true;
            at = e.GetPosition(cell);
            Open(asked: true);
        };
        cell.Tapped += (_, e) =>
        {
            if (isHeld) e.Handled = true;
            isHeld = false;
        };
    }

    /// <summary>
    /// Menu (ContextMenu/MenuItem style of the WPF version): background #1E1E1E, border #333333, corner radius 10, padding 4;
    /// items: corner radius 6, padding 14,8, width from 190, font 13, check mark on the right.
    /// Appears quickly (short fade and slide), not with the standard WinUI animation.
    /// <para><paramref name="inside"/>: the menu is inside the window, not a separate window: only then the hand cursor shows over items
    /// (docs/ARCHITECTURE.md, item 38). Suitable when the menu surely fits in the window.</para>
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
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(FrameworkElement.MinHeightProperty, 0d));
        style.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));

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
                list.Children.Add(new Border { Height = 1, Background = Brush(Glass.Veil(MenuBorder)), Margin = new Thickness(8, 4, 8, 4) });
                continue;
            }
            if (item.Glyph != null || item.Icon != null)
            {
                list.Children.Add(IconRow(item, flyout, subs));
                continue;
            }
            var hover = new Border { CornerRadius = new CornerRadius(6), Background = Brush(RowHover) };
            var row = new Grid { MinWidth = 190, Padding = new Thickness(14, 8, 14, 8) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.Children.Add(new TextBlock { Text = item.Text, FontSize = 13, FontFamily = UiFont, Foreground = Brush(Text), VerticalAlignment = VerticalAlignment.Center });
            var check = new FontIcon
            {
                Glyph = item.Sub != null ? "\uE76C" : "",
                FontFamily = IconFont,
                FontSize = item.Sub != null ? 10 : 12,
                Foreground = Brush(item.Sub != null ? PopupMuted : Accent),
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
            WireContext(cell, item, flyout, subs);
            cell.Tapped += (_, e) =>
            {
                if (item.Sub != null || e.Handled) return; // opens the submenu (WireSub)
                flyout.Hide();
                item.Click();
            };
            list.Children.Add(cell);
        }
        flyout.Content = list;
        Glass.Dress(flyout, style, MenuBg, MenuBorder, 10, new Thickness(4));
        flyout.Opening += (_, _) =>
        {
            Motion.SetOpacity(list, 0);
            Motion.SetTranslation(list, new System.Numerics.Vector3(0, -6, 0));
            Motion.Fade(list, 1, Motion.Show);
            Motion.Translate(list, System.Numerics.Vector3.Zero, Motion.Show);
        };
        flyout.Closed += (_, _) => Hint.HideNow(); // the item's explanation does not stay hanging after selection
        if (closed != null) flyout.Closed += (_, _) => closed();
        return flyout;
    }

    /// <summary>Item with an icon on the left (BookmarkMenuItem style of the WPF version).</summary>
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
        icon.Children.Add(item.Icon ?? Symbol(item.Glyph!, 13, PopupMuted, 0));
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
                Text = item.Keys, FontSize = 12, FontFamily = UiFont, Foreground = Brush(PopupMuted),
                Margin = new Thickness(24, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            }, 2);
        }
        if (item.Mark != null) Put(Symbol(item.Mark, 12, PopupMuted, 12), 3);
        if (item.Checked) Put(Symbol("\uE73E", 12, Accent, 12), 4);
        else if (item.Sub != null) Put(Symbol("\uE76C", 10, PopupMuted, 12), 4);

        var hover = new Border { CornerRadius = new CornerRadius(6), Background = Brush(RowHover) };
        var cell = new HandGrid { Background = Brush(Colors.Transparent), IsHitTestVisible = item.Enabled };
        cell.Children.Add(hover);
        cell.Children.Add(row);
        Motion.AttachHover(cell, hover);
        if (item.Enabled && item.Sub == null) Motion.AttachPress(row);
        if (item.Tip != null) Hint.AttachAtCursor(cell, item.Tip);
        WireSub(cell, item, flyout, subs);
        WireContext(cell, item, flyout, subs);
        cell.Tapped += (_, e) =>
        {
            if (item.Sub != null || e.Handled) return; // opens the submenu (WireSub)
            flyout.Hide();
            item.Click();
        };
        return cell;
    }
}

/// <summary>An area with a given cursor (resize handles and the like).</summary>
public partial class CursorGrid : Grid
{
    public CursorGrid(Microsoft.UI.Input.InputSystemCursorShape shape)
    {
        ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(shape);
        Background = new SolidColorBrush(Colors.Transparent);
    }

    /// <summary>
    /// Dragging by this area: <paramref name="start"/> on press, <paramref name="move"/> is the offset from the press point
    /// (in window coordinates, so it does not depend on the element itself moving), <paramref name="end"/> on release.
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

/// <summary>A clickable area: the cursor over it is a "hand", as over a link.</summary>
public partial class HandGrid : Grid
{
    public HandGrid() => ProtectedCursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Hand);
}
