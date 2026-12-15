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
        InitBookmarkPanels();
        RenderBookmarks();
        UpdateSyncButton();

        // Автоимпорт: проверяем при запуске и раз в 10 минут, не пора ли (срок считается от последнего импорта).
        if (!_isPrimary) return;
        BookmarkSync.Start(_bookmarks, () => AllWindows.FirstOrDefault(w => w.IsActive) ?? _primaryWindow, () => _profile?.Name);
        BookmarkSync.BookmarksArrived += FetchSyncedIcons;
        BookmarkSync.PhaseChanged += () => { foreach (var w in AllWindows) w.UpdateSyncButton(); };
        BookmarkSync.StatusChanged += () =>
        {
            foreach (var w in AllWindows)
                if (w.SettingsOpen) w.SettingsPage.RefreshPage();
        };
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
        if (BookmarkSync.IsEnabled) return; // закладки и так синхронизируются с браузером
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
        // Зовётся при каждом изменении списка вкладок: трогаем только то, что поменялось. Смена WindowChrome
        // перестраивает рамку окна (SWP_FRAMECHANGED) — окно перерисовывается целиком, и страница мигает.
        if (Grid.GetRow(ToolBar) != 1) Grid.SetRow(ToolBar, 1);
        if (TitleRow.Height != new GridLength(38)) TitleRow.Height = new GridLength(38);
        if (ToolBar.Margin != new Thickness(0)) ToolBar.Margin = new Thickness(0);
        WindowButtons.VerticalAlignment = VerticalAlignment.Top;
        if (WindowButtons.Margin != new Thickness(8, 4, 6, 0)) WindowButtons.Margin = new Thickness(8, 4, 6, 0);
        if (WindowChrome.GetWindowChrome(this) is { } chrome && chrome.CaptionHeight != 38) chrome.CaptionHeight = 38;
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
        if (_active.Icon is { } icon && !PinnedIcons().Contains(IconKey(url)))
        {
            _bookmarkIcons[IconKey(url)] = icon;
            _iconMisses.Remove(IconKey(url));
        }
        _bookmarks.Save();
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
    // Слабые ссылки: строки закрытых папок и пересозданные кнопки не держатся в памяти до прихода иконки.
    private static readonly Dictionary<string, List<(WeakReference<Image> Image, WeakReference<TextBlock> Globe)>> _iconWaiters = new(StringComparer.OrdinalIgnoreCase);

    private FrameworkElement SiteIcon(string url)
    {
        var key = IconKey(url);
        var size = _ui.BookmarkIconPx;
        var image = new Image { Width = size, Height = size };
        RenderOptions.SetBitmapScalingMode(image, BitmapScalingMode.HighQuality);
        image.Stretch = Stretch.Uniform;
        var cell = new Grid { Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, UseLayoutRounding = true };
        cell.Children.Add(image);
        var globe = new TextBlock
        {
            Text = "\uE774", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13 * size / 16,
            Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (IconFor(key) is { } icon)
        {
            image.Source = icon;
            globe.Visibility = Visibility.Collapsed;
        }
        cell.Children.Add(globe);
        // \u0416\u0434\u0451\u0442 \u0438 \u0438\u043A\u043E\u043D\u043A\u0443, \u043A\u043E\u0442\u043E\u0440\u0430\u044F \u0443\u0436\u0435 \u0435\u0441\u0442\u044C: \u0441\u043C\u0435\u043D\u0438\u0442\u0441\u044F (\u0432\u044B\u0431\u0440\u0430\u043B\u0438 \u0432 \u00AB\u0418\u0437\u043C\u0435\u043D\u0438\u0442\u044C\u00BB, \u0441\u0430\u0439\u0442 \u043E\u0431\u043D\u043E\u0432\u0438\u043B \u043B\u043E\u0433\u043E\u0442\u0438\u043F) \u2014 \u043F\u043E\u0434\u0441\u0442\u0430\u0432\u0438\u0442\u0441\u044F \u043D\u0430 \u043C\u0435\u0441\u0442\u043E.
        if (!_iconWaiters.TryGetValue(key, out var list)) _iconWaiters[key] = list = new();
        list.RemoveAll(w => !w.Image.TryGetTarget(out _));
        list.Add((new(image), new(globe)));
        // Сами адреса закладок программа НИКОГДА не запрашивает: за адресом может быть действие (вебхук, кнопка,
        // отписка), и запрос его выполнит. Иконка появляется, только когда вы сами открыли страницу (RememberBookmarkIcon).
        return cell;
    }

    /// <summary>
    /// Иконки закладок, которые пришли синхронизацией из другого браузера (единственное исключение из правила «адреса
    /// закладок не запрашиваем»; при ручном импорте иконки по-прежнему появляются, только когда вы откроете страницу).
    /// Сам адрес закладки не запрашивается никогда — только иконка: сначала у сервиса иконок Яндекса (к сайту ни
    /// одного запроса), если у него нет — /favicon.ico в корне сайта. По 4 одновременно.
    /// </summary>
    private async void FetchSyncedIcons(IReadOnlyList<string> urls)
    {
        try
        {
            var files = _files;
            var todo = urls.Where(IsWebUrl).Select(u => (Url: u, Key: IconKey(u)))
                .Where(x => IconFor(x.Key) == null).DistinctBy(x => x.Key).ToList();
            using var gate = new SemaphoreSlim(4);
            await Task.WhenAll(todo.Select(async x =>
            {
                await gate.WaitAsync();
                try
                {
                    var png = await Task.Run(() => FetchLightIconAsync(x.Url));
                    if (png == null || _files != files || IconFor(x.Key) != null) return; // профиль сменился или иконка уже есть
                    SaveBookmarkIcon(x.Key, png);
                    IconArrived(x.Key);
                }
                finally { gate.Release(); }
            }));
        }
        catch (Exception ex) { App.Log(ex); }
    }

    private static async Task<byte[]?> FetchLightIconAsync(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return null;
        var origin = u.GetLeftPart(UriPartial.Authority);
        // Нет иконки — сервис отдаёт картинку 1×1, IconService такую отбрасывает.
        if (await IconService.FetchOneAsync("https://favicon.yandex.net/favicon/v2/" + origin + "?size=32") is { } r) return r.Png;
        return (await IconService.FetchOneAsync(origin + "/favicon.ico"))?.Png;
    }

    private void IconArrived(string key)
    {
        if (!_iconWaiters.TryGetValue(key, out var list) || IconFor(key) is not { } icon) return;
        list.RemoveAll(w => !w.Image.TryGetTarget(out _));
        if (list.Count == 0) _iconWaiters.Remove(key);
        foreach (var (imageRef, globeRef) in list)
        {
            if (imageRef.TryGetTarget(out var image)) image.Source = icon;
            if (globeRef.TryGetTarget(out var globe)) globe.Visibility = Visibility.Collapsed;
        }
    }

    private static string HostOf(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) ? (u.Host.StartsWith("www.") ? u.Host[4..] : u.Host) : url;

    /// <summary>
    /// Иконка запоминается для каждой страницы отдельно (адрес без #якоря и «/» в конце): у страниц одного сайта
    /// бывают разные иконки (например, разные страницы на github.io).
    /// </summary>
    private static string IconKey(string url) => BookmarkStore.Key(url);

    /// <summary>
    /// Ключ иконки сайта целиком (для истории просмотров): её запоминает любая открытая страница сайта, а не только
    /// страница закладки. Не похож на адрес страницы, поэтому с иконками закладок не смешивается.
    /// </summary>
    private static string HostIconKey(string host) => "host:" + host.ToLowerInvariant();

    private static string IconFile(string key)
    {
        var digest = System.Security.Cryptography.SHA1.HashData(System.Text.Encoding.UTF8.GetBytes(key));
        return BookmarkIconDir + "p_" + Convert.ToHexString(digest).ToLowerInvariant() + ".png";
    }

    /// <summary>Ключи, для которых иконки в файлах профиля нет: файлы не читаются заново на каждую строку истории и закладку.</summary>
    private static readonly HashSet<string> _iconMisses = new(StringComparer.OrdinalIgnoreCase);

    private ImageSource? IconFor(string key)
    {
        if (key.Length == 0) return null;
        if (UrlUtil.IsSettings(key)) return SettingsIcon;
        if (_bookmarkIcons.TryGetValue(key, out var cached)) return cached;
        if (_iconMisses.Contains(key)) return null;
        try
        {
            if (_files?.Read(IconFile(key)) is { } bytes) return _bookmarkIcons[key] = IconService.Decode(bytes);
        }
        catch { /* испорченный файл — скачаем заново */ }
        if (_files != null) _iconMisses.Add(key);
        return null;
    }

    /// <summary>Хэш записанной иконки по ключу: favicon приходит на каждую загрузку, а ту же самую незачем писать и декодировать.</summary>
    private static readonly Dictionary<string, int> _savedIconHash = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Файлы иконок пишутся в фоне, по очереди: один файл не пишется дважды одновременно.</summary>
    private static Task _iconWrites = Task.CompletedTask;

    /// <summary>Дождаться фоновой записи иконок закладок (перед закрытием профиля).</summary>
    private static async Task AwaitBookmarkIconWrites()
    {
        try { await _iconWrites; } catch (Exception ex) { App.Log(ex); }
    }

    private static int HashOf(byte[] data)
    {
        var h = new HashCode();
        h.AddBytes(data);
        return h.ToHashCode();
    }

    private void SaveBookmarkIcon(string key, byte[] png)
    {
        try
        {
            if (_files is not { } files) return;
            var hash = HashOf(png);
            var path = IconFile(key);
            int? saved = _savedIconHash.TryGetValue(key, out var h) ? h : files.Read(path) is { } existing ? HashOf(existing) : null;
            _savedIconHash[key] = hash;
            if (saved == hash && IconFor(key) != null) return; // та же иконка уже записана
            _iconMisses.Remove(key);
            _bookmarkIcons[key] = IconService.Decode(png);
            // Обычная папка профиля — запись в фоне; файлы профиля с паролем пишутся в память, это быстро.
            if (files is FolderFiles)
                _iconWrites = _iconWrites.ContinueWith(_ => files.Write(path, png), TaskScheduler.Default);
            else files.Write(path, png);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Сменился профиль: кэши иконок закладок были от прежнего.</summary>
    private static void ResetBookmarkIconCaches()
    {
        _bookmarkIcons.Clear();
        _iconMisses.Clear();
        _savedIconHash.Clear();
        _iconWaiters.Clear();
        _sharpIconHosts.Clear();
        _borrowedKeys = null;
        _sharpKeys = null;
        _perPageKeys = null;
        _pinnedKeys = null;
        _hostIcons.Clear();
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

    /// <summary>Иконки закладок, взятые покрупнее у самой страницы закладки (SharperBookmarkIconAsync): favicon 16 px их не заменяет.</summary>
    private const string SharpIconsFile = BookmarkIconDir + "sharp.txt";

    // Списки читаются из файлов профиля один раз (а не на каждый favicon) и пишутся, только когда поменялись.
    private static HashSet<string>? _borrowedKeys, _sharpKeys;
    private static bool _borrowedDirty, _sharpDirty;

    private static HashSet<string> LoadKeys(string file) =>
        new((_files?.ReadText(file) ?? "").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static HashSet<string> BorrowedIcons() => _files == null ? new() : _borrowedKeys ??= LoadKeys(BorrowedIconsFile);

    private static HashSet<string> SharpIcons() => _files == null ? new() : _sharpKeys ??= LoadKeys(SharpIconsFile);

    private static void SetBorrowed(string key, bool borrowed)
    {
        var set = BorrowedIcons();
        if (borrowed ? set.Add(key) : set.Remove(key)) _borrowedDirty = true;
    }

    private static void SetSharp(string key, bool sharp)
    {
        var set = SharpIcons();
        if (sharp ? set.Add(key) : set.Remove(key)) _sharpDirty = true;
    }

    /// <summary>Записывает поменявшиеся списки — один раз за обработку favicon, а не на каждую закладку.</summary>
    private static void SaveIconLists()
    {
        if (_borrowedDirty && _borrowedKeys != null) _files?.WriteText(BorrowedIconsFile, string.Join('\n', _borrowedKeys));
        if (_sharpDirty && _sharpKeys != null) _files?.WriteText(SharpIconsFile, string.Join('\n', _sharpKeys));
        _borrowedDirty = _sharpDirty = false;
    }

    /// <summary>Favicon открытой страницы — самая точная иконка для её закладки: заменяет скачанную.</summary>
    /// <param name="sharp">Иконка покрупнее, объявленная самой страницей (а не её favicon).</param>
    private void RememberBookmarkIcon(PageHost page, string? url, byte[] png, bool sharp = false)
    {
        if (_bookmarks == null || !IsWebUrl(url)) return;
        var borrowed = BorrowedIcons();
        var sharpKeys = SharpIcons();
        var pinned = PinnedIcons();
        void Save(string key, bool isBorrowed)
        {
            if (pinned.Contains(key)) return; // иконку выбрали вручную
            SaveBookmarkIcon(key, png);
            if (borrowed.Contains(key) != isBorrowed) SetBorrowed(key, isBorrowed);
            IconArrived(key);
        }

        // Открыта сама страница закладки: её иконка главнее любой другой. Только мелкий favicon не заменяет крупную
        // иконку, которую объявила эта же страница.
        string? ownKey = null;
        if (_bookmarks.FindByUrl(url) is { } bookmark)
        {
            var key = ownKey = IconKey(bookmark.Url!);
            if (sharp || !sharpKeys.Contains(key))
            {
                Save(key, false);
                if (sharpKeys.Contains(key) != sharp) SetSharp(key, sharp);
            }
        }
        // Закладки того же сайта: адрес закладки часто не совпадает с открывшимся (store.epicgames.com →
        // store.epicgames.com/?lang=ru, claude.ai/new → claude.ai/chat/…). Свежая иконка сайта заменяет и прежнюю
        // свою — сайты меняют логотипы. Только мелкий favicon не заменяет крупную иконку: её обновит SharperBookmarkIconAsync.
        // Где у разных страниц сайта свои иконки (github.io, Notion), чужая страница лишь заполняет пустые.
        var host = HostOf(url!);
        if (!sharp) NoteHostIcon(host, IconKey(url!), png);
        var perPage = HasPerPageIcons(host);
        foreach (var other in _bookmarks.AllLinks())
        {
            if (!IsWebUrl(other.Url) || HostOf(other.Url!) != host) continue;
            var key = IconKey(other.Url!);
            if (key == ownKey) continue;
            if (!perPage) Replace(key);
            else if (IconFor(key) == null || borrowed.Contains(key)) Save(key, true);
        }
        // Загрузка началась с другого сайта, а он перекинул сюда (chat.openai.com → chatgpt.com, zelenka.guru → lolz.team,
        // в том числе скриптом): сайт переехал — его закладкам иконка отсюда. Перекинуло на вход (вход Microsoft вместо
        // OneDrive) — иконка входа только заполняет пустые, пока не появится своя.
        if (_openedFromBookmark.TryGetValue(page, out var from) && IsWebUrl(from) && HostOf(from) is var fromHost && fromHost != host)
        {
            var signIn = LooksLikeSignIn(url!);
            foreach (var source in _bookmarks.AllLinks())
            {
                if (!IsWebUrl(source.Url) || HostOf(source.Url!) != fromHost) continue;
                var key = IconKey(source.Url!);
                if (!signIn) Replace(key);
                else if (IconFor(key) == null || borrowed.Contains(key)) Save(key, true);
            }
        }
        SaveIconLists();

        void Replace(string key)
        {
            if (!sharp && sharpKeys.Contains(key)) return;
            Save(key, true);
            if (sharpKeys.Contains(key) != sharp) SetSharp(key, sharp);
        }
    }

    /// <summary>Сайты, где у разных страниц свои иконки: иконка одной страницы не подходит закладкам других.</summary>
    private static readonly string[] PerPageIconHosts =
    [
        "github.io", "gitlab.io", "notion.site", "notion.so", "notion.com", "docs.google.com", "sites.google.com",
        "pages.dev", "vercel.app", "netlify.app", "blogspot.com",
    ];

    /// <summary>Такие сайты, замеченные в работе (две страницы с разными иконками), — в данных профиля, рядом с иконками.</summary>
    private const string PerPageIconsFile = BookmarkIconDir + "per-page.txt";
    private static HashSet<string>? _perPageKeys;

    /// <summary>Какая иконка последней пришла с каждого сайта в этом запуске и с какой страницы.</summary>
    private static readonly Dictionary<string, (string Page, int Hash)> _hostIcons = new(StringComparer.OrdinalIgnoreCase);

    private static HashSet<string> PerPageIcons() => _files == null ? new() : _perPageKeys ??= LoadKeys(PerPageIconsFile);

    private static bool HasPerPageIcons(string host) =>
        PerPageIconHosts.Any(h => host.Equals(h, StringComparison.OrdinalIgnoreCase) || host.EndsWith("." + h, StringComparison.OrdinalIgnoreCase))
        || PerPageIcons().Contains(host);

    /// <summary>Две страницы сайта прислали разные favicon — запоминаем, что иконки у него свои у каждой страницы.</summary>
    private static void NoteHostIcon(string host, string pageKey, byte[] png)
    {
        var hash = HashOf(png);
        if (_hostIcons.TryGetValue(host, out var seen) && seen.Page != pageKey && seen.Hash != hash && PerPageIcons().Add(host))
            _files?.WriteText(PerPageIconsFile, string.Join('\n', _perPageKeys!));
        _hostIcons[host] = (pageKey, hash);
    }

    /// <summary>Страница входа: на неё перекидывает сайт, пока вы не вошли, — сам сайт не переехал.</summary>
    private static bool LooksLikeSignIn(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return false;
        var host = u.Host.ToLowerInvariant();
        string[] hostPrefixes = ["login.", "auth.", "accounts.", "account.", "id.", "passport.", "sso.", "signin.", "oauth."];
        if (hostPrefixes.Any(host.StartsWith)) return true;
        var path = u.AbsolutePath.ToLowerInvariant();
        string[] words = ["login", "signin", "sign-in", "sign_in", "auth", "oauth", "sso"];
        return path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(seg => words.Any(w => seg.StartsWith(w)));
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
    private async Task SharperBookmarkIconAsync(PageHost page, Microsoft.Web.WebView2.Core.CoreWebView2 cw, byte[] favicon)
    {
        var url = page.Url;
        if (!IsWebUrl(url)) return;
        // Для страницы, на которую есть закладка, и для любой страницы сайта, на который есть закладки, — кроме сайтов,
        // где у разных страниц свои иконки (проекты на github.io): там только у самой страницы закладки.
        var site = HostOf(url);
        var exact = _bookmarks.FindByUrl(url);
        var siteWide = !HasPerPageIcons(site) && _bookmarks.AllLinks().Any(b => IsWebUrl(b.Url) && HostOf(b.Url!) == site);
        if (exact == null && !siteWide) return;
        var host = siteWide ? "site:" + site : IconKey(exact!.Url!);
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
            if (declared.Count == 0) { NoSharpIcon(); return; }
            var best = await IconService.FetchDeclaredAsync(url, declared);
            if (best == null || HostOf(page.Url) != site) { _sharpIconHosts.Remove(host); return; }
            // Не крупнее favicon — не «крупная»: такую берёт favicon, который точно показывает сайт сейчас
            // (у GitHub объявлена чёрная 32 px, а на тёмной теме он показывает белую).
            if (best.Width < 24 || best.Width <= IconService.Decode(favicon).PixelWidth) { NoSharpIcon(); return; }
            RememberBookmarkIcon(page, url, best.Png, sharp: true);
        }
        catch { _sharpIconHosts.Remove(host); }

        // Крупной иконки сайт больше не объявляет: прежняя крупная устарела — её заменяет нынешний favicon.
        void NoSharpIcon()
        {
            if (HostOf(page.Url) != site) return;
            var keys = siteWide
                ? _bookmarks.AllLinks().Where(b => IsWebUrl(b.Url) && HostOf(b.Url!) == site).Select(b => IconKey(b.Url!))
                : [IconKey(exact!.Url!)];
            foreach (var key in keys) SetSharp(key, false);
            RememberBookmarkIcon(page, url, favicon);
        }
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
        var after = _backgroundFrom == _active && IsOpenOrInserting(_backgroundTail)
            ? _backgroundTail
            : _active as BrowserTab;
        var tab = CreatePendingTab(url, _bookmarks?.FindByUrl(url)?.Title, after);
        _backgroundTail = tab;
        _backgroundFrom = _active;
        _openedFromBookmark.AddOrUpdate(tab, url);
    }

    /// <summary>Средняя кнопка по папке: все её закладки — каждая в своей фоновой вкладке, по порядку.</summary>
    private void OpenFolderInBackground(BookmarkNode folder)
    {
        foreach (var link in (folder.Children ?? new()).Where(n => !n.IsFolder && !string.IsNullOrEmpty(n.Url)))
            OpenBookmarkInBackground(link.Url!);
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

    private void AddBookmark(List<BookmarkNode> list, int index, bool folder)
    {
        var url = _active is null or BrowserTab { IsNewTab: true } || !CanBookmark(_active.Url) ? "" : _active.Url;
        var title = folder ? "Новая папка" : url.Length > 0 ? _active?.View.CoreWebView2?.DocumentTitle ?? _active?.Title ?? "" : "";
        var dialog = new BookmarkDialog(this, folder ? "Новая папка" : "Новая закладка", title, folder ? null : url, folder);
        if (OverPanels(() => dialog.ShowDialog()) != true) return;
        var node = folder
            ? BookmarkNode.Folder(dialog.BookmarkTitle)
            : BookmarkNode.Link(dialog.BookmarkTitle.Length > 0 ? dialog.BookmarkTitle : HostOf(UrlUtil.NormalizeAddress(dialog.BookmarkUrl!)),
                UrlUtil.NormalizeAddress(dialog.BookmarkUrl!));
        list.Insert(Math.Clamp(index, 0, list.Count), node);
        _bookmarks.Save();
    }

    private void EditBookmark(BookmarkNode node)
    {
        var oldKey = node.IsFolder ? "" : IconKey(node.Url!);
        var picker = !node.IsFolder && IsWebUrl(node.Url);
        var dialog = new BookmarkDialog(this, node.IsFolder ? "Папка" : "Закладка", node.Title, node.Url, node.IsFolder, canDelete: true,
            iconPicker: picker, iconPinned: picker && PinnedIcons().Contains(oldKey));
        if (picker) _ = GatherIconChoicesAsync(node.Url!, dialog);
        var ok = OverPanels(() => dialog.ShowDialog()) == true;
        if (dialog.DeleteRequested)
        {
            if (node.IsFolder) DeleteFolder(node); else _bookmarks.Remove(node);
            return;
        }
        if (!ok) return;
        node.Title = dialog.BookmarkTitle;
        if (!node.IsFolder) node.Url = UrlUtil.NormalizeAddress(dialog.BookmarkUrl!);
        _bookmarks.Save();
        if (!picker) return;
        var key = IconKey(node.Url!);
        if (dialog.ChosenIcon is { } png) PinIcon(key, png);
        else if (dialog.IconAuto && PinnedIcons().Remove(oldKey) | PinnedIcons().Remove(key)) SavePinnedIcons();
    }

    /// <summary>
    /// Логотипы на самой странице, перерисованные ею в PNG: встроенные &lt;svg&gt; и картинки в шапке, ссылке на главную,
    /// со словом logo/brand; плюс SVG-иконки из &lt;link rel=icon&gt; (WPF их не читает). Картинка с чужого сайта, которую
    /// страница перерисовать не может, отдаётся адресом — её файл скачивается.
    /// </summary>
    private const string PageLogosScript = """
        (async function () {
          var out = [], seenSrc = {}, S = 128;
          function fit(img) {
            var w = img.naturalWidth || S, h = img.naturalHeight || S, k = Math.min(S / w, S / h);
            var c = document.createElement('canvas'); c.width = S; c.height = S;
            c.getContext('2d').drawImage(img, (S - w * k) / 2, (S - h * k) / 2, w * k, h * k);
            return c.toDataURL('image/png');
          }
          function raster(src, cors) {
            return new Promise(function (res) {
              var img = new Image(), done = false;
              function end(v) { if (!done) { done = true; res(v); } }
              if (cors) img.crossOrigin = 'anonymous';
              img.onload = function () { try { end(fit(img)); } catch (e) { end(null); } };
              img.onerror = function () { end(null); };
              setTimeout(function () { end(null); }, 3000);
              img.src = src;
            });
          }
          function box(el) {
            var r = el.getBoundingClientRect();
            return r.width >= 10 && r.height >= 10 && r.width <= 320 && r.height <= 320 ? r : null;
          }
          function hint(el) {
            for (var n = el, i = 0; n && n !== document.body && i < 6; n = n.parentElement, i++) {
              var s = ((n.id || '') + ' ' + (typeof n.className === 'string' ? n.className : (n.getAttribute && n.getAttribute('class')) || '') + ' ' +
                       (n.getAttribute && (n.getAttribute('alt') || n.getAttribute('aria-label') || '')) ).toLowerCase();
              if (/logo|brand|mark|site-?icon|avatar/.test(s)) return true;
              var t = n.tagName;
              if (t === 'HEADER' || t === 'NAV') return true;
              if (t === 'A') { var h = n.getAttribute('href') || ''; if (h === '/' || h === location.origin + '/' || h === './') return true; }
            }
            return false;
          }
          function svgData(svg, r) {
            var copy = svg.cloneNode(true), a = svg.querySelectorAll('*'), b = copy.querySelectorAll('*');
            var props = ['fill', 'stroke', 'stroke-width', 'opacity', 'fill-opacity', 'stroke-opacity', 'color', 'fill-rule'];
            function paint(from, to) {
              var cs = getComputedStyle(from), st = '';
              props.forEach(function (p) { st += p + ':' + cs.getPropertyValue(p) + ';'; });
              to.setAttribute('style', st + (to.getAttribute('style') || ''));
            }
            paint(svg, copy);
            for (var i = 0; i < a.length && i < 2000; i++) paint(a[i], b[i]);
            copy.setAttribute('xmlns', 'http://www.w3.org/2000/svg');
            copy.setAttribute('width', Math.round(r.width * 4));
            copy.setAttribute('height', Math.round(r.height * 4));
            if (!copy.getAttribute('viewBox')) copy.setAttribute('viewBox', '0 0 ' + r.width + ' ' + r.height);
            return 'data:image/svg+xml;charset=utf-8,' + encodeURIComponent(new XMLSerializer().serializeToString(copy));
          }
          var svgs = Array.prototype.slice.call(document.querySelectorAll('svg')).filter(function (s) {
            if (s.parentElement && s.parentElement.closest('svg')) return false;
            var r = box(s); return r && (hint(s) || r.top < 260);
          }).slice(0, 8);
          for (var i = 0; i < svgs.length; i++) {
            var d = await raster(svgData(svgs[i], svgs[i].getBoundingClientRect()), false);
            if (d) out.push({ d: d, k: 'svg' });
          }
          var imgs = Array.prototype.slice.call(document.images).filter(function (im) {
            var r = box(im); return r && im.currentSrc && (hint(im) || /logo|brand/i.test(im.currentSrc));
          }).slice(0, 8);
          for (var j = 0; j < imgs.length; j++) {
            var src = imgs[j].currentSrc;
            if (seenSrc[src]) continue; seenSrc[src] = 1;
            var p = await raster(src, true);
            out.push(p ? { d: p, k: 'img' } : { h: src, k: 'img' });
          }
          var links = document.querySelectorAll('link[rel~="icon"], link[rel="mask-icon"]');
          for (var m = 0; m < links.length; m++) {
            var l = links[m];
            if (!/\.svg(\?|#|$)/i.test(l.href) && !/svg/i.test(l.type || '')) continue;
            try { if (l.media && !matchMedia(l.media).matches) continue; } catch (e) {}
            var q = await raster(l.href, true);
            if (q) out.push({ d: q, k: 'svgicon' });
          }
          return JSON.stringify(out);
        })()
        """;

    /// <summary>Логотипы открытой страницы (PageLogosScript): PNG, подпись плитки, подсказка.</summary>
    private static async Task<List<(byte[] Png, string Label, string Tip)>> PageLogosAsync(Microsoft.Web.WebView2.Core.CoreWebView2 cw)
    {
        var found = new List<(byte[], string, string)>();
        try
        {
            // Скрипт ждёт загрузки картинок (Promise) — ExecuteScriptAsync такого не ждёт, а Runtime.evaluate умеет.
            var args = System.Text.Json.JsonSerializer.Serialize(new { expression = PageLogosScript, awaitPromise = true, returnByValue = true });
            var reply = await cw.CallDevToolsProtocolMethodAsync("Runtime.evaluate", args);
            using var doc = System.Text.Json.JsonDocument.Parse(reply);
            if (!doc.RootElement.TryGetProperty("result", out var res) || !res.TryGetProperty("value", out var value)) return found;
            using var list = System.Text.Json.JsonDocument.Parse(value.GetString() ?? "[]");
            var fetch = new List<string>();
            foreach (var el in list.RootElement.EnumerateArray())
            {
                var kind = el.GetProperty("k").GetString();
                var (label, tip) = kind switch
                {
                    "svg" => ("Логотип", "Картинка со страницы (SVG)"),
                    "svgicon" => ("SVG", "Иконка сайта в SVG"),
                    _ => ("Логотип", "Картинка со страницы"),
                };
                if (el.TryGetProperty("d", out var d) && d.GetString() is { } data && data.IndexOf(',') is var comma and > 0)
                {
                    if (IconService.FromBytes(Convert.FromBase64String(data[(comma + 1)..])) is { } r) found.Add((r.Png, label, tip));
                }
                else if (el.TryGetProperty("h", out var h) && h.GetString() is { } src && src.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    fetch.Add(src);
            }
            foreach (var r in await Task.WhenAll(fetch.Distinct().Take(6).Select(IconService.FetchOneAsync)))
                if (r != null) found.Add((r.Png, "Логотип", "Картинка со страницы"));
        }
        catch (Exception ex) { App.Log(ex); }
        return found;
    }

    // ───────────────────────────── закреплённые иконки ─────────────────────────────

    /// <summary>
    /// Иконки, выбранные вручную в окне «Изменить»: закреплены за адресом, страницы сайта их не заменяют.
    /// Адрес тот же — и после повторного импорта закладок иконка остаётся. Хранятся в данных профиля, рядом с иконками.
    /// </summary>
    private const string PinnedIconsFile = BookmarkIconDir + "pinned.txt";
    private static HashSet<string>? _pinnedKeys;

    private static HashSet<string> PinnedIcons() => _files == null ? new() : _pinnedKeys ??= LoadKeys(PinnedIconsFile);

    private static void SavePinnedIcons() => _files?.WriteText(PinnedIconsFile, string.Join('\n', PinnedIcons()));

    private void PinIcon(string key, byte[] png)
    {
        SaveBookmarkIcon(key, png);
        SetBorrowed(key, false);
        SetSharp(key, false);
        SaveIconLists();
        if (PinnedIcons().Add(key)) SavePinnedIcons();
        IconArrived(key);
        _ = AwaitBookmarkIconWrites();
    }

    /// <summary>
    /// Варианты иконки для окна «Изменить»: нынешняя, логотип приложения этого сайта, favicon и объявленные иконки
    /// открытых страниц сайта, favicon.ico и apple-touch-icon сайта. Сама страница закладки не запрашивается
    /// (за адресом может быть действие) — только файлы картинок.
    /// </summary>
    private async Task GatherIconChoicesAsync(string url, BookmarkDialog dialog)
    {
        var key = IconKey(url);
        var host = HostOf(url);
        var pinned = PinnedIcons().Contains(key);
        try
        {
            if (_files?.Read(IconFile(key)) is { } current) dialog.AddIconChoice(current, pinned ? "Своя" : "Сейчас", "Иконка закладки сейчас", true, pinned);
            foreach (var site in AllSites.Where(s => IsWebUrl(s.Url) && HostOf(s.Url) == host))
                if (_files?.Read(Store.IconFile(site.Id)) is { } logo) dialog.AddIconChoice(logo, "Прилож.", "Иконка приложения «" + site.Name + "»");

            // Открытые страницы сайта: их favicon и иконки, которые они объявляют.
            var declared = new List<string>();
            var pages = AllWindows.SelectMany(w => w._tabs).Cast<PageHost>().Concat(AllSites.Where(s => s.IsAlive))
                .Where(p => p.View.CoreWebView2 != null && IsWebUrl(p.Url) && HostOf(p.Url) == host).ToList();
            foreach (var page in pages)
            {
                var cw = page.View.CoreWebView2;
                try
                {
                    using var stream = await cw.GetFaviconAsync(Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png);
                    if (stream != null)
                    {
                        using var ms = new MemoryStream();
                        await stream.CopyToAsync(ms);
                        if (ms.Length > 0) dialog.AddIconChoice(ms.ToArray(), "Вкладка", "Иконка, которую сайт показывает на вкладке");
                    }
                    foreach (var (png, label, tip) in await PageLogosAsync(cw)) dialog.AddIconChoice(png, label, tip);
                    var raw = await cw.ExecuteScriptAsync(IconScript);
                    if (System.Text.Json.JsonSerializer.Deserialize<string>(raw) is { Length: > 0 } json)
                    {
                        using var doc = System.Text.Json.JsonDocument.Parse(json);
                        declared.AddRange(doc.RootElement.EnumerateArray().Select(el => el.GetProperty("h").GetString() ?? "")
                            .Where(h => h.StartsWith("http", StringComparison.OrdinalIgnoreCase)));
                    }
                }
                catch { /* страница закрылась или не ответила */ }
            }
            var root = new Uri(url);
            var files = declared.Distinct().Take(12).Select(u => (Url: u, Page: true))
                .Append((new Uri(root, "/favicon.ico").ToString(), false))
                .Append((new Uri(root, "/apple-touch-icon.png").ToString(), false))
                .DistinctBy(f => f.Item1).ToList();
            var results = await Task.WhenAll(files.Select(f => IconService.FetchOneAsync(f.Item1)));
            for (var i = 0; i < files.Count; i++)
            {
                if (results[i] is not { } r) continue;
                var name = Uri.TryCreate(files[i].Item1, UriKind.Absolute, out var u) ? Path.GetFileName(u.AbsolutePath) : "";
                dialog.AddIconChoice(r.Png, r.Width + " px", (files[i].Item2 ? "Со страницы: " : "С сайта: ") + (name.Length > 0 ? name : files[i].Item1));
            }
            dialog.IconSearchDone(pages.Count > 0
                ? "Выбранная иконка закрепится за адресом: страницы сайта её не заменят, повторный импорт тоже."
                : "Откройте страницу этого сайта во вкладке — тут появятся и иконки, которые объявляет страница. " +
                  "Выбранная иконка закрепится за адресом.");
        }
        catch (Exception ex)
        {
            App.Log(ex);
            dialog.IconSearchDone("Иконки сайта найти не удалось. Можно выбрать свою картинку.");
        }
    }

    /// <summary>
    /// Окно правки поверх открытых папок: окна папок — всплывающие и всегда наверху, окно правки оказалось бы под ними.
    /// Пока оно открыто, папки спрятаны (и не ловят мышь), потом снова видны на своих местах.
    /// </summary>
    private T OverPanels<T>(Func<T> show)
    {
        CloseActions();
        _hoverTimer.Stop();
        var hidden = _panels.Select(p => p.Popup.Child).Where(c => c is { Visibility: Visibility.Visible }).ToList();
        foreach (var c in hidden) c.Visibility = Visibility.Hidden;
        try { return show(); }
        finally { foreach (var c in hidden) c.Visibility = Visibility.Visible; }
    }

    private void DeleteFolder(BookmarkNode folder)
    {
        var count = BookmarkStore.Walk(folder.Children ?? new()).Count(n => !n.IsFolder);
        if (count > 0 && OverPanels(() => Dialogs.Choose(this, "Удалить папку?", $"Папка «{folder.Title}» удалится вместе с закладками ({count}).", "Удалить")) != 0) return;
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
            el.SetValue(Border.BackgroundProperty, el.Tag == into && into != null ? IntoBackground : Brushes.Transparent);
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

    /// <summary>Пока включена синхронизация с браузером, импорт мог бы перепутать закладки — объясняем и не импортируем.</summary>
    private bool ImportBlockedBySync()
    {
        if (!BookmarkSync.IsEnabled) return false;
        Dialogs.Info(this, "Импорт недоступен",
            $"Закладки синхронизируются с «{BookmarkSync.Browser}». Пока синхронизация включена, импорт закладок недоступен: " +
            "он мог бы перепутать закладки в обоих браузерах. Чтобы импортировать, отключите синхронизацию в разделе «Закладки».");
        return true;
    }

    public void ImportBookmarks(BookmarkTransfer.Source source)
    {
        if (ImportBlockedBySync()) return;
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
        if (ImportBlockedBySync()) return;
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
