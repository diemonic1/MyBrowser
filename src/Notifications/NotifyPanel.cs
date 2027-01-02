using System.Collections.ObjectModel;
using System.Collections.Specialized;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// The bell on the sidebar: a card with "do not disturb" mode (as in the notification settings) and a history of the last
/// 10 notifications. The layer is stretched over the whole page: a click outside the card closes it.
/// </summary>
public sealed class NotifyPanel : Grid
{
    private static readonly Color CardBg = Color.FromArgb(255, 0x1F, 0x1F, 0x1F);
    private static Color Muted => Glass.On ? Look.PopupMuted : Color.FromArgb(255, 0x9A, 0x9A, 0x9A);

    private readonly Window _owner;
    private readonly Func<ObservableCollection<NotificationRecord>> _history;
    /// <summary>The history on screen: another profile's window can get a different one after an engine crash.</summary>
    private ObservableCollection<NotificationRecord> _shown = [];
    private readonly Func<string> _status;
    private readonly Func<bool> _isDnd;
    private readonly Action<DateTime?> _setDnd;
    private readonly Action<NotificationRecord> _open;
    private readonly Border _card;
    private readonly TextBlock _statusText = new() { FontSize = 12.5, Foreground = new SolidColorBrush(Muted), FontFamily = Look.UiFont, Margin = new Thickness(16, 0, 16, 8) };
    private readonly WrapPanel _chips = new() { Margin = new Thickness(12, 0, 12, 6) };
    private readonly StackPanel _list = new();
    private readonly TextBlock _empty = new()
    {
        Text = L.T("notifications.empty"), Foreground = new SolidColorBrush(Muted), FontSize = 13, Margin = new Thickness(8, 18, 8, 18),
        HorizontalAlignment = HorizontalAlignment.Center, FontFamily = Look.UiFont,
    };
    private readonly UIElement _clear;
    private bool _pending;

    public bool IsOpen => Visibility == Visibility.Visible;
    public event Action? Closed;

