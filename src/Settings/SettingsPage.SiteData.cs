using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// The "Site data" page (chrome://settings/siteData): search by site, what and how much is stored, cookies and storage
/// of each site, deletion one by one and of checked ones. Data of the current profile (SiteDataService).
/// Port of SettingsView.SiteData of the WPF version. Not part of the general settings search (slow to build and searches itself).
/// </summary>
public sealed partial class SettingsPage
{
    private const int SitePage = 150;
    private static readonly Color Danger = Color.FromArgb(255, 0xFF, 0x8A, 0x8A);

    private List<SiteData>? _siteData;
    private CoreWebView2? _siteView;
    private string _siteFilter = "";
    private bool _siteBySize = true;
    private int _siteShown = SitePage;
    private bool _siteLoading;
    private readonly HashSet<string> _siteChecked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _siteExpanded = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Saved icons by site; a site without one shows its first letter.</summary>
    private Dictionary<string, ImageSource> _siteIcons = new(StringComparer.OrdinalIgnoreCase);

    private StackPanel? _siteList;
    private TextBlock? _siteStatus;
    private Tick? _siteAll;
    private FrameworkElement? _siteDeleteSelected;

    /// <summary>Check box square (selected, not selected, partly selected).</summary>
    private sealed class Tick : HandGrid
    {
        private readonly Border _box = new() { Width = 18, Height = 18, CornerRadius = new CornerRadius(5), BorderThickness = new Thickness(1) };
        private readonly FontIcon _mark = new() { FontFamily = Look.IconFont, FontSize = 11, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        private bool? _state;

        public Tick(bool? state, Action click)
        {
            Width = Height = 26;
            Background = Look.Brush(Colors.Transparent);
            Children.Add(_box);
            Children.Add(_mark);
            _box.HorizontalAlignment = HorizontalAlignment.Center;
            _box.VerticalAlignment = VerticalAlignment.Center;
            Set(state);
            Tapped += (_, e) => { e.Handled = true; click(); };
        }

        public void Set(bool? state)
        {
            _state = state;
            _box.Background = Look.Brush(state == false ? Color.FromArgb(255, 0x12, 0x12, 0x12) : Look.Accent);
            _box.BorderBrush = Look.Brush(state == false ? Look.Line2 : Look.Accent);
            _mark.Glyph = state == true ? "" : state == null ? "" : "";
            _mark.Foreground = Look.Brush(Color.FromArgb(255, 0x1A, 0x10, 0x16));
        }

        public bool? State => _state;
    }

