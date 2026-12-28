using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Этап 6 плана: закладки. Панель закладок под строкой адреса, звёздочка в строке адреса, меню и окно правки закладки,
// импорт и экспорт. Окна открытых папок и перетаскивание — MainWindow.BookmarkPanels.cs.
// Данные — Session.Bookmarks (BookmarkStore из Core, общий с WPF-версией).
public sealed partial class MainWindow
{
    private Border _bookmarksBar = null!;
    private StackPanel _bookmarkItems = null!;
    private StackPanel _bookmarksEmpty = null!;
    private Microsoft.UI.Xaml.Shapes.Rectangle _dropMarker = null!;
    private Grid _bookmarksMore = null!;
    private Grid _star = null!;
    private FontIcon _starGlyph = null!;
    private DialogHost _dialogs = null!;
    private readonly List<BookmarkNode> _bookmarkOverflow = new();

    /// <summary>Кнопки панели по закладкам; Sig — чем кнопка нарисована (поменялось — рисуется заново).</summary>
    private readonly Dictionary<BookmarkNode, (FrameworkElement Button, string Sig)> _barButtons = new();
    private string _barStyle = "";
    /// <summary>Рамки кнопок панели: включить/выключить подсветку каждой.</summary>
    private readonly Dictionary<FrameworkElement, Action<bool>> _barLights = new();

    private double BookmarkItemHeight => Math.Max(26, Math.Max(_ui.BookmarkTextSize + 12, _ui.BookmarkIconPx + 10));

    private static bool IsWebUrl(string? url) =>
        url != null && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>Что можно добавить в закладки: сайт, настройки (mybrowser://settings) или страницу расширения (chrome-extension://).</summary>
    private static bool IsBookmarkable(string? url) =>
        IsWebUrl(url) || UrlUtil.IsSettings(url ?? "") || (url ?? "").StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);

    private static string NodeSig(BookmarkNode n) => $"{n.IsFolder}\n{n.Title}\n{n.Url}";

    private static string BookmarkTitle(BookmarkNode node) =>
        node.Title.Length > 0 ? node.Title : node.IsFolder ? L.T("bookmarks.folder") : UrlUtil.HostOf(node.Url);

    // ───────────────────────────── разметка ─────────────────────────────