    /// <param name="history">Notifications of the window's profile.</param>
    public NotifyPanel(Window owner, Func<ObservableCollection<NotificationRecord>> history, Action clearHistory, Func<string> status, Func<bool> isDnd, Action<DateTime?> setDnd, Action<NotificationRecord> open)
    {
        _owner = owner; _history = history; _status = status; _isDnd = isDnd; _setDnd = setDnd; _open = open;
        Visibility = Visibility.Collapsed;
        Background = new SolidColorBrush(Colors.Transparent);
        PointerPressed += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject src && IsInside(src, _card)) return;
            Hide();
        };
        var esc = new KeyboardAccelerator { Key = VirtualKey.Escape };
        esc.Invoked += (_, e) => { if (IsOpen) { Hide(); e.Handled = true; } };
        KeyboardAccelerators.Add(esc);

        var head = new Grid { Margin = new Thickness(16, 12, 10, 6) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock
        {
            Text = L.T("notifications.title"), Foreground = new SolidColorBrush(Look.Text), FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        });
        var clearLabel = new TextBlock { Text = L.T("notifications.clear"), FontSize = 13, Foreground = new SolidColorBrush(Look.Accent), FontFamily = Look.UiFont, VerticalAlignment = VerticalAlignment.Center };
        var clear = new HandGrid { Padding = new Thickness(8, 4, 6, 4), Background = new SolidColorBrush(Colors.Transparent) };
        clear.Children.Add(clearLabel);
        clear.PointerEntered += (_, _) => Motion.Fade(clearLabel, 0.7f, Motion.HoverIn);
        clear.PointerExited += (_, _) => Motion.Fade(clearLabel, 1, Motion.HoverOut);
        clear.Tapped += (_, e) => { e.Handled = true; clearHistory(); };
        Grid.SetColumn(clear, 1);
        head.Children.Add(clear);
        _clear = clear;

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(head);
        Grid.SetRow(_statusText, 1);
        root.Children.Add(_statusText);
        Grid.SetRow(_chips, 2);
        root.Children.Add(_chips);
        var scroll = new ScrollViewer
        {
            Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(8, 0, 8, 10),
        };
        Grid.SetRow(scroll, 3);
        root.Children.Add(scroll);

        var shadow = new Border { IsHitTestVisible = false };
        var shade = PanelShadow.Attach(shadow, 12, CardBg);
        _card = new Border
        {
            Background = new SolidColorBrush(CardBg), BorderBrush = new SolidColorBrush(Look.Line2), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Child = root, Width = 380, MaxHeight = 560,
        };
        Glass.Attach(shadow, _card, 12, CardBg, shade);
        _host = new Grid { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(6, 4, 0, 14) };
        _host.Children.Add(shadow);
        _host.Children.Add(_card);
        Children.Add(_host);
    }

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (var e = element; e != null; e = VisualTreeHelper.GetParent(e))
            if (e == container) return true;
        return false;
    }

    private readonly Grid _host;

    /// <summary>The bell the panel opens at: it lines up with it (as in the WPF version), not in the top corner of the page.</summary>
    public FrameworkElement? Anchor { get; set; }

    /// <summary>Panel at the right edge of the page (the bell is in the header on the right), not at the sidebar.</summary>
    public bool AtRight { get; set; }

    public void Show()
    {
        Visibility = Visibility.Visible;
        _shown = _history();
        Refresh();
        PlaceAtAnchor();
        _shown.CollectionChanged += HistoryChanged;
        Motion.SetOpacity(_card, 0);
        Motion.SetTranslation(_card, new System.Numerics.Vector3(AtRight ? 8 : -8, 0, 0));
        Motion.Fade(_card, 1, Motion.Show);
        Motion.Translate(_card, System.Numerics.Vector3.Zero, Motion.Show);
    }

    private void PlaceAtAnchor()
    {
        double top = 4;
        try
        {
            UpdateLayout(); // the panel has just become visible, sizes are not computed yet
            if (Anchor is { XamlRoot: not null } a && XamlRoot != null && ActualHeight > 0)
            {
                _host.Measure(new Windows.Foundation.Size(ActualWidth, double.PositiveInfinity));
                var y = a.TransformToVisual(this).TransformPoint(new Windows.Foundation.Point(0, 0)).Y;
                top = Math.Max(4, Math.Min(y, ActualHeight - _host.DesiredSize.Height));
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
        _host.HorizontalAlignment = AtRight ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _host.Margin = AtRight ? new Thickness(0, top, 12, 14) : new Thickness(6, top, 0, 14);
    }

    public void Hide()
    {
        if (!IsOpen) return;
        _shown.CollectionChanged -= HistoryChanged;
        Visibility = Visibility.Collapsed;
        _list.Children.Clear();
        Closed?.Invoke();
    }

    /// <summary>"Do not disturb" mode changed (also from the notification itself): the panel updates status and buttons.</summary>
    public void RefreshDnd()
    {
        if (IsOpen) BuildDnd();
    }

    private void HistoryChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_pending) return;
        _pending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _pending = false; if (IsOpen) FillList(); });
    }

    private void Refresh()
    {
        BuildDnd();
        FillList();
    }

    private void BuildDnd()
    {
        _statusText.Text = _status();
        _chips.Children.Clear();
        foreach (var (text, off, until) in MainWindow.DndOptions())
        {
            var active = off && !_isDnd();
            var label = new TextBlock { Text = text, FontSize = 12.5, Foreground = new SolidColorBrush(active ? Colors.White : Look.Text), FontFamily = Look.UiFont, VerticalAlignment = VerticalAlignment.Center };
            var chipBox = new Border
            {
                Background = new SolidColorBrush(active ? Look.ActiveCard : Colors.Transparent), CornerRadius = new CornerRadius(13),
                BorderBrush = new SolidColorBrush(Look.Line2), BorderThickness = new Thickness(1), Padding = new Thickness(10, 0, 10, 0), Child = label,
            };
            // Width follows the text (Cyrillic is wider than "length × 7.2"), buttons that do not fit wrap to the next line.
            label.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var chip = Look.Button(chipBox, Math.Ceiling(label.DesiredSize.Width) + 22, 28, "", () => { _setDnd(until()); BuildDnd(); });
            chip.Margin = new Thickness(0, 0, 4, 4);
            _chips.Children.Add(chip);
        }
    }

    private void FillList()
    {
        _list.Children.Clear();
        var items = _shown;
        _clear.Visibility = items.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        _empty.Text = Session.Ui.NotifyHistory ? L.T("notifications.empty") : L.T("notifications.history_off");
        if (items.Count == 0) { _list.Children.Add(_empty); return; }
        foreach (var r in items) _list.Children.Add(Row(r));
    }

    private FrameworkElement Row(NotificationRecord r)
    {
        var grid = new Grid { Padding = new Thickness(10, 8, 10, 8) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var picture = r.AvatarImage as Microsoft.UI.Xaml.Media.ImageSource ?? r.AppIcon as Microsoft.UI.Xaml.Media.ImageSource;
        if (picture != null)
        {
            var box = new Border { Width = 36, Height = 36, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top };
            box.Child = new Image { Source = picture, Stretch = Stretch.UniformToFill };
            grid.Children.Add(box);
        }
        else grid.ColumnDefinitions[0].Width = new GridLength(0);

        var info = new StackPanel();
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(new TextBlock { Text = r.App, Foreground = new SolidColorBrush(Muted), FontSize = 12, FontFamily = Look.UiFont, TextTrimming = TextTrimming.CharacterEllipsis });
        var time = new TextBlock { Text = r.TimeText, Foreground = new SolidColorBrush(Muted), FontSize = 12, FontFamily = Look.UiFont, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(time, 1);
        top.Children.Add(time);
        info.Children.Add(top);
        if (!string.IsNullOrWhiteSpace(r.Title))
            info.Children.Add(new TextBlock
            {
                Text = r.Title, Foreground = new SolidColorBrush(Look.Text), FontSize = 13.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Look.UiFont, Margin = new Thickness(0, 1, 0, 0),
            });
        if (!string.IsNullOrWhiteSpace(r.Body))
            info.Children.Add(new TextBlock
            {
                Text = r.Body, Foreground = new SolidColorBrush(Color.FromArgb(255, 0xCC, 0xCC, 0xCC)), FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
                TextTrimming = TextTrimming.CharacterEllipsis, MaxHeight = 36, FontFamily = Look.UiFont, Margin = new Thickness(0, 1, 0, 0),
            });
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var hover = new Border { CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Glass.Veil(Color.FromArgb(255, 0x2C, 0x2C, 0x2C))), IsHitTestVisible = false };
        var row = new HandGrid { Margin = new Thickness(0, 0, 0, 2), Background = new SolidColorBrush(Colors.Transparent) };
        row.Children.Add(hover);
        row.Children.Add(grid);
        Motion.AttachHover(row, hover);
        row.Tapped += (_, e) => { e.Handled = true; Hide(); _open(r); };
        return row;
    }
}
