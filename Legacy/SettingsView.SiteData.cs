using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser;

/// <summary>
/// Страница «Данные сайтов» (chrome://settings/siteData): поиск по сайтам, сколько и чего сохранено, cookie и хранилища
/// каждого сайта, удаление поштучно и выбранных галочками. Данные — текущего профиля (SiteDataService).
/// </summary>
public partial class SettingsView
{
    private const int SitePage = 150;

    private List<SiteData>? _siteData;
    private CoreWebView2? _siteView;
    private string _siteFilter = "";
    private bool _siteBySize = true;
    private int _siteShown = SitePage;
    private bool _siteLoading;
    private readonly HashSet<string> _siteChecked = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _siteExpanded = new(StringComparer.OrdinalIgnoreCase);

    private StackPanel? _siteList;
    private TextBlock? _siteStatus;
    private CheckBox? _siteAll;
    private Button? _siteDeleteSelected;
    private bool _siteAllSync;

    private Brush Res(string key) => (Brush)FindResource(key);

    private void BuildSiteData()
    {
        // Поиск, сортировка, обновить.
        var bar = new Grid { Margin = new Thickness(0, 0, 0, 10) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var search = new TextBox
        {
            Text = _siteFilter, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Foreground = Res("TextBrush"), CaretBrush = Res("TextBrush"), FontSize = 13.5,
            VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(30, 0, 8, 0),
        };
        var placeholder = new TextBlock
        {
            Text = "Найти сайт, домен или cookie", Foreground = Res("MutedBrush"), FontSize = 13.5, IsHitTestVisible = false,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(32, 0, 0, 0),
            Visibility = _siteFilter.Length == 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        var searchGrid = new Grid();
        searchGrid.Children.Add(new TextBlock
        {
            Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13, Foreground = Res("MutedBrush"),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(2, 0, 0, 0), IsHitTestVisible = false,
        });
        searchGrid.Children.Add(placeholder);
        searchGrid.Children.Add(search);
        var searchBox = new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1B, 0x1B, 0x1B)), BorderBrush = Res("LineBrush"),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(10, 0, 4, 0),
            Height = 38, Child = searchGrid, Cursor = Cursors.IBeam,
        };
        searchBox.MouseLeftButtonDown += (_, _) => search.Focus();
        search.TextChanged += (_, _) =>
        {
            _siteFilter = search.Text.Trim();
            placeholder.Visibility = search.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            _siteShown = SitePage;
            RenderSites();
        };
        bar.Children.Add(searchBox);

        var sort = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        foreach (var (bySize, title) in new[] { (true, "По объёму"), (false, "По имени") })
        {
            var chip = new RadioButton { Style = (Style)FindResource("Chip"), Content = title, GroupName = "SiteSort", IsChecked = _siteBySize == bySize };
            chip.Checked += (_, _) => { _siteBySize = bySize; RenderSites(); };
            sort.Children.Add(chip);
        }
        Grid.SetColumn(sort, 1);
        bar.Children.Add(sort);

        var refresh = new Button { Style = (Style)FindResource("IconButton"), Content = "", FontSize = 13, ToolTip = "Обновить список", Margin = new Thickness(6, 0, 0, 0) };
        refresh.Click += (_, _) => _ = LoadSitesAsync();
        Grid.SetColumn(refresh, 2);
        bar.Children.Add(refresh);
        Body.Children.Add(bar);

