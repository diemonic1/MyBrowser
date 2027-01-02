using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Numerics;
using Windows.Foundation;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>What the settings can do with the browser besides UiSettings themselves (like ISettingsHost of the WPF version).</summary>
public interface ISettingsHost
{
    Window Owner { get; }
    DialogHost Dialogs { get; }
    nint Hwnd { get; }
    /// <summary>Files of the profile whose site data is shown: the saved site icons are there. null: incognito.</summary>
    ProfileFiles? Files { get; }
    IReadOnlyList<Site> MainApps { get; }
    IReadOnlyList<Site> ExtraApps { get; }
    Task AddApp(bool extra);
    void RemoveApp(Site site);
    void MoveApp(Site site, int delta);
    void RenameApp(Site site, string name);
    void SetExtra(Site site, bool extra);
    void AppPreloadChanged(Site site);
    void ResetPopups();
    void ReloadAllApps();
    void OpenDataFolder();
    /// <summary>Open the tablo and show a tile edit or folder animation on it (<see cref="TabloPage.Show"/>).</summary>
    void ShowOnTablo(System.Text.Json.Nodes.JsonObject show);
    void ExportData();
    void ImportData();
    DateTime? DndUntil { get; }
    void SetDnd(DateTime? untilUtc);
    void ClearNotifications();
    void TestNotification();
    void PlayNotificationSound(double volume);
    IReadOnlyList<BookmarkTransfer.Source> BookmarkSources();
    void ImportBookmarks(BookmarkTransfer.Source source);
    void ImportBookmarksHtml();
    void ExportBookmarks();
    IReadOnlyList<ProfileInfo> Profiles { get; }
    ProfileInfo? CurrentProfile { get; }
    UiSettings CurrentUi { get; }
    void AddProfile();
    void RenameProfile(ProfileInfo p, string name);
    /// <summary>"Notifications while another profile is open" (only for a profile without a password).</summary>
    void SetProfileBackgroundNotify(ProfileInfo p, bool on);
    void ChangeProfileAvatar(ProfileInfo p);
    void RemoveProfileAvatar(ProfileInfo p);
    /// <summary>null: restore the default color. Does not rebuild the settings page: the color is changed while the palette is open.</summary>
    void SetProfileColor(ProfileInfo p, string? color);
    void DeleteProfile(ProfileInfo p);
    void SwitchProfile(ProfileInfo p);
    void SetProfilePassword(ProfileInfo p);
    void RemoveProfilePassword(ProfileInfo p);
    bool IsProfileBusy(ProfileInfo p);
    /// <summary>Engine of the current profile, for the "Site data" page.</summary>
    Task<Microsoft.Web.WebView2.Core.CoreWebView2?> SiteDataViewAsync();
    /// <summary>May the site send notifications: for the profile of this window, and through sync for its other devices.</summary>
    Task SetNotifySiteAsync(string origin, bool allowed);
}

/// <summary>Rows in a line with wrapping: options and color squares.</summary>
public sealed class WrapPanel : Panel
{
    protected override Size MeasureOverride(Size available)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(available.Width, double.PositiveInfinity));
            var s = child.DesiredSize;
            if (x > 0 && x + s.Width > available.Width)
            {
                widest = Math.Max(widest, x);
                y += line;
                x = 0;
                line = 0;
            }
            x += s.Width;
            line = Math.Max(line, s.Height);
        }
        return new Size(Math.Max(widest, x), y + line);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double x = 0, y = 0, line = 0;
        foreach (var child in Children)
        {
            var s = child.DesiredSize;
            if (x > 0 && x + s.Width > final.Width + 0.5)
            {
                y += line;
                x = 0;
                line = 0;
            }
            child.Arrange(new Rect(x, y, s.Width, s.Height));
            x += s.Width;
            line = Math.Max(line, s.Height);
        }
        return final;
    }
}

/// <summary>
/// Settings are a page inside the browser window (the "Settings" tab). Sections and search on the left, rows on the right: name,
/// short description, control. Changes apply at once. Names use the terms of the glossary in Models.cs.
/// Looks like SettingsView of the WPF version. Section rows live in a list (<see cref="Add"/>), not in the element tree:
/// so searching all sections simply filters row texts.
/// </summary>
public sealed partial class SettingsPage : Grid
{
    private static readonly Color RowBg = Color.FromArgb(255, 0x1B, 0x1B, 0x1B);

    private sealed record Item(FrameworkElement El, string Text, bool IsGroup);

    private sealed record PageDef(string Icon, string Id, string Title, string Hint, bool PreviewEdge, Action Build);

    /// <summary>Settings changed (copy); the second parameter: show the edge panel as a preview.</summary>
    public event Action<UiSettings, bool>? Changed;
    public event Action? CloseRequested;

    public ISettingsHost? Host { get; set; }

    private UiSettings _settings = new();
    private bool _ready;
    private int _page;
    private int _buildPage;
    private bool _rebuildPending;
    private double? _hiddenOffset;
    private readonly PageDef[] _pages;
    private readonly List<(HandGrid Cell, Border Back, FontIcon Icon, TextBlock Label)> _nav = new();
    private readonly StackPanel _body = new() { Margin = new Thickness(36, 8, 36, 30), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly ScrollViewer _scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBlock _title = new() { FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Look.Brush(Look.Text), FontFamily = Look.UiFont };
    private readonly TextBlock _hint = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Look.Brush(Look.Muted), Margin = new Thickness(0, 4, 60, 0), FontFamily = Look.UiFont };
    private readonly TextBox _searchBox = new();
    private static readonly string SearchPlaceholder = L.T("settings.search_placeholder");
    private Grid _searchClear = null!;
    private List<Item> _cur = new();

