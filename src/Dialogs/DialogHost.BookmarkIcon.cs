using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Icon choice in the "Bookmark" dialog (like BookmarkDialog of the WPF version): option tiles, "Auto" and "File". The options are added by
/// the browser window (<see cref="Gather"/>): at once what is available without network; on "Find on the site", pictures from the site.
/// The bookmark address itself is not requested (only the site root): it may trigger an action.
/// </summary>
public sealed class IconPicker
{
    /// <summary>The bookmark already has its own (pinned) icon: its tile is selected, not "Auto".</summary>
    public bool Pinned { get; init; }
    /// <summary>Gather options without network (called when the dialog is built).</summary>
    public Func<IconPicker, Task>? Gather { get; init; }
    /// <summary>"Find on the site" button: pictures from the bookmark's site (on an explicit user action).</summary>
    public Func<IconPicker, Task>? FindOnSite { get; init; }
    /// <summary>"File" button: a picture from the computer (PNG up to 128 px) or null.</summary>
    public Func<Task<byte[]?>>? PickFile { get; init; }

    internal Action<byte[], string, string, bool>? AddCore;
    internal Action<string>? HintCore;

    /// <summary>An icon option; identical pictures from different sources are shown once.</summary>
    public void Add(byte[] png, string label, string tip, bool select = false) => AddCore?.Invoke(png, label, tip, select);

    /// <summary>The line under the tiles: where else icons may come from.</summary>
    public void Hint(string text) => HintCore?.Invoke(text);
}

public sealed partial class DialogHost
{
    private const int IconTileWidth = 56;

    /// <summary>Icon choice tiles in the bookmark dialog; <paramref name="chosen"/> is what is selected (an icon or "Auto").</summary>
    private void BuildIconPicker(Panel parent, IconPicker picker, Action<byte[]?, bool> chosen)
    {
        parent.Children.Add(Label(L.T("bookmark_icon.label")));
        var tiles = new VariableSizedWrapGrid
        {
            Orientation = Orientation.Horizontal, ItemWidth = IconTileWidth + 4, ItemHeight = 66, MaximumRowsOrColumns = 7,
            Margin = new Thickness(-2, 0, 0, 2),
        };
        parent.Children.Add(tiles);
        var hint = new TextBlock
        {
            Text = L.T("bookmark_icon.searching"), FontSize = 11.5, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 8),
            Foreground = new SolidColorBrush(Look.PopupMuted), FontFamily = Look.UiFont,
        };
        parent.Children.Add(hint);
        var hintText = hint.Text;
        picker.HintCore = text => hint.Text = hintText = text;

        Border? selected = null;
        var byHash = new Dictionary<int, Border>();
        // Tile cell (a HandGrid around the frame): Parent is not filled in WinUI here, the dialog crashed on it (2.0.23).
        var cells = new Dictionary<Border, HandGrid>();
        UIElement CellOf(Border t) => cells[t];

        void Select(Border tile)
        {
            if (selected != null) selected.BorderBrush = new SolidColorBrush(Colors.Transparent);
            selected = tile;
            tile.BorderBrush = new SolidColorBrush(Look.Accent);
        }

        Border Tile(UIElement content, string label, string tip, Action? choose)
        {
            var stack = new StackPanel();
            var box = new Grid { Width = 34, Height = 34, HorizontalAlignment = HorizontalAlignment.Center };
            box.Children.Add(content);
            stack.Children.Add(box);
            stack.Children.Add(new TextBlock
            {
                Text = label, FontSize = 10.5, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0),
                Foreground = new SolidColorBrush(Look.PopupMuted), FontFamily = Look.UiFont, TextTrimming = TextTrimming.CharacterEllipsis,
            });
            var tile = new Border
            {
                Child = stack, Width = IconTileWidth, Padding = new Thickness(0, 6, 0, 4), CornerRadius = new CornerRadius(8),
                BorderThickness = new Thickness(1.5), BorderBrush = new SolidColorBrush(Colors.Transparent),
                Background = new SolidColorBrush(Color.FromArgb(255, 0x12, 0x12, 0x12)),
            };
            var hand = new HandGrid();
            hand.Children.Add(tile);
            cells[tile] = hand;
            // The tile tooltip goes in the line under the tiles while the cursor is over it.
            hand.PointerEntered += (_, _) => hint.Text = tip;
            hand.PointerExited += (_, _) => hint.Text = hintText;
            hand.Tapped += (_, e) =>
            {
                e.Handled = true;
                if (choose == null) return;
                choose();
                Select(tile);
            };
            return tile;
        }

        FrameworkElement Glyph(string glyph) => new FontIcon
        {
            Glyph = glyph, FontFamily = Look.IconFont, FontSize = 18, Foreground = new SolidColorBrush(Look.PopupMuted),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

        var auto = Tile(new TextBlock
        {
            Text = L.T("bookmark_icon.auto"), FontSize = 12, Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        }, "", L.T("bookmark_icon.auto_tip"), () => chosen(null, true));
        Border? file = null;
        file = Tile(Glyph("\uE8E5"), L.T("bookmark_icon.file"), L.T("bookmark_icon.file_tip"), null);
        ((Grid)CellOf(file)).Tapped += async (_, _) =>
        {
            if (picker.PickFile == null) return;
            try
            {
                if (await picker.PickFile() is not { } png) return;
                Add(png, L.T("bookmark_icon.file"), L.T("bookmark_icon.file_tip"), true);
            }
            catch (InvalidDataException) { picker.Hint(L.T("bookmark_icon.bad_file")); }
            catch (Exception ex) { Journal.Log(ex); }
        };
        tiles.Children.Add(CellOf(auto));
        tiles.Children.Add(CellOf(file));
        if (!picker.Pinned) Select(auto);

        void Add(byte[] png, string label, string tip, bool select)
        {
            var h = new HashCode();
            h.AddBytes(png);
            var hash = h.ToHashCode();
            if (!byHash.TryGetValue(hash, out var tile))
            {
                var image = new Image { Width = 28, Height = 28, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
                tile = Tile(image, label, tip, () => chosen(png, false));
                byHash[hash] = tile;
                // "Auto" and "File" at the end.
                tiles.Children.Insert(Math.Max(0, tiles.Children.Count - 2), CellOf(tile));
                _ = DecodeAsync();

                async Task DecodeAsync()
                {
                    try { image.Source = await TabIcons.DecodeAsync(png); }
                    catch
                    {
                        tiles.Children.Remove(CellOf(tile)); // not a picture
                        byHash.Remove(hash);
                    }
                }
            }
            if (!select) return;
            chosen(png, false);
            Select(tile);
        }
        picker.AddCore = Add;

        if (picker.FindOnSite != null)
        {
            FrameworkElement? find = null;
            find = ButtonOf(L.T("bookmark_icon.find_button"), false, async () =>
            {
                if (find == null || !find.IsHitTestVisible) return;
                find.IsHitTestVisible = false;
                find.Opacity = 0.5;
                LabelOf(find).Text = L.T("bookmark_icon.finding");
                try { await picker.FindOnSite(picker); }
                catch (Exception ex) { Journal.Log(ex); }
                find.Visibility = Visibility.Collapsed;
            });
            find.HorizontalAlignment = HorizontalAlignment.Left;
            find.Margin = new Thickness(0, 0, 0, 12);
            parent.Children.Add(find);
        }
        _ = GatherAsync();

        async Task GatherAsync()
        {
            try { if (picker.Gather != null) await picker.Gather(picker); }
            catch (Exception ex)
            {
                Journal.Log(ex);
                picker.Hint(L.T("bookmark_icon.not_found"));
            }
        }
    }
}