        // Выбрать все, итог, удалить выбранные.
        var actions = new Grid { Margin = new Thickness(4, 0, 0, 10) };
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        actions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _siteAll = new CheckBox { Style = (Style)FindResource("SelectBox"), Content = "Выбрать все", IsThreeState = false };
        _siteAll.Click += (_, _) =>
        {
            if (_siteAllSync) return;
            var all = FilteredSites().Select(s => s.Site).ToList();
            var check = !all.All(_siteChecked.Contains);
            foreach (var site in all) { if (check) _siteChecked.Add(site); else _siteChecked.Remove(site); }
            RenderSites();
        };
        actions.Children.Add(_siteAll);
        _siteStatus = new TextBlock { Style = (Style)FindResource("RowHint"), Margin = new Thickness(18, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(_siteStatus, 1);
        actions.Children.Add(_siteStatus);
        _siteDeleteSelected = new Button { Style = (Style)FindResource("DialogButton"), Content = "Удалить выбранные", Padding = new Thickness(14, 7, 14, 7) };
        ConfirmClick(_siteDeleteSelected, () => $"Удалить данные {_siteChecked.Count} {SiteDataService.Plural(_siteChecked.Count, "сайта", "сайтов", "сайтов")}?", DeleteSelectedAsync);
        Grid.SetColumn(_siteDeleteSelected, 2);
        actions.Children.Add(_siteDeleteSelected);
        Body.Children.Add(actions);

        _siteList = new StackPanel();
        Body.Children.Add(_siteList);
        Note("Удаление сайта стирает его cookie и хранилища (IndexedDB, localStorage, кэш, service worker): " +
             "из аккаунтов на нём придётся войти заново. Удаляется сразу, без корзины.");

        RenderSites();
        _ = LoadSitesAsync();
    }

    /// <summary>Двойное подтверждение на месте: первый щелчок меняет надпись на вопрос, второй (в течение 4 секунд) — выполняет.</summary>
    private void ConfirmClick(Button button, Func<string> question, Func<Task> action)
    {
        var original = button.Content;
        var originalBrush = button.Foreground;
        var armed = false;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
        void Disarm() { timer.Stop(); armed = false; button.Content = original; button.Foreground = originalBrush; }
        timer.Tick += (_, _) => Disarm();
        button.Click += async (_, e) =>
        {
            e.Handled = true;
            if (!armed)
            {
                armed = true;
                button.Content = question();
                button.Foreground = Res("DangerBrush");
                timer.Start();
                return;
            }
            Disarm();
            await action();
        };
    }

    private bool SitePageVisible => _siteList != null && Body.Children.Contains(_siteList);

    private async Task LoadSitesAsync()
    {
        if (_siteLoading || Host == null) return;
        _siteLoading = true;
        SetSiteStatus(_siteData == null ? "Собираю данные сайтов…" : "Обновляю…");
        try
        {
            _siteView = await Host.SiteDataViewAsync();
            if (_siteView == null) { SetSiteStatus("Браузерный движок ещё не запущен — откройте любую вкладку и обновите список."); return; }
            _siteData = await SiteDataService.LoadAsync(_siteView);
            _siteChecked.IntersectWith(_siteData.Select(s => s.Site));
        }
        catch (Exception ex)
        {
            App.Log(ex);
            SetSiteStatus("Не получилось прочитать данные сайтов: " + ex.Message);
            return;
        }
        finally { _siteLoading = false; }
        RenderSites();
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
        if (!SitePageVisible || _siteList == null) return;
        _siteList.Children.Clear();
        var filtered = FilteredSites().ToList();

        if (_siteData != null)
        {
            var total = _siteData.Sum(s => s.Size);
            var text = $"{_siteData.Count} {SiteDataService.Plural(_siteData.Count, "сайт", "сайта", "сайтов")} · {SiteDataService.FormatSize(total)}";
            if (_siteFilter.Length > 0) text += $" · найдено {filtered.Count}";
            if (_siteChecked.Count > 0) text += $" · выбрано {_siteChecked.Count}";
            if (!_siteLoading) SetSiteStatus(text);
        }

        if (_siteAll != null)
        {
            _siteAllSync = true;
            var all = filtered.Count > 0 && filtered.All(s => _siteChecked.Contains(s.Site));
            var some = filtered.Any(s => _siteChecked.Contains(s.Site));
            _siteAll.IsChecked = all ? true : some ? null : false;
            _siteAllSync = false;
        }
        if (_siteDeleteSelected != null) _siteDeleteSelected.IsEnabled = _siteChecked.Count > 0;

        if (_siteData != null && filtered.Count == 0)
            _siteList.Children.Add(new TextBlock
            {
                Text = _siteFilter.Length > 0 ? "Ничего не найдено." : "Сайты ничего не сохранили.",
                Style = (Style)FindResource("RowHint"), Margin = new Thickness(4, 6, 0, 6),
            });

        foreach (var site in filtered.Take(_siteShown)) _siteList.Children.Add(SiteRow(site));
        if (filtered.Count > _siteShown)
        {
            var more = new Button
            {
                Style = (Style)FindResource("DialogButton"), Content = $"Показать ещё (осталось {filtered.Count - _siteShown})",
                HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 6),
            };
            more.Click += (_, _) => { _siteShown += SitePage; RenderSites(); };
            _siteList.Children.Add(more);
        }
    }