    private void BuildSiteData()
    {
        // Search, sorting, refresh.
        var bar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var search = Box(_siteFilter);
        search.PlaceholderText = L.T("settings.site_data.search_placeholder");
        search.Height = 38;
        search.TextChanged += (_, _) =>
        {
            _siteFilter = search.Text.Trim();
            _siteShown = SitePage;
            RenderSites();
        };
        bar.Children.Add(search);

        var sort = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        var chips = new List<(bool BySize, Border Face, TextBlock Label)>();
        void Mark()
        {
            foreach (var (bySize, face, label) in chips)
            {
                var on = bySize == _siteBySize;
                face.Background = Look.Brush(on ? Look.Accent : Color.FromArgb(255, 0x20, 0x20, 0x20));
                face.BorderBrush = Look.Brush(on ? Look.Accent : Look.Line2);
                label.Foreground = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Look.Text);
            }
        }
        foreach (var (bySize, title) in new[] { (true, L.T("settings.site_data.by_size")), (false, L.T("settings.site_data.by_name")) })
        {
            var label = new TextBlock { Text = title, FontSize = 12.5, FontFamily = Look.UiFont, Margin = new Thickness(12, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
            var face = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Child = label, Height = 32 };
            var cell = new HandGrid { Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(face);
            cell.Tapped += (_, _) => { _siteBySize = bySize; Mark(); RenderSites(); };
            chips.Add((bySize, face, label));
            sort.Children.Add(cell);
        }
        Mark();
        SetColumn(sort, 1);
        bar.Children.Add(sort);

        var refresh = Look.IconButton("", 34, 34, 13, L.T("settings.site_data.reload_list"), () => _ = LoadSitesAsync());
        refresh.Margin = new Thickness(6, 0, 0, 0);
        SetColumn(refresh, 2);
        bar.Children.Add(refresh);
        Add(bar, "");

        // Select all, total, delete selected.
        var actions = new Grid { Margin = new Thickness(4, 0, 0, 10) };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var all = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        _siteAll = new Tick(false, () =>
        {
            var visible = FilteredSites().Select(s => s.Site).ToList();
            var check = !visible.All(_siteChecked.Contains);
            foreach (var site in visible) { if (check) _siteChecked.Add(site); else _siteChecked.Remove(site); }
            RenderSites();
        });
        all.Children.Add(_siteAll);
        all.Children.Add(new TextBlock { Text = L.T("settings.site_data.select_all"), FontSize = 13, Foreground = Look.Brush(Look.Text), VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont });
        actions.Children.Add(all);
        _siteStatus = new TextBlock
        {
            FontSize = 12.5, Foreground = Look.Brush(Look.Muted), Margin = new Thickness(18, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Look.UiFont,
        };
        SetColumn(_siteStatus, 1);
        actions.Children.Add(_siteStatus);
        _siteDeleteSelected = ConfirmButton(L.T("settings.site_data.delete_selected"), () => L.T("settings.site_data.delete_selected_question", ("count", _siteChecked.Count)), DeleteSelectedAsync);
        SetColumn(_siteDeleteSelected, 2);
        actions.Children.Add(_siteDeleteSelected);
        Add(actions, "");

        _siteList = new StackPanel();
        Add(_siteList, "");
        Note(L.T("settings.site_data.about_note"));

        RenderSites();
        _ = LoadSitesAsync();
    }

    /// <summary>In-place double confirmation: the first click turns the label into a question, the second (within 4 seconds) executes.</summary>
    private FrameworkElement ConfirmButton(string text, Func<string> question, Func<Task> action, double fontSize = 13)
    {
        FrameworkElement button = null!;
        TextBlock label = null!;
        var armed = false;
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromSeconds(4);
        timer.IsRepeating = false;
        void Disarm()
        {
            timer.Stop();
            armed = false;
            label.Text = text;
            label.Foreground = Look.Brush(Look.Text);
        }
        timer.Tick += (_, _) => Disarm();
        button = DialogHost.ButtonOf(text, false, async () =>
        {
            if (!armed)
            {
                armed = true;
                label.Text = question();
                label.Foreground = Look.Brush(Danger);
                timer.Start();
                return;
            }
            Disarm();
            await action();
        });
        label = DialogHost.LabelOf(button);
        label.FontSize = fontSize;
        return button;
    }

    private bool SitePageVisible => _siteList != null && _siteList.XamlRoot != null;

    private async Task LoadSitesAsync()
    {
        if (_siteLoading || Host == null) return;
        _siteLoading = true;
        SetSiteStatus(_siteData == null ? L.T("settings.site_data.collecting") : L.T("settings.site_data.refreshing"));
        try
        {
            _siteView = await Host.SiteDataViewAsync();
            if (_siteView == null) { SetSiteStatus(L.T("settings.site_data.engine_not_started")); return; }
            _siteData = await SiteDataService.LoadAsync(_siteView);
            _siteChecked.IntersectWith(_siteData.Select(s => s.Site));
            _siteIcons = await SavedIconsAsync(Host.Files, _siteData.Select(s => s.Site).ToList());
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            SetSiteStatus(L.T("settings.site_data.read_failed", ("error", ex.Message)));
            return;
        }
        finally { _siteLoading = false; }
        RenderSites();
    }

    /// <summary>Only icons that are already saved: asking the sites themselves would contact trackers the user never opened.</summary>
    private static async Task<Dictionary<string, ImageSource>> SavedIconsAsync(ProfileFiles? files, List<string> sites)
    {
        var icons = new Dictionary<string, ImageSource>(StringComparer.OrdinalIgnoreCase);
        if (files == null) return icons;
        try
        {
            var found = await Task.Run(() =>
            {
                var hosts = TabIcons.Hosts(files);
                return sites.Select(s => (Site: s, Host: SiteIcons.HostFor(s, hosts) ?? SiteIcons.HostFor(SiteDataService.SiteOf(s), hosts))).Where(x => x.Host != null).ToList();
            });
            foreach (var (site, host) in found)
                if (await TabIcons.LoadAsync(files, "https://" + host) is { } icon) icons[site] = icon;
        }
        catch (Exception ex) { Journal.Log(ex); }
        return icons;
    }

    private void SetSiteStatus(string text)
    {
        if (_siteStatus != null && SitePageVisible) _siteStatus.Text = text;
    }

    private IEnumerable<SiteData> FilteredSites()
    {
        if (_siteData == null) return [];
        var f = _siteFilter;
        var list = f.Length == 0 ? _siteData : _siteData.Where(s =>
            s.Site.Contains(f, StringComparison.OrdinalIgnoreCase)
            || s.Storages.Any(x => x.Origin.Contains(f, StringComparison.OrdinalIgnoreCase))
            || s.Cookies.Any(c => c.Domain.Contains(f, StringComparison.OrdinalIgnoreCase) || c.Name.Contains(f, StringComparison.OrdinalIgnoreCase)));
        return _siteBySize
            ? list.OrderByDescending(s => s.Size).ThenBy(s => s.Site, StringComparer.OrdinalIgnoreCase)
            : list.OrderBy(s => s.Site, StringComparer.OrdinalIgnoreCase);
    }

    private void RenderSites()
    {
        if (_siteList == null) return;
        _siteList.Children.Clear();
        var filtered = FilteredSites().ToList();

        if (_siteData != null)
        {
            var total = _siteData.Sum(s => s.Size);
            var text = L.T("settings.site_data.sites_count", ("count", _siteData.Count)) + " · " + SiteDataService.FormatSize(total);
            if (_siteFilter.Length > 0) text += " · " + L.T("settings.site_data.found", ("count", filtered.Count));
            if (_siteChecked.Count > 0) text += " · " + L.T("settings.site_data.selected", ("count", _siteChecked.Count));
            if (!_siteLoading) SetSiteStatus(text);
        }

        if (_siteAll != null)
        {
            var all = filtered.Count > 0 && filtered.All(s => _siteChecked.Contains(s.Site));
            var some = filtered.Any(s => _siteChecked.Contains(s.Site));
            _siteAll.Set(all ? true : some ? null : false);
        }
        if (_siteDeleteSelected != null)
        {
            _siteDeleteSelected.IsHitTestVisible = _siteChecked.Count > 0;
            _siteDeleteSelected.Opacity = _siteChecked.Count > 0 ? 1 : 0.4;
        }

        if (_siteData != null && filtered.Count == 0)
            _siteList.Children.Add(new TextBlock
            {
                Text = _siteFilter.Length > 0 ? L.T("common.nothing_found_period") : L.T("settings.site_data.empty"),
                FontSize = 12.5, Foreground = Look.Brush(Look.Muted), Margin = new Thickness(4, 6, 0, 6), FontFamily = Look.UiFont,
            });

        foreach (var site in filtered.Take(_siteShown)) _siteList.Children.Add(SiteRow(site));
        if (filtered.Count > _siteShown)
        {
            var more = DialogHost.ButtonOf(L.T("settings.site_data.show_more", ("count", filtered.Count - _siteShown)), false, () => { _siteShown += SitePage; RenderSites(); });
            more.HorizontalAlignment = HorizontalAlignment.Center;
            more.Margin = new Thickness(0, 6, 0, 6);
            _siteList.Children.Add(more);
        }
    }

    private static TextBlock Line(string text, double size, Color color, bool bold = false) => new()
    {
        Text = text, FontSize = size, Foreground = Look.Brush(color), FontFamily = Look.UiFont, VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
    };

    /// <summary>A site's saved icon, otherwise its first letter in a circle.</summary>
    private static FrameworkElement SitePicture(string site, Dictionary<string, ImageSource> icons) => icons.TryGetValue(site, out var icon)
        ? new Image { Width = 24, Height = 24, Margin = new Thickness(2, 0, 14, 0), Source = icon, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center }
        : new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Look.Brush(Look.CardHover), Margin = new Thickness(0, 0, 12, 0),
            Child = new TextBlock
            {
                Text = site.Length > 0 ? char.ToUpperInvariant(site[0]).ToString() : "?", Foreground = Look.Brush(Look.Text),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                FontFamily = Look.UiFont,
            },
        };

    private FrameworkElement SiteRow(SiteData site)
    {
        var expanded = _siteExpanded.Contains(site.Site);
        var root = new StackPanel();

        var head = new HandGrid { Background = Look.Brush(Colors.Transparent) };
        for (var i = 0; i < 6; i++)
            head.ColumnDefinitions.Add(new ColumnDefinition { Width = i == 2 ? new GridLength(1, GridUnitType.Star) : GridLength.Auto });

        var check = new Tick(_siteChecked.Contains(site.Site), () =>
        {
            if (!_siteChecked.Remove(site.Site)) _siteChecked.Add(site.Site);
            RenderSites();
        }) { Margin = new Thickness(0, 0, 8, 0) };
        head.Children.Add(check);

        var picture = SitePicture(site.Site, _siteIcons);
        SetColumn(picture, 1);
        head.Children.Add(picture);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(Line(site.Site, 13.5, Look.Text, bold: true));
        var summary = Line(SiteSummary(site), 12, Look.Muted);
        summary.Margin = new Thickness(0, 1, 0, 0);
        text.Children.Add(summary);
        SetColumn(text, 2);
        head.Children.Add(text);

        var size = Line(SiteDataService.FormatSize(site.Size), 12.5, Look.Muted);
        size.Margin = new Thickness(12, 0, 8, 0);
        SetColumn(size, 3);
        head.Children.Add(size);

        var chevron = new FontIcon
        {
            Glyph = expanded ? "" : "", FontFamily = Look.IconFont, FontSize = 11, Foreground = Look.Brush(Look.Muted),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 10, 0),
        };
        SetColumn(chevron, 4);
        head.Children.Add(chevron);

        var delete = ConfirmButton(L.T("common.delete"), () => L.T("settings.site_data.delete_sure"), async () =>
        {
            if (_siteView == null) return;
            await SiteDataService.DeleteSiteAsync(_siteView, site);
            _siteData?.Remove(site);
            _siteChecked.Remove(site.Site);
            RenderSites();
        }, 12.5);
        delete.Height = 30;
        delete.MinWidth = 70;
        SetColumn(delete, 5);
        head.Children.Add(delete);

        // A click on the row (not on the check box or a button) expands the details.
        head.Tapped += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && (IsInside(d, check) || IsInside(d, delete))) return;
            if (!_siteExpanded.Remove(site.Site)) _siteExpanded.Add(site.Site);
            RenderSites();
        };
        root.Children.Add(head);

