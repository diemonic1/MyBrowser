using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>Emoji choice for a tab: a row in its menu (<see cref="Row"/>) and a window with all emoji and search (<see cref="Show"/>).</summary>
public static class EmojiPicker
{
    public static readonly FontFamily Font = new("Segoe UI Emoji");
    private const int Columns = 9;
    private const double CellSize = 38, ListHeight = 342;

    public static TextBlock Glyph(string emoji, double size) => new()
    {
        Text = emoji, FontFamily = Font, FontSize = size, Foreground = Look.Brush(Look.Text), IsHitTestVisible = false,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>A clickable cell. Without Motion.AttachPress: many cells are created, and it remembers every element.</summary>
    private static HandGrid Cell(FrameworkElement content, bool selected, Action click)
    {
        var hover = new Border { CornerRadius = new CornerRadius(7), Background = Look.Brush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)) };
        var cell = new HandGrid { Background = Look.Brush(Colors.Transparent) };
        if (selected) cell.Children.Add(new Border { CornerRadius = new CornerRadius(7), Background = Look.Brush(Color.FromArgb(0x33, 0xFF, 0xFF, 0xFF)) });
        cell.Children.Add(hover);
        cell.Children.Add(content);
        Motion.AttachHover(cell, hover);
        cell.Tapped += (_, e) => { e.Handled = true; click(); };
        return cell;
    }

    /// <summary>
    /// Menu row: as many emoji as fit in its width (it does not widen the menu itself), "+" last.
    /// <paramref name="current"/> is the tab's reaction, highlighted and always visible.
    /// </summary>
    public static FrameworkElement Row(string? current, Action<string> pick, Action more)
    {
        const double min = 32;
        var row = new Grid { Height = 34, Margin = new Thickness(2, 0, 2, 0) };
        var shown = 0;
        row.SizeChanged += (_, e) =>
        {
            var count = Math.Max(2, (int)(e.NewSize.Width / min));
            if (count == shown) return;
            shown = count;
            row.Children.Clear();
            row.ColumnDefinitions.Clear();
            var emoji = EmojiList.Quick(Session.Config.RecentEmoji, count - 1);
            if (current != null && !emoji.Contains(current)) emoji[^1] = current;
            var cells = emoji.Select(x => Cell(Glyph(x, 17), x == current, () => pick(x))).ToList();
            var plus = Cell(new FontIcon { Glyph = "\uE710", FontFamily = Look.IconFont, FontSize = 13, Foreground = Look.Brush(Look.Muted) }, false, more);
            Hint.AttachAtCursor(plus, L.T("emoji.all_tip"));
            cells.Add(plus);
            for (var i = 0; i < cells.Count; i++)
            {
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                Grid.SetColumn(cells[i], i);
                row.Children.Add(cells[i]);
            }
        };
        return row;
    }

    /// <summary>Window with all emoji: search, recent, sections.</summary>
    public static void Show(FrameworkElement target, FlyoutShowOptions options, string? current, Action<string> pick)
    {
        var flyout = new Flyout
        {
            AreOpenCloseAnimationsEnabled = false, ShouldConstrainToRootBounds = true, // inside the window: the only way the hand cursor shows (ARCHITECTURE.md, item 38)
        };
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Look.Brush(Look.MenuBg)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Look.Brush(Look.MenuBorder)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(12)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
        flyout.FlyoutPresenterStyle = style;

        void Choose(string emoji)
        {
            flyout.Hide();
            pick(emoji);
        }

        var search = new TextBox { PlaceholderText = L.T("emoji.search_placeholder"), FontSize = 13, FontFamily = Look.UiFont, VerticalAlignment = VerticalAlignment.Center, Padding = new Thickness(0) };
        Look.BareTextBox(search);
        var line = new Grid { ColumnSpacing = 9 };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(new FontIcon { Glyph = "\uE721", FontFamily = Look.IconFont, FontSize = 12, Foreground = Look.Brush(Look.Muted) });
        Grid.SetColumn(search, 1);
        line.Children.Add(search);
        var box = new Border
        {
            Height = 34, CornerRadius = new CornerRadius(8), Padding = new Thickness(11, 0, 11, 0), Margin = new Thickness(0, 0, 0, 8),
            Background = Look.Brush(Look.CardHover), Child = line,
        };

        // There are over a thousand emoji: only visible rows (and a couple of neighbors) are in the markup, the rest are created on scroll.
        List<(string? Title, IReadOnlyList<string> Items)> rows = [];
        var made = new Dictionary<int, FrameworkElement>();
        var canvas = new Canvas { Width = Columns * CellSize, Background = Look.Brush(Colors.Transparent), HorizontalAlignment = HorizontalAlignment.Left };
        var scroll = new ScrollViewer
        {
            Width = Columns * CellSize + 14, Height = ListHeight, Content = canvas,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
        };

        void Render(double offset)
        {
            var first = (int)(offset / CellSize) - 3;
            var last = (int)((offset + ListHeight) / CellSize) + 3;
            foreach (var i in made.Keys.Where(i => i < first || i > last).ToList())
            {
                canvas.Children.Remove(made[i]);
                made.Remove(i);
            }
            for (var i = Math.Max(0, first); i <= Math.Min(last, rows.Count - 1); i++)
            {
                if (made.ContainsKey(i)) continue;
                FrameworkElement line;
                if (rows[i].Title is { } title)
                    line = new TextBlock
                    {
                        Text = title, FontSize = 12, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Muted),
                        Height = CellSize, Padding = new Thickness(6, 16, 0, 0),
                    };
                else
                {
                    var panel = new StackPanel { Orientation = Orientation.Horizontal, Height = CellSize };
                    foreach (var emoji in rows[i].Items)
                    {
                        var cell = Cell(Glyph(emoji, 20), emoji == current, () => Choose(emoji));
                        cell.Width = cell.Height = CellSize;
                        panel.Children.Add(cell);
                    }
                    line = panel;
                }
                Canvas.SetTop(line, i * CellSize);
                canvas.Children.Add(line);
                made[i] = line;
            }
        }

        void Fill()
        {
            rows = [];
            void Add(string? title, IEnumerable<string> items)
            {
                var chunks = items.Chunk(Columns).ToList();
                if (chunks.Count == 0) return;
                if (title != null) rows.Add((title, []));
                rows.AddRange(chunks.Select(c => ((string?)null, (IReadOnlyList<string>)c)));
            }
            var query = search.Text.Trim();
            if (query.Length == 0)
            {
                Add(L.T("emoji.recent"), Session.Config.RecentEmoji.Take(Columns * 2));
                foreach (var s in EmojiList.Sections) Add(s.Title, s.Items.Select(e => e.Text));
            }
            else
            {
                Add(null, EmojiList.Search(query));
                if (rows.Count == 0) rows.Add((L.T("emoji.nothing_found"), []));
            }
            canvas.Children.Clear();
            made.Clear();
            canvas.Height = rows.Count * CellSize;
            scroll.ChangeView(null, 0, null, true);
            Render(0);
        }

        scroll.ViewChanged += (_, _) => Render(scroll.VerticalOffset);
        search.TextChanged += (_, _) => Fill();
        search.KeyDown += (_, e) =>
        {
            // Enter picks the first found.
            if (e.Key != VirtualKey.Enter || search.Text.Trim().Length == 0) return;
            e.Handled = true;
            if (rows.FirstOrDefault(r => r.Title == null).Items is { Count: > 0 } found) Choose(found[0]);
        };
        Fill();

        var body = new StackPanel();
        body.Children.Add(box);
        body.Children.Add(scroll);
        flyout.Content = body;
        flyout.Opened += (_, _) => search.Focus(FocusState.Programmatic);
        flyout.ShowAt(target, options);
    }
}
