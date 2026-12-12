using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Панель закладок под строкой адреса, звёздочка в строке адреса и компактная шапка без вкладок.
/// Закладки хранит <see cref="BookmarkStore"/>, импорт и экспорт — <see cref="BookmarkTransfer"/>.
/// </summary>
public partial class MainWindow
{
    private static readonly BookmarkStore _bookmarks = new();
    private readonly List<BookmarkNode> _bookmarkOverflow = new();
    private static readonly Dictionary<string, ImageSource> _bookmarkIcons = new(StringComparer.OrdinalIgnoreCase);
    private Point _bookmarkPress;
    private BookmarkNode? _bookmarkPressed;
    private bool _bookmarkDragging;

    /// <summary>Иконки закладок — в файлах профиля (у каждого профиля свои).</summary>
    private const string BookmarkIconDir = "bookmark-icons/";
    private const string BookmarkFormat = "MyBrowser.Bookmark";

    private void InitBookmarks()
    {
        Action changed = () => { RenderBookmarks(); UpdateStar(); };
        _bookmarks.Changed += changed;
        Closed += (_, _) => _bookmarks.Changed -= changed;
        BookmarksBar.SizeChanged += (_, e) => { if (e.WidthChanged) LayoutBookmarks(); };
        BookmarksBar.DragOver += Bookmarks_DragOver;
        BookmarksBar.DragLeave += (_, _) => DropMarker.Visibility = Visibility.Collapsed;
        BookmarksBar.Drop += Bookmarks_Drop;
        RenderBookmarks();

        // Автоимпорт: проверяем при запуске и раз в 10 минут, не пора ли (срок считается от последнего импорта).
        if (!_isPrimary) return;
        _bookmarkSyncTimer.Tick += async (_, _) => await SyncBookmarksAsync();
        _bookmarkSyncTimer.Start();
    }

    private readonly DispatcherTimer _bookmarkSyncTimer = new() { Interval = TimeSpan.FromMinutes(10) };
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
    /// Автоимпорт закладок из выбранного браузера: если с последнего импорта прошло больше выбранного срока,
    /// закладки тихо, без сообщений, обновляются в фоне. Ошибки только в журнал.
    /// </summary>
    private async Task SyncBookmarksAsync()
    {
        if (_bookmarkSyncing || SyncPeriod(_ui.BookmarkSync) is not { } period || string.IsNullOrEmpty(_ui.BookmarkSyncFile)) return;
        if (_ui.BookmarkLastImportUtc is { } last && DateTime.UtcNow - last < period) return;
        var source = BookmarkTransfer.FindSources().FirstOrDefault(src =>
            string.Equals(src.File, _ui.BookmarkSyncFile, StringComparison.OrdinalIgnoreCase));
        if (source == null) return;
        _bookmarkSyncing = true;
        try
        {
            var imported = await Task.Run(() => BookmarkTransfer.ReadChromium(source.File));
            _bookmarks.ImportFrom(source.Browser, imported);
            MarkBookmarksImported(source);
        }
        catch (Exception ex) { App.Log(ex); }
        finally { _bookmarkSyncing = false; }
    }

    private void MarkBookmarksImported(BookmarkTransfer.Source source)
    {
        if (!string.Equals(source.File, _ui.BookmarkSyncFile, StringComparison.OrdinalIgnoreCase)) return;
        _ui.BookmarkLastImportUtc = DateTime.UtcNow;
        SaveProfile();
    }

    // ───────────────────────────── шапка без вкладок ─────────────────────────────

    /// <summary>
    /// Шапка всегда одинаковая: строка вкладок (без вкладок — пустая, за неё перетаскивают окно), под ней строка адреса.
    /// Восстанавливает её после полноэкранного видео.
    /// </summary>
    private void UpdateTopLayout()
    {
        if (_fullscreen) return;
        Grid.SetRow(ToolBar, 1);
        TitleRow.Height = new GridLength(38);
        ToolBar.Margin = new Thickness(0);
        WindowButtons.VerticalAlignment = VerticalAlignment.Top;
        WindowButtons.Margin = new Thickness(8, 4, 6, 0);
        if (WindowChrome.GetWindowChrome(this) is { } chrome) chrome.CaptionHeight = 38;
    }

    // ───────────────────────────── видимость панели и звёздочка ─────────────────────────────

