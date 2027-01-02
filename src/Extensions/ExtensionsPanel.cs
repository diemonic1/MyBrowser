using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Extension manager (like ExtensionsManagerPopup and ExtensionList of the WPF version): a card in the top right corner of the page, under
/// the manager button. Two views (UiSettings.ExtPopupMode): professional (a row with number, buttons and switch) and
/// compact (as in Yandex Browser: icon and name, pin and "⋯" on hover). The layer covers the whole page: a click outside
/// the card closes it.
/// </summary>
public sealed class ExtensionsPanel : Grid
{
    private static readonly Color Bg = Color.FromArgb(255, 0x1F, 0x1F, 0x1F);
    private static Color RowBg => Glass.Veil(Color.FromArgb(255, 0x27, 0x27, 0x27), 0x12);
    private static Color RowHover => Glass.Veil(Color.FromArgb(255, 0x32, 0x32, 0x32));
    private static Color ButtonBg => Glass.Veil(Color.FromArgb(255, 0x3A, 0x3A, 0x3A), 0x1C);
    private static Color ButtonHover => Glass.Veil(Color.FromArgb(255, 0x4A, 0x4A, 0x4A), 0x2C);
    private static readonly Color DevBadge = Color.FromArgb(255, 0x8D, 0x23, 0x59);
    private static readonly Color ToggleOn = Color.FromArgb(255, 0x07, 0x7B, 0x10);
    private static readonly Color ToggleOff = Color.FromArgb(255, 0x55, 0x55, 0x55);
    private static readonly Color TextColor = Color.FromArgb(255, 0xE8, 0xE8, 0xE8);
    private static Color MutedColor => Glass.On ? Look.PopupMuted : Color.FromArgb(255, 0x9A, 0x9A, 0x9A);
    private static readonly Color Divider = Color.FromArgb(255, 0x3A, 0x3A, 0x3A);

    private static SolidColorBrush B(Color c) => new(c);

    private readonly MainWindow _owner;
    /// <summary>Extensions of the window's profile.</summary>
    private ProfileExtensions Set => _owner.ExtensionsHere;
    private readonly Border _card;
    // The list and counter are recreated on every opening (BuildCard): an element left as a child of the old card
    // cannot be added to a new one (COMException 0x800F1000), and the manager stopped opening.
    private ScrollViewer _scroll = NewScroll();
    private TextBlock _count = NewCount();
    private TextBox? _search;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchTimer;
    private bool _pro;
    private bool _pending;
    /// <summary>Place of the "all extensions" switch in the header and the state it shows (null: not created yet).</summary>
    private Border _all = new();
    private bool? _allOn;

    public bool IsOpen => Visibility == Visibility.Visible;

