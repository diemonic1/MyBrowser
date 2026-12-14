using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Панель закладок, окна открытых папок и перетаскивание закладок.
/// <list type="bullet">
/// <item>Кнопки панели и строки папок не пересоздаются при каждой правке: меняются только затронутые — без мигания.</item>
/// <item>Окна папок — свои Popup без захвата мыши (не ContextMenu): их ничто не закрывает «само». Закрываются щелчком
/// мимо (его ловит хук мыши — щелчок по странице WPF не видит), Esc, уходом в другое окно или открытием закладки.
/// Средняя кнопка мимо папки её не закрывает: можно закрывать вкладки, не теряя открытую папку.</item>
/// <item>Перетаскивание — одно на панель и все папки: копия закладки едет за курсором, полоска показывает место,
/// папка под курсором подсвечивается (отпустить — закладка ляжет в её конец), а если задержаться — раскрывается.
/// За окно программы — обычное перетаскивание Windows (адрес в другую программу).</item>
/// </list>
/// </summary>
public partial class MainWindow
{
    // ───────────────────────────── панель ─────────────────────────────

    /// <summary>Высота закладки на панели — по шрифту и иконкам из настроек.</summary>
    private double BookmarkItemHeight => Math.Max(26, Math.Max(_ui.BookmarkTextSize + 12, _ui.BookmarkIconPx + 10));

    /// <summary>Кнопки панели по закладкам; Sig — чем кнопка нарисована (если поменялось — кнопка рисуется заново).</summary>
    private readonly Dictionary<BookmarkNode, (FrameworkElement Button, string Sig)> _barButtons = new();
    private string _barStyle = "";

    /// <summary>Рамки кнопок на панели: включить/выключить подсветку каждой (заполняет BookmarkButton).</summary>
    private readonly Dictionary<FrameworkElement, Action<bool>> _folderFrames = new();

    private static string NodeSig(BookmarkNode n) => $"{n.IsFolder}\n{n.Title}\n{n.Url}";

    private void RenderBookmarks()
    {
        BookmarksBar.Height = BookmarkItemHeight + 4;
        var style = $"{_ui.BookmarkTextSize}|{_ui.BookmarkIconPx}";
        if (style != _barStyle)
        {
            _barStyle = style;
            _barButtons.Clear();
            _folderFrames.Clear();
        }
        var target = new List<UIElement>();
        foreach (var node in _bookmarks.Bar)
        {
            var sig = NodeSig(node);
            if (!_barButtons.TryGetValue(node, out var b) || b.Sig != sig)
            {
                if (b.Button != null) _folderFrames.Remove(b.Button);
                b = (BookmarkButton(node), sig);
                _barButtons[node] = b;
            }
            target.Add(b.Button);
        }
        foreach (var gone in _barButtons.Keys.Where(k => !_bookmarks.Bar.Contains(k)).ToList())
        {
            _folderFrames.Remove(_barButtons[gone].Button);
            _barButtons.Remove(gone);
        }
        SyncChildren(BookmarkItems.Children, target);
        BookmarksEmpty.Visibility = _bookmarks.Bar.Count == 0 && !_ui.BookmarksHintHidden ? Visibility.Visible : Visibility.Collapsed;
        // Сразу, в том же кадре: иначе на миг видны все кнопки, а потом лишние прячутся в «»» — это и мигало.
        if (BookmarksBar.ActualWidth > 0) LayoutBookmarks();
        else Dispatcher.BeginInvoke(LayoutBookmarks, DispatcherPriority.Loaded);
        RefreshPanels();
    }

    /// <summary>Приводит детей панели к нужному порядку, трогая только то, что поменялось.</summary>
    private static void SyncChildren(UIElementCollection children, IList<UIElement> target)
    {
        var wanted = new HashSet<UIElement>(target);
        for (var i = children.Count - 1; i >= 0; i--)
            if (!wanted.Contains(children[i])) children.RemoveAt(i);
        for (var i = 0; i < target.Count; i++)
        {
            if (i < children.Count && children[i] == target[i]) continue;
            if (children.Contains(target[i])) children.Remove(target[i]);
            children.Insert(Math.Min(i, children.Count), target[i]);
        }
    }