    private void UpdateBookmarksBar()
    {
        if (_bookmarks == null) return;
        var onStart = _active is null or BrowserTab { IsNewTab: true };
        var show = !_fullscreen && _ui.BookmarksBar switch
        {
            BookmarksBarMode.Always => true,
            BookmarksBarMode.StartPage => onStart,
            _ => false,
        };
        BookmarksBar.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private static bool IsWebUrl(string? url) =>
        url != null && (url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || url.StartsWith("https://", StringComparison.OrdinalIgnoreCase));

    /// <summary>В закладки можно добавить сайт или вкладку настроек.</summary>
    private static bool CanBookmark(string? url) => IsWebUrl(url) || UrlUtil.IsSettings(url);

    private void UpdateStar()
    {
        if (_bookmarks == null) return;
        var url = _active is null or BrowserTab { IsNewTab: true } ? null : _active.Url;
        if (!CanBookmark(url))
        {
            StarButton.Visibility = Visibility.Collapsed;
            return;
        }
        StarButton.Visibility = Visibility.Visible;
        var saved = _bookmarks.FindByUrl(url) != null;
        StarButton.Content = saved ? "" : "";
        StarButton.Foreground = saved ? (Brush)FindResource("AccentBrush") : (Brush)FindResource("MutedBrush");
        StarButton.ToolTip = saved ? "Изменить закладку (Ctrl+D)" : "Добавить в закладки (Ctrl+D)";
    }

    private void Star_Click(object sender, RoutedEventArgs e) => ToggleBookmark();

    /// <summary>Звёздочка и Ctrl+D: добавляет открытую страницу на панель закладок, а уже добавленную — даёт изменить или удалить.</summary>
    private void ToggleBookmark()
    {
        if (_active is null or BrowserTab { IsNewTab: true } || !CanBookmark(_active.Url)) return;
        var url = _active.Url;
        if (_bookmarks.FindByUrl(url) is { } existing)
        {
            EditBookmark(existing);
            return;
        }
        var title = _active.View.CoreWebView2?.DocumentTitle ?? _active.Title;
        _bookmarks.Bar.Add(BookmarkNode.Link(string.IsNullOrWhiteSpace(title) ? HostOf(url) : title.Trim(), url));
        if (_active.Icon is { } icon) _bookmarkIcons[IconKey(url)] = icon;
        _bookmarks.Save();
    }

    // ───────────────────────────── панель ─────────────────────────────

    /// <summary>Высота закладки на панели — по шрифту и иконкам из настроек.</summary>
    private double BookmarkItemHeight => Math.Max(26, Math.Max(_ui.BookmarkTextSize + 12, _ui.BookmarkIconPx + 10));

    private void RenderBookmarks()
    {
        BookmarksBar.Height = BookmarkItemHeight + 4;
        // Кнопку папки, у которой сейчас открыто меню, не пересоздаём: убери её из окна — меню закроется
        // (например, после удаления закладки из этой папки).
        var keep = _openFolderMenu is { IsOpen: true, PlacementTarget: FrameworkElement { Tag: BookmarkNode kept } target }
                   && _bookmarks.Bar.Contains(kept) && BookmarkItems.Children.Contains(target) ? target : null;
        var keepLight = keep != null && _folderFrames.TryGetValue(keep, out var light) ? light : null;
        for (var i = BookmarkItems.Children.Count - 1; i >= 0; i--)
            if (BookmarkItems.Children[i] != keep) BookmarkItems.Children.RemoveAt(i);
        _folderFrames.Clear();
        if (keep != null && keepLight != null) _folderFrames[keep] = keepLight;
        var pos = 0;
        foreach (var node in _bookmarks.Bar)
        {
            if (keep != null && keep.Tag == node) { pos++; continue; }
            BookmarkItems.Children.Insert(pos++, BookmarkButton(node));
        }
        BookmarksEmpty.Visibility = _bookmarks.Bar.Count == 0 && !_ui.BookmarksHintHidden ? Visibility.Visible : Visibility.Collapsed;
        Dispatcher.BeginInvoke(LayoutBookmarks, DispatcherPriority.Loaded);
    }

    /// <summary>Что не помещается на панели, уходит в меню «»».</summary>
    private void LayoutBookmarks()
    {
        _bookmarkOverflow.Clear();
        var total = BookmarksBar.ActualWidth - 12;
        if (total <= 0) return;
        var widths = new List<double>();
        foreach (FrameworkElement child in BookmarkItems.Children)
        {
            child.Visibility = Visibility.Visible;
            child.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            widths.Add(child.DesiredSize.Width + child.Margin.Left + child.Margin.Right);
        }
        var room = widths.Sum() <= total ? total : total - 32;
        double used = 0;
        for (var i = 0; i < widths.Count; i++)
        {
            used += widths[i];
            if (used > room)
            {
                BookmarkItems.Children[i].Visibility = Visibility.Collapsed;
                _bookmarkOverflow.Add(_bookmarks.Bar[i]);
            }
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
        if (node.IsFolder)
        {
            var frame = new Border
            {
                BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)), BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6), Opacity = 0, IsHitTestVisible = false, SnapsToDevicePixels = true,
            };
            body.Children.Add(frame);
            void Fade(double to, int ms) => frame.BeginAnimation(OpacityProperty,
                new System.Windows.Media.Animation.DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
                {
                    EasingFunction = new System.Windows.Media.Animation.QuadraticEase(),
                });
            var lit = false;
            void Light(bool on)
            {
                if (on == lit) return;
                lit = on;
                Fade(on ? 1 : 0, on ? 180 : 260);
            }
            _folderFrames[item] = Light;
            // Пока открыто меню папки, мышь у меню и эти события не приходят — подсветку ведёт ShowFolderMenu.
            item.MouseEnter += (_, _) => { if (_openFolderMenu == null) Light(true); };
            item.MouseLeave += (_, _) => { if (_openFolderMenu == null) Light(false); };
        }
        item.MouseLeftButtonDown += (_, e) =>
        {
            _bookmarkPress = e.GetPosition(this);
            _bookmarkPressed = node;
            e.Handled = true;
        };
        item.MouseMove += (_, e) =>
        {
            if (_bookmarkPressed != node || e.LeftButton != MouseButtonState.Pressed) return;
            var d = e.GetPosition(this) - _bookmarkPress;
            if (Math.Abs(d.X) < 6 && Math.Abs(d.Y) < 6) return;
            _bookmarkPressed = null;
            StartBookmarkDrag(item, node);
        };
        item.MouseLeftButtonUp += (_, e) =>
        {
            if (_bookmarkPressed != node) return;
            _bookmarkPressed = null;
            e.Handled = true;
            if (node.IsFolder) ShowFolderMenu(node, item);
            else OpenBookmark(node.Url!, newTab: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
        };
        item.MouseUp += (_, e) =>
        {
            if (e.ChangedButton != MouseButton.Middle) return;
            e.Handled = true;
            if (node.IsFolder) OpenFolderInBackground(node);
            else OpenBookmarkInBackground(node.Url!);
        };
        item.MouseRightButtonUp += (_, e) => { e.Handled = true; ShowBookmarkMenu(node); };
        return item;
    }

    /// <summary>Рамки папок на панели: включить/выключить подсветку каждой (заполняет BookmarkButton).</summary>
    private readonly Dictionary<FrameworkElement, Action<bool>> _folderFrames = new();
    /// <summary>Открытое сейчас меню папки с панели (или null).</summary>
    private ContextMenu? _openFolderMenu;

    /// <summary>Подсветить рамкой только эту папку на панели (null — ни одну).</summary>
    private void HighlightFolder(FrameworkElement? target)
    {
        foreach (var (el, light) in _folderFrames) light(el == target);
    }

    private FrameworkElement BookmarkIcon(BookmarkNode node)
    {
        var icon = node.IsFolder ? FolderIcon() : SiteIcon(node.Url!);
        icon.Margin = new Thickness(0, 0, 7, 0);
        return icon;
    }

    private FrameworkElement FolderIcon() => new TextBlock
    {
        Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 14 * _ui.BookmarkIconPx / 16,
        Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
    };

    // Иконки, которые ждут загрузки: когда она придёт, картинка подставится на место, без перерисовки панели и меню
    // (перерисовка закрывала бы открытое меню папки и сбивала его место).
    private static readonly Dictionary<string, List<(Image Image, TextBlock Globe)>> _iconWaiters = new(StringComparer.OrdinalIgnoreCase);

    private FrameworkElement SiteIcon(string url)
    {
        var key = IconKey(url);
        var size = _ui.BookmarkIconPx;
        var image = new Image { Width = size, Height = size };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        image.Stretch = Stretch.Uniform;
        var cell = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, UseLayoutRounding = true };
        cell.Children.Add(image);
        if (IconFor(key) is { } icon)
        {
            image.Source = icon;
            return cell;
        }
        var globe = new TextBlock
        {
            Text = "\uE774", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13 * size / 16,
            Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        cell.Children.Add(globe);
        if (!_iconWaiters.TryGetValue(key, out var list)) _iconWaiters[key] = list = new();
        list.Add((image, globe));
        // Сами адреса закладок программа НИКОГДА не запрашивает: за адресом может быть действие (вебхук, кнопка,
        // отписка), и запрос его выполнит. Иконка появляется, только когда вы сами открыли страницу (RememberBookmarkIcon).
        return cell;
    }

    private void IconArrived(string key)
    {
        if (!_iconWaiters.Remove(key, out var list) || IconFor(key) is not { } icon) return;
        foreach (var (image, globe) in list)
        {
            image.Source = icon;
            globe.Visibility = Visibility.Collapsed;
        }
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Host.StartsWith("www.") ? u.Host[4..] : u.Host) : url;

    /// <summary>
    /// Иконка запоминается для каждой страницы отдельно (адрес без #якоря и «/» в конце): у страниц одного сайта
    /// бывают разные иконки (например, разные страницы на github.io).
    /// </summary>
    private static string IconKey(string url)
    {
        var hash = url.IndexOf('#');
        if (hash >= 0) url = url[..hash];
        return url.TrimEnd('/').ToLowerInvariant();
    }

    private static string IconFile(string key)
    {
        var digest = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return BookmarkIconDir + "p_" + Convert.ToHexString(digest).ToLowerInvariant() + ".png";
    }

