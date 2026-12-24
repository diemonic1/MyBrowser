using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Этап 6 плана: окна открытых папок и перетаскивание закладок (порт MainWindow.BookmarkPanels.cs).
//  • Окна папок — карточки на слое поверх страницы (не отдельные окна): слой растянут на всю страницу, щелчок мимо карточек
//    закрывает папки. Закрываются также Esc, уходом в другую программу, сменой размера окна и открытием закладки.
//  • Кнопки панели и строки папок не пересоздаются при каждой правке: меняются только затронутые.
//  • Перетаскивание одно на панель и все папки: копия закладки едет за курсором, полоска показывает место,
//    папка под курсором подсвечивается (отпустить — закладка ляжет в её конец), а если задержаться — раскрывается.
//  • Вынесли закладку за окно — своё перетаскивание сменяется обычным перетаскиванием Windows (адрес в другую программу).
public sealed partial class MainWindow
{
    private static readonly Color PanelBackground = Look.MenuBg;
    private static readonly Color IntoBackground = Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF);

    private Grid _folderLayer = null!;
    private Canvas _folderCanvas = null!;
    private Canvas _dragLayer = null!;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer _hoverTimer = null!, _dwell = null!;
    private Action? _hoverAction;

    /// <summary>Строка папки или закладки в окне папки: подсвечивается под курсором и пока открыта её подпапка.</summary>
    private sealed partial class BookmarkRow : HandGrid
    {
        public Border Glow { get; } = new() { CornerRadius = new CornerRadius(6), Background = new SolidColorBrush(Look.CardHover), IsHitTestVisible = false };
        private bool _lit;

        public BookmarkRow()
        {
            Background = new SolidColorBrush(Colors.Transparent);
            Children.Add(Glow);
            Motion.SetOpacity(Glow, 0);
        }

        public void SetLit(bool on, Color? color = null)
        {
            if (color is { } c) Glow.Background = new SolidColorBrush(c);
            if (on == _lit && color == null) return;
            _lit = on;
            Motion.Fade(Glow, on ? 1 : 0, on ? Motion.HoverIn : Motion.HoverOut);
        }
    }

    /// <summary>Открытое окно папки. Folder = null — «»» (закладки, не поместившиеся на панели).</summary>
    private sealed class FolderPanel
    {
        public required BookmarkNode? Folder { get; init; }
        public required Func<List<BookmarkNode>> Source { get; init; }
        public required FrameworkElement Anchor { get; set; }
        public required int Level { get; init; }
        public required Grid Host { get; init; }
        public required Border Card { get; init; }
        public required StackPanel Rows { get; init; }
        public required ScrollViewer Scroll { get; init; }
        public required Canvas Overlay { get; init; }
        public required Border Marker { get; init; }
        public Dictionary<BookmarkNode, (BookmarkRow Row, string Sig)> RowCache { get; } = new();
        public FrameworkElement? Empty { get; set; }
        /// <summary>Строка, чья подпапка сейчас открыта (горит).</summary>
        public BookmarkRow? OpenRow { get; set; }
    }

    /// <summary>Открытые окна папок: [0] — с панели или «»», дальше — вложенные папки.</summary>
    private readonly List<FolderPanel> _panels = new();

    private void InitBookmarkPanels()
    {
        _hoverTimer = DispatcherQueue.CreateTimer();
        _hoverTimer.Interval = TimeSpan.FromMilliseconds(220);
        _hoverTimer.IsRepeating = false;
        _hoverTimer.Tick += (_, _) => { var a = _hoverAction; _hoverAction = null; a?.Invoke(); };
        _dwell = DispatcherQueue.CreateTimer();
        _dwell.Interval = TimeSpan.FromMilliseconds(450);
        _dwell.IsRepeating = false;
        _dwell.Tick += (_, _) => DwellElapsed();

        // Слой окон папок: на всю страницу, под панелью закладок. Сам он сквозной (без фона): щелчок и колесо мимо карточек
        // сразу доходят до страницы (как в WPF-версии), а папки закрывает общий обработчик нажатий окна (CloseFoldersOnPress).
        _folderCanvas = new Canvas();
        _folderLayer = new Grid { Visibility = Visibility.Collapsed };
        _folderLayer.Children.Add(_folderCanvas);
        Grid.SetRow(_folderLayer, 3);
        Grid.SetColumn(_folderLayer, 1);
        Root.Children.Add(_folderLayer);
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(CloseFoldersOnPress), true);
    }

    /// <summary>
    /// Нажатие в любом месте окна мимо открытых папок (страница, строка адреса, боковая панель, пустое место панели закладок)
    /// закрывает их. Средняя кнопка мимо папки оставляет её открытой; кнопки самой панели закладок решают сами (открыть другую папку и т. п.).
    /// </summary>
    private void CloseFoldersOnPress(object sender, PointerRoutedEventArgs e)
    {
        if (_panels.Count == 0 || _drag != null || _dialogs is { IsOpen: true }) return;
        DebugLog.Write($"FOLDERS press src={e.OriginalSource?.GetType().Name}");
        if (e.GetCurrentPoint(Root).Properties.IsMiddleButtonPressed) return;
        if (e.OriginalSource is not DependencyObject src) return;
        if (_panels.Any(p => IsInside(src, p.Host))) return;
        if (IsInside(src, _bookmarksMore) || _barButtons.Values.Any(b => IsInside(src, b.Button))) return;
        CloseBookmarkPanels();
    }

    /// <summary>Слои над всем окном: копия закладки при перетаскивании и окна вопросов. Зовётся последним из Build.</summary>
    private void BuildTopLayers()
    {
        _dragLayer = new Canvas { IsHitTestVisible = false };
        Grid.SetRowSpan(_dragLayer, 4);
        Grid.SetColumnSpan(_dragLayer, 2);
        Root.Children.Add(_dragLayer);

        _dialogs = new DialogHost();
        Grid.SetRowSpan(_dialogs, 4);
        Grid.SetColumnSpan(_dialogs, 2);
        Root.Children.Add(_dialogs);
    }

    private void InitBookmarkKeys()
    {
        var esc = new KeyboardAccelerator { Key = VirtualKey.Escape };
        esc.Invoked += (_, e) =>
        {
            if (_drag != null) { CancelDrag(); e.Handled = true; }
            else if (_panels.Count > 0) { CloseBookmarkPanels(); e.Handled = true; }
        };
        Root.KeyboardAccelerators.Add(esc);

        // Ушли в другую программу или сдвинули окно — папки закрываются.
        Activated += (_, e) =>
        {
            DebugLog.Write($"WINDOW activated={e.WindowActivationState} panels={_panels.Count} fg={Native.GetForegroundWindow():X} me={_hwnd:X}");
            if (e.WindowActivationState == WindowActivationState.Deactivated && _drag == null) CloseBookmarkPanels();
        };
        Root.SizeChanged += (_, e) =>
        {
            DebugLog.Write($"ROOT size {e.PreviousSize} -> {e.NewSize} panels={_panels.Count}");
            if (_drag == null) CloseBookmarkPanels();
        };
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidPositionChange)
            {
                DebugLog.Write($"WINDOW moved panels={_panels.Count}");
                DispatcherQueue.TryEnqueue(() => { if (_drag == null) CloseBookmarkPanels(); });
            }
        };
    }

    // ───────────────────────────── открытие и закрытие ─────────────────────────────

    private void OpenFolderPanel(BookmarkNode folder, FrameworkElement button)
    {
        // С папки на папку (наведением при открытой) — без нового проявления, как в WPF-версии: проявляется только первая.
        var switching = _panels.Count > 0;
        CloseBookmarkPanels();
        OpenPanel(folder, () => folder.Children ??= new(), button, 0, fade: !switching);
        HighlightFolder(button);
    }

    private void ToggleOverflowPanel()
    {
        if (_panels.Count > 0 && _panels[0].Anchor == _bookmarksMore) { CloseBookmarkPanels(); return; }
        OpenOverflowPanel();
    }

    private void OpenOverflowPanel()
    {
        CloseBookmarkPanels();
        OpenPanel(null, () => _bookmarkOverflow, _bookmarksMore, 0, fade: true);
    }

    private FolderPanel OpenPanel(BookmarkNode? folder, Func<List<BookmarkNode>> source, FrameworkElement anchor, int level, bool fade = true)
    {
        ClosePanelsFrom(level);
        HideOtherOverlays();
        _folderLayer.Visibility = Visibility.Visible;
        _folderLayer.UpdateLayout(); // место слоя известно сразу — окно встаёт куда надо уже в первый раз
        var rows = new StackPanel();
        var scroll = new ScrollViewer
        {
            Content = rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            // До самого низа страницы (20 — рамка, поля карточки и зазор снизу); прокрутка — только когда место кончилось.
            MaxHeight = Math.Max(160, _folderLayer.ActualHeight - 20),
        };
        var marker = new Border
        {
            Height = 2, CornerRadius = new CornerRadius(1), Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            Background = new SolidColorBrush(Look.Accent),
        };
        var overlay = new Canvas { IsHitTestVisible = false };
        overlay.Children.Add(marker);
        var inner = new Grid();
        inner.Children.Add(scroll);
        inner.Children.Add(overlay);
        var card = new Border
        {
            Background = new SolidColorBrush(PanelBackground), BorderBrush = new SolidColorBrush(Look.MenuBorder), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(4), Child = inner, MinWidth = 220,
        };
        var shadow = new Border { IsHitTestVisible = false };
        PanelShadow.Attach(shadow, 10, PanelBackground);
        var host = new Grid { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        host.Children.Add(shadow);
        host.Children.Add(card);

        var panel = new FolderPanel
        {
            Folder = folder, Source = source, Anchor = anchor, Level = level, Host = host, Card = card,
            Rows = rows, Scroll = scroll, Overlay = overlay, Marker = marker,
        };
        FillPanel(panel);
        _panels.Add(panel);
        _folderLayer.Visibility = Visibility.Visible;
        _folderCanvas.Children.Add(host);
        Motion.SetOpacity(host, fade ? 0 : 1);
        PlacePanel(panel);
        // Размер известен после разметки; пока её нет — прячем, чтобы не мелькало в углу.
        host.Visibility = Visibility.Visible;
        if (fade) Motion.Fade(host, 1, Motion.Show);
        return panel;
    }

    /// <summary>Левый край — под левым краем кнопки (у «»» — правый под правым); вложенная — справа от строки (или слева, если справа не помещается).</summary>
    private void PlacePanel(FolderPanel panel)
    {
        var layerW = _folderLayer.ActualWidth > 0 ? _folderLayer.ActualWidth : Root.ActualWidth;
        var layerH = _folderLayer.ActualHeight > 0 ? _folderLayer.ActualHeight : Root.ActualHeight;
        panel.Host.Measure(new Size(layerW, layerH));
        var size = panel.Host.DesiredSize;
        var a = panel.Anchor.TransformToVisual(_folderLayer).TransformBounds(new Rect(0, 0, panel.Anchor.ActualWidth, panel.Anchor.ActualHeight));
        double x, y;
        if (panel.Level > 0)
        {
            x = a.Right + 4;
            if (x + size.Width > layerW) x = a.X - 4 - size.Width;
            y = a.Y - 5;
        }
        else if (panel.Anchor == _bookmarksMore)
        {
            x = a.Right - size.Width;
            y = a.Bottom + 4;
        }
        else
        {
            x = a.X;
            y = a.Bottom + 4;
        }
        x = Math.Max(0, Math.Min(x, layerW - size.Width));
        y = Math.Max(0, Math.Min(y, Math.Max(0, layerH - size.Height)));
        DebugLog.Write($"PANEL place level={panel.Level} folder='{panel.Folder?.Title}' anchor={a} inBar={_bookmarkItems.Children.Contains(panel.Anchor)} -> ({x:0},{y:0})");
        Canvas.SetLeft(panel.Host, x);
        Canvas.SetTop(panel.Host, y);
    }

    /// <summary>Закрывает окна папок с этого уровня и глубже.</summary>
    private void ClosePanelsFrom(int level)
    {
        if (_panels.Count > level) DebugLog.Write($"PANELS close from level {level} (open {_panels.Count}) by {DebugLog.Stack()}");
        for (var i = _panels.Count - 1; i >= level && i >= 0; i--)
        {
            var p = _panels[i];
            _panels.RemoveAt(i);
            // Из этой папки несут закладку: её строка держит мышь, и убрать строку из окна — значит оборвать перетаскивание.
            // Поэтому окно папки только становится невидимым, а убирается, когда закладку отпустят (DropParked).
            if (_drag != null && IsInside(_drag.Source, p.Host))
            {
                _parkedHost = p.Host;
                Motion.SetOpacity(p.Host, 0);
            }
            else _folderCanvas.Children.Remove(p.Host);
            if (i > 0 && _panels[i - 1].OpenRow is { } row)
            {
                _panels[i - 1].OpenRow = null;
                row.SetLit(false);
            }
        }
        if (_panels.Count == 0)
        {
            // Спрятать слой — тоже потерять захват мыши.
            if (_parkedHost == null) _folderLayer.Visibility = Visibility.Collapsed;
            HighlightFolder(null);
        }
    }

    /// <summary>Закрытое (невидимое) окно папки, из которой сейчас несут закладку: его строка держит захват мыши.</summary>
    private Grid? _parkedHost;

    /// <summary>Закладку отпустили — окно папки, из которой её взяли, больше не нужно.</summary>
    private void DropParked()
    {
        if (_parkedHost is not { } host) return;
        _parkedHost = null;
        _folderCanvas.Children.Remove(host);
        if (_panels.Count == 0) _folderLayer.Visibility = Visibility.Collapsed;
    }

    private void CloseBookmarkPanels()
    {
        if (_hoverTimer == null) return;
        if (_panels.Count > 0) DebugLog.Write($"PANELS CloseBookmarkPanels by {DebugLog.Stack()}");
        _hoverTimer.Stop();
        _hoverAction = null;
        if (_panels.Count > 0) ClosePanelsFrom(0);
    }

    /// <summary>Закладки поменялись — открытые папки показывают новое, оставаясь открытыми.</summary>
    private void RefreshPanels(bool force = false)
    {
        var all = BookmarkStore.Walk(Session.Bookmarks.Bar).ToHashSet();
        for (var i = 0; i < _panels.Count; i++)
        {
            var p = _panels[i];
            var anchorGone = i == 0 && p.Anchor != _bookmarksMore && !_bookmarkItems.Children.Contains(p.Anchor);
            DebugLog.Write($"PANELS refresh level={i} folder='{p.Folder?.Title}' force={force} anchorGone={anchorGone} folderGone={p.Folder != null && !all.Contains(p.Folder)}");
            if (p.Folder != null && !all.Contains(p.Folder) || anchorGone)
            {
                ClosePanelsFrom(i);
                return;
            }
            if (force) p.RowCache.Clear();
            FillPanel(p);
            if (i + 1 < _panels.Count && _panels[i + 1].Folder is { } sub)
            {
                // Строка подпапки могла смениться — окно подпапки цепляется за новую.
                if (!p.RowCache.TryGetValue(sub, out var r)) { ClosePanelsFrom(i + 1); return; }
                p.OpenRow = r.Row;
                r.Row.SetLit(true);
                _panels[i + 1].Anchor = r.Row;
            }
            PlacePanel(p);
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
                Child = new TextBlock { Text = "Пусто", FontSize = 13, Foreground = new SolidColorBrush(Look.Muted), FontFamily = Look.UiFont },
            };
            target.Add(panel.Empty);
        }
        SyncChildren(panel.Rows.Children, target);
    }

    private BookmarkRow PanelRow(BookmarkNode node, FolderPanel panel)
    {
        var row = new BookmarkRow { Tag = node, MaxWidth = _ui.BookmarkFolderMaxWidth };
        var grid = new Grid { Padding = new Thickness(10, 6, 10, 6) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        // «Размер иконок сайтов» действует и в открытых папках (как в WPF-версии).
        var size = Math.Clamp(_ui.BookmarkIconPx, 12, 28);
        var icon = node.IsFolder ? FolderIcon(size) : SiteIcon(node.Url!, size);
        icon.Margin = new Thickness(0, 0, 10, 0);
        icon.MinWidth = size;
        grid.Children.Add(icon);
        var title = new TextBlock
        {
            Text = BookmarkTitle(node), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont,
        };
        Grid.SetColumn(title, 1);
        grid.Children.Add(title);
        if (node.IsFolder)
        {
            var arrow = new FontIcon
            {
                Glyph = "", FontFamily = Look.IconFont, FontSize = 10, Margin = new Thickness(14, 0, 0, 0),
                Foreground = new SolidColorBrush(Look.Muted), VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(arrow, 2);
            grid.Children.Add(arrow);
        }
        row.Children.Add(grid);
        if (!node.IsFolder) Hint.Attach(row, node.Url!, this, HintSide.Below);

        row.PointerEntered += (_, _) =>
        {
            if (_drag != null) return;
            row.SetLit(true);
            // Как в меню: задержались на папке — открывается её окно; на закладке — закрываются вложенные.
            if (_panels.IndexOf(panel) < 0) return;
            if (node.IsFolder) Hover(() => OpenSubPanel(panel, node, row));
            else Hover(() => { var at = _panels.IndexOf(panel); if (at >= 0) ClosePanelsFrom(at + 1); });
        };
        row.PointerExited += (_, _) => { if (panel.OpenRow != row) row.SetLit(false); };
        AttachNodeInput(row, node, panel);
        // Папку, из которой несут закладку, закрыли и раскрыли снова — закладка на своём месте по-прежнему бледная.
        if (_drag?.Node == node) Motion.SetOpacity(row, 0.4f);
        return row;
    }

    private void OpenSubPanel(FolderPanel parent, BookmarkNode folder, BookmarkRow row)
    {
        var level = _panels.IndexOf(parent);
        if (level < 0) return;
        if (level + 1 < _panels.Count && _panels[level + 1].Folder == folder) return;
        if (parent.OpenRow is { } old && old != row) old.SetLit(false);
        OpenPanel(folder, () => folder.Children ??= new(), row, level + 1, fade: level + 1 >= _panels.Count);
        parent.OpenRow = row;
        row.SetLit(true);
    }

    /// <summary>Задержка наведения (как у меню Windows): не дёргать окна, пока курсор просто проезжает.</summary>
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
            if (panel != null && element is BookmarkRow row) OpenSubPanel(panel, node, row);
            else if (_panels.Count > 0 && _panels[0].Anchor == element) CloseBookmarkPanels();
            else OpenFolderPanel(node, element);
            return;
        }
        CloseBookmarkPanels();
        OpenBookmark(node.Url!, newTab: IsControlDown());
    }

    /// <summary>Открыли историю, меню или подсказки — окна папок мешали бы.</summary>
    private void HideOtherOverlays() => _history?.Hide();

    // ───────────────────────────── ввод: нажатие, щелчок, перетаскивание ─────────────────────────────

    /// <summary>Нажали на закладку (на панели или в папке); перетаскивание начнётся, когда мышь сдвинется.</summary>
    private sealed record PressInfo(BookmarkNode Node, FrameworkElement Element, FolderPanel? Panel, Point At);

    /// <summary>Куда упадёт закладка: в список List на место Index, или внутрь папки Into.</summary>
    private sealed record DropSpot(List<BookmarkNode> List, int Index, BookmarkNode? Into, FrameworkElement? Element, FolderPanel? Panel, bool After);

    private sealed class DragState
    {
        public required BookmarkNode Node { get; init; }
        public required FrameworkElement Source { get; init; }
        public required Border Ghost { get; init; }
        public DropSpot? Spot { get; set; }
        /// <summary>На чём сейчас задержались (папка раскроется) и что раскрыть.</summary>
        public object? DwellOn { get; set; }
        public Action? DwellOpen { get; set; }
    }

    private PressInfo? _press;
    private DragState? _drag;

    /// <summary>Общий ввод кнопки панели и строки папки: щелчок, средняя кнопка, правая кнопка, перетаскивание.</summary>
    private void AttachNodeInput(FrameworkElement el, BookmarkNode node, FolderPanel? panel)
    {
        el.PointerPressed += (_, e) =>
        {
            var props = e.GetCurrentPoint(el).Properties;
            if (props.IsLeftButtonPressed)
            {
                e.Handled = true;
                _press = new PressInfo(node, el, panel, e.GetCurrentPoint(Root).Position);
                // Мышь — этой кнопке, пока не отпущена: движения приходят, где бы ни был курсор (над папкой, над страницей).
                el.CapturePointer(e.Pointer);
            }
            else if (props.IsRightButtonPressed || props.IsMiddleButtonPressed) e.Handled = true;
        };
        el.PointerMoved += (_, e) =>
        {
            if (_press == null && _drag == null) return;
            e.Handled = true;
            var p = e.GetCurrentPoint(Root).Position;
            // Закладку вынесли за окно — дальше обычное перетаскивание Windows: адрес можно бросить в другую программу (как в WPF-версии).
            if (_drag is { Node: { IsFolder: false, Url: { } url } } && IsWebUrl(url)
                && (p.X < 0 || p.Y < 0 || p.X > Root.ActualWidth || p.Y > Root.ActualHeight))
            {
                CancelDrag(keepParked: true); // перетаскивание Windows начинается от этой же строки — она ещё нужна
                el.ReleasePointerCaptures();
                _ = StartOuterDragAsync(el, e.GetCurrentPoint(el));
                return;
            }
            BookmarkDragMove(p, e.GetCurrentPoint(el).Properties.IsLeftButtonPressed);
        };
        if (!node.IsFolder)
            el.DragStarting += (_, e) =>
            {
                if (node.Url is not { } u || !Uri.TryCreate(u, UriKind.Absolute, out var uri)) { e.Cancel = true; return; }
                e.Data.SetWebLink(uri);
                e.Data.SetText(u);
                e.Data.Properties.Title = BookmarkTitle(node);
                e.Data.RequestedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy | Windows.ApplicationModel.DataTransfer.DataPackageOperation.Link;
            };
        el.PointerReleased += (_, e) =>
        {
            var kind = e.GetCurrentPoint(el).Properties.PointerUpdateKind;
            DebugLog.Write($"BOOKMARK released '{node.Title}' kind={kind} inPanel={panel != null} panels={_panels.Count}");
            if (kind == PointerUpdateKind.MiddleButtonReleased)
            {
                e.Handled = true;
                if (node.IsFolder) OpenFolderInBackground(node);
                else OpenBookmarkInBackground(node.Url!, node.Title);
            }
            else if (kind == PointerUpdateKind.LeftButtonReleased && (_press != null || _drag != null))
            {
                e.Handled = true;
                Release(e.GetCurrentPoint(Root).Position);
                el.ReleasePointerCaptures();
            }
        };
        el.PointerCaptureLost += (_, _) =>
        {
            if (_drag != null && !_dropping)
            {
                DebugLog.Write($"BOOKMARK drag '{_drag.Node.Title}' lost capture panels={_panels.Count}");
                CancelDrag();
            }
            else if (_press != null && ReferenceEquals(_press.Element, el)) _press = null;
        };
        el.RightTapped += (_, e) =>
        {
            e.Handled = true;
            ShowBookmarkMenu(node, el, e.GetPosition(el), keepPanels: panel != null);
        };
    }

    private bool _dropping;

    private async Task StartOuterDragAsync(UIElement el, PointerPoint point)
    {
        try { await el.StartDragAsync(point); }
        catch (Exception ex) { Journal.Log(ex); }
        finally { DropParked(); }
    }

    private void Release(Point at)
    {
        var press = _press;
        _press = null;
        if (_drag != null) { BookmarkDrop(); return; }
        if (press == null) return;
        // Отпустили там же, где нажали, — это щелчок.
        if (Inflate(BoundsIn(press.Element), 2).Contains(at)) ClickBookmark(press.Node, press.Element, press.Panel);
    }

    private void BookmarkDragMove(Point p, bool leftDown)
    {
        if (_press is { } press && _drag == null)
        {
            if (!leftDown) { _press = null; return; }
            if (Math.Abs(p.X - press.At.X) < 6 && Math.Abs(p.Y - press.At.Y) < 6) return;
            BeginDrag(press);
        }
        if (_drag == null) return;
        _lastDragPoint = p;
        Canvas.SetLeft(_drag.Ghost, p.X + 6);
        Canvas.SetTop(_drag.Ghost, p.Y + 4);
        UpdateSpot(p);
    }

    private void BeginDrag(PressInfo press)
    {
        _hoverTimer.Stop();
        _hoverAction = null;
        var node = press.Node;
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var icon = node.IsFolder ? FolderIcon(16) : SiteIcon(node.Url!, 16);
        icon.Margin = new Thickness(0, 0, 8, 0);
        row.Children.Add(icon);
        row.Children.Add(new TextBlock
        {
            Text = BookmarkTitle(node), FontSize = 12.5, Foreground = new SolidColorBrush(Colors.White), MaxWidth = 260,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        });
        var ghost = new Border
        {
            Child = row, Height = 30, CornerRadius = new CornerRadius(8), Padding = new Thickness(10, 0, 12, 0), Opacity = 0.92,
            Background = new SolidColorBrush(Color.FromArgb(0xF2, 0x3A, 0x3C, 0x46)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
        };
        _dragLayer.Children.Add(ghost);
        _drag = new DragState { Node = node, Source = press.Element, Ghost = ghost };
        // Сама закладка на месте бледнеет: видно, что её несут.
        Motion.Fade(press.Element, 0.4f, Motion.HoverIn);
    }

    private void UpdateSpot(Point p)
    {
        var drag = _drag!;
        DropSpot? spot = null;
        object? dwellOn = null;
        Action? dwellOpen = null;

        // Сначала окна папок — от самого вложенного: они поверх панели.
        for (var i = _panels.Count - 1; i >= 0 && spot == null; i--)
        {
            var panel = _panels[i];
            if (!BoundsIn(panel.Card).Contains(p)) continue;
            // Прокрутили длинную папку — строки сдвинулись, отметку рисуем заново.
            if (AutoScroll(panel, p) && drag.Spot != null)
            {
                ShowSpot(drag.Spot, null);
                drag.Spot = null;
            }
            foreach (var row in panel.Rows.Children.OfType<BookmarkRow>())
            {
                if (row.Tag is not BookmarkNode node) continue;
                var rr = BoundsIn(row);
                if (p.Y < rr.Top || p.Y >= rr.Bottom) continue;
                var parentList = Session.Bookmarks.ParentList(node) ?? Session.Bookmarks.Bar;
                var y = (p.Y - rr.Top) / Math.Max(1, rr.Height);
                if (node.IsFolder && node != drag.Node && y > 0.25 && y < 0.75)
                {
                    spot = new DropSpot(node.Children ??= new(), node.Children.Count, node, row, panel, false);
                    dwellOn = row;
                    var captured = row;
                    dwellOpen = () => OpenSubPanel(panel, node, captured);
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
                var target = panel.Folder != null ? panel.Folder.Children ??= new() : Session.Bookmarks.Bar;
                var lastRow = panel.Rows.Children.OfType<BookmarkRow>().LastOrDefault(r => r.Tag is BookmarkNode);
                spot = panel.Folder == null && lastRow?.Tag is BookmarkNode ln
                    ? new DropSpot(Session.Bookmarks.Bar, Session.Bookmarks.Bar.IndexOf(ln) + 1, null, lastRow, panel, true)
                    : new DropSpot(target, target.Count, null, lastRow, panel, true);
            }
        }

        // Панель закладок.
        if (spot == null && BoundsIn(_bookmarksBar).Contains(p))
        {
            if (_bookmarksMore.Visibility == Visibility.Visible && BoundsIn(_bookmarksMore).Contains(p))
            {
                spot = new DropSpot(Session.Bookmarks.Bar, Session.Bookmarks.Bar.Count, null, null, null, true);
                dwellOn = _bookmarksMore;
                dwellOpen = () => { if (_panels.Count == 0 || _panels[0].Anchor != _bookmarksMore) OpenOverflowPanel(); };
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
        if (spot != drag.Spot && !SameSpot(spot, drag.Spot)) ShowSpot(drag.Spot, spot);
        drag.Spot = spot;
    }

    private static bool SameSpot(DropSpot? a, DropSpot? b) =>
        a != null && b != null && a.List == b.List && a.Index == b.Index && a.Into == b.Into && a.Element == b.Element && a.After == b.After;

    /// <summary>Место на панели закладок под курсором.</summary>
    private DropSpot? BarSpot(Point p, out object? dwellOn, out Action? dwellOpen)
    {
        dwellOn = null;
        dwellOpen = null;
        var bar = Session.Bookmarks.Bar;
        FrameworkElement? last = null;
        for (var i = 0; i < _bookmarkItems.Children.Count && i < bar.Count; i++)
        {
            if (_bookmarkItems.Children[i] is not FrameworkElement el || el.Visibility != Visibility.Visible) continue;
            var r = BoundsIn(el);
            last = el;
            if (p.X >= r.Right) continue;
            var node = bar[i];
            var x = (p.X - r.X) / Math.Max(1, r.Width);
            if (node.IsFolder && node != _drag!.Node && x > 0.25 && x < 0.75)
            {
                dwellOn = el;
                var button = el;
                dwellOpen = () => { if (_panels.Count == 0 || _panels[0].Anchor != button) OpenFolderPanel(node, button); };
                return new DropSpot(node.Children ??= new(), node.Children.Count, node, el, null, false);
            }
            var after = x >= 0.5;
            return new DropSpot(bar, i + (after ? 1 : 0), null, el, null, after);
        }
        var visible = _bookmarkItems.Children.OfType<FrameworkElement>().Count(c => c.Visibility == Visibility.Visible);
        return new DropSpot(bar, visible, null, last, null, true);
    }

    /// <summary>Показывает, куда упадёт закладка: убирает прошлую отметку и ставит новую (без пересоздания окон — не мигает).</summary>
    private void ShowSpot(DropSpot? old, DropSpot? spot)
    {
        if (old != null)
        {
            if (old.Into != null && old.Element is BookmarkRow oldRow && (old.Panel == null || old.Panel.OpenRow != oldRow)) oldRow.SetLit(false, Look.CardHover);
            if (old.Into != null && old.Panel == null && old.Element != null && _barLights.TryGetValue(old.Element, out var light) && (_panels.Count == 0 || _panels[0].Anchor != old.Element)) light(false);
            if (old.Panel != null) old.Panel.Marker.Visibility = Visibility.Collapsed;
            if (old.Panel == null && old.Into == null) _dropMarker.Visibility = Visibility.Collapsed;
        }
        if (spot == null) return;
        if (spot.Into != null)
        {
            // Папка под курсором: строка в окне — светлым фоном, кнопка на панели — рамкой.
            if (spot.Element is BookmarkRow into) into.SetLit(true, IntoBackground);
            else if (spot.Element != null && _barLights.TryGetValue(spot.Element, out var barLight)) barLight(true);
            return;
        }
        if (spot.Panel != null)
        {
            var m = spot.Panel.Marker;
            var overlay = spot.Panel.Overlay;
            double y = 2;
            if (spot.Element != null)
            {
                var top = spot.Element.TransformToVisual(overlay).TransformPoint(new Point(0, 0)).Y;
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
            var left = spot.Element.TransformToVisual(_bookmarkItems).TransformPoint(new Point(0, 0)).X;
            x = spot.After ? left + spot.Element.ActualWidth : left - 1;
        }
        _dropMarker.Margin = new Thickness(Math.Max(0, x - 1), 0, 0, 0);
        _dropMarker.Visibility = Visibility.Visible;
    }

    /// <summary>Тянут к краю длинной папки — она прокручивается.</summary>
    private bool AutoScroll(FolderPanel panel, Point p)
    {
        if (panel.Scroll.ScrollableHeight <= 0) return false;
        var r = BoundsIn(panel.Scroll);
        var before = panel.Scroll.VerticalOffset;
        if (p.Y < r.Top + 18) panel.Scroll.ChangeView(null, before - 8, null, true);
        else if (p.Y > r.Bottom - 18) panel.Scroll.ChangeView(null, before + 8, null, true);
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
        Root.UpdateLayout();
        if (_lastDragPoint is { } p) UpdateSpot(p);
    }

    private Point? _lastDragPoint;

    private void BookmarkDrop()
    {
        var drag = _drag!;
        var spot = drag.Spot;
        _dropping = true;
        try { EndDrag(); }
        finally { _dropping = false; }
        if (spot == null || spot.Into == drag.Node) return;
        Session.Bookmarks.Move(drag.Node, spot.List, spot.Index);
    }

    private void CancelDrag(bool keepParked = false)
    {
        _press = null;
        if (_drag != null) EndDrag(keepParked);
    }

    private void EndDrag(bool keepParked = false)
    {
        var drag = _drag;
        _drag = null;
        _lastDragPoint = null;
        _dwell.Stop();
        if (drag == null) return;
        ShowSpot(drag.Spot, null);
        _dropMarker.Visibility = Visibility.Collapsed;
        Motion.Fade(drag.Source, 1, Motion.HoverOut);
        foreach (var p in _panels)
            if (p.RowCache.TryGetValue(drag.Node, out var r) && r.Row != drag.Source) Motion.Fade(r.Row, 1, Motion.HoverOut);
        _dragLayer.Children.Remove(drag.Ghost);
        try { drag.Source.ReleasePointerCaptures(); } catch { /* элемента уже нет */ }
        if (!keepParked) DropParked();
    }
}
