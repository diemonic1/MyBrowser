using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

public sealed partial class DialogHost
{
    /// <summary>In a card narrower than this (an app popup) the buttons stand one under another, otherwise they would be cut off.</summary>
    private const double PermissionWidth = 460;

    /// <summary>A site asks for the location, microphone, etc. (<see cref="SitePermission"/>). Returns the index of the clicked button, -1: closed without an answer.</summary>
    /// <param name="wants">What it asks for: icon and text; several are asked about at once (camera and microphone for a call).</param>
    /// <param name="gone">The page has left: the question closes by itself.</param>
    internal Task<int> SitePermission(string site, IReadOnlyList<(string Glyph, string Text)> wants, CancellationToken gone)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(L.T("site_permission.title", ("site", site))));
        foreach (var (glyph, text) in wants)
        {
            var line = new Grid { ColumnSpacing = 12, Margin = new Thickness(0, 0, 0, 10) };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            var accent = Look.Accent;
            line.Children.Add(new Border
            {
                Width = 36, Height = 36, CornerRadius = new CornerRadius(18), Background = new SolidColorBrush(Color.FromArgb(0x26, accent.R, accent.G, accent.B)),
                Child = new FontIcon
                {
                    Glyph = glyph, FontFamily = Look.IconFont, FontSize = 16, Foreground = new SolidColorBrush(accent),
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            });
            var label = new TextBlock
            {
                Text = text, FontSize = 14, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center,
                Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont,
            };
            Grid.SetColumn(label, 1);
            line.Children.Add(label);
            stack.Children.Add(line);
        }

        var narrow = Parent is FrameworkElement { ActualWidth: > 0 } parent && parent.ActualWidth - 24 < PermissionWidth;
        var buttons = new StackPanel
        {
            Orientation = narrow ? Orientation.Vertical : Orientation.Horizontal, Spacing = 8, Margin = new Thickness(0, 10, 0, 0),
            HorizontalAlignment = narrow ? HorizontalAlignment.Stretch : HorizontalAlignment.Right,
        };
        string[] texts = [L.T("notify_permission.allow"), L.T("site_permission.once"), L.T("notify_permission.block")];
        for (var i = 0; i < texts.Length; i++)
        {
            var index = i;
            buttons.Children.Add(ButtonOf(texts[i], i == 0, () => Finish(index, stack)));
        }
        stack.Children.Add(buttons);

        _nextWidth = PermissionWidth;
        var answer = Run(stack, _ => { }, () => (object)-1);
        var watch = gone.Register(() => Finish(-1, stack)); // cancelled on the interface thread; does nothing if already answered
        return answer.ContinueWith(t => { watch.Dispose(); return (int)t.Result; }, TaskScheduler.FromCurrentSynchronizationContext());
    }
}