    private ImageSource? IconFor(string key)
    {
        if (key.Length == 0) return null;
        if (UrlUtil.IsSettings(key)) return SettingsIcon;
        if (_bookmarkIcons.TryGetValue(key, out var cached)) return cached;
        try
        {
            if (_files?.Read(IconFile(key)) is { } bytes) return _bookmarkIcons[key] = IconService.Decode(bytes);
        }
        catch { /* испорченный файл — скачаем заново */ }
        return null;
    }

    private void SaveBookmarkIcon(string key, byte[] png)
    {
        try
        {
            if (_files == null) return;
            _files.Write(IconFile(key), png);
            _bookmarkIcons[key] = IconService.Decode(png);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>
    /// С какого адреса началась загрузка во вкладке (закладка, строка адреса, щелчок по ссылке): сайт мог перекинуть
    /// на другой (onedrive → login.live.com, zelenka.guru → lolz.team). Переходы, начатые самим сайтом, его не меняют.
    /// </summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<PageHost, string> _openedFromBookmark = new();

    /// <summary>
    /// Иконки закладок, взятые со страницы другого сайта после перенаправления (вход Microsoft вместо OneDrive):
    /// иконка самого сайта, когда он откроется, их заменит. Хранится в данных профиля, рядом с иконками.
    /// </summary>
    private const string BorrowedIconsFile = BookmarkIconDir + "borrowed.txt";

    private HashSet<string> BorrowedIcons() =>
        new((_files?.ReadText(BorrowedIconsFile) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private void SetBorrowed(string key, bool borrowed)
    {
        var set = BorrowedIcons();
        if (borrowed ? set.Add(key) : set.Remove(key)) _files?.WriteText(BorrowedIconsFile, string.Join('\n', set));
    }

    /// <summary>Favicon открытой страницы — самая точная иконка для её закладки: заменяет скачанную.</summary>
    /// <summary>Иконки закладок, взятые покрупнее у самой страницы закладки (SharperBookmarkIconAsync): favicon 16 px их не заменяет.</summary>
    private const string SharpIconsFile = BookmarkIconDir + "sharp.txt";

    private HashSet<string> SharpIcons() =>
        new((_files?.ReadText(SharpIconsFile) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private void SetSharp(string key, bool sharp)
    {
        var set = SharpIcons();
        if (sharp ? set.Add(key) : set.Remove(key)) _files?.WriteText(SharpIconsFile, string.Join('\n', set));
    }

    /// <param name="sharp">Иконка покрупнее, объявленная самой страницей (а не её favicon).</param>
    private void RememberBookmarkIcon(PageHost page, string? url, byte[] png, bool sharp = false)
    {
        if (_bookmarks == null || !IsWebUrl(url)) return;
        var borrowed = BorrowedIcons();
        var sharpKeys = SharpIcons();
        void Save(string key, bool isBorrowed)
        {
            SaveBookmarkIcon(key, png);
            if (borrowed.Contains(key) != isBorrowed) SetBorrowed(key, isBorrowed);
            IconArrived(key);
        }

        // Открыта сама страница закладки: её иконка главнее любой другой. Только мелкий favicon не заменяет крупную
        // иконку, которую объявила эта же страница.
        if (_bookmarks.FindByUrl(url) is { } bookmark)
        {
            var key = IconKey(bookmark.Url!);
            if (sharp || !sharpKeys.Contains(key))
            {
                Save(key, false);
                if (sharpKeys.Contains(key) != sharp) SetSharp(key, sharp);
            }
        }
        // Закладки того же сайта без иконки (или с чужой): адрес закладки часто не совпадает с открывшимся
        // (store.epicgames.com → store.epicgames.com/?lang=ru). Своя иконка закладки главнее.
        var host = HostOf(url!);
        foreach (var other in _bookmarks.AllLinks())
        {
            if (!IsWebUrl(other.Url) || HostOf(other.Url!) != host) continue;
            var key = IconKey(other.Url!);
            if (IconFor(key) == null || borrowed.Contains(key)) Save(key, true);
        }
        // Загрузка началась с другого сайта, а он перекинул сюда (вход Microsoft, zelenka.guru → lolz.team, в том числе
        // скриптом): закладкам того сайта без своей иконки — иконка отсюда, пока не появится своя.
        if (_openedFromBookmark.TryGetValue(page, out var from) && IsWebUrl(from) && HostOf(from) is var fromHost && fromHost != host)
        {
            foreach (var source in _bookmarks.AllLinks())
            {
                if (!IsWebUrl(source.Url) || HostOf(source.Url!) != fromHost) continue;
                var key = IconKey(source.Url!);
                if (IconFor(key) == null || borrowed.Contains(key)) Save(key, true);
            }
        }
    }

    /// <summary>
    /// Закладку добавили не звёздочкой (расширение): иконку берём у открытой страницы с этим адресом или с того же сайта —
    /// её favicon запрашивается у движка заново и запоминается для закладки. Сам адрес закладки не запрашивается.
    /// </summary>
    public void IconForNewBookmark(string url)
    {
        if (!IsWebUrl(url)) return;
        var key = IconKey(url);
        var host = HostOf(url);
        var pages = AllWindows.SelectMany(w => w._tabs).Cast<PageHost>().Concat(AllSites.Where(s => s.IsAlive))
            .Where(p => p.View.CoreWebView2 != null && IsWebUrl(p.Url))
            .ToList();
        var page = pages.FirstOrDefault(p => IconKey(p.Url) == key) ?? pages.FirstOrDefault(p => HostOf(p.Url) == host);
        if (page != null) _ = OnFaviconAsync(page, page.View.CoreWebView2);
    }

    /// <summary>Сайты, для закладок которых уже искали иконку крупнее favicon (в этом запуске).</summary>
    private static readonly HashSet<string> _sharpIconHosts = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Favicon обычно 16 px — на панели он мылится. Если у сайта открытой страницы есть закладки, берём самую крупную
    /// иконку из тех, что объявила сама страница (&lt;link rel=icon sizes&gt;, apple-touch-icon), и она заменяет favicon.
    /// </summary>
    private async Task SharperBookmarkIconAsync(PageHost page, Microsoft.Web.WebView2.Core.CoreWebView2 cw)
    {
        var url = page.Url;
        if (!IsWebUrl(url)) return;
        // Только для страницы, на которую есть закладка: у неё и берём иконку (у других страниц того же сайта, например
        // разных проектов на github.io, иконки бывают свои).
        if (_bookmarks.FindByUrl(url) is not { } bookmark) return;
        var host = IconKey(bookmark.Url!);
        if (!_sharpIconHosts.Add(host)) return;
        try
        {
            var raw = await cw.ExecuteScriptAsync(IconScript);
            var json = System.Text.Json.JsonSerializer.Deserialize<string>(raw);
            var declared = new List<string>();
            if (!string.IsNullOrEmpty(json))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                declared = doc.RootElement.EnumerateArray()
                    .Select(el => (Url: el.GetProperty("h").GetString() ?? "", Size: el.GetProperty("s").GetInt32()))
                    .Where(x => x.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(x => x.Size).Select(x => x.Url).ToList();
            }
            var best = await IconService.FetchDeclaredAsync(url, declared);
            if (best == null || best.Width < 24 || page.Url != url) { _sharpIconHosts.Remove(host); return; }
            RememberBookmarkIcon(page, url, best.Png, sharp: true);
        }
        catch { _sharpIconHosts.Remove(host); }
    }

    private void OpenBookmark(string url, bool newTab)
    {
        if (UrlUtil.IsSettings(url)) { OpenSettings(url); return; }
        if (!newTab && _active is BrowserTab tab && tab != _home && tab.View.CoreWebView2 != null)
        {
            tab.View.CoreWebView2.Navigate(url);
            tab.View.Focus();
        }
        else OpenUrlInNewTab(url);
        if (_active is BrowserTab opened) _openedFromBookmark.AddOrUpdate(opened, url);
    }

    /// <summary>Последняя вкладка, открытая в фоне средней кнопкой, и вкладка, из которой её открыли: следующие встают за ней по порядку.</summary>
    private BrowserTab? _backgroundTail;
    private PageHost? _backgroundFrom;

    /// <summary>Средняя кнопка по закладке: новая вкладка в фоне, открытая сейчас остаётся на месте (как в Chrome).</summary>
    private void OpenBookmarkInBackground(string url)
    {
        if (UrlUtil.IsSettings(url)) { OpenSettings(url); return; }
        var after = _backgroundFrom == _active && _backgroundTail != null && _tabs.Contains(_backgroundTail)
            ? _backgroundTail
            : _active as BrowserTab;
        var tab = CreateTab(insertAfter: after);
        _backgroundTail = tab;
        _backgroundFrom = _active;
        _openedFromBookmark.AddOrUpdate(tab, url);
        _ = InitAsync(tab, url);
    }

    /// <summary>Средняя кнопка по папке: все её закладки — каждая в своей фоновой вкладке, по порядку.</summary>
    private void OpenFolderInBackground(BookmarkNode folder)
    {
        foreach (var link in (folder.Children ?? new()).Where(n => !n.IsFolder && !string.IsNullOrEmpty(n.Url)))
            OpenBookmarkInBackground(link.Url!);
    }

    // ───────────────────────────── меню папок ─────────────────────────────

    private void ShowFolderMenu(BookmarkNode folder, FrameworkElement target)
    {
        // Левый край меню — ровно под левым краем кнопки папки. Своё размещение, а не Bottom: на компьютерах с настройкой
        // «меню справа от руки» (планшетный режим Windows) Bottom выравнивает меню по правому краю.
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("BookmarkMenu"),
            PlacementTarget = target,
            Placement = PlacementMode.Custom,
            CustomPopupPlacementCallback = (popup, box, _) =>
            [
                new CustomPopupPlacement(new Point(0, box.Height + 4), PopupPrimaryAxis.Horizontal),
                new CustomPopupPlacement(new Point(0, -popup.Height - 4), PopupPrimaryAxis.Horizontal),
            ],
        };
        menu.Tag = (Func<List<BookmarkNode>>)(() => folder.Children ?? new());
        menu.DataContext = folder;
        FillMenu(menu.Items, folder.Children ?? new(), menu);
        // Пока меню открыто, оно забирает себе мышь: следим за курсором над панелью сами и, если он над другой папкой,
        // сразу открываем её — как в меню программ и в Яндексе.
        // Рамка у открытой папки горит, пока открыто её меню (события наведения в это время не приходят).
        menu.PreviewMouseMove += (_, e) =>
        {
            if (!menu.IsOpen || _menuDrag != null) return;
            // Курсор при открытом меню задаёт меню: над закладками панели — рука, как без меню.
            menu.Cursor = BookmarkButtonAt(e) != null ? Cursors.Hand : null;
            var other = FolderButtonAt(e);
            HighlightFolder(other ?? target);
            if (other == null || other.Tag == folder) return;
            menu.IsOpen = false;
            Dispatcher.BeginInvoke(() => ShowFolderMenu((BookmarkNode)other.Tag, other), DispatcherPriority.Input);
        };
        // Средняя кнопка, пока меню открыто: по закладке в меню (в том числе во вложенной папке) или на самой панели —
        // открыть в фоновой вкладке, по вкладке наверху — закрыть её; меню остаётся открытым. Ловим нажатие до того, как его разберут меню и пункты (они
        // средней кнопкой не пользуются, а захват мыши меню его поглощает).
        WireMiddleClick(menu);
        WireMenuDrag(menu);
        menu.Closed += (_, _) =>
        {
            LogMenuClosed(menu);
            if (_openFolderMenu == menu) _openFolderMenu = null;
            // Меню закрылось насовсем (а не сменилось меню другой папки: оно откроется раньше, с приоритетом Input) — рамка остаётся только у папки под курсором.
            Dispatcher.BeginInvoke(() =>
            {
                if (_openFolderMenu == null) HighlightFolder(_folderFrames.Keys.FirstOrDefault(k => k.IsMouseOver));
            }, DispatcherPriority.Background);
        };
        _openFolderMenu = menu;
        HighlightFolder(target);
        menu.IsOpen = true;
    }

    /// <summary>Кнопка папки на панели закладок под курсором (или null).</summary>
    private FrameworkElement? FolderButtonAt(MouseEventArgs e) =>
        BookmarkButtonAt(e) is { Tag: BookmarkNode { IsFolder: true } } el ? el : null;

    /// <summary>Кнопка закладки или папки на панели под курсором (или null).</summary>
    private FrameworkElement? BookmarkButtonAt(MouseEventArgs e)
    {
        foreach (FrameworkElement el in BookmarkItems.Children)
        {
            if (el.Visibility != Visibility.Visible || el.Tag is not BookmarkNode) continue;
            var p = e.GetPosition(el);
            if (p.X >= 0 && p.Y >= 0 && p.X < el.ActualWidth && p.Y < el.ActualHeight) return el;
        }
        return null;
    }

    private void WireMiddleClick(ContextMenu menu)
    {
        var swallowUp = false;
        PreProcessInputEventHandler middle = (_, args) =>
        {
            if (!menu.IsOpen || args.StagingItem.Input is not MouseButtonEventArgs mb || mb.ChangedButton != MouseButton.Middle) return;
            // Отпускание той же средней кнопки тоже гасим, чтобы меню не приняло его за щелчок мимо себя и не закрылось.
            if (mb.RoutedEvent == Mouse.PreviewMouseUpEvent)
            {
                if (swallowUp) { swallowUp = false; args.Cancel(); }
                return;
            }
            if (mb.RoutedEvent != Mouse.PreviewMouseDownEvent) return;
            // Папка остаётся открытой: средней кнопкой можно открыть подряд несколько закладок или закрыть вкладки.
            if (((HoveredMenuItem(menu.Items)?.Tag as BookmarkNode) ?? (BookmarkButtonAt(mb)?.Tag as BookmarkNode)) is { } node)
            {
                args.Cancel();
                swallowUp = true;
                Dispatcher.BeginInvoke(() =>
                {
                    if (node.IsFolder) OpenFolderInBackground(node);
                    else OpenBookmarkInBackground(node.Url!);
                });
            }
            else if (TabAt(mb) is { } tab)
            {
                args.Cancel();
                swallowUp = true;
                Dispatcher.BeginInvoke(() => CloseTab(tab));
            }
        };
        InputManager.Current.PreProcessInput += middle;
        menu.Closed += (_, _) => InputManager.Current.PreProcessInput -= middle;
    }

    /// <summary>Вкладка на верхней панели под курсором (или null).</summary>
    private BrowserTab? TabAt(MouseEventArgs e)
    {
        if (!TabsList.IsVisible) return null;
        var p = e.GetPosition(TabsList);
        if (p.X < 0 || p.Y < 0 || p.X >= TabsList.ActualWidth || p.Y >= TabsList.ActualHeight) return null;
        for (var x = TabsList.InputHitTest(p) as DependencyObject; x != null && x != TabsList; x = (x is Visual ? VisualTreeHelper.GetParent(x) : null) ?? LogicalTreeHelper.GetParent(x))
            if (x is FrameworkElement { DataContext: BrowserTab tab }) return tab;
        return null;
    }

    private void BookmarksMore_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("BookmarkMenu"),
            PlacementTarget = BookmarksMore,
            Placement = PlacementMode.Bottom,
            VerticalOffset = 4,
        };
        menu.Tag = (Func<List<BookmarkNode>>)(() => _bookmarkOverflow);
        FillMenu(menu.Items, _bookmarkOverflow, menu);
        WireMiddleClick(menu);
        WireMenuDrag(menu);
        menu.IsOpen = true;
    }

    private void FillMenu(ItemCollection items, List<BookmarkNode> nodes, ContextMenu root)
    {
        if (nodes.Count == 0) items.Add(EmptyMenuItem());
        foreach (var node in nodes) items.Add(CreateMenuItem(node, root));
    }

    /// <summary>«Пусто» в пустой папке. Не выключен, а просто ничего не делает: выключенный пункт не держит фокус,
    /// и если удалить из папки последнюю закладку, меню без фокуса закрылось бы.</summary>
    private MenuItem EmptyMenuItem() => new()
    {
        Style = (Style)FindResource("BookmarkMenuItem"), Header = "Пусто", Opacity = 0.5, StaysOpenOnClick = true,
    };

    private MenuItem CreateMenuItem(BookmarkNode node, ContextMenu root)
    {
        {
            var item = new MenuItem
            {
                Style = (Style)FindResource("BookmarkMenuItem"),
                Header = new Grid
                {
                    Children =
                    {
                        new TextBlock
                        {
                            Text = node.Title.Length > 0 ? node.Title : node.IsFolder ? "Папка" : HostOf(node.Url!),
                            TextTrimming = TextTrimming.CharacterEllipsis,
                        },
                    },
                },
                Icon = MenuIcon(node),
                ToolTip = node.IsFolder ? null : node.Url,
                Cursor = Cursors.Hand,
                Tag = node,
            };
            if (node.IsFolder)
            {
                FillMenu(item.Items, node.Children ?? new(), root);
                // Подменю — справа от пункта, верхом вровень с ним (или слева, если справа не помещается).
                item.Loaded += (_, _) =>
                {
                    if (item.Template?.FindName("PART_Popup", item) is not Popup sub) return;
                    sub.Placement = PlacementMode.Custom;
                    sub.CustomPopupPlacementCallback = (popup, box, _) =>
                    [
                        new CustomPopupPlacement(new Point(box.Width + 4, -5), PopupPrimaryAxis.Vertical),
                        new CustomPopupPlacement(new Point(-popup.Width - 4, -5), PopupPrimaryAxis.Vertical),
                    ];
                };
            }
            else item.Click += (_, _) => OpenBookmark(node.Url!, newTab: Keyboard.Modifiers.HasFlag(ModifierKeys.Control));

            item.PreviewMouseUp += (_, e) =>
            {
                // PreviewMouseUp идёт сверху вниз: щелчок по закладке во вложенной папке сначала приходит пунктам
                // папок над ней. Отвечает только пункт, по которому щёлкнули (ближайший к курсору).
                if (NearestMenuItem(e.OriginalSource as DependencyObject) != item || InActionsMenu(e.OriginalSource)) return;
                if (e.ChangedButton == MouseButton.Middle) e.Handled = true;
                else if (e.ChangedButton == MouseButton.Right)
                {
                    e.Handled = true;
                    ShowActionsInMenu(item, node, root);
                }
            };
            // Закладку из меню можно перетащить на панель или в другую папку на панели.
            item.PreviewMouseLeftButtonDown += (_, e) =>
            {
                if (InActionsMenu(e.OriginalSource)) return;
                _bookmarkPress = e.GetPosition(this);
                _bookmarkPressed = node;
            };
            item.PreviewMouseMove += (_, e) =>
            {
                if (_bookmarkPressed != node || e.LeftButton != MouseButtonState.Pressed) return;
                var d = e.GetPosition(this) - _bookmarkPress;
                if (Math.Abs(d.X) < 8 && Math.Abs(d.Y) < 8) return;
                _bookmarkPressed = null;
                // Перетаскивание внутри папки: папка остаётся открытой, закладка встаёт на новое место.
                _menuDrag = new MenuDrag(node, item, root);
            };
            return item;
        }
    }

    /// <summary>
    /// Приводит пункты открытой папки к новому составу, не закрывая её. Пункты, которые остались, не пересоздаются;
    /// пункт с фокусом не вынимается из меню ни на миг: меню, у которого пропал фокус, закрывается само.
    /// </summary>
    private void SyncMenu(ItemCollection items, List<BookmarkNode> nodes, ContextMenu root)
    {
        var existing = new Dictionary<BookmarkNode, MenuItem>();
        foreach (var mi in items.OfType<MenuItem>())
            if (mi.Tag is BookmarkNode n) existing[n] = mi;
        var focused = items.OfType<MenuItem>().FirstOrDefault(m => m.IsKeyboardFocusWithin);
        var keep = focused is { Tag: BookmarkNode fn } && nodes.Contains(fn) ? focused : null;
        MenuItem? placeholder = null;
        if (keep == null && focused != null)
        {
            // Пункт с фокусом уходит (его удалили) — фокус сначала переезжает на оставшийся пункт или на «Пусто».
            keep = nodes.Select(n => existing.GetValueOrDefault(n)).FirstOrDefault(m => m != null);
            if (keep == null)
            {
                placeholder = EmptyMenuItem();
                items.Insert(0, placeholder);
                keep = placeholder;
            }
            keep.Focus();
        }
        // Нужный порядок пунктов: оставшиеся — те же самые, новые создаются.
        var target = new List<object>();
        foreach (var node in nodes)
        {
            var mi = existing.GetValueOrDefault(node);
            if (mi != null && node.IsFolder) SyncMenu(mi.Items, node.Children ?? new(), root);
            target.Add(mi ?? CreateMenuItem(node, root));
        }
        if (placeholder != null) target.Insert(0, placeholder);
        // Лишнее убираем, остальное двигаем по месту; не тронутые правкой пункты (и открытые подпапки) остаются как были.
        for (var i = items.Count - 1; i >= 0; i--)
            if (!target.Contains(items[i])) items.RemoveAt(i);
        for (var i = 0; i < target.Count; i++)
        {
            if (i < items.Count && items[i] == target[i]) continue;
            if (target[i] == keep && i < items.Count)
            {
                // Пункт с фокусом не вынимаем: вместо него сдвигаем то, что стоит перед ним.
                var other = items[i];
                items.RemoveAt(i);
                var at = target.IndexOf(other);
                if (at > i) { i--; continue; }
                items.Insert(Math.Min(at, items.Count), other);
                i--;
                continue;
            }
            if (items.Contains(target[i])) items.Remove(target[i]);
            items.Insert(Math.Min(i, items.Count), target[i]);
        }
        if (nodes.Count == 0 && placeholder == null) items.Insert(0, EmptyMenuItem());
        // «Пусто» держало фокус, пока не появились настоящие пункты.
        if (placeholder != null && nodes.Count > 0)
        {
            (items.OfType<MenuItem>().FirstOrDefault(m => m != placeholder) ?? placeholder).Focus();
            if (items.OfType<MenuItem>().Any(m => m != placeholder)) items.Remove(placeholder);
        }
    }

    /// <summary>
    /// Временно, для поиска причины: кто закрыл меню папки (стек вызовов, фокус, мышь) — в menu-debug.log в папке данных.
    /// </summary>
    private static void LogMenuClosed(ContextMenu menu)
    {
        try
        {
            File.AppendAllText(Path.Combine(Store.Dir, "menu-debug.log"),
                $"{DateTime.Now:HH:mm:ss.fff} меню папки закрыто; фокус={Keyboard.FocusedElement?.GetType().Name}, мышь у={Mouse.Captured?.GetType().Name}\n{Environment.StackTrace}\n\n");
        }
        catch { /* не важно */ }
    }

    // ───────────────── перетаскивание внутри открытой папки ─────────────────

    private sealed record MenuDrag(BookmarkNode Node, MenuItem Item, ContextMenu Root);

    /// <summary>Закладку тянут внутри открытой папки (или null).</summary>
    private MenuDrag? _menuDrag;

    /// <summary>Полоска «сюда встанет» (или подсветка папки, куда упадёт) — поверх меню.</summary>
    private Popup? _menuDropMarker;

    private void WireMenuDrag(ContextMenu root)
    {
        // Мышь у открытого меню: все движения и отпускание приходят ему первому (Preview), пунктам — после.
        root.PreviewMouseMove += (_, e) =>
        {
            if (_menuDrag?.Root != root) return;
            if (e.LeftButton != MouseButtonState.Pressed) { EndMenuDrag(drop: false); return; }
            // Утащили из папки на панель закладок — дальше обычное перетаскивание на панель (папка закрывается).
            if (!root.IsMouseOver && BookmarkButtonAt(e) != null)
            {
                var drag = _menuDrag;
                EndMenuDrag(drop: false);
                root.IsOpen = false;
                StartBookmarkDrag(drag.Item, drag.Node);
                return;
            }
            ShowMenuDropMarker(MenuDropTarget(root));
        };
        root.PreviewMouseUp += (_, e) =>
        {
            if (_menuDrag?.Root != root || e.ChangedButton != MouseButton.Left) return;
            // Гасим отпускание: иначе пункт под курсором примет его за щелчок, откроет закладку и закроет папку.
            e.Handled = true;
            EndMenuDrag(drop: true);
        };
        root.Closed += (_, _) => { if (_menuDrag?.Root == root) EndMenuDrag(drop: false); };
    }

    /// <summary>Куда упадёт закладка: в список List на место Index; Over — пункт под курсором, Into — внутрь этой папки.</summary>
    private (List<BookmarkNode> List, int Index, MenuItem Over, bool Into)? MenuDropTarget(ContextMenu root)
    {
        if (_menuDrag == null || HoveredMenuItem(root.Items) is not { Tag: BookmarkNode over } item) return null;
        if (over == _menuDrag.Node || _bookmarks.ParentList(over) is not { } list) return null;
        var y = Mouse.GetPosition(item).Y;
        var h = Math.Max(1, item.ActualHeight);
        if (over.IsFolder && y > h * 0.25 && y < h * 0.75) return (over.Children ??= new(), (over.Children ??= new()).Count, item, true);
        var index = list.IndexOf(over) + (y >= h / 2 ? 1 : 0);
        return (list, index, item, false);
    }

    private void ShowMenuDropMarker((List<BookmarkNode> List, int Index, MenuItem Over, bool Into)? target)
    {
        if (target is not { } t) { if (_menuDropMarker != null) _menuDropMarker.IsOpen = false; return; }
        var accent = (Brush)FindResource("AccentBrush");
        var below = !t.Into && t.List.IndexOf((BookmarkNode)t.Over.Tag) < t.Index;
        FrameworkElement mark = t.Into
            ? new Border
            {
                Width = t.Over.ActualWidth, Height = t.Over.ActualHeight, CornerRadius = new CornerRadius(6),
                BorderBrush = accent, BorderThickness = new Thickness(1.5),
                Background = new SolidColorBrush(Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF)),
            }
            : new Border { Width = t.Over.ActualWidth - 12, Height = 2, CornerRadius = new CornerRadius(1), Background = accent };
        mark.IsHitTestVisible = false;
        _menuDropMarker ??= new Popup { AllowsTransparency = true, Focusable = false, IsHitTestVisible = false, Placement = PlacementMode.Relative };
        _menuDropMarker.IsOpen = false;
        _menuDropMarker.Child = mark;
        _menuDropMarker.PlacementTarget = t.Over;
        _menuDropMarker.HorizontalOffset = t.Into ? 0 : 6;
        _menuDropMarker.VerticalOffset = t.Into ? 0 : below ? t.Over.ActualHeight - 1 : -1;
        _menuDropMarker.IsOpen = true;
    }

    private void EndMenuDrag(bool drop)
    {
        var drag = _menuDrag;
        var target = drop ? MenuDropTarget(drag?.Root!) : null;
        _menuDrag = null;
        if (_menuDropMarker != null) _menuDropMarker.IsOpen = false;
        if (drag == null || target is not { } t) return;
        if (t.Into && t.Over.Tag == drag.Node) return;
        _bookmarks.Move(drag.Node, t.List, t.Index);
        if (drag.Root.IsOpen && drag.Root.Tag is Func<List<BookmarkNode>> source) SyncMenu(drag.Root.Items, source(), drag.Root);
    }

    /// <summary>Самый глубокий пункт меню под курсором (во вложенных папках — их пункт).</summary>
    private static MenuItem? HoveredMenuItem(ItemCollection items)
    {
        foreach (var x in items)
        {
            if (x is not MenuItem mi) continue;
            if (mi.IsSubmenuOpen && HoveredMenuItem(mi.Items) is { } deeper) return deeper;
            if (mi.IsMouseOver || mi.IsHighlighted && !mi.IsSubmenuOpen) return mi;
        }
        return null;
    }

    private static MenuItem? NearestMenuItem(DependencyObject? d)
    {
        for (var x = d; x != null; x = x is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(x) ?? LogicalTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is MenuItem m) return m;
        return null;
    }

    private FrameworkElement MenuIcon(BookmarkNode node) => node.IsFolder ? FolderIcon() : SiteIcon(node.Url!);

    // ───────────────────────────── правка: меню, окна ─────────────────────────────

    private void BookmarksBar_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        ShowBookmarkMenu(null);
    }

    /// <summary>Меню закладки или папки (по правой кнопке); <paramref name="node"/> = null — пустое место панели.</summary>
    private void ShowBookmarkMenu(BookmarkNode? node)
    {
        var menu = new ContextMenu { Placement = PlacementMode.MousePoint };
        foreach (var a in BookmarkActions(node))
        {
            if (a.Header == null) { menu.Items.Add(new Separator()); continue; }
            var item = new MenuItem { Header = a.Header };
            item.Click += (_, _) => a.Click!();
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    /// <summary>Пункт меню действий с закладкой: Header = null — разделитель; Changes — правит закладки.</summary>
    private record BookmarkAction(string? Header, Action? Click, bool Changes = false, bool Opens = false);

    private List<BookmarkAction> BookmarkActions(BookmarkNode? node)
    {
        var actions = new List<BookmarkAction>();
        void Add(string header, Action click, bool changes = false, bool opens = false) => actions.Add(new(header, click, changes, opens));
        void Sep() => actions.Add(new(null, null));

        // Куда добавлять новое: рядом с выбранной закладкой, в выбранную папку или в конец панели.
        var list = node == null ? _bookmarks.Bar : node.IsFolder ? node.Children ??= new() : _bookmarks.ParentList(node) ?? _bookmarks.Bar;
        var index = node == null || node.IsFolder ? list.Count : list.IndexOf(node) + 1;

        if (node is { IsFolder: false })
        {
            Add("Открыть", () => OpenBookmark(node.Url!, newTab: false), opens: true);
            Add("Открыть в новой вкладке", () => OpenBookmark(node.Url!, newTab: true));
            Sep();
            Add("Изменить…", () => EditBookmark(node), changes: true);
            Add("Удалить", () => _bookmarks.Remove(node), changes: true);
            Sep();
        }
        else if (node != null)
        {
            Add("Открыть все в новых вкладках", () => OpenFolderInBackground(node));
            Add("Переименовать…", () => EditBookmark(node), changes: true);
            Add("Удалить папку", () => DeleteFolder(node), changes: true);
            Sep();
        }
        Add(node is { IsFolder: true } ? "Добавить закладку в папку…" : "Добавить закладку…", () => AddBookmark(list, index, folder: false), changes: true);
        Add(node is { IsFolder: true } ? "Добавить папку в папку…" : "Добавить папку…", () => AddBookmark(list, index, folder: true), changes: true);
        if (node == null)
        {
            Sep();
            Add("Импорт и экспорт закладок…", OpenBookmarkSettings, opens: true);
        }
        return actions;
    }

    // ───────────────── меню действий по правой кнопке внутри открытой папки ─────────────────

    /// <summary>Меню действий, открытое сейчас внутри меню папки (или null).</summary>
    private Popup? _actionsPopup;

    private bool InActionsMenu(object? source)
    {
        if (_actionsPopup is not { IsOpen: true, Child: { } child }) return false;
        for (var x = source as DependencyObject; x != null; x = (x is Visual ? VisualTreeHelper.GetParent(x) : null) ?? LogicalTreeHelper.GetParent(x))
            if (x == child) return true;
        return false;
    }

    /// <summary>
    /// Правая кнопка по закладке в открытой папке: меню действий открывается поверх, а папка остаётся открытой.
    /// Обычное контекстное меню забрало бы мышь у меню папки, и та закрылась бы. Поэтому это Popup внутри самого пункта:
    /// мышь остаётся у меню папки, а щелчки по действиям доходят как по её части.
    /// </summary>
    private void ShowActionsInMenu(MenuItem item, BookmarkNode node, ContextMenu root)
    {
        CloseActionsMenu();
        if (item.Header is not Grid host) return;
        var rows = new StackPanel();
        var popup = new Popup
        {
            AllowsTransparency = true, Focusable = false, StaysOpen = true, PlacementTarget = item, Placement = PlacementMode.MousePoint,
            Child = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)), BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(4), Child = rows,
                Cursor = Cursors.Arrow,
            },
        };
        popup.Child.PreviewMouseDown += (_, e) => e.Handled = true;
        popup.Child.PreviewMouseUp += (_, e) => e.Handled = true;
        foreach (var a in BookmarkActions(node))
        {
            if (a.Header == null)
            {
                rows.Children.Add(new System.Windows.Shapes.Rectangle { Height = 1, Fill = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)), Margin = new Thickness(8, 4, 8, 4) });
                continue;
            }
            var text = new TextBlock { Text = a.Header, FontSize = 13 };
            text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            var row = new Border { Background = Brushes.Transparent, CornerRadius = new CornerRadius(6), Padding = new Thickness(14, 8, 14, 8), MinWidth = 190, Child = text };
            row.MouseEnter += (_, _) => row.SetResourceReference(Border.BackgroundProperty, "CardHoverBrush");
            row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
            // Нажатия гасим ещё на спуске (Preview): иначе WPF успевает поднять «щелчок левой/правой кнопкой» до пункта
            // закладки, в котором живёт это меню, — пункт срабатывает как обычный щелчок, и папка закрывается.
            // Само гашение — у всей карточки меню (в том числе щелчки по отступам и разделителям); строка ловит уже погашенное.
            row.AddHandler(PreviewMouseUpEvent, new MouseButtonEventHandler((_, e) =>
            {
                if (e.ChangedButton != MouseButton.Left) return;
                CloseActionsMenu();
                if (a.Opens) root.IsOpen = false;
                Dispatcher.BeginInvoke(() =>
                {
                    a.Click!();
                    if (!a.Changes) return;
                    // Закладки поменялись — пункты открытой папки пересобираем, чтобы она показывала новое.
                    if (root.IsOpen && root.Tag is Func<List<BookmarkNode>> source) SyncMenu(root.Items, source(), root);
                    // Папка всё же закрылась (например, на время окна правки) — открываем её снова.
                    else if (!root.IsOpen && (_openFolderMenu == null || _openFolderMenu == root) && root.DataContext is BookmarkNode folder
                             && BookmarkItems.Children.OfType<FrameworkElement>().FirstOrDefault(b => b.Tag == folder && b.IsVisible) is { } button)
                        ShowFolderMenu(folder, button);
                });
            }), handledEventsToo: true);
            rows.Children.Add(row);
        }
        host.Children.Add(popup);
        _actionsPopup = popup;
        popup.Closed += (_, _) =>
        {
            host.Children.Remove(popup);
            if (_actionsPopup == popup) _actionsPopup = null;
        };

        // Щелчок мимо меню действий закрывает только его; Esc — тоже только его; папка закрывается вместе с ним.
        MouseButtonEventHandler outside = (_, e) =>
        {
            if (_actionsPopup != popup || InActionsMenu(e.OriginalSource)) return;
            CloseActionsMenu();
            e.Handled = true;
        };
        KeyEventHandler esc = (_, e) =>
        {
            if (_actionsPopup != popup || e.Key != Key.Escape) return;
            CloseActionsMenu();
            e.Handled = true;
        };
        root.PreviewMouseDown += outside;
        root.PreviewKeyDown += esc;
        popup.Closed += (_, _) =>
        {
            root.PreviewMouseDown -= outside;
            root.PreviewKeyDown -= esc;
        };
        root.Closed += (_, _) => { if (_actionsPopup == popup) CloseActionsMenu(); };
        popup.IsOpen = true;
    }

    private void CloseActionsMenu()
    {
        if (_actionsPopup is { } p) { _actionsPopup = null; p.IsOpen = false; }
    }

    private void AddBookmark(List<BookmarkNode> list, int index, bool folder)
    {
        var url = _active is null or BrowserTab { IsNewTab: true } || !CanBookmark(_active.Url) ? "" : _active.Url;
        var title = folder ? "Новая папка" : url.Length > 0 ? _active?.View.CoreWebView2?.DocumentTitle ?? _active?.Title ?? "" : "";
        var dialog = new BookmarkDialog(this, folder ? "Новая папка" : "Новая закладка", title, folder ? null : url, folder);
        if (dialog.ShowDialog() != true) return;
        var node = folder
            ? BookmarkNode.Folder(dialog.BookmarkTitle)
            : BookmarkNode.Link(dialog.BookmarkTitle.Length > 0 ? dialog.BookmarkTitle : HostOf(UrlUtil.NormalizeAddress(dialog.BookmarkUrl!)),
                UrlUtil.NormalizeAddress(dialog.BookmarkUrl!));
        list.Insert(Math.Clamp(index, 0, list.Count), node);
        _bookmarks.Save();
    }

    private void EditBookmark(BookmarkNode node)
    {
        var dialog = new BookmarkDialog(this, node.IsFolder ? "Папка" : "Закладка", node.Title, node.Url, node.IsFolder, canDelete: true);
        var ok = dialog.ShowDialog() == true;
        if (dialog.DeleteRequested)
        {
            if (node.IsFolder) DeleteFolder(node); else _bookmarks.Remove(node);
            return;
        }
        if (!ok) return;
        node.Title = dialog.BookmarkTitle;
        if (!node.IsFolder) node.Url = UrlUtil.NormalizeAddress(dialog.BookmarkUrl!);
        _bookmarks.Save();
    }

    private void DeleteFolder(BookmarkNode folder)
    {
        var count = BookmarkStore.Walk(folder.Children ?? new()).Count(n => !n.IsFolder);
        if (count > 0 && Dialogs.Choose(this, "Удалить папку?", $"Папка «{folder.Title}» удалится вместе с закладками ({count}).", "Удалить") != 0) return;
        _bookmarks.Remove(folder);
    }

    private void ImportBookmarksLink_Click(object sender, RoutedEventArgs e) => OpenBookmarkSettings();

    /// <summary>Крестик у подсказки на пустой панели закладок: больше её не показывать (во всех окнах и профилях).</summary>
    private void HideBookmarksHint_Click(object sender, RoutedEventArgs e)
    {
        _ui.BookmarksHintHidden = true;
        foreach (var w in AllWindows) w.BookmarksEmpty.Visibility = Visibility.Collapsed;
        SaveConfig();
    }

    private void OpenBookmarkSettings()
    {
        OpenSettings();
        SettingsPage.ShowBookmarksPage();
    }

    // ───────────────────────────── перетаскивание ─────────────────────────────

    private void StartBookmarkDrag(FrameworkElement source, BookmarkNode node)
    {
        _bookmarkDragging = true;
        try
        {
            var data = new DataObject(BookmarkFormat, node.Id);
            if (!node.IsFolder) data.SetText(node.Url!);
            DragDrop.DoDragDrop(source, data, DragDropEffects.Move | DragDropEffects.Copy);
        }
        finally
        {
            _bookmarkDragging = false;
            DropMarker.Visibility = Visibility.Collapsed;
            RenderBookmarks();
        }
    }

    /// <summary>Куда упадёт закладка: перед элементом панели с номером Index или в папку Into.</summary>
    private (int Index, BookmarkNode? Into, double MarkerX) DropTarget(DragEventArgs e)
    {
        var p = e.GetPosition(BookmarkItems);
        double lastRight = 0;
        for (var i = 0; i < BookmarkItems.Children.Count; i++)
        {
            if (BookmarkItems.Children[i] is not FrameworkElement el || el.Visibility != Visibility.Visible) continue;
            var left = el.TranslatePoint(new Point(0, 0), BookmarkItems).X;
            var w = el.ActualWidth;
            lastRight = left + w;
            if (p.X > left + w) continue;
            var node = _bookmarks.Bar[i];
            if (node.IsFolder && p.X > left + w * 0.25 && p.X < left + w * 0.75) return (i, node, -1);
            return p.X < left + w / 2 ? (i, null, left - 1) : (i + 1, null, left + w);
        }
        var visible = BookmarkItems.Children.Cast<UIElement>().Count(c => c.Visibility == Visibility.Visible);
        return (visible, null, lastRight);
    }

    private BookmarkNode? DraggedNode(IDataObject data) =>
        data.GetData(BookmarkFormat) is string id ? BookmarkStore.Walk(_bookmarks.Bar).FirstOrDefault(n => n.Id == id) : null;

    private static string? DroppedUrl(IDataObject data)
    {
        var text = data.GetDataPresent(DataFormats.UnicodeText) ? data.GetData(DataFormats.UnicodeText) as string : null;
        text = text?.Trim();
        return CanBookmark(text) && !text!.Contains('\n') ? text : null;
    }

    private void Bookmarks_DragOver(object sender, DragEventArgs e)
    {
        var node = DraggedNode(e.Data);
        if (node == null && DroppedUrl(e.Data) == null)
        {
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            return;
        }
        e.Effects = node != null ? DragDropEffects.Move : DragDropEffects.Copy;
        var (_, into, x) = DropTarget(e);
        foreach (FrameworkElement el in BookmarkItems.Children)
            el.SetValue(Border.BackgroundProperty, el.Tag == into && into != null
                ? new SolidColorBrush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)) : Brushes.Transparent);
        if (into == null)
        {
            DropMarker.Margin = new Thickness(Math.Max(0, x - 1), 0, 0, 0);
            DropMarker.Visibility = Visibility.Visible;
        }
        else DropMarker.Visibility = Visibility.Collapsed;
        e.Handled = true;
    }

    private void Bookmarks_Drop(object sender, DragEventArgs e)
    {
        DropMarker.Visibility = Visibility.Collapsed;
        var (index, into, _) = DropTarget(e);
        var target = into != null ? into.Children ??= new() : _bookmarks.Bar;
        var at = into != null ? target.Count : index;
        e.Handled = true;

        if (DraggedNode(e.Data) is { } node)
        {
            if (node == into) return;
            _bookmarks.Move(node, target, at);
        }
        else if (DroppedUrl(e.Data) is { } url)
        {
            target.Insert(Math.Clamp(at, 0, target.Count), BookmarkNode.Link(HostOf(url), url));
            _bookmarks.Save();
        }
    }

    // ───────────────────────────── импорт и экспорт (ISettingsHost) ─────────────────────────────

    public IReadOnlyList<BookmarkTransfer.Source> BookmarkSources() => BookmarkTransfer.FindSources();

    public void ImportBookmarks(BookmarkTransfer.Source source)
    {
        try
        {
            var imported = BookmarkTransfer.ReadChromium(source.File);
            var count = _bookmarks.ImportFrom(source.Browser, imported);
            MarkBookmarksImported(source);
            Dialogs.Info(this, $"Импортировано закладок: {count}", $"Повторный импорт заменит их свежими из «{source.Browser}».");
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(this, "Закладки не импортированы", $"Не удалось прочитать закладки «{source.Title}»: {ex.Message}");
        }
    }

    public void ImportBookmarksHtml()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Импорт закладок", Filter = "Файл закладок|*.html;*.htm|Все файлы|*.*" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            var imported = BookmarkTransfer.ImportHtml(dialog.FileName);
            var count = _bookmarks.ImportFrom("файл " + Path.GetFileName(dialog.FileName), imported);
            Dialogs.Info(this, "Закладки импортированы", $"Импортировано закладок: {count}.");
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(this, "Закладки не импортированы", $"Не удалось прочитать файл: {ex.Message}");
        }
    }

    public void ExportBookmarks()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Экспорт закладок",
            Filter = "Файл закладок|*.html",
            FileName = $"bookmarks_{DateTime.Now:yyyy-MM-dd}.html",
        };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            BookmarkTransfer.ExportHtml(_bookmarks.Bar, dialog.FileName);
            Dialogs.Info(this, "Закладки сохранены", "Этот файл можно импортировать в любой браузер.");
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(this, "Закладки не сохранены", ex.Message);
        }
    }
}