        if (expanded) root.Children.Add(SiteDetails(site));
        return RowFrame(root, new Thickness(14, 10, 12, 10));
    }

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (var e = element; e != null; e = VisualTreeHelper.GetParent(e))
            if (e == container) return true;
        return false;
    }

    private static string SiteSummary(SiteData site)
    {
        var parts = new List<string>();
        if (site.Cookies.Count > 0) parts.Add($"{site.Cookies.Count} cookie");
        var kinds = site.Storages.SelectMany(s => s.Parts.Select(p => p.Type)).Distinct().Select(SiteDataService.TypeName).ToList();
        if (site.Storages.Any(s => s.LocalStorage)) kinds.Insert(0, L.T("settings.site_data.local_storage_kind"));
        if (kinds.Count > 0) parts.Add(string.Join(", ", kinds));
        var hosts = site.Cookies.Select(c => c.Domain.TrimStart('.')).Concat(site.Storages.Select(s => new Uri(s.Origin).Host))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (hosts > 1) parts.Add(L.T("settings.site_data.addresses_count", ("count", hosts)));
        return parts.Count > 0 ? string.Join(" · ", parts) : L.T("settings.site_data.site_empty");
    }

    private FrameworkElement SiteDetails(SiteData site)
    {
        var panel = new StackPanel { Margin = new Thickness(34, 10, 0, 2) };

        if (site.Storages.Count > 0)
        {
            panel.Children.Add(DetailHeader(L.T("settings.site_data.storages_header"), null, null));
            foreach (var storage in site.Storages)
            {
                var block = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
                block.Children.Add(DetailLine(storage.Origin, SiteDataService.FormatSize(storage.Usage), bold: true,
                    L.T("settings.site_data.clear_address"), () => ClearStorageAsync(site, storage, "all")));
                if (storage.LocalStorage)
                    block.Children.Add(DetailLine("    " + SiteDataService.TypeName("local_storage"), L.T("settings.site_data.has_entries"), bold: false,
                        L.T("settings.site_data.clear_local_storage"), () => ClearStorageAsync(site, storage, "local_storage")));
                foreach (var (type, usage) in storage.Parts)
                    block.Children.Add(DetailLine("    " + SiteDataService.TypeName(type), SiteDataService.FormatSize(usage), bold: false,
                        L.T("settings.site_data.clear_storage", ("name", SiteDataService.TypeName(type))), () => ClearStorageAsync(site, storage, type)));
                panel.Children.Add(block);
            }
        }

        if (site.Cookies.Count > 0)
        {
            panel.Children.Add(DetailHeader($"COOKIE ({site.Cookies.Count})", L.T("settings.site_data.delete_all_cookies"), () =>
            {
                if (_siteView == null) return;
                foreach (var c in site.Cookies) SiteDataService.DeleteCookie(_siteView, c);
                site.Cookies.Clear();
                DropIfEmpty(site);
                RenderSites();
            }));
            foreach (var cookie in site.Cookies) panel.Children.Add(CookieLine(site, cookie));
        }
        return panel;
    }

    private static FrameworkElement DetailHeader(string title, string? action, Action? click)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 4) };
        grid.Children.Add(new TextBlock
        {
            Text = title, FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Look.Brush(Look.Muted),
            VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        });
        if (action != null && click != null)
        {
            var link = new HandGrid { HorizontalAlignment = HorizontalAlignment.Right, Background = Look.Brush(Colors.Transparent) };
            link.Children.Add(new TextBlock { Text = action, FontSize = 12.5, Foreground = Look.Brush(Look.Accent), FontFamily = Look.UiFont });
            link.Tapped += (_, _) => click();
            grid.Children.Add(link);
        }
        return grid;
    }

    private static FrameworkElement SmallDelete(string hint, Action click)
    {
        var button = Look.IconButton("", 26, 26, 10, hint, click, foreground: Look.Muted);
        return button;
    }

    private FrameworkElement DetailLine(string title, string value, bool bold, string deleteHint, Func<Task> delete)
    {
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(Line(title, 12.5, bold ? Look.Text : Look.Muted, bold));
        var v = Line(value, 12, Look.Muted);
        v.Margin = new Thickness(12, 0, 6, 0);
        SetColumn(v, 1);
        grid.Children.Add(v);
        var x = SmallDelete(deleteHint, async () => await delete());
        SetColumn(x, 2);
        grid.Children.Add(x);
        return grid;
    }

    private FrameworkElement CookieLine(SiteData site, SiteCookie cookie)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel();
        var name = new TextBlock { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Look.UiFont };
        name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run
        {
            Text = cookie.Name.Length > 0 ? cookie.Name : L.T("settings.site_data.unnamed"), Foreground = Look.Brush(Look.Text), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        });
        name.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = "  " + cookie.Domain + cookie.Path, Foreground = Look.Brush(Look.Muted) });
        text.Children.Add(name);
        var flags = new List<string>
        {
            cookie.Expires is { } exp ? L.T("settings.site_data.expires_at", ("date", L.Date(exp.ToLocalTime(), "dd.MM.yyyy HH:mm"))) : L.T("settings.site_data.expires_on_close"),
        };
        if (cookie.Raw.IsSecure) flags.Add(L.T("settings.site_data.https_only"));
        if (cookie.Raw.IsHttpOnly) flags.Add(L.T("settings.site_data.http_only"));
        var detail = Line(string.Join(" · ", flags) + "  ·  " + (cookie.Value.Length > 80 ? cookie.Value[..80] + "…" : cookie.Value), 11.5, Look.Muted);
        if (cookie.Value.Length > 0)
            ToolTipService.SetToolTip(detail, cookie.Value.Length > 2000 ? cookie.Value[..2000] + "…" : cookie.Value);
        text.Children.Add(detail);
        grid.Children.Add(text);

        var size = Line(SiteDataService.FormatSize(cookie.Size), 12, Look.Muted);
        size.Margin = new Thickness(12, 0, 6, 0);
        SetColumn(size, 1);
        grid.Children.Add(size);

        var x = SmallDelete(L.T("settings.site_data.delete_cookie"), () =>
        {
            if (_siteView == null) return;
            SiteDataService.DeleteCookie(_siteView, cookie);
            site.Cookies.Remove(cookie);
            DropIfEmpty(site);
            RenderSites();
        });
        SetColumn(x, 2);
        grid.Children.Add(x);
        return grid;
    }

    private async Task ClearStorageAsync(SiteData site, SiteStorage storage, string type)
    {
        if (_siteView == null) return;
        try { await SiteDataService.ClearOriginAsync(_siteView, storage.Origin, type); }
        catch (Exception ex) { Journal.Log(ex); }
        if (type is "all" or "local_storage") storage.LocalStorage = false;
        await SiteDataService.RefreshUsageAsync(_siteView, storage);
        if (storage.Usage <= 0 && !storage.LocalStorage) site.Storages.Remove(storage);
        DropIfEmpty(site);
        RenderSites();
    }

    private void DropIfEmpty(SiteData site)
    {
        if (site.Cookies.Count > 0 || site.Storages.Count > 0) return;
        _siteData?.Remove(site);
        _siteChecked.Remove(site.Site);
    }

    private async Task DeleteSelectedAsync()
    {
        if (_siteView == null || _siteData == null) return;
        var targets = _siteData.Where(s => _siteChecked.Contains(s.Site)).ToList();
        var done = 0;
        foreach (var site in targets)
        {
            SetSiteStatus(L.T("settings.site_data.deleting", ("index", ++done), ("total", targets.Count)));
            await SiteDataService.DeleteSiteAsync(_siteView, site);
            _siteData.Remove(site);
            _siteChecked.Remove(site.Site);
        }
        RenderSites();
    }
}