    /// <summary>Что не помещается на панели, уходит в меню «»».</summary>
    private void LayoutBookmarks()
    {
        _bookmarkOverflow.Clear();
        var total = BookmarksBar.ActualWidth - 12;
        if (total <= 0) return;
        var widths = new List<double>();
        // Все кнопки на миг видимы, чтобы измерить (скрытая меряется нулём); в том же кадре лишние прячутся — на экран это не попадает.
        foreach (FrameworkElement child in BookmarkItems.Children)
        {
            child.Visibility = Visibility.Visible;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widths.Add(child.DesiredSize.Width + child.Margin.Left + child.Margin.Right);
        }
        var room = widths.Sum() <= total ? total : total - 32;
        double used = 0;
        for (var i = 0; i < widths.Count && i < _bookmarks.Bar.Count; i++)
        {
            used += widths[i];
            var hidden = used > room;
            BookmarkItems.Children[i].Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            if (hidden) _bookmarkOverflow.Add(_bookmarks.Bar[i]);
        }
        BookmarksMore.Visibility = _bookmarkOverflow.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private FrameworkElement BookmarkButton(BookmarkNode node)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        // Как в Яндексе: у папок на панели нет значка — название и стрелка вниз.
        if (!node.IsFolder) row.Children.Add(BookmarkIcon(node));
        var text = node.Title.Length > 0 ? node.Title : node.IsFolder ? "Папка" : HostOf(node.Url!);
        row.Children.Add(new TextBlock
        {
            Text = text, FontSize = _ui.BookmarkTextSize, MaxWidth = 160 * _ui.BookmarkTextSize / 13, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
        });
        if (node.IsFolder)
            row.Children.Add(new TextBlock
            {
                Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 8, Margin = new Thickness(6, 1, 0, 0),
                Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
            });

        // У закладок без подсветки при наведении — только курсор-рука. У папки под курсором плавно проступает
        // еле заметная белая рамка: отдельный слой поверх кнопки (мышь его не видит), меняется только его прозрачность.
        row.Margin = new Thickness(9, 0, 9, 0);
        var body = new Grid();
        body.Children.Add(row);
        var item = new Border
        {
            Child = body, Height = BookmarkItemHeight, Margin = new Thickness(0, 0, 2, 0),
            CornerRadius = new CornerRadius(6), Background = Brushes.Transparent, Tag = node, Cursor = Cursors.Hand,
            ToolTip = node.IsFolder ? null : $"{text}\n{node.Url}",
        };
        // Рамка при наведении — у всех кнопок панели (у папки она ещё и горит, пока открыто её окно).
        // В окнах папок её нет: там строки подсвечиваются фоном.
        var frame = new Border
        {
            BorderBrush = FrameBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), Opacity = 0, IsHitTestVisible = false, SnapsToDevicePixels = true,
        };
        body.Children.Add(frame);
        var lit = false;
        void Light(bool on)
        {
            if (on == lit) return;
            lit = on;
            frame.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 1 : 0, TimeSpan.FromMilliseconds(on ? 180 : 260))
            {
                EasingFunction = new QuadraticEase(),
            });
        }
        _folderFrames[item] = Light;
        item.MouseEnter += (_, _) =>
        {
            if (_drag != null) return;
            // Открыта папка с панели — наведение на другую папку сразу открывает её (как в меню программ).
            if (node.IsFolder && _panels.Count > 0 && _panels[0].Anchor != item && _panels[0].Anchor != BookmarksMore) OpenFolderPanel(node, item);
            // Закладка горит при наведении всегда, и при открытой папке тоже (у папки рамка горит, пока открыто её окно).
            else if (!node.IsFolder || _panels.Count == 0 || _panels[0].Anchor == BookmarksMore) Light(true);
        };
        item.MouseLeave += (_, _) => { if (_panels.Count == 0 || _panels[0].Anchor != item) Light(false); };
        item.MouseLeftButtonDown += (_, e) => { Press(node, item); e.Handled = true; };
        item.MouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            if (node.IsFolder) OpenFolderInBackground(node);
            else OpenBookmarkInBackground(node.Url!);
        };
        item.MouseRightButtonUp += (_, e) => { e.Handled = true; CloseBookmarkPanels(); ShowBookmarkMenu(node); };
        return item;
    }

    /// <summary>Подсветить рамкой только эту папку на панели (null — ни одну).</summary>
    private void HighlightFolder(FrameworkElement? target)
    {
        foreach (var (el, light) in _folderFrames) light(el == target);
    }

    private void BookmarksMore_Click(object sender, RoutedEventArgs e)
    {
        if (_panels.Count > 0 && _panels[0].Anchor == BookmarksMore) { CloseBookmarkPanels(); return; }
        OpenOverflowPanel();
    }

    // ───────────────────────────── окна папок ─────────────────────────────

    /// <summary>Открытое окно папки. Folder = null — «»» (закладки, не поместившиеся на панели).</summary>
    private sealed class FolderPanel
    {
        public required BookmarkNode? Folder { get; init; }
        public required Func<List<BookmarkNode>> Source { get; init; }
        public required FrameworkElement Anchor { get; set; }
        public required int Level { get; init; }
        public required Popup Popup { get; init; }
        public required StackPanel Rows { get; init; }
        public required ScrollViewer Scroll { get; init; }
        public required Canvas Overlay { get; init; }
        public required Border Marker { get; init; }
        /// <summary>Строки по закладкам — не пересоздаются, пока закладка не поменялась.</summary>
        public Dictionary<BookmarkNode, (Border Row, string Sig)> RowCache { get; } = new();
        public Border? Empty { get; set; }
        /// <summary>Строка, чья подпапка сейчас открыта (горит).</summary>
        public Border? OpenRow { get; set; }
    }

    /// <summary>Открытые окна папок: [0] — с панели или «»», дальше — вложенные папки.</summary>
    private readonly List<FolderPanel> _panels = new();

    private static readonly Brush PanelBackground = Frozen(Color.FromRgb(0x1E, 0x1E, 0x1E));
    private static readonly Brush PanelBorder = Frozen(Color.FromRgb(0x33, 0x33, 0x33));
    private static readonly Brush IntoBackground = Frozen(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));
    private static readonly Brush FrameBrush = Frozen(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));

    private static Brush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private void InitBookmarkPanels()
    {
        _dwell.Tick += (_, _) => { _dwell.Stop(); DwellElapsed(); };
        _hoverTimer.Tick += (_, _) => { _hoverTimer.Stop(); _hoverAction?.Invoke(); _hoverAction = null; };

        BookmarksBar.MouseMove += (_, e) => BookmarkDragMove();
        BookmarksBar.MouseLeftButtonUp += (_, e) => { if (_press != null || _drag != null) { e.Handled = true; Release(); } };
        BookmarksBar.LostMouseCapture += (_, _) => { if (!_handingOff) CancelDrag(); };

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape) return;
            if (_drag != null) { CancelDrag(); e.Handled = true; }
            else if (_actions != null) { CloseActions(); e.Handled = true; }
            else if (_panels.Count > 0) { CloseBookmarkPanels(); e.Handled = true; }
        };
        // Ушли в другую программу — папки закрываются. Своё окно (правка закладки, сама папка) — не повод.
        Deactivated += (_, _) => Dispatcher.BeginInvoke(() =>
        {
            if (_drag != null || IsActive) return;
            GetWindowThreadProcessId(Native.GetForegroundWindow(), out var pid);
            if (pid == Environment.ProcessId) return;
            CloseBookmarkPanels();
        }, DispatcherPriority.Input);
        LocationChanged += (_, _) => { if (_drag == null) CloseBookmarkPanels(); };
        SizeChanged += (_, _) => { if (_drag == null) CloseBookmarkPanels(); };
        Closed += (_, _) => { CloseBookmarkPanels(); CancelDrag(); };
    }

    private void OpenFolderPanel(BookmarkNode folder, FrameworkElement button)
    {
        // Переход с открытой папки на другую — без появления: окно просто меняет содержимое.
        var switching = _panels.Count > 0;
        CloseBookmarkPanels();
        OpenPanel(folder, () => folder.Children ?? new(), button, 0, fade: !switching);
        HighlightFolder(button);
    }

    private void OpenOverflowPanel()
    {
        var switching = _panels.Count > 0;
        CloseBookmarkPanels();
        OpenPanel(null, () => _bookmarkOverflow, BookmarksMore, 0, fade: !switching);
    }

    /// <summary>Окно папки одного уровня: создаётся один раз и служит всем папкам этого уровня по очереди.</summary>
    private sealed class PanelShell
    {
        public required Popup Popup { get; init; }
        public required Border Card { get; init; }
        public required StackPanel Rows { get; init; }
        public required ScrollViewer Scroll { get; init; }
        public required Canvas Overlay { get; init; }
        public required Border Marker { get; init; }
        public bool Fade { get; set; }
    }

    /// <summary>
    /// Окна папок по уровням ([0] — с панели, дальше — вложенные). Не пересоздаются на каждое наведение: новое
    /// прозрачное окно — заметная задержка и мигание при переходе с папки на папку.
    /// </summary>
    private readonly List<PanelShell> _panelShells = new();

    private PanelShell Shell(int level)
    {
        while (_panelShells.Count <= level)
        {
            var rows = new StackPanel();
            var scroll = new ScrollViewer
            {
                Content = rows, MaxHeight = 640, VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            };
            var marker = new Border
            {
                Height = 2, CornerRadius = new CornerRadius(1), Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            };
            marker.SetResourceReference(Border.BackgroundProperty, "AccentBrush");
            var overlay = new Canvas { IsHitTestVisible = false };
            overlay.Children.Add(marker);
            var grid = new Grid();
            grid.Children.Add(scroll);
            grid.Children.Add(overlay);
            var card = new Border
            {
                Background = PanelBackground, BorderBrush = PanelBorder, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10), Padding = new Thickness(4), Child = grid, MinWidth = 220,
            };
            var popup = new Popup
            {
                Child = card, AllowsTransparency = true, StaysOpen = true, Focusable = false,
                Placement = PlacementMode.Custom, PopupAnimation = PopupAnimation.None,
            };
            var shell = new PanelShell { Popup = popup, Card = card, Rows = rows, Scroll = scroll, Overlay = overlay, Marker = marker };
            // Короткое появление; закрытие — сразу.
            popup.Opened += (_, _) =>
            {
                if (shell.Fade) card.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(110)));
            };
            _panelShells.Add(shell);
        }
        return _panelShells[level];
    }

    private FolderPanel OpenPanel(BookmarkNode? folder, Func<List<BookmarkNode>> source, FrameworkElement anchor, int level, bool fade = true)
    {
        ClosePanelsFrom(level);
        var shell = Shell(level);
        var popup = shell.Popup;
        popup.PlacementTarget = anchor;
        // Левый край — под левым краем кнопки (у «»» — правый под правым); вложенная — справа от строки
        // (или слева, если справа не помещается). Своё размещение: «меню справа от руки» в Windows его не сбивает.
        popup.CustomPopupPlacementCallback = level > 0
            ? (size, box, _) =>
            [
                new CustomPopupPlacement(new Point(box.Width + 4, -5), PopupPrimaryAxis.Vertical),
                new CustomPopupPlacement(new Point(-size.Width - 4, -5), PopupPrimaryAxis.Vertical),
            ]
            : anchor == BookmarksMore
                ? (size, box, _) =>
                [
                    new CustomPopupPlacement(new Point(box.Width - size.Width, box.Height + 4), PopupPrimaryAxis.Horizontal),
                    new CustomPopupPlacement(new Point(box.Width - size.Width, -size.Height - 4), PopupPrimaryAxis.Horizontal),
                ]
                : (size, box, _) =>
                [
                    new CustomPopupPlacement(new Point(0, box.Height + 4), PopupPrimaryAxis.Horizontal),
                    new CustomPopupPlacement(new Point(0, -size.Height - 4), PopupPrimaryAxis.Horizontal),
                ];
        var panel = new FolderPanel
        {
            Folder = folder, Source = source, Anchor = anchor, Level = level, Popup = popup,
            Rows = shell.Rows, Scroll = shell.Scroll, Overlay = shell.Overlay, Marker = shell.Marker,
        };
        shell.Marker.Visibility = Visibility.Collapsed;
        // Строки прежней папки — не этого окна: убираем, чтобы SyncChildren не путал их с новыми.
        shell.Rows.Children.Clear();
        FillPanel(panel);
        shell.Scroll.ScrollToTop();
        _panels.Add(panel);
        shell.Fade = fade;
        shell.Card.BeginAnimation(OpacityProperty, null);
        shell.Card.Opacity = fade ? 0 : 1;
        popup.IsOpen = true;
        if (_panels.Count == 1) StartMouseHook();
        return panel;
    }

    /// <summary>Закрывает окна папок с этого уровня и глубже.</summary>
    private void ClosePanelsFrom(int level)
    {
        for (var i = _panels.Count - 1; i >= level && i >= 0; i--)
        {
            var p = _panels[i];
            _panels.RemoveAt(i);
            p.Popup.IsOpen = false;
            if (i > 0 && _panels[i - 1].OpenRow is { } row)
            {
                _panels[i - 1].OpenRow = null;
                if (!row.IsMouseOver) row.Background = Brushes.Transparent;
            }
        }
        if (_panels.Count == 0)
        {
            CloseActions();
            StopMouseHook();
            HighlightFolder(_folderFrames.Keys.FirstOrDefault(k => k.IsMouseOver));
        }
    }

    private void CloseBookmarkPanels()
    {
        _hoverTimer.Stop();
        _hoverAction = null;
        ClosePanelsFrom(0);
    }

    /// <summary>Закладки поменялись — открытые папки показывают новое, оставаясь открытыми.</summary>
    private void RefreshPanels()
    {
        var all = BookmarkStore.Walk(_bookmarks.Bar).ToHashSet();
        for (var i = 0; i < _panels.Count; i++)
        {
            var p = _panels[i];
            var anchorGone = i == 0 && p.Anchor != BookmarksMore && !BookmarkItems.Children.Contains(p.Anchor);
            if (p.Folder != null && !all.Contains(p.Folder) || anchorGone)
            {
                ClosePanelsFrom(i);
                return;
            }
            FillPanel(p);
            if (i + 1 < _panels.Count && _panels[i + 1].Folder is { } sub)
            {
                // Строка подпапки могла смениться — окно подпапки цепляется за новую.
                if (!p.RowCache.TryGetValue(sub, out var r)) { ClosePanelsFrom(i + 1); return; }
                p.OpenRow = r.Row;
                r.Row.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
                if (_panels[i + 1].Anchor != r.Row)
                {
                    _panels[i + 1].Anchor = r.Row;
                    _panels[i + 1].Popup.PlacementTarget = r.Row;
                }
            }
        }
    }

    private void FillPanel(FolderPanel panel)
    {
        var nodes = panel.Source();
        var target = new List<UIElement>();
        foreach (var node in nodes)
        {
            var sig = NodeSig(node);
            if (!panel.RowCache.TryGetValue(node, out var r) || r.Sig != sig)
            {
                r = (PanelRow(node, panel), sig);
                panel.RowCache[node] = r;
            }
            target.Add(r.Row);
        }
        var present = new HashSet<BookmarkNode>(nodes);
        foreach (var gone in panel.RowCache.Keys.Where(k => !present.Contains(k)).ToList()) panel.RowCache.Remove(gone);
        if (nodes.Count == 0)
        {
            panel.Empty ??= new Border
            {
                Padding = new Thickness(10, 6, 10, 6), MinWidth = 220,
                Child = new TextBlock { Text = "Пусто", FontSize = 13, Foreground = (Brush)FindResource("MutedBrush") },
            };
            target.Add(panel.Empty);
        }
        SyncChildren(panel.Rows.Children, target);
    }

    private Border PanelRow(BookmarkNode node, FolderPanel panel)
    {
        var dock = new DockPanel();
        var icon = MenuIcon(node);
        icon.Margin = new Thickness(0, 0, 10, 0);
        icon.MinWidth = 16;
        icon.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(icon, Dock.Left);
        dock.Children.Add(icon);
        if (node.IsFolder)
        {
            var arrow = new TextBlock
            {
                Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 10, Margin = new Thickness(14, 0, 0, 0),
                Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
            };
            DockPanel.SetDock(arrow, Dock.Right);
            dock.Children.Add(arrow);
        }
        var title = new TextBlock
        {
            Text = node.Title.Length > 0 ? node.Title : node.IsFolder ? "Папка" : HostOf(node.Url!), FontSize = 13,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        dock.Children.Add(title);
        var row = new Border
        {
            Child = dock, Background = Brushes.Transparent, CornerRadius = new CornerRadius(6), Padding = new Thickness(10, 6, 10, 6),
            MaxWidth = _ui.BookmarkFolderMaxWidth, Tag = node, Cursor = Cursors.Hand, ToolTip = node.IsFolder ? null : node.Url,
        };
        row.MouseEnter += (_, _) =>
        {
            if (_drag != null) return;
            row.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
            // Как в меню: задержались на папке — открывается её окно; на закладке — закрываются вложенные.
            var level = _panels.IndexOf(panel);
            if (level < 0) return;
            if (node.IsFolder) Hover(() => OpenSubPanel(panel, node, row));
            else Hover(() => { if (_panels.Contains(panel)) ClosePanelsFrom(_panels.IndexOf(panel) + 1); });
        };
        row.MouseLeave += (_, _) =>
        {
            if (panel.OpenRow != row) row.Background = Brushes.Transparent;
        };
        row.MouseLeftButtonDown += (_, e) => { Press(node, row, panel); e.Handled = true; };
        row.MouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            if (node.IsFolder) OpenFolderInBackground(node);
            else OpenBookmarkInBackground(node.Url!);
        };
        row.MouseRightButtonUp += (_, e) => { e.Handled = true; ShowActions(node); };
        return row;
    }

    private void OpenSubPanel(FolderPanel parent, BookmarkNode folder, Border row)
    {
        var level = _panels.IndexOf(parent);
        if (level < 0) return;
        if (level + 1 < _panels.Count && _panels[level + 1].Folder == folder) return;
        if (parent.OpenRow is { } old && old != row && !old.IsMouseOver) old.Background = Brushes.Transparent;
        // Соседняя подпапка уже была открыта — без появления, окно только меняет содержимое.
        OpenPanel(folder, () => folder.Children ?? new(), row, level + 1, fade: level + 1 >= _panels.Count);
        parent.OpenRow = row;
        row.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
    }

    // Задержка наведения (как у меню Windows): не дёргать окна, пока курсор просто проезжает.
    // Приоритет таймера — обычный, а не фоновый (по умолчанию у DispatcherTimer): фоновые дела WPF выполняет, только
    // когда в очереди ввода окна ничего нет, а очередь ввода у окна браузера общая с окнами движка страниц. Пока
    // страница играет видео, в ней почти всегда что-то лежит — и папка под курсором раскрывалась с опозданием
    // на секунды. Так же — у других таймеров наведения (HoverFlyout, EdgeController, подсказки строки адреса).
    private readonly DispatcherTimer _hoverTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(220) };
    private Action? _hoverAction;

    private void Hover(Action action)
    {
        _hoverTimer.Stop();
        _hoverAction = action;
        _hoverTimer.Start();
    }

    /// <summary>Щелчок по закладке или папке (без перетаскивания).</summary>
    private void ClickBookmark(BookmarkNode node, FrameworkElement element, FolderPanel? panel)
    {
        if (node.IsFolder)
        {
            if (panel != null) OpenSubPanel(panel, node, (Border)element);
            else if (_panels.Count > 0 && _panels[0].Anchor == element) CloseBookmarkPanels();
            else OpenFolderPanel(node, element);
            return;
        }
        CloseBookmarkPanels();
        OpenBookmark(node.Url!, newTab: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
    }

    // ───────────────────────────── меню действий в папке ─────────────────────────────

    /// <summary>Меню действий по правой кнопке на закладке в папке (папки при этом не закрываются).</summary>
    private Popup? _actions;

    private void ShowActions(BookmarkNode node)
    {
        CloseActions();
        var rows = new StackPanel();
        var card = new Border
        {
            Background = PanelBackground, BorderBrush = PanelBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(4), Child = rows,
        };
        var popup = new Popup
        {
            Child = card, AllowsTransparency = true, StaysOpen = true, Focusable = false,
            Placement = PlacementMode.MousePoint, PopupAnimation = PopupAnimation.None,
        };
        foreach (var a in BookmarkActions(node))
        {
            if (a.Header == null)
            {
                rows.Children.Add(new Border { Height = 1, Background = PanelBorder, Margin = new Thickness(8, 4, 8, 4) });
                continue;
            }
            var text = new TextBlock { Text = a.Header, FontSize = 13 };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            var row = new Border
            {
                Background = Brushes.Transparent, CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 8, 14, 8),
                MinWidth = 190, Child = text, Cursor = Cursors.Hand,
            };
            row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            row.MouseLeftButtonUp += (_, e) =>
            {
                e.Handled = true;
                CloseActions();
                if (a.Opens) CloseBookmarkPanels();
                // Окна правки — после того, как отпущена кнопка мыши.
                Dispatcher.BeginInvoke(a.Click!);
            };
            rows.Children.Add(row);
        }
        _actions = popup;
        popup.IsOpen = true;
    }

    private void CloseActions()
    {
        if (_actions is not { } p) return;
        _actions = null;
        p.IsOpen = false;
    }

    // ───────────────────────────── щелчок мимо: хук мыши ─────────────────────────────

    private IntPtr _mouseHook;
    private LowLevelMouseProc? _mouseHookProc;

    private void StartMouseHook()
    {
        if (_mouseHook != IntPtr.Zero) return;
        _mouseHookProc = MouseHookProc;
        _mouseHook = SetWindowsHookEx(14 /* WH_MOUSE_LL */, _mouseHookProc, GetModuleHandle(null), 0);
    }

    private void StopMouseHook()
    {
        if (_mouseHook == IntPtr.Zero) return;
        UnhookWindowsHookEx(_mouseHook);
        _mouseHook = IntPtr.Zero;
    }

    private IntPtr MouseHookProc(int code, IntPtr message, IntPtr data)
    {
        // Только запоминаем и уходим: хук держит мышь всей системы, медлить в нём нельзя.
        var m = (int)message;
        if (code >= 0 && m is 0x0201 or 0x0204 or 0x0207 /* WM_L/R/MBUTTONDOWN */)
        {
            var info = Marshal.PtrToStructure<MouseHookInfo>(data);
            var p = new Native.POINT { X = info.X, Y = info.Y };
            var middle = m == 0x0207;
            Dispatcher.BeginInvoke(() => OutsideClick(p, middle));
        }
        return CallNextHookEx(_mouseHook, code, message, data);
    }

    private void OutsideClick(Native.POINT p, bool middle)
    {
        if (_drag != null || _panels.Count == 0) return;
        if (_actions?.Child is FrameworkElement a && Native.ElementRect(a) is { } ar && ar.Contains(p)) return;
        // Сначала закрывается меню действий; щелчок по самой папке ничего больше не закрывает.
        var inPanel = _panels.Any(x => x.Popup.Child is FrameworkElement c && Native.ElementRect(c) is { } r && r.Contains(p));
        CloseActions();
        if (inPanel || middle) return;
        // Кнопки папок и «»» сами решают, что делать (открыть другую папку или закрыть эту).
        if (BookmarkItems.Children.OfType<FrameworkElement>().Any(b => b.Tag is BookmarkNode { IsFolder: true } && Native.ElementRect(b) is { } br && br.Contains(p))) return;
        if (Native.ElementRect(BookmarksMore) is { } mr && mr.Contains(p)) return;
        // Своё окно правки закладки поверх — не повод закрывать папку.
        var root = Native.RootWindowAt(p);
        if (OwnedWindows.Cast<Window>().Any(w => Native.Handle(w) == root)) return;
        CloseBookmarkPanels();
    }

    private delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr data);

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookInfo
    {
        public int X, Y;
        public uint MouseData, Flags, Time;
        public IntPtr Extra;
    }

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookEx(int id, LowLevelMouseProc proc, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string? name);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    // ───────────────────────────── перетаскивание ─────────────────────────────

    /// <summary>Нажали на закладку (на панели или в папке); перетаскивание начнётся, когда мышь сдвинется.</summary>
    private sealed record PressInfo(BookmarkNode Node, FrameworkElement Element, FolderPanel? Panel, Native.POINT At);

    private PressInfo? _press;

    /// <summary>Куда упадёт закладка: в список List на место Index, или внутрь папки Into.</summary>
    private sealed record DropSpot(List<BookmarkNode> List, int Index, BookmarkNode? Into, FrameworkElement? Element, FolderPanel? Panel, bool After);

    private sealed class DragState
    {
        public required BookmarkNode Node { get; init; }
        public required FrameworkElement Source { get; init; }
        public required BookmarkGhost Ghost { get; init; }
        public DropSpot? Spot { get; set; }
        /// <summary>На чём сейчас задержались (папка раскроется) и что раскрыть.</summary>
        public object? DwellOn { get; set; }
        public Action? DwellOpen { get; set; }
    }

    private DragState? _drag;
    private bool _handingOff;
    private readonly DispatcherTimer _dwell = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(450) };

    private void Press(BookmarkNode node, FrameworkElement element, FolderPanel? panel = null)
    {
        CloseActions();
        _press = new PressInfo(node, element, panel, Native.Cursor());
        // Мышь — панели закладок, пока кнопка не отпущена: так движения приходят, где бы ни был курсор
        // (над папкой, над страницей, за окном).
        Mouse.Capture(BookmarksBar, CaptureMode.Element);
    }

    private void Release()
    {
        var press = _press;
        _press = null;
        if (_drag != null) { BookmarkDrop(); return; }
        if (BookmarksBar.IsMouseCaptured) BookmarksBar.ReleaseMouseCapture();
        if (press == null) return;
        // Отпустили там же, где нажали, — это щелчок.
        var now = Native.Cursor();
        var r = Native.ElementRect(press.Element);
        if (r is { } rect && rect.Inflate(2).Contains(now)) ClickBookmark(press.Node, press.Element, press.Panel);
    }

    private void BookmarkDragMove()
    {
        if (_press is { } press && _drag == null)
        {
            if (Mouse.LeftButton != MouseButtonState.Pressed) { _press = null; BookmarksBar.ReleaseMouseCapture(); return; }
            var c = Native.Cursor();
            if (Math.Abs(c.X - press.At.X) < 6 && Math.Abs(c.Y - press.At.Y) < 6) return;
            BeginDrag(press);
        }
        if (_drag == null) return;
        var p = Native.Cursor();
        _drag.Ghost.MoveTo(p);
        UpdateSpot(p);
    }

    private void BeginDrag(PressInfo press)
    {
        _hoverTimer.Stop();
        _hoverAction = null;
        var icon = press.Node.IsFolder ? null : IconFor(IconKey(press.Node.Url!));
        var title = press.Node.Title.Length > 0 ? press.Node.Title : press.Node.IsFolder ? "Папка" : HostOf(press.Node.Url!);
        _drag = new DragState
        {
            Node = press.Node, Source = press.Element,
            Ghost = new BookmarkGhost(icon, press.Node.IsFolder, title, (FontFamily)FindResource("IconFont")),
        };
        // Сама закладка на месте бледнеет: видно, что её несут.
        press.Element.Opacity = 0.4;
    }

    private void UpdateSpot(Native.POINT p)
    {
        var drag = _drag!;
        DropSpot? spot = null;
        object? dwellOn = null;
        Action? dwellOpen = null;

        // Сначала окна папок — от самого вложенного: они поверх панели.
        for (var i = _panels.Count - 1; i >= 0 && spot == null; i--)
        {
            var panel = _panels[i];
            if (panel.Popup.Child is not FrameworkElement card || Native.ElementRect(card) is not { } cr || !cr.Contains(p)) continue;
            // Прокрутили длинную папку — строки сдвинулись, отметку рисуем заново.
            if (AutoScroll(panel, p) && drag.Spot != null)
            {
                ShowSpot(drag.Spot, null);
                drag.Spot = null;
                panel.Scroll.UpdateLayout();
            }
            var list = panel.Folder?.Children ?? (panel.Folder == null ? null : panel.Folder.Children ??= new());
            foreach (var row in panel.Rows.Children.OfType<Border>())
            {
                if (row.Tag is not BookmarkNode node || Native.ElementRect(row) is not { } rr || p.Y < rr.Top || p.Y >= rr.Bottom) continue;
                var parentList = _bookmarks.ParentList(node) ?? list ?? _bookmarks.Bar;
                var y = (p.Y - rr.Top) / (double)Math.Max(1, rr.Height);
                if (node.IsFolder && node != drag.Node && y > 0.25 && y < 0.75)
                {
                    spot = new DropSpot(node.Children ??= new(), node.Children.Count, node, row, panel, false);
                    dwellOn = row;
                    var r2 = row;
                    dwellOpen = () => OpenSubPanel(panel, node, r2);
                }
                else
                {
                    var after = y >= 0.5;
                    spot = new DropSpot(parentList, parentList.IndexOf(node) + (after ? 1 : 0), null, row, panel, after);
                }
                break;
            }
            // Пусто или ниже последней строки — в конец этой папки.
            if (spot == null)
            {
                var target = panel.Folder != null ? panel.Folder.Children ??= new() : _bookmarks.Bar;
                var lastRow = panel.Rows.Children.OfType<Border>().LastOrDefault(r => r.Tag is BookmarkNode);
                spot = panel.Folder == null && lastRow?.Tag is BookmarkNode ln
                    ? new DropSpot(_bookmarks.Bar, _bookmarks.Bar.IndexOf(ln) + 1, null, lastRow, panel, true)
                    : new DropSpot(target, target.Count, null, lastRow, panel, true);
            }
        }

        // Панель закладок.
        if (spot == null && Native.ElementRect(BookmarksBar) is { } bar && bar.Contains(p))
        {
            if (BookmarksMore.IsVisible && Native.ElementRect(BookmarksMore) is { } more && more.Contains(p))
            {
                spot = new DropSpot(_bookmarks.Bar, _bookmarks.Bar.Count, null, null, null, true);
                dwellOn = BookmarksMore;
                dwellOpen = () => { if (_panels.Count == 0 || _panels[0].Anchor != BookmarksMore) OpenOverflowPanel(); };
            }
            else spot = BarSpot(p, out dwellOn, out dwellOpen);
        }

        // Папку в саму себя не положить.
        if (spot != null && drag.Node.IsFolder && (spot.List == drag.Node.Children || BookmarkStore.Walk(drag.Node.Children ?? new()).Any(n => n.Children == spot.List)))
            spot = null;

        if (dwellOn != drag.DwellOn)
        {
            drag.DwellOn = dwellOn;
            drag.DwellOpen = dwellOpen;
            _dwell.Stop();
            if (dwellOn != null) _dwell.Start();
        }

        // Ни над панелью, ни над папкой, и вне окна — дальше обычное перетаскивание Windows (адрес в другую программу).
        if (spot == null && !_panels.Any(x => x.Popup.Child is FrameworkElement c && Native.ElementRect(c) is { } r && r.Contains(p))
            && !Native.WindowRect(this).Contains(p))
        {
            HandOff();
            return;
        }
        if (spot != drag.Spot && !SameSpot(spot, drag.Spot)) ShowSpot(drag.Spot, spot);
        drag.Spot = spot;
    }

    private static bool SameSpot(DropSpot? a, DropSpot? b) =>
        a != null && b != null && a.List == b.List && a.Index == b.Index && a.Into == b.Into && a.Element == b.Element && a.After == b.After;

    /// <summary>Место на панели закладок под курсором.</summary>
    private DropSpot? BarSpot(Native.POINT p, out object? dwellOn, out Action? dwellOpen)
    {
        dwellOn = null;
        dwellOpen = null;
        FrameworkElement? last = null;
        for (var i = 0; i < BookmarkItems.Children.Count && i < _bookmarks.Bar.Count; i++)
        {
            if (BookmarkItems.Children[i] is not FrameworkElement el || el.Visibility != Visibility.Visible || Native.ElementRect(el) is not { } r) continue;
            last = el;
            if (p.X >= r.Right) continue;
            var node = _bookmarks.Bar[i];
            var x = (p.X - r.Left) / (double)Math.Max(1, r.Width);
            if (node.IsFolder && node != _drag!.Node && x > 0.25 && x < 0.75)
            {
                dwellOn = el;
                var button = el;
                dwellOpen = () => { if (_panels.Count == 0 || _panels[0].Anchor != button) OpenFolderPanel(node, button); };
                return new DropSpot(node.Children ??= new(), node.Children.Count, node, el, null, false);
            }
            var after = x >= 0.5;
            return new DropSpot(_bookmarks.Bar, i + (after ? 1 : 0), null, el, null, after);
        }
        var visible = BookmarkItems.Children.OfType<FrameworkElement>().Count(c => c.Visibility == Visibility.Visible);
        return new DropSpot(_bookmarks.Bar, visible, null, last, null, true);
    }

    /// <summary>Показывает, куда упадёт закладка: убирает прошлую отметку и ставит новую (без пересоздания окон — не мигает).</summary>
    private void ShowSpot(DropSpot? old, DropSpot? spot)
    {
        if (old != null)
        {
            if (old.Into != null && old.Element is Border b && (old.Panel == null || old.Panel.OpenRow != b)) b.Background = Brushes.Transparent;
            if (old.Panel != null) old.Panel.Marker.Visibility = Visibility.Collapsed;
            if (old.Panel == null && old.Into == null) DropMarker.Visibility = Visibility.Collapsed;
        }
        if (spot == null) return;
        if (spot.Into != null && spot.Element is Border into)
        {
            into.Background = IntoBackground;
            return;
        }
        if (spot.Panel != null)
        {
            var m = spot.Panel.Marker;
            var overlay = spot.Panel.Overlay;
            double y = 2;
            if (spot.Element != null)
            {
                var top = spot.Element.TranslatePoint(new Point(0, 0), overlay).Y;
                y = spot.After ? top + spot.Element.ActualHeight : top;
            }
            m.Width = Math.Max(20, overlay.ActualWidth - 16);
            Canvas.SetLeft(m, 8);
            Canvas.SetTop(m, Math.Max(0, y - 1));
            m.Visibility = Visibility.Visible;
            return;
        }
        // Панель: вертикальная полоска между кнопками.
        double x = 0;
        if (spot.Element != null)
        {
            var left = spot.Element.TranslatePoint(new Point(0, 0), BookmarkItems).X;
            x = spot.After ? left + spot.Element.ActualWidth : left - 1;
        }
        DropMarker.Margin = new Thickness(Math.Max(0, x - 1), 0, 0, 0);
        DropMarker.Visibility = Visibility.Visible;
    }

    /// <summary>Тянут к краю длинной папки — она прокручивается.</summary>
    private static bool AutoScroll(FolderPanel panel, Native.POINT p)
    {
        if (Native.ElementRect(panel.Scroll) is not { } r || panel.Scroll.ScrollableHeight <= 0) return false;
        var before = panel.Scroll.VerticalOffset;
        if (p.Y < r.Top + 18) panel.Scroll.ScrollToVerticalOffset(before - 8);
        else if (p.Y > r.Bottom - 18) panel.Scroll.ScrollToVerticalOffset(before + 8);
        else return false;
        return true;
    }

    private void DwellElapsed()
    {
        if (_drag?.DwellOpen is not { } open) return;
        // Окно раскрытой папки — новые строки и место; прошлая отметка могла остаться на закрытом окне.
        ShowSpot(_drag.Spot, null);
        _drag.Spot = null;
        open();
        UpdateLayout();
        UpdateSpot(Native.Cursor());
    }

    private void BookmarkDrop()
    {
        var drag = _drag!;
        var spot = drag.Spot;
        EndDrag();
        if (spot == null) return;
        if (spot.Into == drag.Node) return;
        _bookmarks.Move(drag.Node, spot.List, spot.Index);
    }

    private void CancelDrag()
    {
        _press = null;
        if (_drag != null) EndDrag();
        else if (BookmarksBar.IsMouseCaptured) BookmarksBar.ReleaseMouseCapture();
    }

    private void EndDrag()
    {
        var drag = _drag;
        _drag = null;
        _dwell.Stop();
        if (drag == null) return;
        ShowSpot(drag.Spot, null);
        DropMarker.Visibility = Visibility.Collapsed;
        drag.Source.Opacity = 1;
        drag.Ghost.Close();
        if (BookmarksBar.IsMouseCaptured) BookmarksBar.ReleaseMouseCapture();
    }

    /// <summary>Закладку вынесли за окно: дальше — перетаскивание Windows, её адрес можно бросить в другую программу.</summary>
    private void HandOff()
    {
        var drag = _drag!;
        _handingOff = true;
        try
        {
            EndDrag();
            CloseBookmarkPanels();
            var data = new DataObject(BookmarkFormat, drag.Node.Id);
            if (!drag.Node.IsFolder) data.SetText(drag.Node.Url!);
            DragDrop.DoDragDrop(BookmarksBar, data, DragDropEffects.Move | DragDropEffects.Copy);
        }
        finally
        {
            _handingOff = false;
            DropMarker.Visibility = Visibility.Collapsed;
        }
    }
}