    /// <summary>Панель закладок (между строкой адреса и страницей) и звёздочка. Зовётся из Build после BuildToolbar.</summary>
    private void BuildBookmarkBar()
    {
        _bookmarksBar = new Border { Background = new SolidColorBrush(Colors.Transparent), Visibility = Visibility.Collapsed };
        Grid.SetRow(_bookmarksBar, 2);
        Grid.SetColumn(_bookmarksBar, 1);
        var grid = new Grid { Margin = new Thickness(6, 0, 6, 0) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _bookmarkItems = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(_bookmarkItems);
        _dropMarker = new Microsoft.UI.Xaml.Shapes.Rectangle
        {
            Width = 2, Height = 20, RadiusX = 1, RadiusY = 1, HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center, Fill = new SolidColorBrush(Look.Accent), IsHitTestVisible = false,
            Visibility = Visibility.Collapsed,
        };
        grid.Children.Add(_dropMarker);

        // Подсказка на пустой панели: «Чтобы быстро открывать страницы…» со ссылкой на импорт и крестиком «больше не показывать».
        _bookmarksEmpty = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Visibility = Visibility.Collapsed };
        var (beforeLink, afterLink) = L.Split("bookmarks.empty_bar", "link");
        TextBlock EmptyText(string text, double left) => new()
        {
            Text = text, FontSize = 12,
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0x55, 0x55, 0x55)), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(left, 0, 0, 0), FontFamily = Look.UiFont,
        };
        _bookmarksEmpty.Children.Add(EmptyText(beforeLink, 6));
        var link = new TextBlock
        {
            Text = L.T("bookmarks.empty_bar_link"), FontSize = 12, Foreground = new SolidColorBrush(Look.Accent), VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0), FontFamily = Look.UiFont, TextDecorations = Windows.UI.Text.TextDecorations.Underline,
        };
        var linkHost = new HandGrid { Background = new SolidColorBrush(Colors.Transparent) };
        linkHost.Children.Add(link);
        linkHost.Tapped += (_, e) => { e.Handled = true; ShowBookmarkTransfer(); };
        _bookmarksEmpty.Children.Add(linkHost);
        if (afterLink.Length > 0) _bookmarksEmpty.Children.Add(EmptyText(afterLink, 0));
        var hideHint = Look.IconButton("", 20, 20, 8, "", () =>
        {
            _ui.BookmarksHintHidden = true;
            _bookmarksEmpty.Visibility = Visibility.Collapsed;
            Session.Save();
        }, Look.Muted);
        Hint.Attach(hideHint, L.T("common.dont_show_again"), this, HintSide.Below);
        _bookmarksEmpty.Children.Add(hideHint);
        grid.Children.Add(_bookmarksEmpty);

        _bookmarksMore = Look.IconButton("", 28, 24, 12, "", ToggleOverflowPanel);
        _bookmarksMore.Visibility = Visibility.Collapsed;
        Hint.Attach(_bookmarksMore, L.T("bookmarks.more_tip"), this, HintSide.Below);
        Grid.SetColumn(_bookmarksMore, 1);
        grid.Children.Add(_bookmarksMore);
        _bookmarksBar.Child = grid;
        Root.Children.Add(_bookmarksBar);

        _bookmarksBar.SizeChanged += (_, e) => { if (e.NewSize.Width != e.PreviousSize.Width) LayoutBookmarks(); };
        _bookmarksBar.RightTapped += (_, e) =>
        {
            e.Handled = true;
            ShowBookmarkMenu(null, _bookmarksBar, e.GetPosition(_bookmarksBar), keepPanels: false);
        };
        // Закладку (или адрес) из другого места — на панель.
        _bookmarksBar.AllowDrop = true;
        _bookmarksBar.DragOver += BookmarksBar_DragOver;
        _bookmarksBar.DragLeave += (_, _) => { _dropMarker.Visibility = Visibility.Collapsed; if (_panels.Count == 0) HighlightFolder(null); };
        _bookmarksBar.Drop += BookmarksBar_Drop;

        // Звёздочка — в строке адреса, после кнопок поиска.
        _starGlyph = new FontIcon { Glyph = "", FontFamily = Look.IconFont, FontSize = 14, Foreground = new SolidColorBrush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _star = Look.Button(_starGlyph, 30, 26, "", ToggleBookmark);
        _star.VerticalAlignment = VerticalAlignment.Center;
        _star.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_star, 2);
        _addressInner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _addressInner.Children.Add(_star);
        Hint.Attach(_star, () => Session.Bookmarks.FindByUrl(_active?.Url) != null ? L.T("bookmarks.edit_tip") : L.T("bookmarks.add_tip"),
            this, () => HintSide.Below);

        InitBookmarkPanels();
        InitBookmarkKeys();
        Session.Bookmarks.Changed += OnBookmarksChanged;
        Icons.Changed += OnIconChanged;
        Closed += (_, _) =>
        {
            Session.Bookmarks.Changed -= OnBookmarksChanged;
            Icons.Changed -= OnIconChanged;
        };

        SyncHub.Changed += UpdateSyncButton;
        SyncHub.Changed += UpdateDevices;
        Closed += (_, _) => { SyncHub.Changed -= UpdateSyncButton; SyncHub.Changed -= UpdateDevices; };
        UpdateSyncButton();
        BookmarkIconFetch.Start();
        // Автоимпорт из другого браузера — один на программу (основное окно).
        if (!_isPrimary) return;
        _bookmarkSyncTimer = DispatcherQueue.CreateTimer();
        _bookmarkSyncTimer.Interval = TimeSpan.FromMinutes(10);
        _bookmarkSyncTimer.Tick += async (_, _) => await SyncBookmarksAsync();
        _bookmarkSyncTimer.Start();
    }

    private void OnBookmarksChanged()
    {
        RenderBookmarks();
        UpdateStar();
    }

    /// <summary>У сайта появился значок открытой страницы — закладки этого сайта рисуются заново.</summary>
    private void OnIconChanged(string host)
    {
        DebugLog.Write($"ICON changed panels={_panels.Count}");
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_drag != null || _bookmarksBar == null) return;
            if (!BookmarkStore.Walk(Session.Bookmarks.Bar).Any(n => !n.IsFolder && UrlUtil.HostOf(n.Url) == host)) return;
            // Только картинки: пересоздание кнопок панели закрывало открытую папку (её окно привязано к кнопке).
            ReloadSiteIcons(_bookmarkItems, host);
            foreach (var p in _panels) ReloadSiteIcons(p.Rows, host);
            // Окна закрытых папок строятся заново при открытии — их значки и так свежие.
        });
    }

    // ───────────────────────────── панель ─────────────────────────────

    private void RenderBookmarks(bool force = false)
    {
        if (IsOther) return; // закладки — открытого профиля
        var bar = Session.Bookmarks.Bar;
        DebugLog.Write($"BAR render force={force} panels={_panels.Count} by {DebugLog.Stack(5)}");
        _bookmarksBar.Height = BookmarkItemHeight + 4;
        var style = $"{_ui.BookmarkTextSize}|{_ui.BookmarkIconPx}";
        if (force || style != _barStyle)
        {
            _barStyle = style;
            _barButtons.Clear();
            _barLights.Clear();
        }
        var target = new List<UIElement>();
        foreach (var node in bar)
        {
            var sig = NodeSig(node);
            if (!_barButtons.TryGetValue(node, out var b) || b.Sig != sig)
            {
                if (b.Button != null) _barLights.Remove(b.Button);
                b = (BookmarkButton(node), sig);
                _barButtons[node] = b;
            }
            target.Add(b.Button);
        }
        foreach (var gone in _barButtons.Keys.Where(k => !bar.Contains(k)).ToList())
        {
            _barLights.Remove(_barButtons[gone].Button);
            _barButtons.Remove(gone);
        }
        SyncChildren(_bookmarkItems.Children, target);
        _bookmarksEmpty.Visibility = bar.Count == 0 && !_ui.BookmarksHintHidden ? Visibility.Visible : Visibility.Collapsed;
        LayoutBookmarks();
        RefreshPanels(force);
    }

    /// <summary>Приводит детей панели к нужному порядку, трогая только то, что поменялось (без мигания).</summary>
    private static void SyncChildren(IList<UIElement> children, IList<UIElement> target)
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
        var total = _bookmarksBar.ActualWidth - 12;
        if (total <= 0) return;
        var bar = Session.Bookmarks.Bar;
        var widths = new List<double>();
        // Все кнопки на миг видимы, чтобы измерить (скрытая меряется нулём); лишние прячутся в том же кадре.
        foreach (FrameworkElement child in _bookmarkItems.Children)
        {
            child.Visibility = Visibility.Visible;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widths.Add(child.DesiredSize.Width + child.Margin.Left + child.Margin.Right);
        }
        var room = widths.Sum() <= total ? total : total - 32;
        double used = 0;
        for (var i = 0; i < widths.Count && i < bar.Count; i++)
        {
            used += widths[i];
            var hidden = used > room;
            _bookmarkItems.Children[i].Visibility = hidden ? Visibility.Collapsed : Visibility.Visible;
            if (hidden) _bookmarkOverflow.Add(bar[i]);
        }
        _bookmarksMore.Visibility = _bookmarkOverflow.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Когда панель видна — по настройке: всегда, только на стартовой странице или никогда.</summary>
    private void UpdateBookmarksBar()
    {
        if (_bookmarksBar == null || _pageFullScreen) return; // во весь экран панели спрятаны; обновится при выходе
        var show = !IsOther && _ui.BookmarksBar switch
        {
            BookmarksBarMode.Always => true,
            BookmarksBarMode.StartPage => _active == null,
            _ => false,
        };
        _bookmarksBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) CloseBookmarkPanels();
    }

    // ───────────────────────────── значки ─────────────────────────────

    private static FrameworkElement FolderIcon(double size) => new FontIcon
    {
        Glyph = "", FontFamily = Look.IconFont, FontSize = 14 * size / 16, Foreground = new SolidColorBrush(Look.Muted),
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>
    /// Значок закладки — значок сайта, который сохранила открытая вами страница или нашёл в фоне <see cref="BookmarkIconFetch"/>. Пока значка нет — глобус.
    /// </summary>
    private static FrameworkElement SiteIcon(string url, double size)
    {
        // Настройки (mybrowser://, chrome://, browser://settings…) — шестерёнка, как у вкладки настроек.
        if (UrlUtil.IsSettings(url))
            return new FontIcon
            {
                Glyph = "\uE713", FontFamily = Look.IconFont, FontSize = 13 * size / 16, Foreground = new SolidColorBrush(Look.Muted),
                Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center,
            };
        var cell = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center };
        var image = new Image { Width = size, Height = size, Stretch = Stretch.Uniform };
        var globe = new FontIcon
        {
            Glyph = "", FontFamily = Look.IconFont, FontSize = 13 * size / 16, Foreground = new SolidColorBrush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        cell.Children.Add(image);
        cell.Children.Add(globe);
        var tag = new SiteIconTag(url, image, globe);
        cell.Tag = tag;
        _ = tag.LoadAsync();
        return cell;
    }

    /// <summary>Новая закладка на открытую страницу: её значок сразу запоминается за адресом страницы, а не только за сайтом.</summary>
    /// <param name="owner">Чья закладка.</param>
    private static async Task SavePageIconAsync(BrowserTab? tab, string url, TabContext owner)
    {
        try
        {
            if (tab?.View.CoreWebView2 is not { } cw || !IsWebUrl(url)) return;
            using var stream = await cw.GetFaviconAsync(Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png);
            if (stream == null || stream.Size == 0) return;
            using var memory = new MemoryStream();
            await stream.AsStreamForRead().CopyToAsync(memory);
            BookmarkIcons.SavePage(owner.Store.Files, url, memory.ToArray());
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Значок закладки на месте: у сайта появился новый значок — меняется картинка, кнопка и строка остаются те же.</summary>
    private sealed record SiteIconTag(string Url, Image Image, FontIcon Globe)
    {
        public async Task LoadAsync()
        {
            try
            {
                if (await Icons.ForBookmarkAsync(Url) is not { } source) return;
                Image.Source = source;
                Globe.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    /// <summary>Обновляет значки сайта <paramref name="host"/> во всём, что лежит внутри <paramref name="root"/>.</summary>
    private static void ReloadSiteIcons(DependencyObject root, string host)
    {
        if (root is FrameworkElement { Tag: SiteIconTag tag } && UrlUtil.HostOf(tag.Url) == host) { _ = tag.LoadAsync(); return; }
        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var i = 0; i < count; i++) ReloadSiteIcons(VisualTreeHelper.GetChild(root, i), host);
    }

    private FrameworkElement BookmarkButton(BookmarkNode node)
    {
        var text = BookmarkTitle(node);
        var row = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(9, 0, 9, 0) };
        // Как в Яндексе: у папок на панели нет значка — название и стрелка вниз.
        if (!node.IsFolder)
        {
            var icon = SiteIcon(node.Url!, _ui.BookmarkIconPx);
            icon.Margin = new Thickness(0, 0, 7, 0);
            row.Children.Add(icon);
        }
        row.Children.Add(new TextBlock
        {
            Text = text, FontSize = _ui.BookmarkTextSize, MaxWidth = 160 * _ui.BookmarkTextSize / 13, TextTrimming = TextTrimming.CharacterEllipsis,
            Foreground = new SolidColorBrush(Colors.White), VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        });
        if (node.IsFolder)
            row.Children.Add(new FontIcon
            {
                Glyph = "", FontFamily = Look.IconFont, FontSize = 8, Margin = new Thickness(6, 1, 0, 0),
                Foreground = new SolidColorBrush(Look.Muted), VerticalAlignment = VerticalAlignment.Center,
            });

        // У закладок без подсветки — только курсор-рука; у кнопок под курсором плавно проступает еле заметная белая рамка
        // (у папки она ещё и горит, пока открыто её окно).
        var frame = new Border
        {
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6), IsHitTestVisible = false,
        };
        Motion.SetOpacity(frame, 0);
        var item = new HandGrid { Height = BookmarkItemHeight, Margin = new Thickness(0, 0, 2, 0), Background = new SolidColorBrush(Colors.Transparent), Tag = node };
        item.Children.Add(row);
        item.Children.Add(frame);
        var lit = false;
        void Light(bool on)
        {
            // Над папкой держат закладку — она ещё и залита светлым (как в WPF-версии), а не только в рамке.
            if (on) frame.Background = new SolidColorBrush(_drag != null && node.IsFolder ? IntoBackground : Colors.Transparent);
            if (on == lit) return;
            lit = on;
            Motion.Fade(frame, on ? 1 : 0, on ? Motion.HoverIn : Motion.HoverOut);
        }
        _barLights[item] = Light;
        if (!node.IsFolder) Hint.Attach(item, $"{text}\n{node.Url}", this, HintSide.Below);

        item.PointerEntered += (_, _) =>
        {
            if (_drag != null) return;
            // Открыта папка с панели — наведение на другую папку сразу открывает её (как в меню программ).
            if (node.IsFolder && _panels.Count > 0 && _panels[0].Anchor != item && _panels[0].Anchor != _bookmarksMore) OpenFolderPanel(node, item);
            else if (!node.IsFolder || _panels.Count == 0 || _panels[0].Anchor == _bookmarksMore) Light(true);
        };
        item.PointerExited += (_, _) => { if (_panels.Count == 0 || _panels[0].Anchor != item) Light(false); };
        AttachNodeInput(item, node, null);
        return item;
    }

    /// <summary>Подсветить рамкой только эту кнопку-папку на панели (null — ни одну).</summary>
    private void HighlightFolder(FrameworkElement? target)
    {
        foreach (var (el, light) in _barLights) light(el == target);
    }

    // ───────────────────────────── звёздочка ─────────────────────────────

    private void UpdateStar()
    {
        if (_star == null) return;
        var url = _active?.Url;
        if (IsOther || !IsBookmarkable(url))
        {
            _star.Visibility = Visibility.Collapsed;
            return;
        }
        _star.Visibility = Visibility.Visible;
        var saved = Session.Bookmarks.FindByUrl(url) != null;
        _starGlyph.Glyph = saved ? "" : "";
        _starGlyph.Foreground = new SolidColorBrush(saved ? Look.Accent : Look.Muted);
    }

    /// <summary>Звёздочка и Ctrl+D: добавляет открытую страницу на панель закладок, а уже добавленную — даёт изменить или удалить.</summary>
    private void ToggleBookmark()
    {
        if (IsOther || _active == null || !IsBookmarkable(_active.Url)) return;
        var url = _active.Url;
        if (Session.Bookmarks.FindByUrl(url) is { } existing)
        {
            EditBookmark(existing);
            return;
        }
        var title = _active.View.CoreWebView2?.DocumentTitle ?? _active.Title;
        Session.Bookmarks.Bar.Add(BookmarkNode.Link(string.IsNullOrWhiteSpace(title) ? UrlUtil.HostOf(url) : title.Trim(), url));
        Session.Bookmarks.Save();
        _ = SavePageIconAsync(_active, url, WindowContext);
        // Звёздочка загорается сразу (Changed), а на самой панели закладка появляется, если панель видна; иначе — короткий отклик.
        Motion.Scale(_starGlyph, 1.35f, Motion.PressIn, () => Motion.Scale(_starGlyph, 1f, Motion.PressOut));
    }

    // ───────────────────────────── открытие ─────────────────────────────

    private void OpenBookmark(string url, bool newTab)
    {
        if (UrlUtil.IsSettings(url)) { OpenFromAddress(UrlUtil.NormalizeAddress(url), newTab: false, WindowContext); return; } // закладка на настройки
        if (!IsBookmarkable(url)) return;
        // Страница расширения — тем же путём, что из строки адреса, но не во вкладке инкогнито: её движок расширений профиля не знает.
        if (!IsWebUrl(url)) { OpenFromAddress(url, newTab || ActiveContext != WindowContext, WindowContext); return; }
        if (!newTab && _active is { } tab && tab.View.CoreWebView2 is { } cw)
        {
            cw.Navigate(url);
            tab.View.Focus(FocusState.Programmatic);
        }
        else OpenTab(url, WindowContext, activate: true, after: _active);
    }

    /// <summary>Последняя вкладка, открытая в фоне средней кнопкой, и вкладка, из которой её открыли: следующие встают за ней по порядку.</summary>
    private BrowserTab? _backgroundTail;
    private BrowserTab? _backgroundFrom;

    /// <summary>Средняя кнопка по закладке: новая вкладка в фоне, открытая сейчас остаётся на месте (как в Chrome).</summary>
    private void OpenBookmarkInBackground(string url, string? title = null)
    {
        if (UrlUtil.IsSettings(url)) { OpenFromAddress(UrlUtil.NormalizeAddress(url), newTab: false, WindowContext); return; } // настройки — не страница, в фон их не отправить
        if (!IsBookmarkable(url)) return;
        DebugLog.Write($"OPEN background panels={_panels.Count}");
        var after = _backgroundFrom == _active && _backgroundTail is { Removed: false } ? _backgroundTail : _active;
        // Страница расширения — обычной вкладкой (её адрес понимает только движок); сайт — грузится сразу, видео и звук ждут показа.
        var tab = IsWebUrl(url) ? OpenBackgroundTab(url, title, WindowContext, after) : OpenTab(url, WindowContext, activate: false, after: after);
        _backgroundTail = tab;
        _backgroundFrom = _active;
    }

    /// <summary>Средняя кнопка по папке: все её закладки — каждая в своей фоновой вкладке, по порядку.</summary>
    private void OpenFolderInBackground(BookmarkNode folder)
    {
        foreach (var link in (folder.Children ?? new()).Where(n => !n.IsFolder && !string.IsNullOrEmpty(n.Url)))
            OpenBookmarkInBackground(link.Url!, link.Title);
    }

    // ───────────────────────────── меню и окна правки ─────────────────────────────

    /// <summary>Меню закладки или папки (правая кнопка); <paramref name="node"/> = null — пустое место панели.</summary>
    private void ShowBookmarkMenu(BookmarkNode? node, FrameworkElement target, Point at, bool keepPanels)
    {
        if (!keepPanels) CloseBookmarkPanels();
        Hint.HideNow();
        Look.Menu(BookmarkMenuItems(node)).ShowAt(target, new FlyoutShowOptions { Position = at, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
    }

    private List<Look.MenuItem> BookmarkMenuItems(BookmarkNode? node)
    {
        var items = new List<Look.MenuItem>();
        void Add(string text, Action click, bool opens = false) =>
            items.Add(new(text, false, opens ? () => { CloseBookmarkPanels(); click(); } : click));
        void Sep() => items.Add(Look.MenuItem.Separator);

        // Куда добавлять новое: рядом с выбранной закладкой, в выбранную папку или в конец панели.
        var bar = Session.Bookmarks.Bar;
        var list = node == null ? bar : node.IsFolder ? node.Children ??= new() : Session.Bookmarks.ParentList(node) ?? bar;
        var index = node == null || node.IsFolder ? list.Count : list.IndexOf(node) + 1;

        if (node is { IsFolder: false })
        {
            Add(L.T("common.open"), () => OpenBookmark(node.Url!, newTab: false), opens: true);
            Add(L.T("common.open_in_new_tab"), () => OpenBookmark(node.Url!, newTab: true)); // папка остаётся открытой (как в WPF-версии)
            if (LinkMenu.CanOpen(node.Url, node.Url))
            {
                Add(L.T("common.open_in_incognito_window"), () => OpenInIncognitoWindow(node.Url!), opens: true);
                Add(L.T("common.open_in_incognito_tab"), () => OpenInIncognitoTab(node.Url!), opens: true);
            }
            Add(L.T("common.copy_link"), () => CopyText(node.Url!));
            Sep();
            Add(L.T("common.edit_ellipsis"), () => EditBookmark(node));
            Add(L.T("common.delete"), () => Session.Bookmarks.Remove(node));
            Sep();
        }
        else if (node != null)
        {
            Add(L.T("bookmarks.open_all"), () => OpenFolderInBackground(node));
            Add(L.T("common.rename_ellipsis"), () => EditBookmark(node));
            Add(L.T("bookmarks.delete_folder"), () => DeleteFolder(node));
            Sep();
        }
        Add(node is { IsFolder: true } ? L.T("bookmarks.add_to_folder") : L.T("bookmarks.add"), () => AddBookmark(list, index, folder: false));
        Add(node is { IsFolder: true } ? L.T("bookmarks.add_folder_to_folder") : L.T("bookmarks.add_folder"), () => AddBookmark(list, index, folder: true));
        if (node == null)
        {
            Sep();
            Add(L.T("bookmarks.import_html"), ImportBookmarksHtml, opens: true);
            Add(L.T("bookmarks.export_html"), ExportBookmarks, opens: true);
            Add(L.T("bookmarks.import_browser"), ShowBookmarkTransfer, opens: true);
        }
        return items;
    }

    private async void AddBookmark(List<BookmarkNode> list, int index, bool folder)
    {
        try
        {
            var url = _active != null && IsBookmarkable(_active.Url) ? _active.Url : "";
            var title = folder ? L.T("bookmarks.new_folder")
                : url.Length == 0 ? ""
                : _active?.View.CoreWebView2?.DocumentTitle is { Length: > 0 } t ? t : _active?.Title ?? "";
            var r = await _dialogs.Bookmark(folder ? L.T("bookmarks.new_folder") : L.T("bookmarks.new_bookmark"), title, folder ? null : url, folder, canDelete: false);
            if (!r.Saved) return;
            BookmarkNode node;
            if (folder) node = BookmarkNode.Folder(r.Title);
            else
            {
                var address = UrlUtil.NormalizeAddress(r.Url!, _ui.SearchEngine);
                node = BookmarkNode.Link(r.Title.Length > 0 ? r.Title : UrlUtil.HostOf(address), address);
            }
            list.Insert(Math.Clamp(index, 0, list.Count), node);
            Session.Bookmarks.Save();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async void EditBookmark(BookmarkNode node)
    {
        try
        {
            var oldUrl = node.Url;
            var picker = !node.IsFolder && IsWebUrl(node.Url) ? BookmarkIconPicker(node.Url!) : null;
            var r = await _dialogs.Bookmark(node.IsFolder ? L.T("bookmarks.folder") : L.T("bookmarks.bookmark"), node.Title, node.Url, node.IsFolder, canDelete: true, picker);
            if (r.Delete)
            {
                if (node.IsFolder) DeleteFolder(node); else Session.Bookmarks.Remove(node);
                return;
            }
            if (!r.Saved) return;
            node.Title = r.Title;
            if (!node.IsFolder) node.Url = UrlUtil.NormalizeAddress(r.Url!, _ui.SearchEngine);
            Session.Bookmarks.Save();
            if (picker == null || !IsWebUrl(node.Url)) return;
            // Выбранная иконка закрепляется за адресом закладки (как в WPF-версии); «Авто» снимает закрепление.
            if (r.Icon is { } png)
            {
                if (oldUrl != null && BookmarkStore.Key(oldUrl) != BookmarkStore.Key(node.Url!)) await BookmarkIcons.UnpinAsync(oldUrl);
                await BookmarkIcons.PinAsync(node.Url!, png);
            }
            else if (r.IconAuto)
            {
                if (oldUrl != null) await BookmarkIcons.UnpinAsync(oldUrl);
                await BookmarkIcons.UnpinAsync(node.Url!);
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── выбор иконки закладки ─────────────────────────────

    /// <summary>Объявленные страницей иконки (адреса из &lt;link rel=icon&gt; и apple-touch-icon).</summary>
    private const string DeclaredIconsScript = """
        JSON.stringify(Array.from(document.querySelectorAll('link[rel~="icon"], link[rel="shortcut icon"], link[rel^="apple-touch-icon"], link[rel="mask-icon"]'))
            .map(l => l.href).filter(h => h && h.startsWith('http')))
        """;

    /// <summary>
    /// Варианты иконки для окна «Изменить» (как GatherIconChoicesAsync WPF-версии, ). Сразу, без сети:
    /// нынешняя, иконка приложения этого сайта, значок открытых страниц сайта (вкладки и приложения). По кнопке «Найти на сайте» —
    /// иконки, объявленные открытыми страницами сайта, и /favicon.ico, /apple-touch-icon.png сайта. Сам адрес закладки не запрашивается.
    /// </summary>
    private IconPicker BookmarkIconPicker(string url)
    {
        var host = UrlUtil.HostOf(url);
        var pinned = BookmarkIcons.IsPinned(url);

        bool IsOurs(string? page) => !string.IsNullOrEmpty(page) && (UrlUtil.HostOf(page) == host || BookmarkStore.SamePage(page, url));

        List<Microsoft.Web.WebView2.Core.CoreWebView2> OpenPages()
        {
            var pages = new List<Microsoft.Web.WebView2.Core.CoreWebView2>();
            foreach (var w in All)
                foreach (var t in w._strip.Tabs)
                    if (!t.Removed && t.Context.IsOpenProfile && IsOurs(t.Url) && t.View.CoreWebView2 is { } cw) pages.Add(cw);
            foreach (var site in Apps.All)
                if (site.View?.CoreWebView2 is { } cw && IsOurs(cw.Source)) pages.Add(cw);
            // Сама страница закладки — первой, за ней остальные страницы сайта.
            return pages.OrderByDescending(p => BookmarkStore.SamePage(p.Source, url)).ToList();
        }

        return new IconPicker
        {
            Pinned = pinned,
            Gather = async p =>
            {
                var files = Session.Files;
                if (await Task.Run(() => BookmarkIcons.CurrentBytes(files, url, pinned)) is { } current)
                    p.Add(current, pinned ? L.T("bookmark_icon.own") : L.T("bookmark_icon.current"), L.T("bookmark_icon.current_tip"), select: pinned);
                foreach (var site in Apps.All.Where(s => UrlUtil.HostOf(s.StartUrl) == host))
                {
                    var builtin = Site.BuiltinIcon(site.StartUrl);
                    var logo = await Task.Run(() => builtin != null ? File.ReadAllBytes(builtin) : files?.Read(Store.IconFile(site.Id)));
                    if (logo != null) p.Add(logo, L.T("bookmark_icon.app"), L.T("bookmark_icon.app_tip", ("name", site.Name)));
                }
                var pages = OpenPages();
                foreach (var cw in pages)
                {
                    try
                    {
                        using var stream = await cw.GetFaviconAsync(Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png);
                        if (stream == null || stream.Size == 0) continue;
                        using var memory = new MemoryStream();
                        await stream.AsStreamForRead().CopyToAsync(memory);
                        if (memory.Length > 0) p.Add(memory.ToArray(), L.T("bookmark_icon.tab"), L.T("bookmark_icon.tab_tip"));
                    }
                    catch { /* страница закрылась */ }
                }
                p.Hint(pages.Count > 0
                    ? L.T("bookmark_icon.pinned_note")
                    : L.T("bookmark_icon.open_page_note"));
            },
            FindOnSite = async p =>
            {
                var declared = new List<string>();
                foreach (var cw in OpenPages())
                {
                    try
                    {
                        var raw = await cw.ExecuteScriptAsync(DeclaredIconsScript);
                        if (System.Text.Json.JsonSerializer.Deserialize<string>(raw) is { Length: > 0 } json)
                            declared.AddRange(System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? []);
                    }
                    catch { /* страница закрылась или не ответила */ }
                }
                var root = new Uri(url);
                var addresses = declared.Distinct().Take(12).Select(u => (Url: u, Page: true))
                    .Append((new Uri(root, "/favicon.ico").ToString(), false))
                    .Append((new Uri(root, "/apple-touch-icon.png").ToString(), false))
                    .DistinctBy(f => f.Item1).ToList();
                var results = await Task.WhenAll(addresses.Select(a => IconFetch.FetchOneAsync(a.Item1)));
                var found = 0;
                for (var i = 0; i < addresses.Count; i++)
                {
                    if (results[i] is not { } r) continue;
                    found++;
                    var name = Uri.TryCreate(addresses[i].Item1, UriKind.Absolute, out var u) ? Path.GetFileName(u.AbsolutePath) : "";
                    p.Add(r.Png, r.Width + " px", addresses[i].Item2
                            ? L.T("bookmark_icon.from_page_tip", ("name", name.Length > 0 ? name : addresses[i].Item1))
                            : L.T("bookmark_icon.from_site_tip", ("name", name.Length > 0 ? name : addresses[i].Item1)));
                }
                p.Hint(found > 0 ? L.T("bookmark_icon.pinned_note")
                    : L.T("bookmark_icon.none_on_site"));
            },
            PickFile = async () =>
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
                foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif" }) picker.FileTypeFilter.Add(ext);
                var file = await picker.PickSingleFileAsync();
                if (file == null) return null;
                var bytes = await File.ReadAllBytesAsync(file.Path);
                // Окно закладки открыто (окна-вопросы — по одному): о негодном файле скажет строка под плитками.
                return await IconFetch.FromBytesAsync(bytes) is { } r ? r.Png : throw new InvalidDataException();
            },
        };
    }

    private async void DeleteFolder(BookmarkNode folder)
    {
        try
        {
            var count = BookmarkStore.Walk(folder.Children ?? new()).Count(n => !n.IsFolder);
            if (count > 0 && await _dialogs.Choose(L.T("bookmarks.delete_folder_title"), L.T("bookmarks.delete_folder_text", ("folder", folder.Title), ("count", count)), L.T("common.delete")) != 0) return;
            Session.Bookmarks.Remove(folder);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── закладка из другого места ─────────────────────────────

    private static bool CanDrop(DragEventArgs e) =>
        e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)
        || e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.WebLink);

    /// <summary>Что тащат (последнее прочитанное): адрес, который можно положить в закладки, или null — текст без адреса.</summary>
    private Windows.ApplicationModel.DataTransfer.DataPackageView? _dropView;
    private string? _dropUrl;
    private string? _dropTitle;

    private async Task<string?> DropUrlAsync(Windows.ApplicationModel.DataTransfer.DataPackageView view)
    {
        if (ReferenceEquals(view, _dropView)) return _dropUrl;
        string? text = null, title = null;
        try
        {
            if (view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.WebLink))
                text = (await view.GetWebLinkAsync())?.AbsoluteUri;
            if (text == null && view.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text))
                text = (await view.GetTextAsync())?.Trim();
            title = view.Properties.Title;
        }
        catch (Exception ex) { Journal.Log(ex); }
        _dropView = view;
        _dropUrl = text != null && !text.Contains('\n') && IsBookmarkable(text) ? text : null;
        _dropTitle = string.IsNullOrWhiteSpace(title) || title == _dropUrl ? null : title.Trim();
        return _dropUrl;
    }

    /// <summary>Папка на панели под точкой (координаты окна) — брошенная ссылка ляжет в её конец.</summary>
    private (BookmarkNode Folder, FrameworkElement Button)? BarFolderAt(Point p)
    {
        foreach (var (node, (button, _)) in _barButtons)
        {
            if (!node.IsFolder || button.Visibility != Visibility.Visible) continue;
            var r = BoundsIn(button);
            // Края кнопки оставлены под «встать рядом», середина — «в папку» (как при перетаскивании своих закладок).
            if (p.Y >= r.Top && p.Y <= r.Bottom && p.X > r.X + r.Width * 0.2 && p.X < r.Right - r.Width * 0.2) return (node, button);
        }
        return null;
    }

    private async void BookmarksBar_DragOver(object sender, DragEventArgs e)
    {
        if (!CanDrop(e)) return;
        e.Handled = true;
        var p = e.GetPosition(Root);
        var deferral = e.GetDeferral();
        try
        {
            // Текст без адреса панель не принимает (как в WPF-версии).
            if (await DropUrlAsync(e.DataView) == null)
            {
                e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
                _dropMarker.Visibility = Visibility.Collapsed;
                HighlightFolder(null);
                return;
            }
            e.AcceptedOperation = Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy;
            if (BarFolderAt(p) is { } f)
            {
                e.DragUIOverride.Caption = L.T("bookmarks.drop_to_folder", ("folder", BookmarkTitle(f.Folder)));
                _dropMarker.Visibility = Visibility.Collapsed;
                HighlightFolder(f.Button);
                return;
            }
            HighlightFolder(null);
            e.DragUIOverride.Caption = L.T("bookmarks.drop_to_bookmarks");
            var (_, x) = BarInsertIndex(p.X);
            _dropMarker.Margin = new Thickness(Math.Max(0, x - 1), 0, 0, 0);
            _dropMarker.Visibility = Visibility.Visible;
        }
        finally { deferral.Complete(); }
    }

    private async void BookmarksBar_Drop(object sender, DragEventArgs e)
    {
        _dropMarker.Visibility = Visibility.Collapsed;
        HighlightFolder(null);
        if (!CanDrop(e)) return;
        var deferral = e.GetDeferral();
        try
        {
            var p = e.GetPosition(Root);
            var at = BarInsertIndex(p.X).Index;
            var folder = BarFolderAt(p)?.Folder;
            if (await DropUrlAsync(e.DataView) is not { } text) return;
            var title = _dropTitle ?? (UrlUtil.IsSettings(text) ? L.T("settings.title") : UrlUtil.HostOf(text));
            var link = BookmarkNode.Link(title, text);
            if (folder != null) (folder.Children ??= new()).Add(link);
            else
            {
                var bar = Session.Bookmarks.Bar;
                bar.Insert(Math.Clamp(at, 0, bar.Count), link);
            }
            Session.Bookmarks.Save();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally
        {
            _dropView = null;
            deferral.Complete();
        }
    }

    /// <summary>Куда встанет закладка, брошенная на панель в точке x (координаты окна): номер места и положение полоски.</summary>
    private (int Index, double MarkerX) BarInsertIndex(double rootX)
    {
        var origin = BoundsIn(_bookmarkItems).X;
        double lastRight = 0;
        var visible = 0;
        for (var i = 0; i < _bookmarkItems.Children.Count; i++)
        {
            if (_bookmarkItems.Children[i] is not FrameworkElement el || el.Visibility != Visibility.Visible) continue;
            visible++;
            var r = BoundsIn(el);
            lastRight = r.Right - origin;
            if (rootX > r.Right) continue;
            return rootX < r.X + r.Width / 2 ? (i, r.X - origin - 1) : (i + 1, r.Right - origin);
        }
        return (visible, lastRight);
    }

    // ───────────────────────────── автоимпорт из выбранного браузера ─────────────────────────────

    private Microsoft.UI.Dispatching.DispatcherQueueTimer _bookmarkSyncTimer = null!;
    private bool _bookmarkSyncing;

    private static TimeSpan? SyncPeriod(BookmarkSyncInterval interval) => interval switch
    {
        BookmarkSyncInterval.Hours6 => TimeSpan.FromHours(6),
        BookmarkSyncInterval.Hours12 => TimeSpan.FromHours(12),
        BookmarkSyncInterval.Day => TimeSpan.FromDays(1),
        BookmarkSyncInterval.Week => TimeSpan.FromDays(7),
        _ => null,
    };

    /// <summary>
    /// Автоимпорт закладок из выбранного браузера: если с последнего импорта прошло больше выбранного срока, закладки тихо,
    /// без сообщений, обновляются в фоне. Ошибки — только в журнал.
    /// </summary>
    private async Task SyncBookmarksAsync()
    {
        if (_bookmarkSyncing || Session.Files == null || SyncPeriod(_ui.BookmarkSync) is not { } period || string.IsNullOrEmpty(_ui.BookmarkSyncFile)) return;
        if (_ui.BookmarkLastImportUtc is { } last && DateTime.UtcNow - last < period) return;
        var source = BookmarkTransfer.FindSources().FirstOrDefault(src =>
            string.Equals(src.File, _ui.BookmarkSyncFile, StringComparison.OrdinalIgnoreCase));
        if (source == null) return;
        _bookmarkSyncing = true;
        try
        {
            var files = Session.Files;
            var imported = await Task.Run(() => BookmarkTransfer.ReadChromium(source.File));
            if (Session.Files != files) return; // пока читали, профиль сменили
            Session.Bookmarks.ImportFrom(source.Mark, imported);
            MarkBookmarksImported(source);
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _bookmarkSyncing = false; }
    }

    private void MarkBookmarksImported(BookmarkTransfer.Source source)
    {
        if (!string.Equals(source.File, _ui.BookmarkSyncFile, StringComparison.OrdinalIgnoreCase)) return;
        _ui.BookmarkLastImportUtc = DateTime.UtcNow;
        Session.Save();
    }

    // ───────────────────────────── импорт и экспорт ─────────────────────────────

    /// <summary>
    /// «Импорт из браузера…» и ссылка на пустой панели закладок — раздел настроек «Закладки» (как в WPF-версии):
    /// там же автоимпорт.
    /// </summary>
    private void ShowBookmarkTransfer() => OpenSettings("bookmarks");

    private async void ImportBookmarks(BookmarkTransfer.Source source)
    {
        try
        {
            var imported = await Task.Run(() => BookmarkTransfer.ReadChromium(source.File));
            var count = Session.Bookmarks.ImportFrom(source.Mark, imported);
            MarkBookmarksImported(source);
            await _dialogs.Info(L.T("bookmarks.imported_title", ("count", count)), L.T("bookmarks.reimport_text", ("browser", source.Browser)));
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await _dialogs.Info(L.T("bookmarks.import_failed_title"), L.T("bookmarks.import_failed_text", ("source", source.Title), ("error", ex.Message)));
        }
    }

    private async void ImportBookmarksHtml()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            picker.FileTypeFilter.Add(".html");
            picker.FileTypeFilter.Add(".htm");
            picker.FileTypeFilter.Add("*"); // «Все файлы»: закладки бывают сохранены и без расширения
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            try
            {
                var imported = await Task.Run(() => BookmarkTransfer.ImportHtml(file.Path));
                if (imported.Count == 0)
                {
                    // Пустой импорт убрал бы закладки, взятые раньше из файла с тем же именем.
                    await _dialogs.Info(L.T("bookmarks.import_failed_title"), L.T("bookmarks.import_empty_file", ("file", file.Name)));
                    return;
                }
                var count = Session.Bookmarks.ImportFrom("файл " + file.Name /* метка источника в данных, не показывается */, imported);
                await _dialogs.Info(L.T("bookmarks.import_done_title"), L.T("bookmarks.import_done_text", ("count", count)));
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                await _dialogs.Info(L.T("bookmarks.import_failed_title"), L.T("common.file_read_failed", ("error", ex.Message)));
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async void ExportBookmarks()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileSavePicker { SuggestedFileName = $"bookmarks_{DateTime.Now:yyyy-MM-dd}" };
            WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
            picker.FileTypeChoices.Add(L.T("bookmarks.file_type"), new List<string> { ".html" });
            var file = await picker.PickSaveFileAsync();
            if (file == null) return;
            try
            {
                BookmarkTransfer.ExportHtml(Session.Bookmarks.Bar, file.Path);
                await _dialogs.Info(L.T("bookmarks.saved_title"), L.T("bookmarks.saved_text"));
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                await _dialogs.Info(L.T("bookmarks.save_failed_title"), ex.Message);
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── вспомогательное ─────────────────────────────

    /// <summary>Где элемент в окне (координаты окна, в независимых от экрана пикселях).</summary>
    private Rect BoundsIn(FrameworkElement e) =>
        e.TransformToVisual(Root).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));

    private static Rect Inflate(Rect r, double d) => new(r.X - d, r.Y - d, r.Width + 2 * d, r.Height + 2 * d);
}
