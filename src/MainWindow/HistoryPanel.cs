using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>A row of the history list.</summary>
internal sealed partial class VisitRow : HandGrid
{
    /// <summary>The cursor came to the row or left it.</summary>
    public Action<bool> ShowHot { get; set; } = _ => { };
}

/// <summary>
/// Profile browsing history (stage 5 of the plan; in the WPF version a popup in MainWindow.xaml and MainWindow.Profiles.cs): visited
/// pages by day, search by title and address, a "go to date" calendar, a trash can on a row, "Clear history".
/// The panel is an ordinary element over the page, to the right of the sidebar: a separate window as in the WPF version is not needed.
/// The list is loaded in portions while scrolling: all at once (thousands of rows with icons) would hang the window.
/// </summary>
public sealed class HistoryPanel : Grid
{
    private const double PanelWidth = 480;
    private const int Page = 20;
    /// <summary>Approximate row height: how many rows are needed to fill the panel with a margin.</summary>
    private const double RowHeight = 34;

    private static Color CardBg => Glass.Veil(Color.FromArgb(255, 0x20, 0x20, 0x20), 0x1A);
    private static Color Field => Glass.Veil(Color.FromArgb(255, 0x22, 0x22, 0x26), 0x1A);
    private static readonly Color PanelBg = Color.FromArgb(255, 0x1A, 0x1A, 0x1A);
    private static Color Subtle => Glass.On ? Color.FromArgb(255, 0xA0, 0xA0, 0xA0) : Color.FromArgb(255, 0x55, 0x55, 0x55);

    private readonly Window _owner;
    private readonly Func<HistoryEntry, Task<ImageSource?>> _iconLoader;
    /// <summary>Whose history: asked every time, after an engine crash in another profile's window it is already new.</summary>
    private readonly Func<BrowsingHistory> _source;
    private BrowsingHistory History => _source();

    private readonly Grid _stage = new();
    private readonly Border _box;
    private readonly TextBox _search = new();
    private readonly FontIcon _searchGlyph = new();
    private readonly Grid _searchClear;
    private readonly Border _calendar = new();
    private readonly TextBlock _empty = new();
    private readonly ScrollViewer _scroll = new();
    private readonly StackPanel _rows = new();
    private readonly StackPanel _headerButtons = new() { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Grid _calendarButton;
    private readonly FrameworkElement _clearButton;

    /// <summary>Records the open list works with: a snapshot of history at filling time (new visits are inserted at the start).</summary>
    private List<HistoryEntry> _shown = new();
    private int _next;
    private string? _day;
    private DateTime? _dayFilter;
    private DateTime _calendarMonth;
    private bool _filling, _morePending;
    private VisitRow? _hot;
    /// <summary>Empty space under the last row: keeps rows in place while records are deleted one after another.</summary>
    private double _tail;
    /// <summary>When a record was last deleted with the trash can (<see cref="Environment.TickCount64"/>).</summary>
    private long _lastDelete;
    /// <summary>For this long after a deletion a click past the trash can does not open a page: most likely it is one more fast click on the trash can.</summary>
    private const int DeleteSeriesMs = 400;
    private int _version;

    public bool IsOpen { get; private set; }

    /// <summary>A record was chosen: the address opens in a new tab.</summary>
    public event Action<string>? OpenRequested;

    public HistoryPanel(Window owner, Func<BrowsingHistory> source, Func<HistoryEntry, Task<ImageSource?>> iconLoader)
    {
        _source = source;
        _owner = owner;
        _iconLoader = iconLoader;
        Background = new SolidColorBrush(Colors.Transparent); // a click outside the panel closes it
        Visibility = Visibility.Collapsed;
        PointerPressed += (_, e) => { if (ReferenceEquals(e.OriginalSource, this)) Hide(); };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape) return;
            e.Handled = true;
            Hide();
        };

        _stage.Width = PanelWidth;
        _stage.HorizontalAlignment = HorizontalAlignment.Left;
        _stage.VerticalAlignment = VerticalAlignment.Stretch;
        _stage.Margin = new Thickness(6, 8, 0, 8);

