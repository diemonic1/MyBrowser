using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

// Раздел «Стартовая вкладка»: как она открывается и все настройки табло. Строки табло описаны в Assets/tablo/panel.js — общем
// с панелью под шестерёнкой; здесь руками сделано только то, что одной строкой не описать (custom): город, плитки, обои, сброс.
public sealed partial class SettingsPage
{
    /// <summary>Часть «Открытие»; остальные — id вкладок панели табло (panel.js).</summary>
    private const string StartOpenPart = "opening";
    private string _startPart = StartOpenPart;
    private Action? _tabloChanged;
    private bool _tabloStale;

    private void BuildStart()
    {
        WatchTablo();
        var tabs = TabloPage.Panel["tabs"]!.AsArray().OfType<JsonObject>().ToList();
        var parts = tabs.Select(t => (Id: t["id"]!.ToString(), Name: t["name"]!.ToString())).Prepend((Id: StartOpenPart, Name: L.T("settings.tablo.part_opening"))).ToList();
        if (!Searching) Add(PartBar(parts), "");
        foreach (var (id, name) in parts)
        {
            if (!Searching && id != _startPart) continue;
            var first = _cur.Count;
            if (Searching) Group(name);
            if (id == StartOpenPart) BuildStartOpen();
            else BuildTabloPart(name, tabs.First(t => t["id"]!.ToString() == id));
            foreach (var item in _cur.Skip(first)) item.El.Tag = id; // из поиска раздел откроется на этой части
        }
    }

    /// <summary>Табло поменяли на нём самом (в другом окне) или пришло с другого устройства — перерисовать; спрятанную страницу — когда покажут.</summary>
    private void WatchTablo()
    {
        if (_tabloChanged != null) return;
        void Refresh()
        {
            if (Searching || _pages[_page].Build != BuildStart) return;
            if (Visibility == Visibility.Visible) Rebuild();
            else _tabloStale = true;
        }
        _tabloChanged = () => DispatcherQueue.TryEnqueue(Refresh);
        TabloPage.Changed += _tabloChanged;
        var token = RegisterPropertyChangedCallback(VisibilityProperty, (_, _) =>
        {
            if (!_tabloStale || Visibility != Visibility.Visible) return;
            _tabloStale = false;
            Refresh();
        });
        void Off(object sender, RoutedEventArgs e)
        {
            Unloaded -= Off;
            UnregisterPropertyChangedCallback(VisibilityProperty, token);
            TabloPage.Changed -= _tabloChanged;
            _tabloChanged = null;
            _tabloStale = false;
        }
        Unloaded += Off;
    }

