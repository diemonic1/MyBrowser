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

// Plan stage 6: bookmarks. The bar below the address bar, the star in the address bar, the menu and the edit window,
// import and export. Open folder windows and dragging — MainWindow.BookmarkPanels.cs.
// Data — BookmarksHere (BookmarkStore from Core): of the open profile, and in another profile's window — of that profile.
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

    /// <summary>Bar buttons by bookmark; Sig — what the button was drawn with (changed — drawn again).</summary>
    private readonly Dictionary<BookmarkNode, (FrameworkElement Button, string Sig)> _barButtons = new();
    private string _barStyle = "";
    /// <summary>Bar button borders: turn the highlight of each on/off.</summary>
    private readonly Dictionary<FrameworkElement, Action<bool>> _barLights = new();

    private double BookmarkItemHeight => Math.Max(26, Math.Max(_ui.BookmarkTextSize + 12, _ui.BookmarkIconPx + 10));

    private static bool IsWebUrl(string? url) =>
        url != null && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>What can be bookmarked: a site, settings (mybrowser://settings), engine flags or an extension page (chrome-extension://).</summary>
    private static bool IsBookmarkable(string? url) =>
        IsWebUrl(url) || UrlUtil.IsSettings(url) || UrlUtil.IsFlags(url) || (url ?? "").StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase);

    private static string NodeSig(BookmarkNode n) => $"{n.IsFolder}\n{n.Title}\n{n.Url}";

    private static string BookmarkTitle(BookmarkNode node) =>
        node.Title.Length > 0 ? node.Title : node.IsFolder ? L.T("bookmarks.folder") : UrlUtil.HostOf(node.Url);

    // ───────────────────────────── layout ─────────────────────────────

    /// <summary>The bookmarks bar (between the address bar and the page) and the star. Called from Build after BuildToolbar.</summary>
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

        // Hint on an empty bar: "To open pages quickly…" with an import link and a "don't show again" cross.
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
        // A bookmark (or address) from elsewhere — onto the bar.
        _bookmarksBar.AllowDrop = true;
        _bookmarksBar.DragOver += BookmarksBar_DragOver;
        _bookmarksBar.DragLeave += (_, _) => { _dropMarker.Visibility = Visibility.Collapsed; if (_panels.Count == 0) HighlightFolder(null); };
        _bookmarksBar.Drop += BookmarksBar_Drop;

        // The star — in the address bar, after the search buttons.
        _starGlyph = new FontIcon { Glyph = "", FontFamily = Look.IconFont, FontSize = 14, Foreground = new SolidColorBrush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _star = Look.Button(_starGlyph, 30, 26, "", ClickStar);
        _star.VerticalAlignment = VerticalAlignment.Center;
        _star.Visibility = Visibility.Collapsed;
        Grid.SetColumn(_star, 1);
        _addressInner.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _addressInner.Children.Add(_star);
        Hint.Attach(_star, () => BookmarksHere.FindByUrl(_active?.Url) != null ? L.T("bookmarks.saved_tip") : L.T("bookmarks.add_tip"),
            this, () => HintSide.Below);

        InitBookmarkPanels();
        InitBookmarkKeys();
        WatchBookmarks();
        Icons.Changed += OnIconChanged;
        Closed += (_, _) =>
        {
            if (_watchedBookmarks != null) _watchedBookmarks.Changed -= OnBookmarksChanged;
            Icons.Changed -= OnIconChanged;
        };

        SyncHub.Changed += UpdateSyncButton;
        SyncHub.Changed += UpdateDevices;
        Closed += (_, _) => { SyncHub.Changed -= UpdateSyncButton; SyncHub.Changed -= UpdateDevices; };
        UpdateSyncButton();
        BookmarkIconFetch.Start();
        // Auto-import from another browser — one per program (the primary window).
        if (!_isPrimary) return;
        _bookmarkSyncTimer = DispatcherQueue.CreateTimer();
        _bookmarkSyncTimer.Interval = TimeSpan.FromMinutes(10);
        _bookmarkSyncTimer.Tick += async (_, _) => await SyncBookmarksAsync();
        _bookmarkSyncTimer.Start();
    }

    /// <summary>Bookmarks of the window: of another profile in its window, otherwise of the open one.</summary>
    private BookmarkStore BookmarksHere => _owner?.Other?.Bookmarks ?? Session.Bookmarks;
    private BookmarkStore? _watchedBookmarks;

    /// <summary>The window follows the bookmarks it shows. They are different after an engine crash in another profile's window.</summary>
    private void WatchBookmarks()
    {
        if (_watchedBookmarks == BookmarksHere) return;
        if (_watchedBookmarks != null) _watchedBookmarks.Changed -= OnBookmarksChanged;
        _watchedBookmarks = BookmarksHere;
        _watchedBookmarks.Changed += OnBookmarksChanged;
    }

    private void OnBookmarksChanged()
    {
        if (_closed) return;
        RenderBookmarks();
        UpdateStar();
    }

    /// <summary>A site got an icon from an open page — bookmarks of that site are drawn again.</summary>
    private void OnIconChanged(string host)
    {
        DispatcherQueue.TryEnqueue(() =>
        {
            if (_drag != null || _bookmarksBar == null) return;
            if (!BookmarkStore.Walk(BookmarksHere.Bar).Any(n => !n.IsFolder && UrlUtil.HostOf(n.Url) == host)) return;
            // Pictures only: recreating bar buttons closed the open folder (its window is attached to the button).
            ReloadSiteIcons(_bookmarkItems, host);
            foreach (var p in _panels) ReloadSiteIcons(p.Rows, host);
            // Windows of closed folders are built anew on opening — their icons are fresh anyway.
        });
    }

    // ───────────────────────────── bar ─────────────────────────────

    private void RenderBookmarks(bool force = false)
    {
        var bar = BookmarksHere.Bar;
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
        _bookmarksEmpty.Visibility = bar.Count == 0 && !_ui.BookmarksHintHidden && !IsOther ? Visibility.Visible : Visibility.Collapsed;
        LayoutBookmarks();
        RefreshPanels(force);
    }

    /// <summary>Brings the bar children to the right order, touching only what changed (no flicker).</summary>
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

    /// <summary>What does not fit on the bar goes to the "»" menu.</summary>
    private void LayoutBookmarks()
    {
        _bookmarkOverflow.Clear();
        var total = _bookmarksBar.ActualWidth - 12;
        if (total <= 0) return;
        var bar = BookmarksHere.Bar;
        var widths = new List<double>();
        // All buttons are visible for a moment to be measured (a hidden one measures zero); extra ones are hidden in the same frame.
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

    /// <summary>When the bar is visible — by the setting: always, only on the start page or never.</summary>
    private void UpdateBookmarksBar()
    {
        if (_bookmarksBar == null || _pageFullScreen && !_peek) return; // bars are hidden in full screen; updated on exit
        var show = _ui.BookmarksBar switch
        {
            BookmarksBarMode.Always => true,
            BookmarksBarMode.StartPage => _active == null,
            _ => false,
        };
        _bookmarksBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (!show) CloseBookmarkPanels();
    }

    // ───────────────────────────── icons ─────────────────────────────

    private static FrameworkElement FolderIcon(double size) => new FontIcon
    {
        Glyph = "", FontFamily = Look.IconFont, FontSize = 14 * size / 16, Foreground = new SolidColorBrush(Look.Muted),
        VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>
    /// The bookmark icon is the site icon saved by a page you opened or found in the background by <see cref="BookmarkIconFetch"/>. A globe until there is one.
    /// </summary>
    private FrameworkElement SiteIcon(string url, double size)
    {
        // Settings (mybrowser://, chrome://, browser://settings…) — a gear, like the settings tab.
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
        var tag = new SiteIconTag(url, image, globe, this);
        cell.Tag = tag;
        _ = tag.LoadAsync();
        return cell;
    }

    /// <summary>A bookmark's icon: in another profile's window, from that profile's files.</summary>
    private Task<Microsoft.UI.Xaml.Media.Imaging.BitmapImage?> BookmarkIconAsync(string url) => IsOther ? WindowContext.IconForAsync(url) : Icons.ForBookmarkAsync(url);

    /// <summary>A new bookmark for the open page: its icon is remembered at once for the page address, not only for the site.</summary>
    /// <param name="owner">Whose bookmark.</param>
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

    /// <summary>Bookmark icon in place: the site got a new icon — the picture changes, the button and row stay.</summary>
    private sealed record SiteIconTag(string Url, Image Image, FontIcon Globe, MainWindow Window)
    {
        public async Task LoadAsync()
        {
            try
            {
                if (await Window.BookmarkIconAsync(Url) is not { } source) return;
                Image.Source = source;
                Globe.Visibility = Visibility.Collapsed;
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    /// <summary>Updates the icons of site <paramref name="host"/> in everything inside <paramref name="root"/>.</summary>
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
        // As in Yandex: folders on the bar have no icon — a name and a down arrow.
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

        // Bookmarks have no highlight — only the hand cursor; buttons get a faint white border smoothly under the cursor
        // (a folder's also stays lit while its window is open).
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
            // A bookmark is held over the folder — it is also filled light (as in the WPF version), not only bordered.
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
            // A folder is open from the bar — hovering another folder opens it at once (as in a program menu).
            if (node.IsFolder && _panels.Count > 0 && _panels[0].Anchor != item && _panels[0].Anchor != _bookmarksMore) OpenFolderPanel(node, item);
            else if (!node.IsFolder || _panels.Count == 0 || _panels[0].Anchor == _bookmarksMore) Light(true);
        };
        item.PointerExited += (_, _) => { if (_panels.Count == 0 || _panels[0].Anchor != item) Light(false); };
        AttachNodeInput(item, node, null);
        return item;
    }

    /// <summary>Highlight only this folder button on the bar with a border (null — none).</summary>
    private void HighlightFolder(FrameworkElement? target)
    {
        foreach (var (el, light) in _barLights) light(el == target);
    }

    // ───────────────────────────── star ─────────────────────────────

    private void UpdateStar()
    {
        if (_star == null) return;
        var url = _active?.Url;
        if (!IsBookmarkable(url))
        {
            _star.Visibility = Visibility.Collapsed;
            return;
        }
        _star.Visibility = Visibility.Visible;
        var saved = BookmarksHere.FindByUrl(url) != null;
        _starGlyph.Glyph = saved ? "" : "";
        _starGlyph.Foreground = new SolidColorBrush(saved ? Look.Accent : Look.Muted);
    }

    /// <summary>The star: adds the open page, and for an added one opens a menu: add once more or remove.</summary>
    private void ClickStar()
    {
        if (_active is not { } tab || !IsBookmarkable(tab.Url)) return;
        // The menu is about the page it was opened on, even if the tab goes elsewhere meanwhile.
        var (url, title) = (tab.Url, PageTitle(tab));
        if (BookmarksHere.FindByUrl(url) == null)
        {
            ToggleBookmark();
            return;
        }
        CloseBookmarkPanels();
        Hint.HideNow();
        Look.Menu(
        [
            new(L.T("bookmarks.add_again"), false, () => AddPageBookmark(tab, url, title)) { Glyph = "\uE710" },
            new(L.T("bookmarks.remove_page"), false, () => BookmarksHere.RemoveByUrl(url)) { Glyph = "\uE74D" },
        ]).ShowAt(_star, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
    }

    /// <summary>Ctrl+D (and the star of a page not added yet): adds the open page to the bookmarks bar, and for an added one lets edit or delete it.</summary>
    private void ToggleBookmark()
    {
        if (_active == null || !IsBookmarkable(_active.Url)) return;
        var url = _active.Url;
        if (BookmarksHere.FindByUrl(url) is { } existing)
        {
            EditBookmark(existing);
            return;
        }
        AddPageBookmark(_active, url, PageTitle(_active));
    }

    private static string PageTitle(BrowserTab tab) => tab.View.CoreWebView2?.DocumentTitle ?? tab.Title;

    /// <summary>A bookmark for a page at the end of the bookmarks bar.</summary>
    private void AddPageBookmark(BrowserTab tab, string url, string title)
    {
        BookmarksHere.Bar.Add(BookmarkNode.Link(string.IsNullOrWhiteSpace(title) ? UrlUtil.HostOf(url) : title.Trim(), url));
        BookmarksHere.Save();
        if (tab.Url == url) _ = SavePageIconAsync(tab, url, WindowContext);
        // The star lights up at once (Changed), and the bookmark appears on the bar if the bar is visible; otherwise a short feedback.
        Motion.Scale(_starGlyph, 1.35f, Motion.PressIn, () => Motion.Scale(_starGlyph, 1f, Motion.PressOut));
    }

    // ───────────────────────────── opening ─────────────────────────────

    private void OpenBookmark(string url, bool newTab)
    {
        if (UrlUtil.IsSettings(url)) { OpenFromAddress(UrlUtil.NormalizeAddress(url), newTab: false, WindowContext); return; } // a settings bookmark
        if (!IsBookmarkable(url)) return;
        // Extension page — the same way as from the address bar, but not in an incognito tab: its engine does not know the profile's extensions.
        if (!IsWebUrl(url)) { OpenFromAddress(url, newTab || ActiveContext != WindowContext, WindowContext); return; }
        if (!newTab && _active is { } tab && tab.View.CoreWebView2 is { } cw)
        {
            cw.Navigate(url);
            tab.View.Focus(FocusState.Programmatic);
        }
        else OpenTab(url, WindowContext, activate: true, after: _active);
    }

    /// <summary>The last tab opened in the background by middle click, and the tab it was opened from: the next ones line up after it.</summary>
    private BrowserTab? _backgroundTail;
    private BrowserTab? _backgroundFrom;

    /// <summary>Middle click on a bookmark: a new background tab, the current one stays in place (as in Chrome).</summary>
    private void OpenBookmarkInBackground(string url, string? title = null)
    {
        if (UrlUtil.IsSettings(url)) { OpenFromAddress(UrlUtil.NormalizeAddress(url), newTab: false, WindowContext); return; } // settings are not a page, cannot go to the background
        if (!IsBookmarkable(url)) return;
        var after = _backgroundFrom == _active && _backgroundTail is { Removed: false } ? _backgroundTail : _active;
        // Extension page — a regular tab (only the engine understands its address); a site loads at once, video and sound wait to be shown.
        var tab = IsWebUrl(url) ? OpenBackgroundTab(url, title, WindowContext, after) : OpenTab(url, WindowContext, activate: false, after: after);
        _backgroundTail = tab;
        _backgroundFrom = _active;
    }

    /// <summary>Middle click on a folder: all its bookmarks, each in its own background tab, in order.</summary>
    private void OpenFolderInBackground(BookmarkNode folder)
    {
        foreach (var link in (folder.Children ?? new()).Where(n => !n.IsFolder && !string.IsNullOrEmpty(n.Url)))
            OpenBookmarkInBackground(link.Url!, link.Title);
    }

    // ───────────────────────────── menu and edit windows ─────────────────────────────

    /// <summary>Menu of a bookmark or folder (right click); <paramref name="node"/> = null — empty spot of the bar.</summary>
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

        // Where to add the new one: next to the chosen bookmark, into the chosen folder or at the end of the bar.
        var bar = BookmarksHere.Bar;
        var list = node == null ? bar : node.IsFolder ? node.Children ??= new() : BookmarksHere.ParentList(node) ?? bar;
        var index = node == null || node.IsFolder ? list.Count : list.IndexOf(node) + 1;

        if (node is { IsFolder: false })
        {
            Add(L.T("common.open"), () => OpenBookmark(node.Url!, newTab: false), opens: true);
            Add(L.T("common.open_in_new_tab"), () => OpenBookmark(node.Url!, newTab: true)); // the folder stays open (as in the WPF version)
            if (LinkMenu.CanOpen(node.Url, node.Url))
            {
                Add(L.T("common.open_in_incognito_window"), () => OpenInIncognitoWindow(node.Url!), opens: true);
                Add(L.T("common.open_in_incognito_tab"), () => OpenInIncognitoTab(node.Url!), opens: true);
            }
            Add(L.T("common.copy_link"), () => CopyText(node.Url!, WindowContext.IsIncognito));
            Sep();
            Add(L.T("common.edit_ellipsis"), () => EditBookmark(node));
            Add(L.T("common.delete"), () => BookmarksHere.Remove(node));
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
            if (!IsOther) Add(L.T("bookmarks.import_browser"), ShowBookmarkTransfer, opens: true); // the settings section is about the open profile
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
            BookmarksHere.Save();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async void EditBookmark(BookmarkNode node)
    {
        try
        {
            var oldUrl = node.Url;
            var picker = !node.IsFolder && IsWebUrl(node.Url) ? BookmarkIconPicker(node.Url!) : null;
            var files = BookmarksHere.Files;
            var r = await _dialogs.Bookmark(node.IsFolder ? L.T("bookmarks.folder") : L.T("bookmarks.bookmark"), node.Title, node.Url, node.IsFolder, canDelete: true, picker);
            if (r.Delete)
            {
                if (node.IsFolder) DeleteFolder(node); else BookmarksHere.Remove(node);
                return;
            }
            if (!r.Saved) return;
            node.Title = r.Title;
            if (!node.IsFolder) node.Url = UrlUtil.NormalizeAddress(r.Url!, _ui.SearchEngine);
            BookmarksHere.Save();
            if (picker == null || !IsWebUrl(node.Url)) return;
            // The chosen icon is pinned to the bookmark address (as in the WPF version); "Auto" removes the pin.
            if (r.Icon is { } png)
            {
                if (oldUrl != null && BookmarkStore.Key(oldUrl) != BookmarkStore.Key(node.Url!)) await BookmarkIcons.UnpinAsync(files, oldUrl);
                await BookmarkIcons.PinAsync(files, node.Url!, png);
            }
            else if (r.IconAuto)
            {
                if (oldUrl != null) await BookmarkIcons.UnpinAsync(files, oldUrl);
                await BookmarkIcons.UnpinAsync(files, node.Url!);
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── choosing a bookmark icon ─────────────────────────────

    /// <summary>Icons declared by the page (addresses from &lt;link rel=icon&gt; and apple-touch-icon).</summary>
    private const string DeclaredIconsScript = """
        JSON.stringify(Array.from(document.querySelectorAll('link[rel~="icon"], link[rel="shortcut icon"], link[rel^="apple-touch-icon"], link[rel="mask-icon"]'))
            .map(l => l.href).filter(h => h && h.startsWith('http')))
        """;

    /// <summary>
    /// Icon choices for the "Edit" window (like GatherIconChoicesAsync of the WPF version). At once, without network:
    /// the current one, the icon of this site's app, the icon of the site's open pages (tabs and apps). By the "Find on site" button —
    /// icons declared by the site's open pages, and the site's /favicon.ico, /apple-touch-icon.png. The bookmark address itself is not requested.
    /// </summary>
    private IconPicker BookmarkIconPicker(string url)
    {
        var host = UrlUtil.HostOf(url);
        var (files, context) = (BookmarksHere.Files, IsOther ? WindowContext : TabContext.Open); // in incognito too, bookmarks are the open profile's
        var pinned = BookmarkIcons.IsPinned(files, url);
        var apps = AppsHere;

        bool IsOurs(string? page) => !string.IsNullOrEmpty(page) && (UrlUtil.HostOf(page) == host || BookmarkStore.SamePage(page, url));

        List<Microsoft.Web.WebView2.Core.CoreWebView2> OpenPages()
        {
            var pages = new List<Microsoft.Web.WebView2.Core.CoreWebView2>();
            foreach (var w in All)
                foreach (var t in w._strip.Tabs)
                    if (!t.Removed && t.Context == context && IsOurs(t.Url) && t.View.CoreWebView2 is { } cw) pages.Add(cw);
            foreach (var site in apps)
                if (site.View?.CoreWebView2 is { } cw && IsOurs(cw.Source)) pages.Add(cw);
            // The bookmark page itself first, then other pages of the site.
            return pages.OrderByDescending(p => BookmarkStore.SamePage(p.Source, url)).ToList();
        }

        return new IconPicker
        {
            Pinned = pinned,
            Gather = async p =>
            {
                if (await Task.Run(() => BookmarkIcons.CurrentBytes(files, url, pinned)) is { } current)
                    p.Add(current, pinned ? L.T("bookmark_icon.own") : L.T("bookmark_icon.current"), L.T("bookmark_icon.current_tip"), select: pinned);
                foreach (var site in apps.Where(s => UrlUtil.HostOf(s.StartUrl) == host))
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
                    catch { /* the page closed */ }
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
                    catch { /* the page closed or did not answer */ }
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
                // The bookmark window is open (dialogs go one at a time): a line under the tiles reports a bad file.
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
            BookmarksHere.Remove(folder);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── bookmark from elsewhere ─────────────────────────────

    private static bool CanDrop(DragEventArgs e) =>
        e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Text)
        || e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.WebLink);

    /// <summary>What is being dragged (the last read): an address that can be bookmarked, or null — text without an address.</summary>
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

    /// <summary>Bar folder under the point (window coordinates) — a dropped link goes to its end.</summary>
    private (BookmarkNode Folder, FrameworkElement Button)? BarFolderAt(Point p)
    {
        foreach (var (node, (button, _)) in _barButtons)
        {
            if (!node.IsFolder || button.Visibility != Visibility.Visible) continue;
            var r = BoundsIn(button);
            // Button edges are left for "place next to", the middle means "into the folder" (as when dragging your own bookmarks).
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
            // The bar does not accept text without an address (as in the WPF version).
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
                var bar = BookmarksHere.Bar;
                bar.Insert(Math.Clamp(at, 0, bar.Count), link);
            }
            BookmarksHere.Save();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally
        {
            _dropView = null;
            deferral.Complete();
        }
    }

    /// <summary>Where a bookmark dropped on the bar at point x (window coordinates) lands: index and line position.</summary>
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

    // ───────────────────────────── auto-import from the chosen browser ─────────────────────────────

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
    /// Auto-import of bookmarks from the chosen browser: if more than the chosen period passed since the last import, bookmarks are updated
    /// quietly in the background, without messages. Errors go to the log only.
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
            if (Session.Files != files) return; // the profile changed while reading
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

    // ───────────────────────────── import and export ─────────────────────────────

    /// <summary>
    /// "Import from browser…" and the link on an empty bookmarks bar — the "Bookmarks" settings section (as in the WPF version):
    /// auto-import is there too.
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
            picker.FileTypeFilter.Add("*"); // "All files": bookmarks are sometimes saved without an extension
            var file = await picker.PickSingleFileAsync();
            if (file == null) return;
            try
            {
                var imported = await Task.Run(() => BookmarkTransfer.ImportHtml(file.Path));
                if (imported.Count == 0)
                {
                    // An empty import would remove bookmarks taken earlier from a file with the same name.
                    await _dialogs.Info(L.T("bookmarks.import_failed_title"), L.T("bookmarks.import_empty_file", ("file", file.Name)));
                    return;
                }
                var count = BookmarksHere.ImportFrom("файл " + file.Name /* source label in the data, not shown */, imported);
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
                BookmarkTransfer.ExportHtml(BookmarksHere.Bar, file.Path);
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

    // ───────────────────────────── helpers ─────────────────────────────

    /// <summary>Where the element is in the window (window coordinates, device-independent pixels).</summary>
    private Rect BoundsIn(FrameworkElement e) =>
        e.TransformToVisual(Root).TransformBounds(new Rect(0, 0, e.ActualWidth, e.ActualHeight));

    private static Rect Inflate(Rect r, double d) => new(r.X - d, r.Y - d, r.Width + 2 * d, r.Height + 2 * d);
}