        var shadow = new Border { IsHitTestVisible = false };
        var shade = PanelShadow.Attach(shadow, 12, PanelBg);
        _stage.Children.Add(shadow);

        _box = new Border
        {
            Background = new SolidColorBrush(PanelBg), BorderBrush = new SolidColorBrush(Look.Line2), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
        };
        Glass.Attach(shadow, _box, 12, PanelBg, shade);
        _stage.Children.Add(_box);

        var layout = new Grid();
        for (var i = 0; i < 5; i++) layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _box.Child = layout;

        // Header
        var header = new Grid { Margin = new Thickness(19, 14, 12, 7) };
        header.Children.Add(new TextBlock
        {
            Text = L.T("history.title_caps"), Foreground = new SolidColorBrush(Look.PopupMuted), FontSize = 13.8, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center,
        });
        _calendarButton = Look.IconButton("", 32, 30, 15, "", ToggleCalendar);
        _calendarButton.Margin = new Thickness(0, 0, 10, 0);
        Hint.Attach(_calendarButton, L.T("history.go_to_date"), owner, HintSide.Below);
        _clearButton = LinkButton(L.T("history.clear"), 14.4, AskClear);
        _headerButtons.Children.Add(_calendarButton);
        _headerButtons.Children.Add(_clearButton);
        header.Children.Add(_headerButtons);
        layout.Children.Add(header);