/// <summary>Копия закладки, которая едет за курсором при перетаскивании (мышь сквозь неё проходит).</summary>
internal sealed class BookmarkGhost : Window
{
    public BookmarkGhost(ImageSource? icon, bool folder, string title, FontFamily iconFont)
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.WidthAndHeight;
        IsHitTestVisible = false;
        Left = -32000;
        Top = -32000;

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        if (icon != null)
        {
            var image = new Image { Source = icon, Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
            RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
            row.Children.Add(image);
        }
        else
            row.Children.Add(new TextBlock
            {
                Text = folder ? "" : "", FontFamily = iconFont, FontSize = 14, Margin = new Thickness(0, 0, 8, 0),
                Foreground = Brushes.White, VerticalAlignment = VerticalAlignment.Center,
            });
        row.Children.Add(new TextBlock
        {
            Text = title, FontSize = 12.5, Foreground = Brushes.White, MaxWidth = 260,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        });
        Content = new Border
        {
            Child = row, Height = 30, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 0, 12, 0), Margin = new Thickness(8),
            Opacity = 0.92,
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x3A, 0x3C, 0x46)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 3, Opacity = 0.5 },
        };
        SourceInitialized += (_, _) => Native.MakeClickThrough(this);
    }

    /// <summary>Копия — чуть правее и ниже курсора, чтобы не закрывать место, куда её кладут.</summary>
    public void MoveTo(Native.POINT cursor)
    {
        if (!IsVisible) Show();
        var k = Native.Monitors().FirstOrDefault(m => m.Bounds.Contains(cursor))?.Scale ?? 1;
        Native.MoveOnly(this, cursor.X + (int)(6 * k), cursor.Y + (int)(4 * k));
    }
}
