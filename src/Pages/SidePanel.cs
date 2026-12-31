using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// The panel on the right of the page: Google Lens (<see cref="LensPanel"/>) or an extension's one (<see cref="ExtensionPage"/>).
/// The window places it and makes the page narrower (MainWindow.SidePanel.cs). Not the sidebar with apps.
/// </summary>
internal interface ISidePanel
{
    /// <summary>The left edge is being dragged: the width wanted.</summary>
    event Action<double>? WidthDragged;
    /// <summary>The edge was released: remember the width.</summary>
    event Action? WidthChosen;
    event Action? Closed;
    void Close();
}

/// <summary>Parts common to all panels on the right.</summary>
internal static class SidePanelParts
{
    /// <summary>The panel reaches the window edge and the bottom, like the page: only the corner at the top left is rounded.</summary>
    public static readonly CornerRadius Corner = new(10, 0, 0, 0);

    /// <summary>The left edge the width is changed by.</summary>
    public static CursorGrid Grip(FrameworkElement panel, Action<double> dragged, Action chosen)
    {
        var grip = new CursorGrid(Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast)
        {
            Width = 8, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(-4, 0, 0, 0),
        };
        Canvas.SetZIndex(grip, 1);
        double from = 0;
        grip.OnDrag(() => from = panel.ActualWidth, (dx, _) => dragged(from - dx), chosen);
        return grip;
    }

    /// <summary>Icon, title and the close button above the page (an extension's panel: otherwise it is unclear whose it is).</summary>
    public static Grid WithHeader(FrameworkElement? icon, TextBlock title, FrameworkElement page, Action close)
    {
        var header = new Grid { Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (icon != null)
        {
            icon.Width = icon.Height = 16;
            icon.Margin = new Thickness(10, 0, 8, 0);
            icon.VerticalAlignment = VerticalAlignment.Center;
            header.Children.Add(icon);
        }
        title.Foreground = new SolidColorBrush(Look.Text);
        title.FontSize = 13;
        title.FontFamily = Look.UiFont;
        title.VerticalAlignment = VerticalAlignment.Center;
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        Grid.SetColumn(title, 1);
        header.Children.Add(title);
        var button = Look.IconButton("\uE8BB", 32, 28, 10, "", close);
        Grid.SetColumn(button, 2);
        header.Children.Add(button);

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(34) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(header);
        Grid.SetRow(page, 1);
        root.Children.Add(page);
        return root;
    }
}