        // History search: by page title and address (all words of the query)
        var searchBox = new Border
        {
            Margin = new Thickness(14, 0, 14, 10), Height = 38, CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Field), BorderBrush = new SolidColorBrush(Look.Line), BorderThickness = new Thickness(1),
        };
        Grid.SetRow(searchBox, 1);
        var searchGrid = new Grid();
        _searchGlyph.Glyph = "";
        _searchGlyph.FontFamily = Look.IconFont;
        _searchGlyph.FontSize = 14;
        _searchGlyph.Foreground = new SolidColorBrush(Subtle);
        _searchGlyph.Margin = new Thickness(13, 0, 0, 0);
        _searchGlyph.HorizontalAlignment = HorizontalAlignment.Left;
        _searchGlyph.VerticalAlignment = VerticalAlignment.Center;
        _searchGlyph.IsHitTestVisible = false;
        searchGrid.Children.Add(_searchGlyph);
        _search.PlaceholderText = L.T("history.search_placeholder");
        _search.FontSize = 14.4;
        _search.BorderThickness = new Thickness(0);
        _search.MinHeight = 0;
        _search.Padding = new Thickness(0);
        _search.Margin = new Thickness(36, 0, 36, 0);
        _search.VerticalAlignment = VerticalAlignment.Center;
        _search.IsSpellCheckEnabled = false;
        _search.IsTextPredictionEnabled = false;
        Look.SetSelection(_search);
        Look.BareTextBox(_search);
        _search.TextChanged += (_, _) =>
        {
            _searchClear!.Visibility = _search.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
            if (!_filling && IsOpen) Fill(_dayFilter);
        };
        searchGrid.Children.Add(_search);
        _searchClear = Look.IconButton("", 28, 28, 11, "", () => { _search.Text = ""; _search.Focus(FocusState.Programmatic); }, Look.Text);
        _searchClear.HorizontalAlignment = HorizontalAlignment.Right;
        _searchClear.Margin = new Thickness(0, 0, 4, 0);
        _searchClear.Visibility = Visibility.Collapsed;
        Hint.Attach(_searchClear, L.T("history.clear_search"), owner, HintSide.Below);
        searchGrid.Children.Add(_searchClear);
        searchBox.Child = searchGrid;
        layout.Children.Add(searchBox);

        // Calendar: days with records are highlighted, a click shows the list from that day
        _calendar.Margin = new Thickness(14, 0, 14, 8);
        _calendar.Padding = new Thickness(10, 8, 10, 8);
        _calendar.CornerRadius = new CornerRadius(10);
        _calendar.Background = new SolidColorBrush(Field);
        _calendar.Visibility = Visibility.Collapsed;
        Grid.SetRow(_calendar, 2);
        layout.Children.Add(_calendar);

        var line = new Border { Height = 1, Background = new SolidColorBrush(Look.Line) };
        Grid.SetRow(line, 3);
        layout.Children.Add(line);

        _empty.FontSize = 15.6;
        _empty.Foreground = new SolidColorBrush(Look.PopupMuted);
        _empty.Margin = new Thickness(19, 22, 19, 17);
        _empty.Visibility = Visibility.Collapsed;
        Grid.SetRow(_empty, 4);
        layout.Children.Add(_empty);

        _scroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
        _scroll.Margin = new Thickness(0, 4, 0, 6);
        _scroll.Content = _rows;
        _scroll.ViewChanged += (_, _) => MoreOnScroll();
        _scroll.PointerExited += (_, e) =>
        {
            var p = e.GetCurrentPoint(_scroll).Position;
            if (p.X >= 0 && p.Y >= 0 && p.X < _scroll.ActualWidth && p.Y < _scroll.ActualHeight) return; // only the row under the cursor is gone
            SetHot(null);
            SetTail(0);
        };
        Grid.SetRow(_scroll, 5);
        layout.Children.Add(_scroll);

        Children.Add(_stage);
    }

    // ───────────────────────────── show and hide ─────────────────────────────

    /// <summary>Opens the panel: search starts blank, the list from the newest records. The cursor is in search at once.</summary>
    /// <summary>The panel is at the right edge of the page (the history button is in the header on the right), not at the sidebar.</summary>
    public bool AtRight { get; set; }

    public void Show()
    {
        if (IsOpen) return;
        _stage.HorizontalAlignment = AtRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _stage.Margin = AtRight ? new Thickness(0, 8, 12, 8) : new Thickness(6, 8, 0, 8);
        IsOpen = true;
        _version++;
        _calendar.Visibility = Visibility.Collapsed;
        _filling = true;
        _search.Text = "";
        _filling = false;
        // The list is filled before showing and at full height at once: loading right after opening would redraw the panel.
        Fill(null);
        Visibility = Visibility.Visible;
        Motion.SetOpacity(_stage, 0);
        Motion.SetTranslation(_stage, new Vector3(AtRight ? 12 : -12, 0, 0));
        Motion.Fade(_stage, 1, Motion.Show);
        Motion.Translate(_stage, Vector3.Zero, Motion.Show);
        DispatcherQueue.TryEnqueue(() => _search.Focus(FocusState.Programmatic));
    }

    public void Hide()
    {
        if (!IsOpen) return;
        IsOpen = false;
        var version = ++_version;
        Motion.Fade(_stage, 0, Motion.Hide, () =>
        {
            if (version != _version) return;
            Visibility = Visibility.Collapsed;
            _hot = null;
            _rows.Children.Clear(); // rows with icons are not kept while history is closed
        });
    }

    // ───────────────────────────── list ─────────────────────────────

    /// <summary>A record matches the query: every query word is in the title or address (case-insensitive).</summary>
    private static bool Matches(HistoryEntry entry, string[] words)
    {
        foreach (var word in words)
            if (!SearchText.Contains(entry.Title, word)
                && !entry.Url.Contains(word, StringComparison.OrdinalIgnoreCase))
                return false;
        return true;
    }

    /// <summary>Fills the list: from the newest records or, if a day is chosen, from that day and earlier.</summary>
    private void Fill(DateTime? day)
    {
        _dayFilter = day;
        var words = _search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var searching = words.Length > 0;
        _shown = searching ? History.Items.Where(x => Matches(x, words)).ToList() : History.Items.ToList();
        _day = null;
        _next = 0;
        if (day is { } d)
        {
            var limit = d.Date.AddDays(1);
            _next = _shown.FindIndex(x => x.TimeUtc.ToLocalTime() < limit);
            if (_next < 0) _next = _shown.Count;
        }
        _hot = null;
        _rows.Children.Clear();
        SetTail(0);
        _scroll.ChangeView(null, 0, null, true);
        // At once as many rows as fill the panel with a margin.
        var height = _stage.ActualHeight > 0 ? _stage.ActualHeight : 800;
        More(Math.Max(Page, (int)((height + 400) / RowHeight)));
        var empty = _rows.Children.Count == 0;
        _empty.Text = searching
            ? (_shown.Count == 0 ? L.T("history.nothing_found") : L.T("history.nothing_found_before"))
            : _shown.Count == 0 ? L.T("history.empty") : L.T("history.empty_before");
        _empty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        var any = History.Items.Count > 0;
        _clearButton.Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        _calendarButton.Visibility = _clearButton.Visibility;
    }

    /// <summary>The next <paramref name="count"/> records (with day headers).</summary>
    private void More(int count = Page)
    {
        var end = Math.Min(_shown.Count, _next + count);
        for (var i = _next; i < end; i++)
        {
            var entry = _shown[i];
            var d = BrowsingHistory.DayText(entry.TimeUtc);
            if (d != _day)
            {
                _rows.Children.Add(new TextBlock
                {
                    Text = d, Foreground = new SolidColorBrush(Look.PopupMuted), FontSize = 14.4, FontWeight = FontWeights.SemiBold,
                    Margin = new Thickness(19, 12, 19, 5), Tag = "day",
                });
                _day = d;
            }
            _rows.Children.Add(BuildRow(entry));
        }
        _next = end;
    }

    private void MoreOnScroll()
    {
        if (_morePending || _next >= _shown.Count) return;
        if (_scroll.VerticalOffset + _scroll.ViewportHeight < _scroll.ExtentHeight - _tail - 300) return;
        _morePending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            _morePending = false;
            if (IsOpen) More();
        });
    }

    private FrameworkElement BuildRow(HistoryEntry entry)
    {
        var row = new VisitRow { Margin = new Thickness(7, 1, 7, 1), Background = new SolidColorBrush(Colors.Transparent) };
        var hover = new Border { CornerRadius = new CornerRadius(10), Background = new SolidColorBrush(CardBg) };
        Motion.SetOpacity(hover, 0);
        row.Children.Add(hover);

        var content = new Grid { Margin = new Thickness(12, 7, 12, 7) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // A globe only for a record without an icon: otherwise it shows through the transparent parts of the icon.
        var icon = new Grid { Width = 19, Height = 19, Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        var globe = new FontIcon
        {
            Glyph = "", FontFamily = Look.IconFont, FontSize = 15.6, Foreground = new SolidColorBrush(Look.PopupMuted),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var image = new Image { Width = 19, Height = 19 };
        icon.Children.Add(globe);
        icon.Children.Add(image);
        content.Children.Add(icon);
        _ = LoadIconAsync(entry, image, globe);

        var texts = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        texts.Children.Add(new TextBlock
        {
            Text = entry.DisplayTitle, Foreground = new SolidColorBrush(Look.Text), FontSize = 15.6,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });
        texts.Children.Add(new TextBlock
        {
            Text = entry.Host, Foreground = new SolidColorBrush(Subtle), FontSize = 13.8, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(texts, 1);
        content.Children.Add(texts);

        var right = new Grid { Margin = new Thickness(12, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var time = new TextBlock
        {
            Text = entry.TimeText, Foreground = new SolidColorBrush(Subtle), FontSize = 14.4,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        // Under the cursor a trash can replaces the time: delete the record at once, without a question.
        var trash = Look.IconButton("", 30, 30, 14, "", () => Delete(entry, row));
        trash.HorizontalAlignment = HorizontalAlignment.Right;
        trash.Margin = new Thickness(0, -6, -6, -6);
        trash.Visibility = Visibility.Collapsed;
        Hint.Attach(trash, L.T("history.delete_entry"), _owner, HintSide.Below);
        right.Children.Add(time);
        right.Children.Add(trash);
        Grid.SetColumn(right, 2);
        content.Children.Add(right);
        row.Children.Add(content);

        row.ShowHot = on =>
        {
            Motion.Fade(hover, on ? 1 : 0, on ? Motion.HoverIn : Motion.HoverOut);
            time.Opacity = on ? 0 : 1;
            trash.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        };
        void Leave() { if (_hot == row) SetHot(null); }
        row.PointerEntered += (_, _) => SetHot(row);
        row.PointerExited += (_, _) => Leave();
        row.PointerCanceled += (_, _) => Leave();
        // The trash can takes the press itself (Look.Button), so it does not reach the row.
        var pressed = false;
        row.PointerPressed += (_, e) => pressed = e.GetCurrentPoint(row).Properties.IsLeftButtonPressed
            && Environment.TickCount64 - _lastDelete > DeleteSeriesMs;
        row.PointerReleased += (_, e) =>
        {
            if (!pressed) return;
            pressed = false;
            var p = e.GetCurrentPoint(row).Position;
            if (p.X < 0 || p.Y < 0 || p.X > row.ActualWidth || p.Y > row.ActualHeight) return;
            Hide();
            OpenRequested?.Invoke(entry.Url);
        };
        row.PointerExited += (_, _) => pressed = false;
        Hint.Attach(row, entry.Url, _owner, HintSide.Below);
        return row;
    }

    private async Task LoadIconAsync(HistoryEntry entry, Image image, FontIcon globe)
    {
        try
        {
            if (await _iconLoader(entry) is not { } icon) return;
            image.Source = icon;
            globe.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>
    /// The trash can of a history row: the record is deleted at once, without a question. The next row takes exactly the place of the deleted one
    /// and its trash can is ready at once, so records can be deleted by clicking fast without moving the mouse.
    /// </summary>
    private void Delete(HistoryEntry entry, VisitRow row)
    {
        History.Remove(entry);
        var shown = _shown.IndexOf(entry);
        if (shown >= 0)
        {
            _shown.RemoveAt(shown);
            if (shown < _next) _next--;
        }
        var i = _rows.Children.IndexOf(row);
        if (i < 0) return;
        _lastDelete = Environment.TickCount64;
        if (_hot == row) _hot = null;
        var top = TopOf(row);
        var offset = _scroll.VerticalOffset;
        // While the rows are rearranged the list must not become shorter than the scroll position, or it would jump.
        SetTail(_tail + row.ActualHeight + 100);
        _rows.Children.RemoveAt(i);
        // A day header with no records left under it is removed too.
        if (i > 0 && _rows.Children[i - 1] is FrameworkElement { Tag: "day" }
            && (i == _rows.Children.Count || _rows.Children[i] is FrameworkElement { Tag: "day" }))
        {
            _rows.Children.RemoveAt(--i);
            // The next load starts from this same day: the header appears again if there are still records.
            if (i == _rows.Children.Count) _day = null;
        }
        if (_shown.Count == 0) { Fill(null); return; }
        if (i >= _rows.Children.Count && _next < _shown.Count) More();
        if (_rows.Children.Count == 0) { Fill(null); return; } // the chosen day and everything before it is deleted
        KeepUnderCursor(i, top, offset);
        MoreOnScroll(); // the list became shorter, and it may be not scrolled at all
    }

    /// <summary>
    /// Scrolls the list so that the row after the deleted one (after the last one: the row before it) stands where the deleted one stood, at <paramref name="top"/>
    /// with scroll <paramref name="offset"/>, and shows its trash can. WinUI itself tells about the cursor over a row only when the mouse moves.
    /// </summary>
    private void KeepUnderCursor(int index, double top, double offset)
    {
        var next = _rows.Children.Skip(index).OfType<VisitRow>().FirstOrDefault() ?? _rows.Children.Take(index).OfType<VisitRow>().LastOrDefault();
        _rows.UpdateLayout();
        var wanted = next == null ? offset : offset + TopOf(next) - top;
        var target = Math.Max(0, wanted);
        // Exactly as much empty space below as this scroll position needs; it goes away with the cursor.
        SetTail(target > 0 ? Math.Max(0, target + _scroll.ViewportHeight - (_rows.DesiredSize.Height - _tail)) : 0);
        _scroll.UpdateLayout();
        if (Math.Abs(target - _scroll.VerticalOffset) > 0.5) _scroll.ChangeView(null, target, null, true);
        if (next != null && Math.Abs(target - wanted) < 1) SetHot(next);
    }

    private double TopOf(UIElement row) => row.TransformToVisual(_rows).TransformPoint(default).Y;

    private void SetTail(double height)
    {
        if (_tail == height) return;
        _tail = height;
        _rows.Padding = new Thickness(0, 0, 0, height);
    }

    /// <summary>The row under the cursor: highlighted, with a trash can instead of the time. There is only one.</summary>
    private void SetHot(VisitRow? row)
    {
        if (_hot == row) return;
        _hot?.ShowHot(false);
        _hot = row;
        row?.ShowHot(true);
    }

    // ───────────────────────────── clearing ─────────────────────────────

    /// <summary>Asks with the program's dialog for what period (before the given moment, UTC) to clear history; null: cancelled.</summary>
    public Func<BrowsingHistory, DateTime, Task<HistoryPeriod?>> AskPeriod { get; set; } = (_, _) => Task.FromResult<HistoryPeriod?>(null);

    private async void AskClear()
    {
        try
        {
            var (history, now) = (History, DateTime.UtcNow);
            if (await AskPeriod(history, now) is not { } period) return;
            history.Clear(period, now);
            if (IsOpen) Fill(period == HistoryPeriod.All ? null : _dayFilter);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Link button (LinkButton style of the WPF version): grey text, lighter under the cursor, corner radius 6.</summary>
    private static FrameworkElement LinkButton(string text, double size, Action click, bool danger = false)
    {
        var normal = danger ? Color.FromArgb(255, 0xFF, 0x8A, 0x8A) : Look.PopupMuted;
        var hot = danger ? Color.FromArgb(255, 0xFF, 0xB0, 0xB0) : Look.Text;
        var label = new TextBlock
        {
            Text = text, FontSize = size, Foreground = new SolidColorBrush(normal),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var hover = new Border { CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Look.RowHover) };
        var cell = new HandGrid { Background = new SolidColorBrush(Colors.Transparent), VerticalAlignment = VerticalAlignment.Center };
        label.Margin = new Thickness(8, 4, 8, 4);
        cell.Children.Add(hover);
        cell.Children.Add(label);
        Motion.AttachHover(cell, hover);
        cell.PointerEntered += (_, _) => label.Foreground = new SolidColorBrush(hot);
        cell.PointerExited += (_, _) => label.Foreground = new SolidColorBrush(normal);
        Motion.AttachPress(label);
        var pressed = false;
        cell.PointerPressed += (_, e) => pressed = e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed;
        cell.PointerReleased += (_, e) =>
        {
            if (!pressed) return;
            pressed = false;
            var p = e.GetCurrentPoint(cell).Position;
            if (p.X >= 0 && p.Y >= 0 && p.X <= cell.ActualWidth && p.Y <= cell.ActualHeight) click();
        };
        cell.PointerExited += (_, _) => pressed = false;
        return cell;
    }

    // ───────────────────────────── calendar ─────────────────────────────

    private void ToggleCalendar()
    {
        if (_calendar.Visibility == Visibility.Visible)
        {
            _calendar.Visibility = Visibility.Collapsed;
            return;
        }
        var first = _next > 0 && _next - 1 < _shown.Count ? _shown[Math.Max(0, _next - 1)].TimeUtc.ToLocalTime() : DateTime.Now;
        _calendarMonth = new DateTime(first.Year, first.Month, 1);
        BuildCalendar();
        _calendar.Visibility = Visibility.Visible;
    }

    /// <summary>A month in the history calendar: days when something was opened are bright and clickable.</summary>
    private void BuildCalendar()
    {
        var days = History.Items.Select(x => x.TimeUtc.ToLocalTime().Date).ToHashSet();
        var text = new SolidColorBrush(Look.Text);
        var subtle = new SolidColorBrush(Subtle);
        var root = new StackPanel();

        var head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        Grid.SetColumnSpan(head, 1);
        Grid Arrow(string glyph, int delta, HorizontalAlignment side, bool enabled)
        {
            var b = Look.IconButton(glyph, 30, 28, 11, "", () => { _calendarMonth = _calendarMonth.AddMonths(delta); BuildCalendar(); });
            b.HorizontalAlignment = side;
            if (!enabled) Look.SetEnabled(b, false);
            return b;
        }
        head.Children.Add(Arrow("", -1, HorizontalAlignment.Left, true));
        var month = L.Date(_calendarMonth, "MMMM yyyy");
        head.Children.Add(new TextBlock
        {
            Text = char.ToUpper(month[0]) + month[1..], Foreground = text, FontSize = 14, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        });
        head.Children.Add(Arrow("", 1, HorizontalAlignment.Right, _calendarMonth.AddMonths(1) <= DateTime.Today));
        root.Children.Add(head);

        var grid = new Grid();
        for (var c = 0; c < 7; c++) grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var names = new[] { L.T("common.weekdays_short.monday"), L.T("common.weekdays_short.tuesday"), L.T("common.weekdays_short.wednesday"), L.T("common.weekdays_short.thursday"), L.T("common.weekdays_short.friday"), L.T("common.weekdays_short.saturday"), L.T("common.weekdays_short.sunday") };
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        for (var c = 0; c < 7; c++)
        {
            var name = new TextBlock { Text = names[c], Foreground = subtle, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 4) };
            Grid.SetColumn(name, c);
            grid.Children.Add(name);
        }
        var offset = ((int)_calendarMonth.DayOfWeek + 6) % 7;
        for (var day = _calendarMonth; day.Month == _calendarMonth.Month; day = day.AddDays(1))
        {
            var index = offset + day.Day - 1;
            var row = 1 + index / 7;
            while (grid.RowDefinitions.Count <= row) grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var has = days.Contains(day);
            var date = day;
            var today = day == DateTime.Today;
            // A day with records gets a hand cursor (as in the WPF version), an empty one a tooltip saying why it cannot be clicked.
            var cell = has ? new HandGrid() : new Grid();
            cell.Height = 30;
            cell.Margin = new Thickness(2);
            cell.CornerRadius = new CornerRadius(8);
            cell.Background = new SolidColorBrush(Colors.Transparent);
            cell.BorderBrush = today ? new SolidColorBrush(Look.Accent) : null;
            cell.BorderThickness = new Thickness(today ? 1 : 0);
            cell.Children.Add(new TextBlock
            {
                Text = day.Day.ToString(), FontSize = 13, Foreground = has ? text : subtle,
                FontWeight = has ? FontWeights.SemiBold : FontWeights.Normal,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            });
            if (!has && day <= DateTime.Today) Hint.Attach(cell, L.T("history.empty_day"), _owner, HintSide.Below);
            Grid.SetRow(cell, row);
            Grid.SetColumn(cell, index % 7);
            if (has)
            {
                cell.PointerEntered += (_, _) => cell.Background = new SolidColorBrush(CardBg);
                cell.PointerExited += (_, _) => cell.Background = new SolidColorBrush(Colors.Transparent);
                var pressed = false;
                cell.PointerPressed += (_, e) => pressed = e.GetCurrentPoint(cell).Properties.IsLeftButtonPressed;
                cell.PointerReleased += (_, _) =>
                {
                    if (!pressed) return;
                    pressed = false;
                    _calendar.Visibility = Visibility.Collapsed;
                    Fill(date);
                };
            }
            grid.Children.Add(cell);
        }
        root.Children.Add(grid);

        var latest = LinkButton(L.T("history.to_latest"), 13, () => { _calendar.Visibility = Visibility.Collapsed; Fill(null); });
        latest.HorizontalAlignment = HorizontalAlignment.Center;
        latest.Margin = new Thickness(0, 6, 0, 2);
        root.Children.Add(latest);
        _calendar.Child = root;
    }
}
