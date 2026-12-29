using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>What was chosen in the "Add site" dialog.</summary>
public sealed record AddSiteResult(string Url, string Name, string? IconUrl);

public sealed partial class DialogHost
{
    /// <summary>
    /// "Add site" dialog (like AddSiteWindow of the WPF version): any site address or a card of a popular service from the catalog.
    /// Card logos are not requested: a card has a colored square with letters; the real app icon
    /// is looked up on the site itself only after adding.
    /// </summary>
    public Task<AddSiteResult?> AddSite(bool extra)
    {
        var stack = new StackPanel();
        stack.Children.Add(Heading(extra ? L.T("add_site.extra_title") : L.T("add_site.title")));

        var row = new Grid { ColumnSpacing = 10 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var fieldHost = new StackPanel();
        var urlBox = Field(fieldHost, L.T("add_site.address_hint"), "");
        row.Children.Add(fieldHost);
        var error = new TextBlock
        {
            Text = L.T("add_site.bad_address"), FontSize = 12, Visibility = Visibility.Collapsed,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xE5, 0x48, 0x4D)), FontFamily = Look.UiFont, Margin = new Thickness(2, -6, 0, 10),
        };

        void AddCustom()
        {
            var url = UrlUtil.TryNormalizeSite(urlBox.Text);
            if (url == null)
            {
                error.Visibility = Visibility.Visible;
                urlBox.Focus(FocusState.Programmatic);
                return;
            }
            var catalog = Catalog.FindByUrl(url);
            Finish(new AddSiteResult(url, catalog?.Name ?? UrlUtil.HostOf(url), catalog?.IconUrl));
        }
        var add = ButtonOf(L.T("common.add"), true, AddCustom);
        add.VerticalAlignment = VerticalAlignment.Bottom;
        add.Margin = new Thickness(0, 0, 0, 12);
        Grid.SetColumn(add, 1);
        row.Children.Add(add);
        urlBox.TextChanged += (_, _) => error.Visibility = Visibility.Collapsed;
        urlBox.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Enter) return;
            e.Handled = true;
            AddCustom();
        };
        stack.Children.Add(row);
        stack.Children.Add(error);
        stack.Children.Add(Label(L.T("add_site.popular")));

        var wrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 118, ItemHeight = 104 };
        foreach (var entry in Catalog.All)
        {
            var e = entry;
            wrap.Children.Add(CatalogCard(e, () => Finish(new AddSiteResult(e.Url, e.Name, e.IconUrl))));
        }
        stack.Children.Add(new ScrollViewer
        {
            Content = wrap, MaxHeight = 330, VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, Margin = new Thickness(0, 6, 0, 0),
        });

        var cancel = ButtonOf(L.T("common.cancel"), false, () => Finish(null));
        cancel.HorizontalAlignment = HorizontalAlignment.Right;
        cancel.Margin = new Thickness(0, 14, 0, 0);
        stack.Children.Add(cancel);

        _nextWidth = 660;
        return Run(stack, _ => { }, () => (object?)null, urlBox)
            .ContinueWith(t => t.Result as AddSiteResult, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Service card: a colored square with letters and a name; hover and press like the program's buttons.</summary>
    private static FrameworkElement CatalogCard(CatalogEntry entry, Action click)
    {
        var color = ColorText.Parse(entry.Color, ColorText.ForName(entry.Name));
        var square = new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(13), Background = new SolidColorBrush(color),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = entry.Initials, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        var name = new TextBlock
        {
            Text = entry.Name, FontSize = 12, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.Text), TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(6, 9, 6, 0),
        };
        var content = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        content.Children.Add(square);
        content.Children.Add(name);
        // Under the cursor: a backing and an accent-colored border (like the catalog card in the WPF version).
        var hover = new Border
        {
            CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(Look.CardHover), IsHitTestVisible = false,
            BorderBrush = new SolidColorBrush(Look.Accent), BorderThickness = new Thickness(1),
        };
        var face = new Border { CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20)) };
        var cell = new HandGrid { Width = 110, Height = 96, Margin = new Thickness(0, 0, 8, 8) };
        cell.Children.Add(face);
        cell.Children.Add(hover);
        cell.Children.Add(content);
        Motion.AttachHover(cell, hover);
        Motion.AttachPress(content);
        cell.Tapped += (_, e) => { e.Handled = true; click(); };
        Microsoft.UI.Xaml.Controls.ToolTipService.SetToolTip(cell, entry.Url);
        return cell;
    }
}