    private FrameworkElement SiteRow(SiteData site)
    {
        var expanded = _siteExpanded.Contains(site.Site);
        var root = new StackPanel();

        var head = new Grid { Background = Brushes.Transparent, Cursor = Cursors.Hand };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var check = new CheckBox { Style = (Style)FindResource("SelectBox"), IsChecked = _siteChecked.Contains(site.Site), Margin = new Thickness(0, 0, 12, 0) };
        check.Click += (_, e) =>
        {
            if (check.IsChecked == true) _siteChecked.Add(site.Site); else _siteChecked.Remove(site.Site);
            RenderSites();
        };
        head.Children.Add(check);

        var letter = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14), Background = Res("CardHoverBrush"), Margin = new Thickness(0, 0, 12, 0),
            Child = new TextBlock
            {
                Text = site.Site.Length > 0 ? char.ToUpperInvariant(site.Site[0]).ToString() : "?", Foreground = Res("TextBrush"),
                FontWeight = FontWeights.SemiBold, FontSize = 13, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        Grid.SetColumn(letter, 1);
        head.Children.Add(letter);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = site.Site, Style = (Style)FindResource("RowTitle"), FontSize = 13.5, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis });
        text.Children.Add(new TextBlock { Text = SiteSummary(site), Style = (Style)FindResource("RowHint"), Margin = new Thickness(0, 1, 0, 0), FontSize = 12, TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis });
        Grid.SetColumn(text, 2);
        head.Children.Add(text);

        var size = new TextBlock { Text = SiteDataService.FormatSize(site.Size), Foreground = Res("MutedBrush"), FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 8, 0) };
        Grid.SetColumn(size, 3);
        head.Children.Add(size);

        var chevron = new TextBlock
        {
            Text = expanded ? "" : "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 11,
            Foreground = Res("MutedBrush"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 6, 0),
        };
        Grid.SetColumn(chevron, 4);
        head.Children.Add(chevron);

        var delete = new Button { Style = (Style)FindResource("DialogButton"), Content = "Удалить", Padding = new Thickness(12, 5, 12, 5), FontSize = 12.5 };
        ConfirmClick(delete, () => "Точно удалить?", async () =>
        {
            if (_siteView == null) return;
            await SiteDataService.DeleteSiteAsync(_siteView, site);
            _siteData?.Remove(site);
            _siteChecked.Remove(site.Site);
            RenderSites();
        });
        Grid.SetColumn(delete, 5);
        head.Children.Add(delete);

        head.MouseLeftButtonUp += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject d && (IsInside<CheckBox>(d) || IsInside<Button>(d))) return;
            if (!_siteExpanded.Remove(site.Site)) _siteExpanded.Add(site.Site);
            RenderSites();
        };
        root.Children.Add(head);

        if (expanded) root.Children.Add(SiteDetails(site));
        return new Border { Style = (Style)FindResource("Row"), Padding = new Thickness(14, 10, 12, 10), Child = root };
    }

    private static bool IsInside<T>(DependencyObject d) where T : DependencyObject
    {
        for (var x = d; x != null; x = x is Visual or System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(x) : LogicalTreeHelper.GetParent(x))
            if (x is T) return true;
        return false;
    }

    private static string SiteSummary(SiteData site)
    {
        var parts = new List<string>();
        if (site.Cookies.Count > 0) parts.Add($"{site.Cookies.Count} cookie");
        var kinds = site.Storages.SelectMany(s => s.Parts.Select(p => p.Type)).Distinct().Select(SiteDataService.TypeName).ToList();
        if (site.Storages.Any(s => s.LocalStorage)) kinds.Insert(0, "локальное хранилище");
        if (kinds.Count > 0) parts.Add(string.Join(", ", kinds));
        var hosts = site.Cookies.Select(c => c.Domain.TrimStart('.')).Concat(site.Storages.Select(s => new Uri(s.Origin).Host))
            .Distinct(StringComparer.OrdinalIgnoreCase).Count();
        if (hosts > 1) parts.Add($"{hosts} {SiteDataService.Plural(hosts, "адрес", "адреса", "адресов")}");
        return parts.Count > 0 ? string.Join(" · ", parts) : "Пусто";
    }

    private FrameworkElement SiteDetails(SiteData site)
    {
        var panel = new StackPanel { Margin = new Thickness(30, 10, 0, 2) };

        if (site.Storages.Count > 0)
        {
            panel.Children.Add(DetailHeader("ХРАНИЛИЩА", null, null));
            foreach (var storage in site.Storages)
            {
                var block = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
                block.Children.Add(DetailLine(storage.Origin, SiteDataService.FormatSize(storage.Usage), bold: true,
                    "Очистить всё для этого адреса", async () => await ClearStorageAsync(site, storage, "all")));
                if (storage.LocalStorage)
                    block.Children.Add(DetailLine("    " + SiteDataService.TypeName("local_storage"), "есть записи", bold: false,
                        "Очистить локальное хранилище", async () => await ClearStorageAsync(site, storage, "local_storage")));
                foreach (var (type, usage) in storage.Parts)
                    block.Children.Add(DetailLine("    " + SiteDataService.TypeName(type), SiteDataService.FormatSize(usage), bold: false,
                        "Очистить: " + SiteDataService.TypeName(type), async () => await ClearStorageAsync(site, storage, type)));
                panel.Children.Add(block);
            }
        }

        if (site.Cookies.Count > 0)
        {
            panel.Children.Add(DetailHeader($"COOKIE ({site.Cookies.Count})", "Удалить все cookie", () =>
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

    private FrameworkElement DetailHeader(string title, string? action, Action? click)
    {
        var grid = new Grid { Margin = new Thickness(0, 6, 0, 4) };
        grid.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("Group"), Margin = new Thickness(0), VerticalAlignment = VerticalAlignment.Center });
        if (action != null && click != null)
        {
            var b = new Button { Style = (Style)FindResource("LinkButton"), Content = action, HorizontalAlignment = HorizontalAlignment.Right };
            b.Click += (_, _) => click();
            grid.Children.Add(b);
        }
        return grid;
    }

    private FrameworkElement DetailLine(string title, string value, bool bold, string deleteHint, Func<Task> delete)
    {
        var grid = new Grid { Margin = new Thickness(0, 1, 0, 1) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.Children.Add(new TextBlock
        {
            Text = title, Foreground = Res(bold ? "TextBrush" : "MutedBrush"), FontSize = 12.5, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
        });
        var v = new TextBlock { Text = value, Foreground = Res("MutedBrush"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) };
        Grid.SetColumn(v, 1);
        grid.Children.Add(v);
        var x = SmallDelete(deleteHint);
        x.Click += async (_, _) => await delete();
        Grid.SetColumn(x, 2);
        grid.Children.Add(x);
        return grid;
    }

    private Button SmallDelete(string hint) => new()
    {
        Style = (Style)FindResource("IconButton"), Content = "", FontSize = 10, Width = 26, Height = 26,
        Foreground = Res("MutedBrush"), ToolTip = hint,
    };

    private FrameworkElement CookieLine(SiteData site, SiteCookie cookie)
    {
        var grid = new Grid { Margin = new Thickness(0, 2, 0, 2) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel();
        var name = new TextBlock { FontSize = 12.5, TextTrimming = TextTrimming.CharacterEllipsis };
        name.Inlines.Add(new System.Windows.Documents.Run(cookie.Name.Length > 0 ? cookie.Name : "(без имени)") { Foreground = Res("TextBrush"), FontWeight = FontWeights.SemiBold });
        name.Inlines.Add(new System.Windows.Documents.Run("  " + cookie.Domain + cookie.Path) { Foreground = Res("MutedBrush") });
        text.Children.Add(name);
        var flags = new List<string>
        {
            cookie.Expires is { } exp ? "до " + exp.ToLocalTime().ToString("dd.MM.yyyy HH:mm") : "до закрытия браузера",
        };
        if (cookie.Raw.IsSecure) flags.Add("только HTTPS");
        if (cookie.Raw.IsHttpOnly) flags.Add("недоступна скриптам");
        text.Children.Add(new TextBlock
        {
            Text = string.Join(" · ", flags) + "  ·  " + (cookie.Value.Length > 80 ? cookie.Value[..80] + "…" : cookie.Value),
            Foreground = Res("MutedBrush"), FontSize = 11.5, TextTrimming = TextTrimming.CharacterEllipsis,
            ToolTip = cookie.Value.Length > 0 ? (cookie.Value.Length > 2000 ? cookie.Value[..2000] + "…" : cookie.Value) : null,
        });
        grid.Children.Add(text);

        var size = new TextBlock { Text = SiteDataService.FormatSize(cookie.Size), Foreground = Res("MutedBrush"), FontSize = 12, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 6, 0) };
        Grid.SetColumn(size, 1);
        grid.Children.Add(size);

        var x = SmallDelete("Удалить cookie");
        x.Click += (_, _) =>
        {
            if (_siteView == null) return;
            SiteDataService.DeleteCookie(_siteView, cookie);
            site.Cookies.Remove(cookie);
            DropIfEmpty(site);
            RenderSites();
        };
        Grid.SetColumn(x, 2);
        grid.Children.Add(x);
        return grid;
    }

    private async Task ClearStorageAsync(SiteData site, SiteStorage storage, string type)
    {
        if (_siteView == null) return;
        try { await SiteDataService.ClearOriginAsync(_siteView, storage.Origin, type); }
        catch (Exception ex) { App.Log(ex); }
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
            SetSiteStatus($"Удаляю… {++done} из {targets.Count}");
            await SiteDataService.DeleteSiteAsync(_siteView, site);
            _siteData.Remove(site);
            _siteChecked.Remove(site.Site);
        }
        RenderSites();
    }
}