    /// <summary>Части раздела — те же вкладки, что в панели на табло.</summary>
    private FrameworkElement PartBar(IEnumerable<(string Id, string Name)> parts)
    {
        var bar = new WrapPanel { Margin = new Thickness(0, 4, 0, 10) };
        foreach (var (id, name) in parts)
        {
            var on = id == _startPart;
            var face = new Border
            {
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(13, 6, 13, 7),
                Background = Look.Brush(on ? Look.Accent : Windows.UI.Color.FromArgb(255, 0x20, 0x20, 0x20)), BorderBrush = Look.Brush(on ? Look.Accent : Look.Line2),
                Child = new TextBlock
                {
                    Text = name, FontSize = 13, FontFamily = Look.UiFont, Foreground = Look.Brush(on ? Windows.UI.Color.FromArgb(255, 0x1A, 0x10, 0x16) : Look.Text),
                    FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
                },
            };
            var hover = new Border { CornerRadius = new CornerRadius(8), Background = Look.Brush(Windows.UI.Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), IsHitTestVisible = false };
            var cell = new HandGrid { Margin = new Thickness(0, 2, 6, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(face);
            cell.Children.Add(hover);
            Motion.AttachHover(cell, hover);
            Motion.AttachPress(face);
            cell.Tapped += (_, _) =>
            {
                if (id == _startPart) return;
                _startPart = id;
                ShowPage(_page);
            };
            bar.Children.Add(cell);
        }
        return bar;
    }

    // ───────────────────────────── строки по описанию ─────────────────────────────

    private static JsonNode? At(JsonObject root, string path)
    {
        JsonNode? node = root;
        foreach (var key in path.Split('.')) node = (node as JsonObject)?[key];
        return node;
    }

    private static double Number(JsonNode? node, double fallback = 0) =>
        double.TryParse(node?.ToJsonString().Trim('"'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static void SetTablo(string path, JsonNode? value) => TabloPage.Edit(s =>
    {
        var keys = path.Split('.');
        s[keys[0]]![keys[1]] = value;
    });

    private void BuildTabloPart(string name, JsonObject tab)
    {
        if (TabloPage.Settings() is not { } all) return;
        if (!TabloPage.IsPage(_settings.StartUrl))
            Note(L.T("settings.tablo.own_address_note", ("part", L.T("settings.tablo.part_opening"))));
        var rows = tab["rows"]!.AsArray().OfType<JsonObject>().ToList();
        var watched = rows.Select(r => r["when"]?[0]?.ToString()).OfType<string>().ToHashSet();
        foreach (var r in rows)
        {
            if (r["when"] is JsonArray when && At(all, when[0]!.ToString())?.ToString() != when[1]!.ToString()) continue;
            var label = r["label"]?.ToString() ?? "";
            var title = r["title"]?.ToString() ?? label;
            var hint = r["hint"]?.ToString() ?? "";
            var path = r["path"]?.ToString() ?? "";
            var value = path.Length > 0 ? At(all, path) : null;
            var standard = path.Length > 0 ? At((JsonObject)TabloPage.Panel["defaults"]!, path) : null;
            switch (r["type"]!.ToString())
            {
                case "section":
                    Group(Searching ? name + " · " + label : label);
                    break;
                case "note":
                    Note(label);
                    break;
                case "switch":
                    Switch(title, hint, value?.ToJsonString() == "true", v => SetTablo(path, v));
                    break;
                case "range":
                    var unit = r["unit"]?.ToString() ?? "";
                    Slider(title, hint, Number(r["min"]), Number(r["max"]), Number(r["step"], 1), Number(value, Number(standard)),
                        v => SetTablo(path, Math.Round(v, 2)), v => v.ToString("0.##") + (unit is "" or "%" ? unit : " " + unit));
                    break;
                case "color":
                    string color = value?.ToString() ?? "#ffffff", usual = standard?.ToString() ?? "#ffffff";
                    ColorRow(title, hint, new[] { usual.ToUpperInvariant(), "#FFFFFF", "#000000", "#FFD6F0", "#3E8BFF", "#30A46C", "#FF8A00", "#E5484D" }.Distinct().ToArray(),
                        () => color.ToUpperInvariant(), v =>
                        {
                            if (v.Length != 7) return; // прозрачность у табло отдельной настройкой
                            color = v;
                            SetTablo(path, v.ToLowerInvariant());
                        });
                    break;
                case "font":
                    FontRow(title, hint, path, value?.ToString() ?? "");
                    break;
                case "weight":
                    Chips(title, hint, Number(value).ToString("0"), v => SetTablo(path, double.Parse(v, CultureInfo.InvariantCulture)), Options(TabloPage.Panel["weights"]));
                    break;
                case "select":
                    Chips(title, hint, value?.ToString() ?? "", v =>
                    {
                        SetTablo(path, v);
                        if (watched.Contains(path)) Rebuild();
                    }, Options(r["options"]));
                    break;
                case "url":
                    TextField(title, hint, value?.ToString() ?? "", "", v =>
                    {
                        var url = v.Length == 0 ? "" : UrlUtil.TryNormalizeSite(v);
                        if (url == null) return false;
                        SetTablo(path, url);
                        return true;
                    }, r["placeholder"]?.ToString() ?? "");
                    break;
                case "custom":
                    BuildTabloCustom(r["name"]!.ToString(), all);
                    break;
            }
        }
    }

    private static (string, string)[] Options(JsonNode? list) => list!.AsArray().Select(o => (o![0]!.ToString(), o[1]!.ToString())).ToArray();

    /// <summary>Шрифтов под сорок — не плашками, а меню.</summary>
    private void FontRow(string title, string hint, string path, string current)
    {
        var fonts = Options(TabloPage.FontsFor(path));
        string Caption() => current + "  ▾";
        FrameworkElement button = null!;
        button = Button(Caption(), () => Look.Menu(fonts.Select(f => new Look.MenuItem(f.Item2, f.Item1 == current, () =>
        {
            current = f.Item1;
            DialogHost.LabelOf(button).Text = Caption();
            SetTablo(path, current);
        }))).ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight }));
        Row(title, hint, button, current + " " + string.Join(" ", fonts.Select(f => f.Item1)));
    }

    // ───────────────────────────── город, плитки, обои, сброс ─────────────────────────────

    private void BuildTabloCustom(string name, JsonObject all)
    {
        switch (name)
        {
            case "city":
                CityRow(all);
                break;
            case "source":
                Row("Open-Meteo", L.T("settings.tablo.weather_source"),
                    Line(Button("Open-Meteo.com", () => ExtensionsHub.OpenUrl("https://open-meteo.com/")),
                        Button("CC BY 4.0", () => ExtensionsHub.OpenUrl("https://creativecommons.org/licenses/by/4.0/")),
                        Button("GeoNames", () => ExtensionsHub.OpenUrl("https://www.geonames.org/"))));
                break;
            case "tilesAdd":
                Row(L.T("common.add"), L.T("settings.tablo.add_hint"),
                    Line(Button(L.T("settings.tablo.add_site_button"), () => _ = AddTileAsync(null), primary: true), Button(L.T("settings.tablo.add_folder_button"), () => _ = AddTileFolderAsync())), L.T("settings.search_words.tablo_add"));
                break;
            case "tilesList":
                TilesList(all["items"] as JsonArray ?? []);
                break;
            case "tryFolder":
                ButtonRow(L.T("settings.tablo.try_folder"), L.T("settings.tablo.try_folder_hint"), L.T("settings.tablo.try_folder_button"),
                    () => Host?.ShowOnTablo(new JsonObject { ["what"] = "folder" }));
                break;
            case "wallpaper":
                WallpaperRow();
                break;
            case "reset":
                ButtonRow(L.T("settings.tablo.reset"), L.T("settings.tablo.reset_hint"), L.T("common.reset_ellipsis"), async () =>
                {
                    if (Host == null || await Host.Dialogs.Choose(L.T("settings.tablo.reset_title"), L.T("settings.tablo.reset_text"), L.T("common.reset")) != 0) return;
                    TabloPage.Reset();
                    Rebuild();
                });
                break;
        }
    }

    private void CityRow(JsonObject all)
    {
        var words = L.T("settings.search_words.tablo_city");
        var city = all["weather"]?["city"] as JsonObject;
        var place = city == null ? null : string.Join(", ", new[] { city["name"]?.ToString(), city["region"]?.ToString() }.Where(x => !string.IsNullOrEmpty(x)));
        var box = Box("", 260);
        box.PlaceholderText = L.T("settings.tablo.find_city");
        Row(L.T("settings.tablo.city"), place == null ? L.T("settings.tablo.city_not_chosen") : L.T("settings.tablo.city_chosen", ("city", place)), box, words);

        var found = new StackPanel { Spacing = 4, Margin = new Thickness(4, 0, 4, 8), Visibility = Visibility.Collapsed };
        Add(found, words);
        void Say(string text) => found.Children.Add(new TextBlock { Text = text, FontSize = 12.5, Foreground = Look.Brush(Look.Muted), FontFamily = Look.UiFont });
        box.TextChanged += async (_, _) =>
        {
            var name = box.Text.Trim();
            if (name.Length < 2) { found.Children.Clear(); found.Visibility = Visibility.Collapsed; return; } // одна буква ничего не находит
            await Task.Delay(400);
            if (box.Text.Trim() != name) return;
            var list = await OpenMeteo.CitiesAsync(name);
            if (box.Text.Trim() != name) return;
            found.Children.Clear();
            found.Visibility = Visibility.Visible;
            if (list == null) Say(L.T("settings.tablo.city_no_connection"));
            else if (list.Count == 0) Say(L.T("settings.tablo.city_not_found"));
            foreach (var c in list?.OfType<JsonObject>() ?? [])
            {
                var pick = Button(c["name"] + (c["region"]?.ToString() is { Length: > 0 } region ? " — " + region : ""), () =>
                {
                    SetTablo("weather.city", c.DeepClone());
                    Rebuild();
                });
                pick.HorizontalAlignment = HorizontalAlignment.Left;
                found.Children.Add(pick);
            }
        };

        if (city == null || Searching) return;
        var now = new TextBlock { Text = L.T("settings.tablo.weather_loading"), FontSize = 13, Foreground = Look.Brush(Look.Text), Margin = new Thickness(4, 2, 4, 10), FontFamily = Look.UiFont };
        Add(now, "");
        _ = ShowNowAsync(now, city, all["weather"]?["unit"]?.ToString() == "f");
    }

    /// <summary>Погода в выбранном городе — чтобы было видно, тот ли это город.</summary>
    private static async Task ShowNowAsync(TextBlock line, JsonObject city, bool fahrenheit)
    {
        var w = await OpenMeteo.WeatherAsync(Number(city["lat"]), Number(city["lon"]));
        if (w == null) { line.Text = L.T("settings.tablo.weather_failed"); return; }
        var celsius = Number(w["celsius"]);
        var degrees = Math.Round(fahrenheit ? celsius * 9 / 5 + 32 : celsius, MidpointRounding.AwayFromZero);
        var at = DateTimeOffset.FromUnixTimeMilliseconds((long)Number(w["at"])).ToLocalTime();
        line.Text = L.T("settings.tablo.weather_now", ("degrees", $"{(degrees < 0 ? "−" : "")}{Math.Abs(degrees):0}"), ("time", L.Date(at.DateTime, "HH:mm")));
    }

    private void WallpaperRow()
    {
        var image = new Image { Width = 160, Height = 90, Stretch = Stretch.UniformToFill };
        _ = ShowWallpaperAsync(image);
        var preview = new Border { CornerRadius = new CornerRadius(8), Child = image };
        Row(L.T("settings.tablo.wallpaper"), L.T("settings.tablo.wallpaper_hint"), Line(preview, Button(L.T("common.choose_ellipsis"), async () =>
        {
            try
            {
                var picker = new Windows.Storage.Pickers.FileOpenPicker();
                WinRT.Interop.InitializeWithWindow.Initialize(picker, Host?.Hwnd ?? 0);
                foreach (var ext in new[] { ".jpg", ".jpeg", ".png", ".webp", ".avif", ".bmp", ".gif" }) picker.FileTypeFilter.Add(ext);
                var file = await picker.PickSingleFileAsync();
                if (file == null) return;
                if (new FileInfo(file.Path).Length <= 40 * 1024 * 1024 && TabloPage.SetWallpaper(await File.ReadAllBytesAsync(file.Path))) { Rebuild(); return; }
            }
            catch (Exception ex) { Journal.Log(ex); }
            if (Host != null) await Host.Dialogs.Info(L.T("settings.tablo.wallpaper_failed_title"), L.T("settings.tablo.wallpaper_failed_text"));
        }), Button(L.T("settings.tablo.wallpaper_default_button"), () => { TabloPage.SetWallpaper(null); Rebuild(); })), L.T("settings.search_words.tablo_wallpaper"));
    }

    private static async Task ShowWallpaperAsync(Image image)
    {
        try
        {
            var bitmap = new Microsoft.UI.Xaml.Media.Imaging.BitmapImage { DecodePixelWidth = 320 };
            image.Source = bitmap;
            using var stream = new MemoryStream(TabloPage.Wallpaper(), writable: false);
            await bitmap.SetSourceAsync(stream.AsRandomAccessStream());
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── плитки ─────────────────────────────

    private void TilesList(JsonArray items)
    {
        Note(L.T("settings.tablo.tiles_note"));
        var folders = items.OfType<JsonObject>().Where(IsFolder).ToList();
        if (items.Count == 0) Note(L.T("settings.tablo.tiles_empty"));
        foreach (var item in items.OfType<JsonObject>())
        {
            TileRow(item, null, items, folders);
            if (IsFolder(item))
                foreach (var link in Links(item).OfType<JsonObject>()) TileRow(link, item, Links(item), folders);
        }
        ButtonRow(L.T("settings.tablo.default_tiles"), L.T("settings.tablo.default_tiles_hint"), L.T("settings.tablo.default_tiles_button"), async () =>
        {
            if (Host == null || await Host.Dialogs.Choose(L.T("settings.tablo.default_tiles_title"), L.T("settings.tablo.default_tiles_text"), L.T("settings.tablo.default_tiles_confirm")) != 0) return;
            TabloPage.ResetItems();
            Rebuild();
        });
    }

    private static bool IsFolder(JsonObject item) => item["type"]?.ToString() == "folder";
    private static JsonArray Links(JsonObject folder) => folder["items"] as JsonArray ?? [];
    private static string Id(JsonObject item) => item["id"]?.ToString() ?? "";

    /// <summary>Плитка по id и список, где она лежит: настройки каждый раз читаются заново.</summary>
    private static (JsonObject Item, JsonArray List)? FindTile(JsonObject settings, string id)
    {
        if (settings["items"] is not JsonArray items) return null;
        foreach (var item in items.OfType<JsonObject>())
        {
            if (Id(item) == id) return (item, items);
            if (IsFolder(item) && Links(item).OfType<JsonObject>().FirstOrDefault(x => Id(x) == id) is { } link) return (link, Links(item));
        }
        return null;
    }

    private void EditTile(string id, Action<JsonObject, JsonArray, JsonObject> change)
    {
        TabloPage.Edit(s => { if (FindTile(s, id) is var (item, list)) change(item, list, s); });
        Rebuild();
    }

    private void TileRow(JsonObject item, JsonObject? parent, JsonArray list, List<JsonObject> folders)
    {
        var (id, folder, url) = (Id(item), IsFolder(item), item["url"]?.ToString() ?? "");
        var title = item["title"]?.ToString() is { Length: > 0 } t ? t : folder ? L.T("settings.tablo.untitled") : UrlUtil.HostOf(url);
        var index = list.IndexOf(item);
        var icon = new Border
        {
            Width = 26, Height = 26,
            Child = new FontIcon { Glyph = folder ? "\uE8B7" : "\uE774", FontFamily = Look.IconFont, FontSize = 18, Foreground = Look.Brush(Look.Muted) },
        };
        if (!folder) _ = TileIconAsync(icon, url);

        void Move(int delta) => EditTile(id, (x, l, _) =>
        {
            var i = l.IndexOf(x);
            if (i + delta < 0 || i + delta >= l.Count) return;
            l.RemoveAt(i);
            l.Insert(i + delta, x);
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Action? rename = null;
        buttons.Children.Add(SmallIcon("\uE70E", L.T("common.move_up"), () => Move(-1), index > 0));
        buttons.Children.Add(SmallIcon("\uE70D", L.T("common.move_down"), () => Move(1), index < list.Count - 1));
        Grid? more = null;
        more = SmallIcon("\uE712", L.T("common.more"), () =>
        {
            var menu = new List<Look.MenuItem> { new(L.T("common.rename"), false, () => rename?.Invoke()) };
            if (folder)
            {
                menu.Add(new(L.T("settings.tablo.add_to_folder"), false, () => _ = AddTileAsync(id)));
                menu.Add(new(L.T("settings.tablo.ungroup_folder"), false, () => EditTile(id, (x, l, _) =>
                {
                    var at = l.IndexOf(x);
                    l.RemoveAt(at);
                    foreach (var link in Links(x).ToList()) { Links(x).Remove(link); l.Insert(at++, link); }
                })));
                menu.Add(Look.MenuItem.Separator);
                menu.Add(new(L.T("settings.tablo.delete_folder"), false, async () =>
                {
                    var count = Links(item).Count;
                    if (count > 0 && (Host == null || await Host.Dialogs.Choose(L.T("settings.tablo.delete_folder_title", ("name", title)), L.T("settings.tablo.delete_folder_text", ("count", count)), L.T("common.delete")) != 0)) return;
                    EditTile(id, (x, l, _) => l.Remove(x));
                }));
            }
            else
            {
                menu.Add(new(L.T("settings.tablo.edit_address"), false, async () =>
                {
                    if (await AskTileUrlAsync(L.T("settings.tablo.tile_address_title", ("name", title)), url) is { } fresh) EditTile(id, (x, _, _) => x["url"] = fresh);
                }));
                var places = new List<Look.MenuItem>();
                if (parent != null) places.Add(new(L.T("settings.tablo.no_folder"), false, () => MoveTile(id, null)));
                foreach (var f in folders.Where(f => f != parent))
                    places.Add(new(f["title"]?.ToString() is { Length: > 0 } n ? n : L.T("settings.tablo.untitled"), false, () => MoveTile(id, Id(f))));
                if (places.Count > 0) menu.Add(new(L.T("settings.tablo.move"), false, () => { }) { Sub = places });
                menu.Add(new(L.T("settings.tablo.tile_look"), false, () => Host?.ShowOnTablo(new JsonObject { ["what"] = "tile", ["id"] = id })));
                menu.Add(Look.MenuItem.Separator);
                menu.Add(new(L.T("common.delete"), false, () => EditTile(id, (x, l, _) => l.Remove(x))));
            }
            Look.Menu(menu).ShowAt(more, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        });
        buttons.Children.Add(more);
        var row = ListRow(icon, title, folder ? L.T("settings.tablo.folder_info", ("count", Links(item).Count)) : UrlUtil.HostOf(url),
            name => TabloPage.Edit(s => { if (FindTile(s, id) is var (x, _)) x["title"] = name; }), buttons, title, start => rename = start);
        if (parent != null) row.Margin = new Thickness(28, 0, 0, 6);
        Add(row, title + " " + url);
    }

    private void MoveTile(string id, string? folderId) => EditTile(id, (x, l, s) =>
    {
        var target = folderId == null ? s["items"] as JsonArray : FindTile(s, folderId) is var (folder, _) ? folder["items"] as JsonArray : null;
        if (target == null) return;
        l.Remove(x);
        target.Add(x);
    });

    private static async Task TileIconAsync(Border place, string url)
    {
        try
        {
            var files = Session.Files;
            if (await Task.Run(() => BookmarkIcons.CurrentBytes(files, url, false)) is not { } bytes) return;
            place.Child = new Image { Width = 22, Height = 22, Stretch = Stretch.Uniform, Source = await TabIcons.DecodeAsync(bytes) };
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Спрашивает адрес, пока не введут годный; null — отменили.</summary>
    private async Task<string?> AskTileUrlAsync(string heading, string current)
    {
        var text = L.T("settings.tablo.address_prompt");
        while (Host != null)
        {
            if (await Host.Dialogs.Prompt(heading, text, current) is not { } typed) return null;
            if (UrlUtil.TryNormalizeSite(typed.Trim()) is { } url) return url;
            (current, text) = (typed, L.T("settings.tablo.bad_address"));
        }
        return null;
    }

    private async Task AddTileAsync(string? folderId)
    {
        if (await AskTileUrlAsync(L.T("settings.tablo.new_tile_title"), "") is not { } url || Host == null) return;
        if (await Host.Dialogs.Prompt(L.T("settings.tablo.tile_name_title"), L.T("settings.tablo.tile_name_text", ("site", UrlUtil.HostOf(url))), UrlUtil.HostOf(url)) is not { } title) return;
        TabloPage.Edit(s =>
        {
            var list = folderId != null && FindTile(s, folderId) is var (folder, _) ? folder["items"] as JsonArray : s["items"] as JsonArray;
            list?.Add(new JsonObject { ["type"] = "link", ["id"] = TabloPage.NewId(), ["title"] = title.Trim() is { Length: > 0 } t ? t : UrlUtil.HostOf(url), ["url"] = url });
        });
        Rebuild();
    }

    private async Task AddTileFolderAsync()
    {
        if (Host == null || await Host.Dialogs.Prompt(L.T("settings.tablo.new_folder_title"), L.T("settings.tablo.new_folder_text"), L.T("settings.tablo.folder_default_name")) is not { } title) return;
        TabloPage.Edit(s => (s["items"] as JsonArray)?.Add(new JsonObject
        {
            ["type"] = "folder", ["id"] = TabloPage.NewId(), ["title"] = title.Trim() is { Length: > 0 } t ? t : L.T("settings.tablo.folder_default_name"), ["items"] = new JsonArray(),
        }));
        Rebuild();
    }
}