    public ExtensionsPanel(MainWindow owner)
    {
        _owner = owner;
        Visibility = Visibility.Collapsed;
        Background = B(Colors.Transparent);
        PointerPressed += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject src && Inside(src, _host)) return; // the card and resize handles
            Hide();
        };
        var esc = new KeyboardAccelerator { Key = VirtualKey.Escape };
        esc.Invoked += (_, e) =>
        {
            if (!IsOpen || _owner.Dialogs.IsOpen) return; // Esc closes the question dialog above the manager, not the manager
            Hide();
            e.Handled = true;
        };
        KeyboardAccelerators.Add(esc);

        var shadow = new Border { IsHitTestVisible = false };
        var shade = PanelShadow.Attach(shadow, 12, Bg);
        _card = new Border
        {
            Background = B(Bg), BorderBrush = B(Look.Line2), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(12),
        };
        Glass.Attach(shadow, _card, 12, Bg, shade);
        _host = new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 14, 14) };
        _host.Children.Add(shadow);
        _host.Children.Add(_card);
        AddGrips();
        Children.Add(_host);
        Children.Add(_focusCatcher);
        SizeChanged += (_, _) => { if (IsOpen) Place(); };
    }

    private readonly Grid _host;
    private UiSettings? _ui;
    private FrameworkElement? _anchor;
    private const double MinW = 280, MinH = 220;

    /// <summary>
    /// Resize handles: left and bottom edges and the bottom left corner (the card is anchored to the button at the top right, like the manager
    /// window in the WPF version). The size is remembered separately for each view.
    /// </summary>
    private void AddGrips()
    {
        (HorizontalAlignment H, VerticalAlignment V, Microsoft.UI.Input.InputSystemCursorShape Cursor, bool X, bool Y)[] grips =
        [
            (HorizontalAlignment.Left, VerticalAlignment.Stretch, Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast, true, false),
            (HorizontalAlignment.Stretch, VerticalAlignment.Bottom, Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth, false, true),
            (HorizontalAlignment.Left, VerticalAlignment.Bottom, Microsoft.UI.Input.InputSystemCursorShape.SizeNortheastSouthwest, true, true),
        ];
        foreach (var g in grips)
        {
            var grip = new CursorGrid(g.Cursor)
            {
                HorizontalAlignment = g.H, VerticalAlignment = g.V,
                Width = g.H == HorizontalAlignment.Stretch ? double.NaN : (g.Y ? 16 : 8),
                Height = g.V == VerticalAlignment.Stretch ? double.NaN : (g.X ? 16 : 8),
                Margin = new Thickness(g.X ? -4 : 0, 0, 0, g.Y ? -4 : 0),
            };
            double w0 = 0, h0 = 0;
            grip.OnDrag(
                () => { w0 = _card.Width; h0 = _card.Height; },
                (dx, dy) =>
                {
                    var (maxW, maxH) = Limits();
                    if (g.X) _card.Width = Math.Clamp(w0 - dx, MinW, Math.Max(MinW, maxW));
                    if (g.Y) _card.Height = Math.Clamp(h0 + dy, MinH, Math.Max(MinH, maxH));
                },
                Remember);
            _host.Children.Add(grip);
        }
    }

    private void Remember()
    {
        if (_ui == null) return;
        if (_pro) { _ui.ExtProWidth = Math.Round(_card.Width); _ui.ExtProHeight = Math.Round(_card.Height); }
        else { _ui.ExtCompactWidth = Math.Round(_card.Width); _ui.ExtCompactHeight = Math.Round(_card.Height); }
        ExtensionsHub.SaveUi();
    }

    /// <summary>How much space the card has on the page at the current position.</summary>
    private (double W, double H) Limits() =>
        (ActualWidth - _host.Margin.Right - 8, ActualHeight - _host.Margin.Top - 12);

    /// <summary>
    /// Under the manager button, aligned to its right edge; the size is the saved one but not bigger than the page (not clipped in a small window).
    /// </summary>
    private void Place()
    {
        if (_ui == null || ActualWidth <= 0) return;
        var right = 14.0;
        var top = 4.0;
        if (_anchor is { XamlRoot: not null } a)
        {
            try
            {
                var corner = a.TransformToVisual(this).TransformPoint(new Windows.Foundation.Point(a.ActualWidth, a.ActualHeight));
                right = Math.Clamp(ActualWidth - corner.X, 4, Math.Max(4, ActualWidth - MinW - 4));
                top = Math.Max(4, corner.Y + 4);
            }
            catch { /* the button is gone: top right corner */ }
        }
        _host.Margin = new Thickness(0, top, right, 12);
        var (maxW, maxH) = Limits();
        _card.Width = Math.Clamp(_pro ? _ui.ExtProWidth : _ui.ExtCompactWidth, MinW, Math.Max(MinW, maxW));
        _card.Height = Math.Clamp(_pro ? _ui.ExtProHeight : _ui.ExtCompactHeight, MinH, Math.Max(MinH, maxH));
    }

    /// <summary>
    /// An invisible element that takes focus from the page in compact view (there is no search field there): while focus is in the page,
    /// keys go to the engine and Esc does not reach the manager.
    /// </summary>
    private readonly ContentControl _focusCatcher = new()
    {
        IsTabStop = true, Width = 0, Height = 0, UseSystemFocusVisuals = false,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
    };

    private static bool Inside(DependencyObject element, DependencyObject container)
    {
        for (var e = element; e != null; e = VisualTreeHelper.GetParent(e))
            if (e == container) return true;
        return false;
    }

    // ───────────────────────────── show ─────────────────────────────

    public void Show(UiSettings ui, FrameworkElement? anchor = null)
    {
        _ui = ui;
        _anchor = anchor;
        _pro = ui.ExtPopupMode == ExtPopupMode.Professional;
        _card.Width = Math.Max(MinW, _pro ? ui.ExtProWidth : ui.ExtCompactWidth);
        _card.Height = Math.Max(MinH, _pro ? ui.ExtProHeight : ui.ExtCompactHeight);
        try
        {
            _card.Child = BuildCard();
            Visibility = Visibility.Visible;
            UpdateLayout();
            Place();
            Fill();
        }
        catch (Exception ex)
        {
            // Do not leave the manager half open: the next click on the button must open it anew.
            Journal.Log(ex);
            _card.Child = null;
            Visibility = Visibility.Collapsed;
            return;
        }
        ExtensionsHub.Changed += OnChanged;
        Motion.SetOpacity(_card, 0);
        Motion.SetTranslation(_card, new System.Numerics.Vector3(0, -8, 0));
        Motion.Fade(_card, 1, Motion.Show);
        Motion.Translate(_card, System.Numerics.Vector3.Zero, Motion.Show);
        if (_search != null) _search.Focus(FocusState.Programmatic);
        else _focusCatcher.Focus(FocusState.Programmatic);
    }

    public void Hide()
    {
        if (!IsOpen) return;
        ExtensionsHub.Changed -= OnChanged;
        _searchTimer?.Stop();
        _card.Child = null;
        Visibility = Visibility.Collapsed;
    }

    private void OnChanged()
    {
        if (_pending || !IsOpen) return;
        _pending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _pending = false; if (IsOpen) Fill(); });
    }

    private UIElement BuildCard()
    {
        _scroll = NewScroll();
        _count = NewCount();
        var root = new Grid { MinHeight = 160 };
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new Grid { Margin = new Thickness(14, 12, 10, 8), ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock
        {
            Text = L.T("extensions.title"), Foreground = B(TextColor), FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        });
        _search = null;
        if (_pro)
        {
            _search = new TextBox { PlaceholderText = L.T("extensions.search_placeholder"), FontSize = 13, MinHeight = 0, Padding = new Thickness(8, 5, 8, 5) };
            Look.BareTextBox(_search);
            var frame = new Border
            {
                Background = B(RowBg), CornerRadius = new CornerRadius(8), Child = _search, HorizontalAlignment = HorizontalAlignment.Right, Width = 220,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(frame, 1);
            head.Children.Add(frame);
            _searchTimer = DispatcherQueue.CreateTimer();
            _searchTimer.Interval = TimeSpan.FromMilliseconds(150);
            _searchTimer.IsRepeating = false;
            _searchTimer.Tick += (_, _) => { if (IsOpen) Fill(); };
            _search.TextChanged += (_, _) => { _searchTimer.Stop(); _searchTimer.Start(); };
        }
        var more = Look.IconButton("", 32, 30, 14, "", () => ShowMainMenu(head));
        Hint.Attach(more, L.T("extensions.more_tip"), _owner, HintSide.Below);
        Grid.SetColumn(more, 3);
        head.Children.Add(more);
        _all = new Border { VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_all, 2);
        head.Children.Add(_all);
        _allOn = null;
        root.Children.Add(head);

        _scroll.Padding = new Thickness(_pro ? 12 : 6, 0, _pro ? 12 : 6, 0);
        Grid.SetRow(_scroll, 1);
        root.Children.Add(_scroll);

        var foot = new Grid { Margin = new Thickness(12, 6, 12, 12) };
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        foot.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var add = FooterButton(L.T("extensions.add"), () => { Hide(); _owner.OpenStorePage("https://chromewebstore.google.com/"); });
        if (_pro)
        {
            Grid.SetColumn(add, 1);
            foot.Children.Add(_count);
            foot.Children.Add(add);
        }
        else
        {
            Grid.SetColumnSpan(add, 2);
            add.HorizontalAlignment = HorizontalAlignment.Stretch;
            foot.Children.Add(add);
        }
        Grid.SetRow(foot, 2);
        root.Children.Add(foot);
        return root;
    }

    private static ScrollViewer NewScroll() => new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

    private static TextBlock NewCount() => new() { Foreground = B(MutedColor), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont };

    private static Grid FooterButton(string text, Action click)
    {
        var hover = new Border { CornerRadius = new CornerRadius(8), Background = B(ButtonHover) };
        var cell = new HandGrid { Background = B(ButtonBg), CornerRadius = new CornerRadius(8), HorizontalAlignment = HorizontalAlignment.Right };
        cell.Children.Add(hover);
        // The margin is on the text, not the button: otherwise the highlight would cover only the area under the text.
        cell.Children.Add(new TextBlock
        {
            Text = text, FontSize = 13, Foreground = B(TextColor), FontFamily = Look.UiFont, HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(14, 8, 14, 8),
        });
        Motion.AttachHover(cell, hover);
        cell.Tapped += (_, e) => { e.Handled = true; click(); };
        return cell;
    }

    private void ShowMainMenu(FrameworkElement anchor)
    {
        var items = new List<Look.MenuItem>
        {
            new(L.T("extensions.load_unpacked"), false, () => _ = ExtensionsHub.LoadUnpackedAsync(Set)),
            new(L.T("extensions.check_updates"), false, () => _ = CheckUpdatesAsync()),
            Look.MenuItem.Separator,
            new(L.T("extensions.list_file.save_menu"), false, () => _ = ExtensionsHub.ExportListAsync(Set)),
            new(L.T("extensions.list_file.install_menu"), false, () => _ = ExtensionsHub.ImportListAsync(Hide, Set)),
        };
        // Settings of extensions are moved from another browser only into the open profile.
        var sources = Set.IsOpenProfile ? ExtensionImport.FindSources() : [];
        if (sources.Count > 0) items.Add(Look.MenuItem.Separator);
        foreach (var s in sources) items.Add(new(L.T("extensions.import.menu", ("source", s.Title)), false, () => _ = ImportAsync(s)));
        var menu = Look.Menu(items);
        menu.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
        menu.ShowAt(anchor);
    }

    private async Task CheckUpdatesAsync()
    {
        var updated = await ExtensionsHub.CheckUpdatesAsync();
        if (ExtensionsHub.Dialogs() is { } d)
            await d.Info(L.T("extensions.updates_title"), updated.Count == 0 ? L.T("extensions.updates_none")
                : L.T("extensions.updates_done", ("names", string.Join(", ", updated.Select(ExtensionsHub.DisplayName)))));
    }

    private async Task ImportAsync(ExtensionImport.Source source)
    {
        Hide();
        if (ExtensionsHub.Dialogs() is { } d) await d.ImportExtensions(source);
    }

    private void Fill()
    {
        // The switch is recreated only if the state was changed not by itself (for example, in another window).
        if (_allOn != !Set.Paused)
        {
            _allOn = !Set.Paused;
            _all.Child = Toggle(_allOn.Value, on => { _allOn = on; _ = Set.SetPausedAsync(!on); },
                on => on ? L.T("extensions.pause_all") : L.T("extensions.unpause_all"));
        }
        var offset = _scroll.VerticalOffset;
        _scroll.Content = BuildList(_search?.Text);
        _scroll.UpdateLayout();
        _scroll.ChangeView(null, offset, null, true);
        _count.Text = L.T("extensions.installed_count", ("count", Set.Visible.Count));
    }

    // ───────────────────────────── list ─────────────────────────────

    private StackPanel BuildList(string? filter)
    {
        var panel = new StackPanel();
        var sections = Set.Sections(filter);
        var number = 0;
        if (Set.Paused)
            panel.Children.Add(new TextBlock
            {
                Text = L.T("extensions.paused_note"),
                Foreground = B(MutedColor), FontSize = 12, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 2, 8, 10), FontFamily = Look.UiFont,
            });
        for (var s = 0; s < sections.Count; s++)
        {
            var (title, items) = sections[s];
            if (title != null) panel.Children.Add(SectionLine(title, first: s == 0));
            else if (s > 0) panel.Children.Add(new Border { Height = 1, Background = B(Divider), Margin = new Thickness(6, _pro ? 6 : 4, 6, _pro ? 10 : 6) });
            foreach (var e in items)
            {
                number++;
                panel.Children.Add(_pro ? ProRow(e, number) : CompactRow(e));
            }
        }
        if (number == 0)
            panel.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(filter) ? L.T("extensions.empty") : L.T("extensions.nothing_found"),
                Foreground = B(MutedColor), FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 12, 8, 12),
                HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center, FontFamily = Look.UiFont,
            });
        return panel;
    }

    private FrameworkElement SectionLine(string title, bool first)
    {
        var grid = new Grid { Margin = new Thickness(6, first ? 2 : (_pro ? 6 : 4), 6, _pro ? 8 : 4) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var left = new Border { Height = 1, Background = B(Divider), VerticalAlignment = VerticalAlignment.Center };
        var text = new TextBlock
        {
            Text = title, Foreground = B(MutedColor), FontSize = 10.5, Margin = new Thickness(10, 0, 10, 1), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260, FontFamily = Look.UiFont,
        };
        var right = new Border { Height = 1, Background = B(Divider), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(text, 1);
        Grid.SetColumn(right, 2);
        grid.Children.Add(left);
        grid.Children.Add(text);
        grid.Children.Add(right);
        return grid;
    }

    // ───────────────────────────── rows ─────────────────────────────

    private static FrameworkElement IconOf(ExtensionEntry e, double size)
    {
        if (ExtensionsHub.Icon(e, (int)Math.Max(16, size * 2)) is { } src)
            return new Image { Source = src, Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        var name = ExtensionsHub.DisplayName(e);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 4), Background = B(ButtonBg), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?", Foreground = B(TextColor), FontSize = size * 0.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }

    private Grid SmallButton(UIElement glyph, string tip, Action click, bool flat = false)
    {
        var bg = new Border { CornerRadius = new CornerRadius(7), Background = B(flat ? Colors.Transparent : ButtonBg) };
        var hover = new Border { CornerRadius = new CornerRadius(7), Background = B(ButtonHover) };
        var cell = new HandGrid { Width = 30, Height = 28, Margin = new Thickness(flat ? 2 : 4, 0, 0, 0), Background = B(Colors.Transparent) };
        cell.Children.Add(bg);
        cell.Children.Add(hover);
        glyph.IsHitTestVisible = false;
        if (glyph is FrameworkElement fe) { fe.HorizontalAlignment = HorizontalAlignment.Center; fe.VerticalAlignment = VerticalAlignment.Center; }
        cell.Children.Add(glyph);
        Motion.AttachHover(cell, hover);
        Hint.Attach(cell, tip, _owner, HintSide.Below);
        cell.Tapped += (_, ev) => { ev.Handled = true; click(); };
        cell.RightTapped += (_, ev) => ev.Handled = true;
        return cell;
    }

    private static FontIcon Glyph(string g) => new() { Glyph = g, FontFamily = Look.IconFont, FontSize = 13, Foreground = B(TextColor) };

    /// <summary>Pin: outline means not pinned; pinned is filled (fill plus outline on top, or the filled one has no stick).</summary>
    private static UIElement PinGlyph(bool pinned)
    {
        if (!pinned) return Glyph("");
        var g = new Grid();
        g.Children.Add(Glyph(""));
        g.Children.Add(Glyph(""));
        return g;
    }

    private Border Toggle(bool on, Action<bool> set, Func<bool, string>? hint = null)
    {
        var knob = new Border
        {
            Width = 14, Height = 14, CornerRadius = new CornerRadius(7), Background = B(Colors.White),
            HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left, Margin = new Thickness(3, 0, 3, 0),
        };
        var track = new Border
        {
            Width = 36, Height = 20, CornerRadius = new CornerRadius(10), Background = B(on ? ToggleOn : ToggleOff), Child = knob,
            Margin = new Thickness(10, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center,
        };
        track.Tapped += (_, e) =>
        {
            e.Handled = true;
            on = !on;
            knob.HorizontalAlignment = on ? HorizontalAlignment.Right : HorizontalAlignment.Left;
            track.Background = B(on ? ToggleOn : ToggleOff);
            set(on);
        };
        track.RightTapped += (_, e) => e.Handled = true;
        Hint.Attach(track, () => hint?.Invoke(on) ?? (on ? L.T("extensions.turn_off_tip") : L.T("extensions.turn_on_tip")), _owner, () => HintSide.Below);
        return track;
    }

    private FrameworkElement DevMark()
    {
        var mark = new Border
        {
            Background = B(DevBadge), CornerRadius = new CornerRadius(5), Padding = new Thickness(6, 1, 6, 2), Margin = new Thickness(8, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = "dev", Foreground = B(Colors.White), FontSize = 11, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontFamily = Look.UiFont },
        };
        Hint.Attach(mark, L.T("extensions.unpacked_tip"), _owner, HintSide.Below);
        return mark;
    }

    /// <summary>A "name + tags" row: the name is cut with an ellipsis, the tags (dev, "off") stay visible.</summary>
    private static Grid NameLine(TextBlock name, params FrameworkElement[] marks)
    {
        var line = new Grid { VerticalAlignment = VerticalAlignment.Center };
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        foreach (var _ in marks) line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        line.Children.Add(name);
        for (var i = 0; i < marks.Length; i++)
        {
            Grid.SetColumn(marks[i], i + 1);
            line.Children.Add(marks[i]);
        }
        // An Auto column does not trim text by itself: limit the name to what the row has left after the tags.
        line.SizeChanged += (_, _) =>
        {
            var rest = marks.Sum(m => m.ActualWidth + m.Margin.Left + m.Margin.Right);
            name.MaxWidth = Math.Max(0, line.ActualWidth - rest);
        };
        return line;
    }

    private static Border RowFrame(UIElement child, double height, Thickness padding, Thickness margin)
    {
        var row = new Border { Background = B(RowBg), CornerRadius = new CornerRadius(10), MinHeight = height, Padding = padding, Margin = margin, Child = child };
        return row;
    }

    private TextBlock Label(string text, double size, Color color) =>
        new() { Text = text, Foreground = B(color), FontSize = size, FontFamily = Look.UiFont, TextTrimming = TextTrimming.CharacterEllipsis };

    private FrameworkElement ProRow(ExtensionEntry e, int number)
    {
        var enabled = Set.IsEnabled(e.Id);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var num = Label(number.ToString(), 11, MutedColor);
        num.MinWidth = 22;
        num.VerticalAlignment = VerticalAlignment.Center;
        num.TextAlignment = TextAlignment.Right;
        num.Margin = new Thickness(0, 0, 10, 0);
        grid.Children.Add(num);

        var icon = IconOf(e, 30);
        icon.Margin = new Thickness(0, 0, 12, 0);
        icon.Opacity = enabled ? 1 : 0.5;
        Grid.SetColumn(icon, 1);
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Opacity = enabled ? 1 : 0.6 };
        text.Children.Add(NameLine(Label(ExtensionsHub.DisplayName(e), 13, TextColor), e.IsDev ? [DevMark()] : []));
        var version = Label(L.T("extensions.version", ("version", e.Version)), 11, MutedColor);
        version.Margin = new Thickness(0, 2, 0, 0);
        text.Children.Add(version);
        Grid.SetColumn(text, 2);
        grid.Children.Add(text);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var pinned = Set.IsPinned(e.Id);
        buttons.Children.Add(SmallButton(PinGlyph(pinned), pinned ? L.T("extensions.unpin_tip") : L.T("extensions.pin_tip"), () => TogglePin(e)));
        buttons.Children.Add(SmallButton(Glyph(""), L.T("extensions.about_menu"), () => ShowInfo(e)));
        var options = SmallButton(Glyph(""), L.T("extensions.options_tip"), () => { Hide(); _owner.OpenExtensionOptions(e.Id); });
        Look.SetEnabled(options, enabled && ExtensionsHub.HasOptions(e));
        buttons.Children.Add(options);
        Grid? download = null;
        download = SmallButton(Glyph(""), L.T("extensions.download_tip"), () => DownloadMenu(e, download!));
        buttons.Children.Add(download);
        // While all are turned off, the switch shows whether the extension turns on together with the rest.
        var toggle = Toggle(Set.IsOn(e.Id), on => _ = Set.SetEnabledAsync(e.Id, on));
        toggle.Opacity = Set.Paused ? 0.45 : 1;
        buttons.Children.Add(toggle);
        Grid.SetColumn(buttons, 3);
        grid.Children.Add(buttons);

        var row = RowFrame(grid, 50, new Thickness(10, 8, 10, 8), new Thickness(0, 0, 0, 6));
        Hover(row, RowBg, RowHover);
        row.Tapped += (_, ev) =>
        {
            if (ev.Handled || !enabled) return;
            Hide();
            _owner.OpenExtensionPopup(e.Id);
        };
        row.RightTapped += (_, ev) => { ev.Handled = true; MoreMenu(e, row); };
        return row;
    }

    private static void Hover(Border row, Color normal, Color hover)
    {
        row.PointerEntered += (_, _) => row.Background = B(hover);
        row.PointerExited += (_, _) => row.Background = B(normal);
    }

    /// <summary>Compact row: icon and name across the full width; pin and "⋯" over the end of the row on hover (the pinned pin is always visible).</summary>
    private FrameworkElement CompactRow(ExtensionEntry e)
    {
        var enabled = Set.IsEnabled(e.Id);
        var pinned = Set.IsPinned(e.Id);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        var icon = IconOf(e, 20);
        icon.Margin = new Thickness(0, 0, 10, 0);
        icon.Opacity = enabled ? 1 : 0.45;
        grid.Children.Add(icon);

        var name = Label(ExtensionsHub.DisplayName(e), 13, TextColor);
        name.VerticalAlignment = VerticalAlignment.Center;
        var marks = new List<FrameworkElement>();
        if (e.IsDev) marks.Add(DevMark());
        if (!Set.IsOn(e.Id))
        {
            var off = Label(L.T("extensions.install_state.off"), 11, MutedColor);
            off.Margin = new Thickness(8, 1, 0, 0);
            off.VerticalAlignment = VerticalAlignment.Center;
            marks.Add(off);
        }
        var line = NameLine(name, [.. marks]);
        line.Opacity = enabled ? 1 : 0.55;
        Grid.SetColumn(line, 1);
        grid.Children.Add(line);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var pin = SmallButton(PinGlyph(pinned), pinned ? L.T("common.unpin") : L.T("common.pin"), () => TogglePin(e), flat: true);
        Grid? more = null;
        more = SmallButton(Glyph(""), L.T("common.more"), () => MoreMenu(e, more!), flat: true);
        buttons.Children.Add(pin);
        buttons.Children.Add(more);
        var cover = new Border { Child = buttons, HorizontalAlignment = HorizontalAlignment.Right, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, -4, -6, -4) };
        Grid.SetColumn(cover, 1);
        grid.Children.Add(cover);

        var row = RowFrame(grid, 38, new Thickness(10, 4, 6, 4), new Thickness(0, 0, 0, 2));
        void Paint(bool hover)
        {
            row.Background = B(hover ? RowHover : Colors.Transparent);
            cover.Background = B(Glass.On ? Colors.Transparent : hover ? RowHover : Bg);
            more.Visibility = hover ? Visibility.Visible : Visibility.Collapsed;
            cover.Visibility = hover || pinned ? Visibility.Visible : Visibility.Collapsed;
        }
        Paint(false);
        row.PointerEntered += (_, _) => Paint(true);
        row.PointerExited += (_, _) => Paint(false);
        row.Tapped += (_, ev) =>
        {
            if (ev.Handled) return;
            if (Set.Paused) return;
            if (!enabled) { _ = Set.SetEnabledAsync(e.Id, true); return; }
            Hide();
            _owner.OpenExtensionPopup(e.Id);
        };
        row.RightTapped += (_, ev) => { ev.Handled = true; MoreMenu(e, row); };
        return row;
    }

    // ───────────────────────────── actions and menu ─────────────────────────────

    private void TogglePin(ExtensionEntry e) => _ = Set.TogglePinWithMessageAsync(e.Id);

    private void ShowInfo(ExtensionEntry e) => _ = InfoAsync(e);

    private async Task InfoAsync(ExtensionEntry e)
    {
        var action = await _owner.Dialogs.ExtensionInfo(e, Set);
        switch (action)
        {
            case "store": Hide(); _owner.OpenStorePage(ExtensionLibrary.StoreUrl(e.Id)); break;
            case "options": Hide(); _owner.OpenExtensionOptions(e.Id); break;
        }
    }

    private void DownloadMenu(ExtensionEntry e, FrameworkElement target)
    {
        var menu = Look.Menu(
        [
            new Look.MenuItem(L.T("extensions.download_crx"), false, () => _ = ExtensionsHub.DownloadPackageAsync(e, true)),
            new Look.MenuItem(L.T("extensions.download_zip"), false, () => _ = ExtensionsHub.DownloadPackageAsync(e, false)),
        ]);
        menu.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
        menu.ShowAt(target);
    }

    /// <summary>The "⋯" menu (and right click on a row): the extension's own items, enable/disable, pin, options, about, remove.</summary>
    private void MoreMenu(ExtensionEntry e, FrameworkElement target)
    {
        var enabled = Set.IsEnabled(e.Id);
        var pinned = Set.IsPinned(e.Id);
        var items = new List<Look.MenuItem>();
        var (rt, tw, url) = _owner.ActiveTabForExtensions();
        if (enabled)
        {
            var own = ExtensionMenus.ActionItems(rt, e.Id, tw, url);
            if (own.Count > 0) { items.AddRange(own); items.Add(Look.MenuItem.Separator); }
        }
        var isOn = Set.IsOn(e.Id);
        items.Add(new(isOn ? L.T("common.turn_off") : L.T("common.turn_on"), false, () => _ = Set.SetEnabledAsync(e.Id, !isOn)));
        items.Add(new(pinned ? L.T("common.unpin") : L.T("common.pin"), false, () => TogglePin(e)));
        items.Add(new(L.T("extensions.options"), false, () => { Hide(); _owner.OpenExtensionOptions(e.Id); }) { Enabled = enabled && ExtensionsHub.HasOptions(e) });
        if (Set.IsOpenProfile) items.Add(_owner.IncognitoItem(e));
        items.Add(new(L.T("extensions.about_menu"), false, () => ShowInfo(e)));
        items.Add(Look.MenuItem.Separator);
        items.Add(new(L.T("common.delete_ellipsis"), false, () => _ = Set.AskRemoveAsync(e)));
        var menu = Look.Menu(items);
        menu.Placement = FlyoutPlacementMode.BottomEdgeAlignedRight;
        menu.ShowAt(target);
    }
}
