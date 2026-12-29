using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

public sealed partial class DialogHost
{
    /// <summary>A question with an input field (page prompt). Returns the input, or null if closed or "Cancel" was clicked.</summary>
    public Task<string?> Prompt(string heading, string text, string initial)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(heading));
        stack.Children.Add(new TextBlock
        {
            Text = text, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont,
            Margin = new Thickness(0, 0, 0, 12),
        });
        var box = Field(stack, "", initial);
        var row = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8, Margin = new Thickness(0, 6, 0, 0) };
        row.Children.Add(ButtonOf(L.T("common.ok"), true, () => Finish(box.Text)));
        row.Children.Add(ButtonOf(L.T("common.cancel"), false, () => Finish(null)));
        stack.Children.Add(row);
        box.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            Finish(box.Text);
        };
        return Run(stack, _ => { }, () => (object?)null, box, select: true).ContinueWith(t => t.Result as string);
    }
}