    public SettingsPage()
    {
        Background = Look.Brush(Look.ContentBg);
        IsTabStop = true;
        _pages =
        [
            new("", "general", L.T("settings.section.general"), L.T("settings.section.general_hint"), false, BuildGeneral),
            new("\uE777", "updates", L.T("settings.section.updates"), L.T("settings.section.updates_hint"), false, BuildUpdates),
            new(EcoMode.Leaf, "eco", L.T("settings.section.eco"), L.T("settings.section.eco_hint"), false, BuildEco),
            new("", "profiles", L.T("settings.section.profiles"), L.T("settings.section.profiles_hint"), false, BuildProfiles),
            new("\uE895", "sync", L.T("settings.section.sync"), L.T("settings.section.sync_hint"), false, BuildSync),
            new("", "look", L.T("settings.section.look"), L.T("settings.section.look_hint"), false, BuildLook),
            new("\uE737", "window", L.T("settings.section.window"), L.T("settings.section.window_hint"), false, BuildWindow),
            new("\uE80F", "start_tab", L.T("settings.section.start_tab"), L.T("settings.section.start_tab_hint"), false, BuildStart),
            new("", "tabs", L.T("settings.section.tabs"), L.T("settings.section.tabs_hint"), false, BuildTabs),
            new("", "bookmarks", L.T("settings.section.bookmarks"), L.T("settings.section.bookmarks_hint"), false, BuildBookmarks),
            new("", "search", L.T("settings.section.search"), L.T("settings.section.search_hint"), false, BuildSearch),
            new("\uE8CB", "scroll", L.T("settings.section.scroll"), L.T("settings.section.scroll_hint"), false, BuildScroll),
            new("", "apps", L.T("settings.section.apps"), L.T("settings.section.apps_hint"), false, BuildApps),
            new("", "sidebar", L.T("settings.section.sidebar"), L.T("settings.section.sidebar_hint"), false, BuildSidebar),
            new("", "popups", L.T("settings.section.popups"), L.T("settings.section.popups_hint"), false, BuildPopups),
            new("", "edge", L.T("settings.section.edge"), L.T("settings.section.edge_hint"), true, BuildEdgeBehavior),
            new("", "edge_look", L.T("settings.section.edge_look"), L.T("settings.section.edge_look_hint"), true, BuildEdgeLook),
            new("", "icons", L.T("settings.section.icons"), L.T("settings.section.icons_hint"), true, BuildIcons),
            new("", "notifications", L.T("settings.section.notifications"), L.T("settings.section.notifications_hint"), false, BuildNotifications),
            new("", "downloads", L.T("settings.section.downloads"), L.T("settings.section.downloads_hint"), false, BuildDownloads),
            new("", "extensions", L.T("settings.section.extensions"), L.T("settings.section.extensions_hint"), false, BuildExtensions),
            new("", "keys", L.T("settings.section.keys"), L.T("settings.section.keys_hint"), false, BuildShortcuts),
            new("\uEDA2", "site_data", L.T("settings.section.site_data"), L.T("settings.section.site_data_hint"), false, BuildSiteData),
            new("\uEA18", "site_permissions", L.T("settings.section.site_permissions"), L.T("settings.section.site_permissions_hint"), false, BuildSitePermissions),
            new("\uE8A7", "links", L.T("settings.section.links"), L.T("settings.section.links_hint"), false, BuildLinks),
            new("\uE71B", "app_links", L.T("settings.section.app_links"), L.T("settings.section.app_links_hint"), false, BuildAppLinks),
            new("\uEA80", "features", L.T("settings.section.features"), L.T("settings.section.features_hint"), false, BuildFeatures),
        ];

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(260) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        BuildNav();

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var head = new StackPanel { Margin = new Thickness(36, 22, 24, 6) };
        head.Children.Add(_title);
        head.Children.Add(_hint);
        right.Children.Add(head);
        _scroller.Content = _body;
        // Width is explicit: WinUI sizes a stretched column with MaxWidth to its content, and it jumped sideways between sections.
        _scroller.SizeChanged += (_, e) => _body.Width = Math.Clamp(e.NewSize.Width - _body.Margin.Left - _body.Margin.Right, 0, 900);
        Grid.SetRow(_scroller, 1);
        right.Children.Add(_scroller);
        SetColumn(right, 1);
        Children.Add(right);
        InitExtensionDrop();

        KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || e.OriginalSource is TextBox) return;
            e.Handled = true;
            CloseRequested?.Invoke();
        };
    }

    // ───────────────────────────── sections on the left and search ─────────────────────────────

    private void BuildNav()
    {
        var side = new Border { Background = Look.Brush(Color.FromArgb(255, 0x14, 0x14, 0x14)), BorderBrush = Look.Brush(Look.Line), BorderThickness = new Thickness(0, 0, 1, 0) };
        var dock = new Grid { Margin = new Thickness(14, 20, 14, 16) };
        dock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        dock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var caption = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(12, 0, 0, 14) };
        caption.Children.Add(new TextBlock
        {
            Text = L.T("settings.title_caps"), FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Look.Brush(Look.Muted),
            FontFamily = Look.UiFont,
        });
        // The program version, dimmer than the heading.
        var version = new Grid { Background = Look.Brush(Colors.Transparent) }; // the tooltip needs a surface between the letters too
        version.Children.Add(new TextBlock
        {
            Text = "\u2022  " + ErrorConsent.Version, FontSize = 12, Foreground = Look.Brush(Color.FromArgb(255, 0x55, 0x55, 0x55)), FontFamily = Look.UiFont,
        });
        Hint.AttachAtCursor(version, L.T("settings.version_tip"));
        caption.Children.Add(version);
        dock.Children.Add(caption);

        // Search across all sections at once.
        var box = new Grid { Height = 36 };
        var frame = new Border
        {
            Background = Look.Brush(RowBg), BorderBrush = Look.Brush(Look.Line), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 12), Child = box,
        };
        Grid.SetRow(frame, 1);
        box.Children.Add(new FontIcon
        {
            Glyph = "", FontFamily = Look.IconFont, FontSize = 13, Foreground = Look.Brush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), IsHitTestVisible = false,
        });
        // The hint is the field's own (PlaceholderText): a separate label on top did not match the caret position.
        // Text starts at Margin + border 1 + Padding = 34, as the hint did before.
        _searchBox.FontSize = 13.5;
        _searchBox.FontFamily = Look.UiFont;
        _searchBox.Margin = new Thickness(33, 0, 28, 0);
        _searchBox.Padding = new Thickness(0, 5, 6, 6);
        _searchBox.VerticalAlignment = VerticalAlignment.Center;
        _searchBox.IsSpellCheckEnabled = false;
        _searchBox.PlaceholderText = SearchPlaceholder;
        Look.BareTextBox(_searchBox);
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
            _searchBox.Resources["TextControlPlaceholderForeground" + state] = Look.Brush(Look.Muted);
        _searchBox.TextChanged += (_, _) => OnSearchTyped();
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || _searchBox.Text.Length == 0) return;
            e.Handled = true;
            _searchBox.Text = "";
        };
        box.Children.Add(_searchBox);
        _searchClear = Look.IconButton("", 24, 24, 9, "", () => { _searchBox.Text = ""; _searchBox.Focus(FocusState.Programmatic); });
        _searchClear.HorizontalAlignment = HorizontalAlignment.Right;
        _searchClear.Margin = new Thickness(0, 0, 4, 0);
        _searchClear.Visibility = Visibility.Collapsed;
        box.Children.Add(_searchClear);
        dock.Children.Add(frame);

        var list = new StackPanel();
        for (var i = 0; i < _pages.Length; i++)
        {
            var index = i;
            var back = new Border { CornerRadius = new CornerRadius(9), Background = Look.Brush(Colors.Transparent) };
            var icon = new FontIcon { Glyph = _pages[i].Icon, FontFamily = Look.IconFont, FontSize = 15, Width = 22, Foreground = Look.Brush(Look.Muted), VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock { Text = _pages[i].Title, FontSize = 13.5, Foreground = Look.Brush(Look.Muted), VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 9, 12, 9), Spacing = 10 };
            row.Children.Add(icon);
            if (_pages[i].Id == "eco")
            {
                // On or off is visible without opening the section.
                _ecoStatus = new TextBlock { FontSize = 11, FontFamily = Look.UiFont };
                row.Children.Add(new StackPanel { VerticalAlignment = VerticalAlignment.Center, Children = { label, _ecoStatus } });
            }
            else row.Children.Add(label);
            var cell = new HandGrid { Margin = new Thickness(0, 0, 0, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(back);
            cell.Children.Add(row);
            cell.PointerEntered += (_, _) => { if (Selected != index || Searching) Look_NavState(index, hover: true); };
            cell.PointerExited += (_, _) => Look_NavState(index, hover: false);
            cell.Tapped += (_, _) =>
            {
                ClearSearch();
                if (_page != index || !_ready) { _page = index; ShowPage(index); }
                UpdateNav();
            };
            _nav.Add((cell, back, icon, label));
            list.Children.Add(cell);
        }
        // Many sections: in a low window the list scrolls and the button under it stays in place.
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, -10, 10), Padding = new Thickness(0, 0, 10, 0) };
        Grid.SetRow(scroll, 2);
        dock.Children.Add(scroll);

        var reset = DialogHost.ButtonOf(L.T("settings.reset_all"), false, ResetAll);
        reset.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetRow(reset, 3);
        dock.Children.Add(reset);
        side.Child = dock;
        Children.Add(side);
        UpdateNav();
    }

    private int Selected => _page;
    private TextBlock? _ecoStatus;

    private void Look_NavState(int index, bool hover)
    {
        var selected = index == _page && !Searching;
        _nav[index].Back.Background = Look.Brush(hover || selected ? Look.CardHover : Colors.Transparent);
        _nav[index].Label.Foreground = Look.Brush(selected ? Look.Accent : hover ? Look.Text : Look.Muted);
        _nav[index].Icon.Foreground = Look.Brush(selected ? Look.Accent : hover ? Look.Text : Look.Muted);
        if (_pages[index].Id != "eco" || _ecoStatus == null) return;
        var on = _settings.EcoMode;
        if (on) _nav[index].Icon.Foreground = Look.Brush(EcoMode.Green);
        _ecoStatus.Text = EcoMode.Status(on);
        _ecoStatus.Foreground = Look.Brush(on ? EcoMode.Green : Look.Muted);
    }

    private void UpdateNav()
    {
        for (var i = 0; i < _nav.Count; i++)
        {
            Look_NavState(i, hover: false);
            _nav[i].Label.FontWeight = i == _page && !Searching ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
    }

    // ───────────────────────────── entry and exit ─────────────────────────────

    /// <param name="id">Section identifier, the second one in the section list: "general", "site_data"…</param>
    public void ShowPageNamed(string id)
    {
        var index = Array.FindIndex(_pages, p => p.Id == id);
        if (index < 0) return;
        ClearSearch();
        _page = index;
        ShowPage(index);
        UpdateNav();
    }

    public void ShowBookmarksPage() => ShowPageNamed("bookmarks");
    public void ShowSiteDataPage() => ShowPageNamed("site_data");
    public void ShowDownloadsPage() => ShowPageNamed("downloads");
    public void ShowExtensionsPage() => ShowPageNamed("extensions");

    /// <summary>Redraws the open page (e.g. "do not disturb" was turned on from a notification, the profile changed).</summary>
    public void RefreshPage()
    {
        if (Host?.CurrentUi is { } ui)
        {
            _settings.BookmarkSync = ui.BookmarkSync;
            _settings.BookmarkSyncFile = ui.BookmarkSyncFile;
            _settings.BookmarkLastImportUtc = ui.BookmarkLastImportUtc;
        }
        if (Visibility == Visibility.Visible && XamlRoot != null) Rebuild();
    }

    /// <summary>Settings changed elsewhere (came from another device).</summary>
    public void TakeSettings(UiSettings settings)
    {
        _settings = settings.Clone();
        if (Visibility == Visibility.Visible && XamlRoot != null) Rebuild();
    }

    /// <summary>The edge panel was dragged elsewhere: the open page shows the new edge and offset.</summary>
    public void EdgePlacementChanged(EdgeSide side, double offset)
    {
        _settings.EdgeSide = side;
        _settings.EdgeOffset = offset;
        if (Visibility == Visibility.Visible && XamlRoot != null) Rebuild();
    }

    /// <summary>Opens the page with current settings; <paramref name="keepScroll"/>: returned to the same settings tab.</summary>
    public void Load(UiSettings settings, bool keepScroll = false)
    {
        _settings = settings.Clone();
        if (Searching) ShowSearch(keepScroll);
        else ShowPage(_page, keepScroll);
        if (keepScroll && _hiddenOffset is { } offset)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _scroller.ChangeView(null, offset, null, true));
        _hiddenOffset = null;
        UpdateNav();
    }

    public void RememberScroll() => _hiddenOffset = _scroller.VerticalOffset;

    // ───────────────────────────── showing a section ─────────────────────────────

    private List<Item> BuildPageItems(int index)
    {
        _buildPage = index;
        var saved = _cur;
        _cur = new List<Item>();
        try { _pages[index].Build(); }
        catch (Exception ex) { Journal.Log(ex); }
        var result = _cur;
        _cur = saved;
        return result;
    }

    private void Fill(IEnumerable<FrameworkElement> elements, bool keepScroll)
    {
        var offset = _scroller.VerticalOffset;
        _body.Children.Clear();
        foreach (var e in elements) _body.Children.Add(e);
        if (keepScroll) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _scroller.ChangeView(null, offset, null, true));
        else _scroller.ChangeView(null, 0, null, true);
    }

    private void ShowPage(int index, bool keepScroll = false)
    {
        _rebuildPending = false;
        _page = index;
        _title.Text = _pages[index].Title;
        _hint.Text = _pages[index].Hint;
        _ready = false;
        Fill(BuildPageItems(index).Select(i => i.El), keepScroll);
        _ready = true;
        UpdateNav();
    }

    /// <summary>Redraw the page a bit later, at once (several calls in a row make one redraw).</summary>
    private void Rebuild()
    {
        if (_rebuildPending) return;
        _rebuildPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (!_rebuildPending) return;
            _rebuildPending = false;
            if (Searching) ShowSearch(keepScroll: true);
            else ShowPage(_page, keepScroll: true);
        });
    }

    // ───────────────────────────── search across all sections ─────────────────────────────

    private string _query = "";
    private bool _settingQuery;
    private bool Searching => _query.Length > 0;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchTimer;

    private void OnSearchTyped()
    {
        _searchClear.Visibility = _searchBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_settingQuery) return;
        _searchTimer?.Stop();
        if (_searchBox.Text.Trim().Length == 0) { RunSearch(); return; }
        // Search builds all sections: wait until typing stops (~0.25 s), not on every letter.
        if (_searchTimer == null)
        {
            _searchTimer = DispatcherQueue.CreateTimer();
            _searchTimer.Interval = TimeSpan.FromMilliseconds(250);
            _searchTimer.IsRepeating = false;
            _searchTimer.Tick += (_, _) => RunSearch();
        }
        _searchTimer.Start();
    }

    private void RunSearch()
    {
        var query = _searchBox.Text.Trim();
        if (query == _query) return;
        _query = query;
        if (Searching) ShowSearch();
        else ShowPage(_page);
        UpdateNav();
    }

    private void ClearSearch()
    {
        _searchTimer?.Stop();
        if (!Searching && _searchBox.Text.Length == 0) return;
        _settingQuery = true;
        _searchBox.Text = "";
        _settingQuery = false;
        _query = "";
        _searchClear.Visibility = Visibility.Collapsed;
    }

    private static bool Matches(string text, string[] words) => SearchText.Matches(text, words);

    /// <summary>Builds each section and keeps the rows containing all query words, under the section heading.</summary>
    private void ShowSearch(bool keepScroll = false)
    {
        var words = SearchText.Words(_query);
        _title.Text = L.T("settings.search_title", ("query", _query));
        _rebuildPending = false;
        _ready = false;
        var result = new List<FrameworkElement>();
        var found = 0;
        for (var i = 0; i < _pages.Length; i++)
        {
            var page = _pages[i];
            var pageMatch = Matches(page.Title + " " + page.Hint, words);
            // "Site data" is slow to build and searches by itself: the general search only links to the section.
            if (page.Build == BuildSiteData)
            {
                if (!pageMatch) continue;
                result.Add(SearchSectionHeader(i));
                found++;
                continue;
            }
            var kept = new List<Item>();
            var items = BuildPageItems(i);
            var group = (Item?)null;
            var groupMatch = false;
            Item? groupShown = null;
            foreach (var item in items)
            {
                if (item.IsGroup)
                {
                    group = item;
                    groupMatch = Matches(item.Text, words);
                    continue;
                }
                if (!groupMatch && !Matches(item.Text, words)) continue;
                if (group != null && groupShown != group) { kept.Add(group); groupShown = group; }
                kept.Add(item);
            }
            if (kept.Count == 0 && !pageMatch) continue;
            // "Start page" is split into parts: open the one where the match was found.
            result.Add(SearchSectionHeader(i, kept.FirstOrDefault()?.El.Tag as string));
            result.AddRange(kept.Select(k => k.El));
            found += kept.Count(k => !k.IsGroup);
            if (kept.Count == 0) found++;
        }
        _hint.Text = found == 0 ? L.T("settings.search_nothing") : L.T("settings.search_found");
        Fill(result, keepScroll);
        _ready = true;
        UpdateNav();
    }

    private FrameworkElement SearchSectionHeader(int index, string? part = null)
    {
        var page = _pages[index];
        var accent = Look.Brush(Look.Accent);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(new FontIcon { Glyph = page.Icon, FontFamily = Look.IconFont, FontSize = 15, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = page.Title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = accent, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont });
        panel.Children.Add(new FontIcon { Glyph = "", FontFamily = Look.IconFont, FontSize = 11, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        var header = new HandGrid { Margin = new Thickness(0, 22, 0, 4), HorizontalAlignment = HorizontalAlignment.Left, Background = Look.Brush(Colors.Transparent) };
        header.Children.Add(panel);
        header.Tapped += (_, _) =>
        {
            ClearSearch();
            if (part != null) _startPart = part;
            _page = index;
            ShowPage(index);
        };
        return header;
    }

    /// <summary>
    /// The settings changed. <paramref name="page"/> is the control's section: search results hold controls from different
    /// sections, and the edge panel slides out as a preview only if the control is from its section.
    /// </summary>
    private void Notify(int? page = null)
    {
        if (!_ready) return;
        _tabSample?.Update(_settings);
        var preview = page is { } p ? _pages[p].PreviewEdge : !Searching && _pages[_page].PreviewEdge;
        Changed?.Invoke(_settings.Clone(), preview);
    }

    /// <summary>
    /// Everything on the page goes to default. What the program remembers itself and the page does not configure
    /// (sound, sites muted for good, popup sizes, import time, dismissed bookmark hint) stays, as in the WPF version.
    /// </summary>
    private void ResetAll()
    {
        var old = _settings;
        _settings = new UiSettings
        {
            MutedSites = new List<string>(old.MutedSites ?? new()),
            AppLinks = new List<string>(old.AppLinks),
            BookmarksHintHidden = old.BookmarksHintHidden,
            BookmarkLastImportUtc = old.BookmarkLastImportUtc,
            ExtProWidth = old.ExtProWidth, ExtProHeight = old.ExtProHeight,
            ExtCompactWidth = old.ExtCompactWidth, ExtCompactHeight = old.ExtCompactHeight,
            ExtSidePanelWidth = old.ExtSidePanelWidth,
            DownloadsWidth = old.DownloadsWidth, DownloadsHeight = old.DownloadsHeight,
            TileSize = old.TileSize,
            // Not null: sync would return "not chosen" to the previous choice.
            SpecialTabs = old.SpecialTabs == null ? null : SpecialTabStyle.Outline,
        };
        if (Searching) ShowSearch(); else ShowPage(_page);
        Notify();
    }

    // ───────────────────────────── building blocks ─────────────────────────────

    private void Add(FrameworkElement el, string text) => _cur.Add(new Item(el, text, false));

    private void Group(string text) =>
        _cur.Add(new Item(new TextBlock
        {
            Text = text.ToUpperInvariant(), FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Look.Brush(Look.Muted), Margin = new Thickness(4, 18, 0, 8), FontFamily = Look.UiFont,
        }, text, true));

    private void Note(string text) =>
        Add(new TextBlock
        {
            Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Look.Brush(Look.Muted),
            Margin = new Thickness(4, 2, 4, 10), FontFamily = Look.UiFont,
        }, text);

    private static TextBlock RowTitle(string text) => new()
    {
        Text = text, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        Foreground = Look.Brush(Look.Text), FontFamily = Look.UiFont,
    };

    private static TextBlock RowHint(string text) => new()
    {
        Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Look.Brush(Look.Muted),
        Margin = new Thickness(0, 3, 0, 0), FontFamily = Look.UiFont,
    };

    private static Border RowFrame(UIElement child, Thickness? padding = null) => new()
    {
        Background = Look.Brush(RowBg), BorderBrush = Look.Brush(Look.Line), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
        Padding = padding ?? new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 0, 6), Child = child,
    };

    /// <summary>Row: name and description on the left, control on the right. <paramref name="glyph"/>: an icon before the name, for a row that must be found without reading.</summary>
    private void Row(string title, string hint, FrameworkElement control, string extraSearch = "", string? glyph = null)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 220 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
        text.Children.Add(RowTitle(title));
        if (hint.Length > 0) text.Children.Add(RowHint(hint));
        if (glyph != null)
        {
            text.Margin = new Thickness(38, 0, 24, 0);
            grid.Children.Add(new FontIcon
            {
                Glyph = glyph, FontFamily = Look.IconFont, FontSize = 22, Foreground = Look.Brush(Look.Text),
                HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            });
        }
        grid.Children.Add(text);
        control.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(control, 1);
        grid.Children.Add(control);
        Add(RowFrame(grid), title + " " + hint + " " + extraSearch);
    }

    private FrameworkElement Button(string text, Action click, bool primary = false, double opacity = 1)
    {
        var b = DialogHost.ButtonOf(text, primary, click);
        b.Opacity = opacity;
        return b;
    }

    private void ButtonRow(string title, string hint, string button, Action click, bool dimmed = false) =>
        Row(title, hint, Button(button, click, opacity: dimmed ? 0.4 : 1), button);

    private static StackPanel Line(params FrameworkElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    /// <summary>Input field in the program's style (background #121212, border, accent on focus).</summary>
    internal static TextBox Box(string text, double width = double.NaN, bool readOnly = false)
    {
        var box = new TextBox
        {
            Text = text, FontSize = 13, Padding = new Thickness(8, 6, 8, 6), IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            VerticalAlignment = VerticalAlignment.Center, IsReadOnly = readOnly, CornerRadius = new CornerRadius(6), FontFamily = Look.UiFont,
            SelectionHighlightColor = Look.Brush(Look.SelectionColor),
            SelectionHighlightColorWhenNotFocused = Look.Brush(Look.SelectionColor),
        };
        if (!double.IsNaN(width)) box.Width = width;
        var fill = Look.Brush(Color.FromArgb(255, 0x11, 0x11, 0x11));
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            box.Resources["TextControlBackground" + state] = fill;
            box.Resources["TextControlBorderBrush" + state] = Look.Brush(state == "Focused" ? Look.Accent : Look.Line);
            box.Resources["TextControlForeground" + state] = Look.Brush(Look.Text);
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1);
        return box;
    }

    /// <summary>Option row ("chip"): the selected one has the accent color.</summary>
    private void Chips<T>(string title, string hint, T current, Action<T> set, params (T Value, string Text)[] options)
        where T : notnull
    {
        var page = _buildPage;
        var panel = ChipPanel(current, v => { set(v); Notify(page); }, options);
        Row(title, hint, panel, string.Join(" ", options.Select(o => o.Text)));
    }

    /// <summary>The options of <see cref="Chips"/> alone, without a row.</summary>
    private static WrapPanel ChipPanel<T>(T current, Action<T> set, params (T Value, string Text)[] options)
        where T : notnull
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 420 };
        var chips = new List<(T Value, Border Face, TextBlock Label)>();
        void Mark(T value)
        {
            foreach (var (v, face, label) in chips)
            {
                var on = EqualityComparer<T>.Default.Equals(v, value);
                face.Background = Look.Brush(on ? Look.Accent : Color.FromArgb(255, 0x20, 0x20, 0x20));
                face.BorderBrush = Look.Brush(on ? Look.Accent : Look.Line2);
                label.Foreground = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Look.Text);
                label.FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            }
        }
        foreach (var (value, text) in options)
        {
            var label = new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont };
            var face = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(13, 6, 13, 7), Child = label };
            var hover = new Border { CornerRadius = new CornerRadius(8), Background = Look.Brush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), IsHitTestVisible = false };
            var cell = new HandGrid { Margin = new Thickness(0, 2, 6, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(face);
            cell.Children.Add(hover);
            Motion.AttachHover(cell, hover);
            Motion.AttachPress(face);
            var captured = value;
            cell.Tapped += (_, _) =>
            {
                Mark(captured);
                set(captured);
            };
            chips.Add((value, face, label));
            panel.Children.Add(cell);
        }
        Mark(current);
        return panel;
    }

    private void Switch(string title, string hint, bool value, Action<bool> set)
    {
        var page = _buildPage;
        var track = new Border { Width = 42, Height = 24, CornerRadius = new CornerRadius(12) };
        var knob = new Ellipse { Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var holder = new HandGrid { Width = 42, Height = 24, Background = Look.Brush(Colors.Transparent) };
        holder.Children.Add(track);
        holder.Children.Add(knob);
        var on = value;
        void Paint(bool animate)
        {
            track.Background = Look.Brush(on ? Look.Accent : Look.CardHover);
            knob.Fill = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Color.FromArgb(255, 0x9B, 0x9B, 0xA8));
            var to = new Vector3(on ? 22 : 4, 0, 0);
            if (animate) Motion.Translate(knob, to, Motion.HoverIn);
            else Motion.SetTranslation(knob, to);
        }
        Paint(false);
        holder.Tapped += (_, _) =>
        {
            on = !on;
            Paint(true);
            set(on);
            Notify(page);
        };
        Row(title, hint, holder);
    }

    private void Slider(string title, string hint, double min, double max, double step, double value, Action<double> set, Func<double, string> format)
    {
        var page = _buildPage;
        var grid = new Grid { Width = 320 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        var slider = new Microsoft.UI.Xaml.Controls.Slider
        {
            Minimum = min, Maximum = max, StepFrequency = step, SnapsTo = Microsoft.UI.Xaml.Controls.Primitives.SliderSnapsTo.StepValues,
            Value = Math.Clamp(value, min, max), VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = false,
        };
        slider.Resources["SliderTrackValueFill"] = Look.Brush(Look.Accent);
        slider.Resources["SliderTrackValueFillPointerOver"] = Look.Brush(Look.Accent);
        slider.Resources["SliderTrackValueFillPressed"] = Look.Brush(Look.Accent);
        slider.Resources["SliderTrackFill"] = Look.Brush(Look.CardHover);
        slider.Resources["SliderTrackFillPointerOver"] = Look.Brush(Look.CardHover);
        slider.Resources["SliderTrackFillPressed"] = Look.Brush(Look.CardHover);
        slider.Resources["SliderThumbBackground"] = Look.Brush(Look.Accent);
        slider.Resources["SliderThumbBackgroundPointerOver"] = Look.Brush(Look.Accent);
        slider.Resources["SliderThumbBackgroundPressed"] = Look.Brush(Look.Accent);
        var box = new TextBox
        {
            FontSize = 13, BorderThickness = new Thickness(0, 0, 0, 1), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right, MinWidth = 40, Padding = new Thickness(2, 2, 0, 2), Text = format(slider.Value), FontFamily = Look.UiFont,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        Look.BareTextBox(box);
        SetColumn(box, 1);
        Tip(box, L.T("settings.number_tip"));
        var editing = false;
        box.GotFocus += (_, _) =>
        {
            editing = true;
            box.Text = slider.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            DispatcherQueue.TryEnqueue(() => box.SelectAll());
        };
        void Commit()
        {
            if (!editing) return;
            editing = false;
            var raw = new string(box.Text.Trim().Replace(',', '.').TakeWhile(c => char.IsDigit(c) || c is '.' or '-').ToArray());
            if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                slider.Value = Math.Clamp(v, min, max);
            box.Text = format(slider.Value);
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { Commit(); slider.Focus(FocusState.Programmatic); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { editing = false; box.Text = format(slider.Value); slider.Focus(FocusState.Programmatic); e.Handled = true; }
        };
        slider.ValueChanged += (_, e) =>
        {
            if (!editing) box.Text = format(e.NewValue);
            set(e.NewValue);
            Notify(page);
        };
        grid.Children.Add(slider);
        grid.Children.Add(box);
        Row(title, hint, grid);
    }

    private void ColorRow(string title, string hint, string[] presets, Func<string> get, Action<string> set)
    {
        var page = _buildPage;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var swatches = new WrapPanel { MaxWidth = 340 };
        var hex = Box(get(), 92);
        hex.Padding = new Thickness(6, 4, 6, 4);
        ToolTipService.SetToolTip(hex, null);
        Tip(hex, L.T("settings.color_hex_tip"));
        var rings = new List<(string Color, Border Ring)>();
        // The "custom color" cell: a rainbow with a palette icon, and when a non-preset color is chosen, that color in an accent border.
        var customFace = new Border { CornerRadius = new CornerRadius(5), BorderBrush = Look.Brush(Color.FromArgb(0x44, 255, 255, 255)), BorderThickness = new Thickness(1) };
        var customGlyph = new FontIcon { Glyph = "\uE790", FontFamily = Look.IconFont, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var customInner = new Grid();
        customInner.Children.Add(customFace);
        customInner.Children.Add(customGlyph);
        var customRing = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2), Padding = new Thickness(2), Child = customInner,
        };
        void Mark()
        {
            var cur = get();
            var inPresets = false;
            foreach (var (c, ring) in rings)
            {
                var on = string.Equals(c, cur, StringComparison.OrdinalIgnoreCase);
                inPresets |= on;
                ring.BorderBrush = Look.Brush(on ? Look.Accent : Colors.Transparent);
            }
            customRing.BorderBrush = Look.Brush(inPresets ? Colors.Transparent : Look.Accent);
            if (inPresets)
            {
                customFace.Background = Rainbow();
                customGlyph.Foreground = Look.Brush(Colors.White);
            }
            else
            {
                var c = ColorText.Parse(cur, Colors.Black);
                customFace.Background = Look.Brush(c);
                customGlyph.Foreground = Look.Brush(0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 150 ? Colors.Black : Colors.White);
            }
        }
        foreach (var c in presets)
        {
            var color = ColorText.Parse(c, Colors.Black);
            var ring = new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2), Padding = new Thickness(2),
                Child = new Border { CornerRadius = new CornerRadius(5), Background = Look.Brush(color), BorderBrush = Look.Brush(Color.FromArgb(0x44, 255, 255, 255)), BorderThickness = new Thickness(1) },
            };
            var cell = new HandGrid { Margin = new Thickness(0, 2, 5, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(ring);
            var captured = c;
            cell.Tapped += (_, _) =>
            {
                set(captured);
                hex.Text = captured;
                Mark();
                Notify(page);
            };
            rings.Add((c, ring));
            swatches.Children.Add(cell);
        }
        var customCell = new HandGrid { Margin = new Thickness(0, 2, 5, 2), Background = Look.Brush(Colors.Transparent) };
        customCell.Children.Add(customRing);
        Tip(customCell, L.T("settings.color_custom_tip"));
        customCell.Tapped += (_, e) =>
        {
            e.Handled = true;
            Hint.HideNow();
            ShowPalette(customCell, get(), presets.Any(p => p.Trim().Length == 9) || get().Trim().Length == 9, v =>
            {
                if (string.Equals(v, get(), StringComparison.OrdinalIgnoreCase)) return;
                set(v);
                hex.Text = v;
                Mark();
                Notify(page);
            });
        };
        swatches.Children.Add(customCell);
        Mark();
        hex.TextChanged += (_, _) =>
        {
            var t = hex.Text.Trim();
            if (!t.StartsWith('#')) t = "#" + t;
            if (t.Length is not (7 or 9) || !t.Skip(1).All(Uri.IsHexDigit)) return;
            if (string.Equals(t, get(), StringComparison.OrdinalIgnoreCase)) return;
            set(t.ToUpperInvariant());
            Mark();
            Notify(page);
        };
        row.Children.Add(swatches);
        row.Children.Add(hex);
        Row(title, hint, row, get()); // search also finds by the color itself (#…)
    }

    /// <summary>Rainbow for the "custom color" cell.</summary>
    private static LinearGradientBrush Rainbow()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        Color[] stops =
        [
            Color.FromArgb(255, 0xFF, 0x4D, 0x4D), Color.FromArgb(255, 0xFF, 0xC1, 0x3B), Color.FromArgb(255, 0x5C, 0xD6, 0x5C),
            Color.FromArgb(255, 0x3B, 0xB8, 0xFF), Color.FromArgb(255, 0x9B, 0x5C, 0xFF), Color.FromArgb(255, 0xFF, 0x4D, 0xC4),
        ];
        for (var i = 0; i < stops.Length; i++) b.GradientStops.Add(new GradientStop { Color = stops[i], Offset = i / (double)(stops.Length - 1) });
        return b;
    }

    /// <summary>
    /// Palette (WinUI ColorPicker: hue and brightness field, slider, opacity when <paramref name="alpha"/>) in a small window by the cell.
    /// The color applies at once while dragging, but at most once per 60 ms: every change rebuilds the browser window.
    /// </summary>
    private void ShowPalette(FrameworkElement target, string current, bool alpha, Action<string> apply)
    {
        var picker = new ColorPicker
        {
            Color = ColorText.Parse(current, Look.Accent),
            ColorSpectrumShape = ColorSpectrumShape.Box,
            IsAlphaEnabled = alpha, IsAlphaSliderVisible = alpha, IsAlphaTextInputVisible = false,
            IsColorPreviewVisible = true, IsColorSliderVisible = true, IsColorChannelTextInputVisible = false,
            IsHexInputVisible = false, IsMoreButtonVisible = false,
            Width = 300,
        };
        var body = new StackPanel { Margin = new Thickness(16, 16, 16, 14), Spacing = 12, RequestedTheme = ElementTheme.Dark };
        body.Children.Add(picker);

        string pending = "";
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(60);
        timer.IsRepeating = false;
        void Flush()
        {
            timer.Stop();
            if (pending.Length == 0) return;
            var v = pending;
            pending = "";
            apply(v);
        }
        timer.Tick += (_, _) => Flush();
        picker.ColorChanged += (_, e) =>
        {
            var c = e.NewColor;
            pending = alpha && c.A != 255 ? $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}" : $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (!timer.IsRunning) timer.Start();
        };

        var flyout = new Flyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight,
            AreOpenCloseAnimationsEnabled = false, ShouldConstrainToRootBounds = false, Content = body,
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(DialogHost.ButtonOf(L.T("common.cancel"), false, () =>
        {
            timer.Stop();
            pending = "";
            apply(current);
            flyout.Hide();
        }));
        buttons.Children.Add(DialogHost.ButtonOf(L.T("common.done"), true, () => flyout.Hide()));
        body.Children.Add(buttons);

        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 1000d));
        style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, 1000d));
        style.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
        Glass.Dress(flyout, style, Color.FromArgb(255, 0x1A, 0x1A, 0x1A), Look.Line2, 12, new Thickness(0));
        flyout.Closed += (_, _) => Flush();
        flyout.ShowAt(target);
    }

    /// <summary>Text field: Enter or leaving it applies (if <paramref name="commit"/> accepted the value), Esc cancels.</summary>
    private void TextField(string title, string hint, string value, string reset, Func<string, bool> commit, string placeholder = "")
    {
        var page = _buildPage;
        var box = Box(value, 300);
        box.PlaceholderText = placeholder;
        var current = value;
        void Paint(bool ok)
        {
            box.Resources["TextControlBorderBrush"] = Look.Brush(ok ? Look.Line : Color.FromArgb(255, 0xE5, 0x48, 0x4D));
            box.Resources["TextControlBorderBrushPointerOver"] = box.Resources["TextControlBorderBrush"];
        }
        void Apply()
        {
            if (box.Text.Trim() == current) return;
            if (commit(box.Text.Trim()))
            {
                current = box.Text = UrlUtil.TryNormalizeSite(box.Text.Trim()) ?? box.Text.Trim();
                Paint(true);
                Notify(page);
            }
            else Paint(false);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { Apply(); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { box.Text = current; Paint(true); e.Handled = true; }
        };
        box.LostFocus += (_, _) => Apply();
        Row(title, hint, Line(box, Button(L.T("common.by_default"), () => { box.Text = reset; Apply(); })), value + " " + L.T("common.by_default")); // by the entered value too
    }

    /// <summary>"Press a shortcut" field: remembers a combination with Ctrl or Alt.</summary>
    private void HotkeyRow(string title, string hint, string value, string reset, Action<string> set)
    {
        var box = Box(value, 180, readOnly: true);
        var current = value;
        box.GotFocus += (_, _) => box.Text = L.T("settings.hotkey.press");
        Tip(box, L.T("settings.hotkey.tip"));
        box.LostFocus += (_, _) => box.Text = current;
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            if (e.Key == VirtualKey.Escape) { Focus(FocusState.Programmatic); return; }
            if (e.Key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or VirtualKey.LeftControl or VirtualKey.RightControl
                or VirtualKey.LeftShift or VirtualKey.RightShift or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.LeftWindows or VirtualKey.RightWindows) return;
            bool Down(VirtualKey k) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var parts = new List<string>();
            if (Down(VirtualKey.Control)) parts.Add("Ctrl");
            if (Down(VirtualKey.Menu)) parts.Add("Alt");
            if (Down(VirtualKey.Shift)) parts.Add("Shift");
            if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) parts.Add("Win");
            if (!parts.Contains("Ctrl") && !parts.Contains("Alt")) { box.Text = L.T("settings.hotkey.needs_modifier"); return; }
            // Only keys that the page script also recognizes (letters, digits, F1–F12): signs like "," would be recorded as "Alt+188"
            // and would not work in the page.
            string? key = e.Key switch
            {
                >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((int)(e.Key - VirtualKey.Number0)).ToString(),
                >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => ((int)(e.Key - VirtualKey.NumberPad0)).ToString(),
                >= VirtualKey.A and <= VirtualKey.Z => e.Key.ToString(),
                >= VirtualKey.F1 and <= VirtualKey.F12 => e.Key.ToString(),
                _ => null,
            };
            if (key == null) { box.Text = L.T("settings.hotkey.wrong_key"); return; }
            parts.Add(key);
            current = string.Join("+", parts);
            set(current);
            Focus(FocusState.Programmatic);
        };
        Row(title, hint, Line(box, Button(L.T("common.by_default"), () => { current = reset; box.Text = reset; set(reset); })), value + " " + L.T("common.by_default"));
    }

    /// <summary>Small icon button in a list row (up, down, more…).</summary>
    private static Grid SmallIcon(string glyph, string tip, Action click, bool enabled = true)
    {
        var b = Look.IconButton(glyph, 32, 30, 12, tip, click);
        if (!enabled) Look.SetEnabled(b, false);
        return b;
    }

    /// <summary>List row: icon on the left, name and description, buttons on the right. The name is editable on click.</summary>
    /// <param name="renameStarter">Receives the "start renaming" action, for the "Rename" item in the row menu.</param>
    private FrameworkElement ListRow(FrameworkElement icon, string title, string hint, Action<string>? rename, FrameworkElement buttons, string nameForEdit,
        Action<Action>? renameStarter = null)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        icon.Margin = new Thickness(0, 0, 14, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = RowTitle(title);
        // A renamable name has an "I" cursor and a tooltip, as in the WPF version.
        FrameworkElement shown = name;
        if (rename != null)
        {
            var holder = new CursorGrid(Microsoft.UI.Input.InputSystemCursorShape.IBeam) { HorizontalAlignment = HorizontalAlignment.Left };
            holder.Children.Add(name);
            Tip(holder, L.T("settings.rename_tip"));
            shown = holder;
        }
        text.Children.Add(shown);
        text.Children.Add(new TextBlock
        {
            Text = hint, FontSize = 12.5, Foreground = Look.Brush(Look.Muted), Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = Look.UiFont,
        });
        if (rename != null)
        {
            shown.PointerReleased += (_, _) => StartRename(text, shown, name, nameForEdit, rename);
            ToolTipService.SetToolTip(name, null);
            renameStarter?.Invoke(() => StartRename(text, shown, name, nameForEdit, rename));
        }
        SetColumn(text, 1);
        grid.Children.Add(text);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(buttons, 2);
        grid.Children.Add(buttons);
        return RowFrame(grid, new Thickness(16, 10, 10, 10));
    }

    /// <summary>Inline renaming: Enter or leaving the field saves, Esc cancels.</summary>
    private void StartRename(StackPanel text, FrameworkElement shown, TextBlock title, string value, Action<string> save)
    {
        if (text.Children.OfType<TextBox>().Any()) return;
        Hint.HideNow();
        var box = Box(value, 260);
        box.FontSize = 14;
        box.HorizontalAlignment = HorizontalAlignment.Left;
        var index = text.Children.IndexOf(shown);
        text.Children.RemoveAt(index);
        text.Children.Insert(index, box);
        var done = false;
        void Finish(bool ok)
        {
            if (done) return;
            done = true;
            var name = box.Text.Trim();
            if (ok && name.Length > 0 && name != value) { save(name); title.Text = name; }
            text.Children.Remove(box);
            text.Children.Insert(index, shown);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { Finish(true); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { Finish(false); e.Handled = true; }
        };
        box.LostFocus += (_, _) => Finish(true);
        DispatcherQueue.TryEnqueue(() => { box.Focus(FocusState.Programmatic); box.SelectAll(); });
    }

    private static FrameworkElement Spacer() => new Border { Width = 1, Height = 1 };

    /// <summary>The program's tooltip on an element (as for window buttons).</summary>
    private void Tip(FrameworkElement e, string text)
    {
        if (Host?.Owner is { } owner) Hint.Attach(e, text, owner);
    }
}
