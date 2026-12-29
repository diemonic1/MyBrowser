using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Tabs of other devices (docs/SYNC.md, 5.4). At the top right, left of the buttons and the profile avatar, there is a capsule with a device name and an arrow: present only if
// another device of this profile has tabs. Choose another one — its tabs replace your own: a click opens a copy here
// (and the strip returns to yours), the cross closes the tab on that device, "+" is a new tab here.
public sealed partial class MainWindow
{
    private readonly HandGrid _deviceButton = new() { Background = new SolidColorBrush(Colors.Transparent), Visibility = Visibility.Collapsed };
    private readonly Border _deviceFrame = new() { BorderThickness = new Thickness(1), BorderBrush = new SolidColorBrush(Color.FromArgb(0x8C, 0xD0, 0xD0, 0xD0)) };
    private readonly TextBlock _deviceName = new()
    {
        FontSize = 12.5, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.Text), MaxWidth = 150,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap, VerticalAlignment = VerticalAlignment.Center,
    };
    private DeviceTabStrip _deviceStrip = null!;
    /// <summary>Whose tabs are in the strip; null — own.</summary>
    private string? _device;
    private List<DeviceTabs> _devices = [];

    /// <summary>Both tab strips and the capsule (BuildTitleBar itself puts it at the top right).</summary>
    private Grid BuildTabRow()
    {
        var row = new Grid();
        var hover = new Border { Background = new SolidColorBrush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)), IsHitTestVisible = false };
        var text = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Padding = new Thickness(11, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(_deviceName);
        text.Children.Add(new FontIcon { Glyph = "\uE70D", FontFamily = Look.IconFont, FontSize = 8, Foreground = new SolidColorBrush(Look.Muted), VerticalAlignment = VerticalAlignment.Center });
        _deviceButton.Children.Add(hover);
        _deviceButton.Children.Add(_deviceFrame);
        _deviceButton.Children.Add(text);
        _deviceFrame.SizeChanged += (_, e) => _deviceFrame.CornerRadius = hover.CornerRadius = new CornerRadius(e.NewSize.Height / 2);
        _deviceButton.VerticalAlignment = VerticalAlignment.Bottom;
        Motion.AttachHover(_deviceButton, hover);
        Motion.AttachPress(_deviceButton);
        Hint.Attach(_deviceButton, () => L.T("device_tabs.which_tip"), this, () => HintSide.Below);
        _deviceButton.Tapped += (_, e) => { e.Handled = true; ShowDeviceMenu(); };

        row.Children.Add(_strip);
        _deviceStrip = new DeviceTabStrip(this, _strip, _ui) { Visibility = Visibility.Collapsed };
        _deviceStrip.Opened += tab => OpenTab(tab.Url, WindowContext, activate: true, after: _strip.Tabs.LastOrDefault());
        _deviceStrip.Closed += tab => { if (_device is { } d) SyncHub.CloseOtherTab(d, tab); };
        _deviceStrip.NewTabClicked += () => { ShowDevice(null); OpenStart(); };
        _deviceStrip.SizeChanged += (_, _) => QueueCaption();
        _deviceStrip.LayoutChanged += QueueCaption;
        row.Children.Add(_deviceStrip);
        SizeDeviceButton();
        return row;
    }

    private void QueueCaption() => DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, UpdateCaption);

    /// <summary>As high as the header buttons (depends on the tab height from settings), centred with them.</summary>
    private void SizeDeviceButton()
    {
        _deviceButton.Height = Math.Min(28, TitleButtonHeight - 2);
        _deviceButton.Margin = new Thickness(0, 0, 6, (TitleButtonHeight - _deviceButton.Height) / 2);
    }

    private void ShowDeviceMenu()
    {
        Hint.HideNow();
        var items = new List<Look.MenuItem>
        {
            new(SyncHub.Settings.DeviceName, _device == null, () => ShowDevice(null)) { Glyph = "\uE7F4", Tip = L.T("device_tabs.this_device") },
        };
        items.AddRange(_devices.Select(d => new Look.MenuItem(d.Device, d.DeviceId == _device, () => ShowDevice(d.DeviceId))
        {
            Glyph = "\uE772", Tip = L.T("device_tabs.device_tip", ("count", d.Tabs.Count), ("time", L.Date(d.Utc.ToLocalTime(), "dd.MM HH:mm"))),
        }));
        Look.Menu(items, inside: true).ShowAt(_deviceButton, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    private void ShowDevice(string? id)
    {
        if (_device == id) return;
        _device = id;
        UpdateDevices();
    }

    /// <summary>Sync learned something, another device was chosen or an own tab was opened.</summary>
    private void UpdateDevices()
    {
        if (_closed) return;
        _devices = !IsRegular ? [] : SyncHub.OtherTabs();
        var shown = _devices.FirstOrDefault(d => d.DeviceId == _device);
        if (shown == null) _device = null; // no tabs there any more
        _deviceButton.Visibility = _devices.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        _deviceName.Text = shown?.Device ?? SyncHub.Settings.DeviceName;
        // Own tabs are not hidden but faded out: the strip layout stays alive, and tabs don't jump on return.
        _strip.IsHitTestVisible = shown == null;
        Motion.Fade(_strip, shown == null ? 1 : 0, shown == null ? Motion.Show : Motion.Hide);
        if (shown == null) _deviceStrip.Visibility = Visibility.Collapsed;
        else
        {
            if (_deviceStrip.Visibility == Visibility.Collapsed)
            {
                _deviceStrip.Visibility = Visibility.Visible;
                Motion.SetOpacity(_deviceStrip, 0);
                Motion.Fade(_deviceStrip, 1, Motion.Show);
            }
            _deviceStrip.Show(shown);
        }
        QueueCaption();
    }
}

/// <summary>Strip with another device's tabs: only titles and icons (from the local cache), no pages behind them.</summary>
public sealed partial class DeviceTabStrip : Grid
{
    private const double MinTabWidth = 90;

    private readonly Window _owner;
    private readonly TabStrip _own;
    private readonly UiSettings _s;
    private readonly StackPanel _row = new() { Orientation = Orientation.Horizontal };
    private readonly ScrollViewer _scroll;
    private readonly Grid _newTab;
    private string _shown = "";
    private int _count;

    public event Action<TabState>? Opened;
    public event Action<TabState>? Closed;
    public event Action? NewTabClicked;
    public event Action? LayoutChanged;

    public DeviceTabStrip(Window owner, TabStrip own, UiSettings settings)
    {
        (_owner, _own, _s) = (owner, own, settings);
        _newTab = Look.IconButton("\uE710", 28, 26, 11, "", () => NewTabClicked?.Invoke());
        _newTab.VerticalAlignment = VerticalAlignment.Top;
        Hint.Attach(_newTab, L.T("device_tabs.new_tab_tip"), owner, HintSide.Below);
        _scroll = new ScrollViewer
        {
            Content = _row, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden, VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalScrollMode = ScrollMode.Enabled, VerticalScrollMode = ScrollMode.Disabled, HorizontalAlignment = HorizontalAlignment.Left,
        };
        // There are often many tabs from a phone: the strip scrolls with the wheel.
        _scroll.AddHandler(PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            e.Handled = true;
            _scroll.ChangeView(_scroll.HorizontalOffset - e.GetCurrentPoint(_scroll).Properties.MouseWheelDelta, null, null);
        }), true);
        Children.Add(_scroll);
        SizeChanged += (_, _) => Resize();
    }

    /// <summary>The clickable part of the strip; beyond it is the window title area.</summary>
    public double InteractiveWidth => Math.Min(ActualWidth, _count * TabWidth + 32);

    private double TabWidth => Math.Clamp(Math.Floor((ActualWidth - 90) / Math.Max(1, _count)), MinTabWidth, Math.Clamp(_s.TabWidth, 100, 400));

    private void Resize()
    {
        foreach (var cell in _row.Children.OfType<HandGrid>()) if (cell != _newTab) cell.Width = TabWidth;
        _scroll.MaxWidth = Math.Max(0, ActualWidth - 56); // room for dragging the window
        LayoutChanged?.Invoke();
    }

    public void Show(DeviceTabs device)
    {
        // Sync reports once a minute: the same content is not rebuilt — the highlight under the cursor does not flicker.
        var key = device.DeviceId + "|" + _own.RowHeight + "|" + _s.TabTextSize + "|" + string.Join("|", device.Tabs.Select(t => t.Id + t.Url + t.Title));
        if (key == _shown) return;
        _shown = key;
        Hint.HideNow();
        _count = device.Tabs.Count;
        _row.Children.Clear();
        foreach (var tab in device.Tabs) _row.Children.Add(Cell(tab));
        _newTab.Margin = new Thickness(2, TabStrip.TabTop + (_own.TabHeight - 26) / 2, 2, 0);
        _row.Children.Add(_newTab);
        Resize();
    }

    private HandGrid Cell(TabState tab)
    {
        var cell = new HandGrid { Height = _own.RowHeight, Background = new SolidColorBrush(Colors.Transparent) };
        var hover = new Border
        {
            CornerRadius = _own.TabCorner, Margin = new Thickness(3, TabStrip.TabTop, 3, 0), IsHitTestVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF)),
        };
        var row = new Grid { Margin = new Thickness(13, TabStrip.TabTop, 7, 0) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var box = new Grid { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        var globe = new FontIcon { Glyph = "\uE774", FontFamily = Look.IconFont, FontSize = 13, Foreground = new SolidColorBrush(Look.Muted) };
        box.Children.Add(globe);
        row.Children.Add(box);
        var host = UrlUtil.HostOf(tab.Url);
        var title = new TextBlock
        {
            Text = !string.IsNullOrWhiteSpace(tab.Title) ? tab.Title : host.Length > 0 ? host : tab.Url,
            FontSize = Math.Clamp(_s.TabTextSize, 9, 18), Foreground = new SolidColorBrush(Look.Text), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
        };
        SetColumn(title, 1);
        row.Children.Add(title);
        // Without an Id (old version on that device) the tab cannot be closed remotely.
        if (tab.Id != null)
        {
            var close = Look.IconButton("\uE711", 22, 22, 8.5, "", () => Closed?.Invoke(tab),
                foreground: Look.Muted, hoverBackground: Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), hoverForeground: Look.Text);
            close.VerticalAlignment = VerticalAlignment.Center;
            Hint.Attach(close, L.T("device_tabs.close_tab_tip"), _owner, HintSide.Below);
            Motion.SetOpacity(close, 0);
            cell.PointerEntered += (_, _) => Motion.Fade(close, 1, Motion.HoverIn);
            cell.PointerExited += (_, _) => Motion.Fade(close, 0, Motion.HoverOut);
            SetColumn(close, 2);
            row.Children.Add(close);
        }
        cell.Children.Add(hover);
        cell.Children.Add(row);
        Motion.AttachHover(cell, hover);
        Hint.Attach(cell, () => title.Text + "\n" + tab.Url, _owner, () => HintSide.Below);
        cell.Tapped += (_, e) => { e.Handled = true; Hint.HideNow(); Opened?.Invoke(tab); };
        cell.PointerReleased += (_, e) =>
        {
            if (e.GetCurrentPoint(cell).Properties.PointerUpdateKind != Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased || tab.Id == null) return;
            e.Handled = true;
            Closed?.Invoke(tab);
        };
        _ = LoadIconAsync();
        return cell;

        async Task LoadIconAsync()
        {
            try
            {
                if (await TabIcons.LoadAsync(Session.Files, tab.Url) is not { } icon) return;
                box.Children.Clear();
                box.Children.Add(new Image { Source = icon, Width = 16, Height = 16 });
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }
}
