using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

public sealed partial class DialogHost
{
    private static readonly Color Muted = Color.FromArgb(255, 0x9A, 0x9A, 0x9A);

    /// <summary>
    /// Extension "i" card (like ExtensionInfoCard of the WPF version): description, version, type, Web Store link, download, options,
    /// enable, remove. Returns where to go: "store" (open in Web Store), "options" or null.
    /// </summary>
    /// <param name="of">In which profile; null: the open one.</param>
    public Task<string?> ExtensionInfo(ExtensionEntry e, ProfileExtensions? of = null)
    {
        var set = of ?? ExtensionsHub.Open;
        var info = ExtensionLibrary.Info(e);
        var stack = new StackPanel();
        var head = new Grid { Margin = new Thickness(0, 0, 0, 12), ColumnSpacing = 14 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        if (ExtensionsHub.Icon(e, 96) is { } icon)
            head.Children.Add(new Image { Source = icon, Width = 48, Height = 48, VerticalAlignment = VerticalAlignment.Top });
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock
        {
            Text = ExtensionsHub.DisplayName(e), FontSize = 17, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Look.Text),
            TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont,
        });
        names.Children.Add(new TextBlock
        {
            Text = L.T("extensions.version", ("version", e.Version)) + (e.IsDev ? " · dev" : ""), FontSize = 12, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 3, 0, 0), FontFamily = Look.UiFont,
        });
        Grid.SetColumn(names, 1);
        head.Children.Add(names);
        // A cross in the top right corner instead of a "Close" button (a click on the backdrop and Esc close too).
        var x = Look.IconButton("\uE711", 32, 30, 14, "", () => Finish(null));
        x.VerticalAlignment = VerticalAlignment.Top;
        x.Margin = new Thickness(0, -6, -10, 0);
        Grid.SetColumn(x, 2);
        head.Children.Add(x);
        stack.Children.Add(head);

        if (info.Description.Length > 0)
            stack.Children.Add(new TextBlock
            {
                Text = info.Description, FontSize = 13, Foreground = new SolidColorBrush(Look.Text), TextWrapping = TextWrapping.Wrap, LineHeight = 19,
                Margin = new Thickness(0, 0, 0, 12), FontFamily = Look.UiFont,
            });

        void Line(string label, string value, bool copy = false)
        {
            var row = new Grid { Margin = new Thickness(0, 0, 0, 6) };
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(110) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            if (copy)
            {
                // "Copy": the icon turns into a checkmark for a moment, so it is visible that it was copied.
                var glyph = new FontIcon { Glyph = "\uE8C8", FontFamily = Look.IconFont, FontSize = 12, Foreground = new SolidColorBrush(Look.Text) };
                var button = Look.Button(glyph, 28, 22, "", () =>
                {
                    var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                    data.SetText(value);
                    try { Windows.ApplicationModel.DataTransfer.Clipboard.SetContent(data); } catch (Exception ex) { Journal.Log(ex); return; }
                    glyph.Glyph = "\uE73E";
                    var timer = DispatcherQueue.CreateTimer();
                    timer.Interval = TimeSpan.FromMilliseconds(1200);
                    timer.IsRepeating = false;
                    timer.Tick += (_, _) => glyph.Glyph = "\uE8C8";
                    timer.Start();
                });
                button.VerticalAlignment = VerticalAlignment.Top;
                button.Margin = new Thickness(6, -3, -6, 0);
                Grid.SetColumn(button, 2);
                row.Children.Add(button);
            }
            row.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = new SolidColorBrush(Muted), FontFamily = Look.UiFont });
            var v = new TextBlock
            {
                Text = value, FontSize = 12, Foreground = new SolidColorBrush(Look.Text), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, FontFamily = Look.UiFont,
            };
            Grid.SetColumn(v, 1);
            row.Children.Add(v);
            stack.Children.Add(row);
        }
        Line(L.T("extensions.about.type"), ExtensionsHub.TypeText(e));
        Line(L.T("extensions.about.state"), set.IsOn(e.Id)
            ? set.Paused ? L.T("extensions.about.on_paused") : L.T("extensions.about.on")
            : set.Paused ? L.T("extensions.about.off_paused") : L.T("extensions.about.off"));
        Line("ID", e.Id, copy: true);
        Line(L.T("extensions.about.updated"), L.Date(e.UpdatedUtc.ToLocalTime(), "d MMMM yyyy, HH:mm"));
        if (e.IsDev && e.SourcePath != null) Line(L.T("extensions.about.folder"), e.SourcePath, copy: true);
        var store = ExtensionLibrary.StoreUrl(e.Id);
        var inStore = e.FromStore || info.UpdateUrl?.Contains("google.com") == true || e.Source == ExtensionSource.Imported;
        if (inStore) Line("Web Store", store, copy: true);
        if (info.Permissions.Count > 0) Line(L.T("extensions.about.permissions"), string.Join(", ", info.Permissions));

        if (set.IsOpenProfile) // incognito works with the open profile's extensions
        {
            var incognito = IncognitoCheck.Create(e, about: true);
            incognito.Margin = new Thickness(0, 4, 0, 8);
            stack.Children.Add(incognito);
        }

        var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var on = set.IsOn(e.Id);
        void Btn(string caption, Action click, bool primary = false, bool enabled = true)
        {
            var b = ButtonOf(caption, primary, click);
            b.Margin = new Thickness(0, 0, 8, 8);
            if (!enabled) { b.Opacity = 0.4; b.IsHitTestVisible = false; }
            wrap.Children.Add(b);
        }
        if (inStore) Btn(L.T("extensions.open_in_store"), () => Finish("store"));
        if (e.IsDev && e.SourcePath != null) Btn(L.T("common.open_folder"), () => System.Diagnostics.Process.Start("explorer.exe", "\"" + e.SourcePath + "\""));
        if (ExtensionsHub.HasOptions(e)) Btn(L.T("extensions.options"), () => Finish("options"), enabled: set.IsEnabled(e.Id));
        Btn(L.T("extensions.download_crx"), () => _ = ExtensionsHub.DownloadPackageAsync(e, true));
        Btn(L.T("extensions.download_zip"), () => _ = ExtensionsHub.DownloadPackageAsync(e, false));
        Btn(on ? L.T("common.turn_off") : L.T("common.turn_on"), () => { _ = set.SetEnabledAsync(e.Id, !on); Finish(null); });
        Btn(L.T("common.delete_ellipsis"), () => { Finish(null); _ = set.AskRemoveAsync(e); });
        stack.Children.Add(wrap);

        _nextWidth = 520;
        return Run<object?>(stack, _ => { }, () => null, dismissOnClick: true)
            .ContinueWith(t => t.Result as string, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Import of extensions from Yandex Browser or Google Chrome: choose which and install (like ExtensionImportDialog of the WPF version).</summary>
    public async Task ImportExtensions(ExtensionImport.Source source)
    {
        List<ExtensionImport.Item> items;
        try { items = await Task.Run(() => ExtensionImport.ReadItems(source)); }
        catch (Exception ex) { await Info(L.T("extensions.import.read_failed_title"), ex.Message); return; }
        if (items.Count == 0) { await Info(source.Title, L.T("extensions.import.nothing_text")); return; }

        var stack = new StackPanel();
        stack.Children.Add(Heading(L.T("extensions.import.title", ("source", source.Title))));
        stack.Children.Add(new TextBlock
        {
            Text = L.T("extensions.import.text"),
            FontSize = 12, Foreground = new SolidColorBrush(Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), FontFamily = Look.UiFont,
        });

        var list = new StackPanel();
        var boxes = new List<(CheckBox Box, ExtensionImport.Item Item, TextBlock Status)>();
        foreach (var item in items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var installed = ExtensionLibrary.Find(item.Id) != null;
            var (row, box, status) = ExtensionCheck(item.Name + "  " + item.Version + (item.UnpackedPath != null ? "  " + L.T("extensions.unpacked_note") : ""),
                installed ? L.T("extensions.install_state.already") : item.Enabled ? "" : L.T("extensions.install_state.off"),
                on: !installed && item.Id != ExtensionLibrary.ManagerExtensionId, enabled: item.Id != ExtensionLibrary.ManagerExtensionId);
            list.Children.Add(row);
            boxes.Add((box, item, status));
        }
        stack.Children.Add(new ScrollViewer { Content = list, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) });

        var withData = new CheckBox
        {
            IsChecked = true, Margin = new Thickness(0, 0, 0, 10), MinWidth = 0,
            Content = new TextBlock
            {
                Text = L.T("extensions.import.with_data"),
                Foreground = new SolidColorBrush(Look.Text), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont,
            },
        };
        stack.Children.Add(withData);
        var progress = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont };
        stack.Children.Add(progress);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var close = ButtonOf(L.T("common.close"), false, () => Finish(null));
        FrameworkElement go = null!;
        go = ButtonOf(L.T("extensions.import.import_button"), true, () => _ = Go());
        buttons.Children.Add(go);
        buttons.Children.Add(close);
        stack.Children.Add(buttons);

        async Task Go()
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).ToList();
            if (chosen.Count == 0) return;
            go.IsHitTestVisible = false;
            go.Opacity = 0.4;
            foreach (var b in boxes) b.Box.IsEnabled = false;
            int ok = 0, failed = 0;
            for (var i = 0; i < chosen.Count; i++)
            {
                var (_, item, status) = chosen[i];
                if (ExtensionLibrary.Find(item.Id) != null)
                {
                    status.Text = withData.IsChecked == true ? L.T("extensions.import.data_only") : L.T("extensions.install_state.already");
                    continue;
                }
                progress.Text = L.T("extensions.install_state.progress", ("index", i + 1), ("total", chosen.Count), ("name", item.Name));
                status.Text = L.T("extensions.install_state.installing");
                try
                {
                    var entry = await ExtensionImport.ImportAsync(item);
                    if (item.Enabled) await ExtensionsHub.InstalledAsync(entry);
                    else if (ExtensionsHub.Runtime is { } rt) { rt.StateOf(entry.Id).Hidden = false; await ExtensionsHub.SyncAsync(); }
                    status.Text = L.T("extensions.install_state.done");
                    ok++;
                }
                catch (Exception ex)
                {
                    Journal.Log(new Exception("Import of \"" + item.Name + "\": " + ex.Message, ex));
                    status.Text = L.T("extensions.install_state.failed", ("error", ex.Message));
                    failed++;
                }
            }
            ExtensionsHub.WatchUnpacked();
            ExtensionsHub.RaiseChanged();
            var data = 0;
            if (withData.IsChecked == true)
            {
                var ids = chosen.Where(c => ExtensionLibrary.Find(c.Item.Id) != null).Select(c => c.Item.Id).ToList();
                var profile = ExtensionsHub.ProfileId;
                progress.Text = L.T("extensions.import.copying_data");
                try { data = await Task.Run(() => ExtensionImport.StageData(source, ids, profile)); }
                catch (Exception ex) { Journal.Log(new Exception("Extension settings were not copied: " + ex.Message, ex)); }
            }
            LabelOf(close).Text = L.T("common.done"); // as in WPF: after import "Close" → "Done"
            progress.Text = (failed > 0 ? L.T("extensions.install_result_failed", ("ok", ok), ("failed", failed)) : L.T("extensions.install_result", ("ok", ok))) +
                (data > 0 ? " " + L.T("extensions.import.data_after_restart", ("count", data)) : "");
        }

        _nextWidth = 560;
        await Run<object?>(stack, _ => { }, () => null);
    }

    /// <summary>A row with an extension in the install dialog: a checkbox with the name and the state on the right.</summary>
    private static (Grid Row, CheckBox Box, TextBlock Status) ExtensionCheck(string name, string state, bool on, bool enabled)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var status = new TextBlock
        {
            FontSize = 11, Foreground = new SolidColorBrush(Muted), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), FontFamily = Look.UiFont,
            MaxWidth = 240, TextWrapping = TextWrapping.Wrap, // a long failure reason wraps instead of going out of the window
            Text = state,
        };
        Grid.SetColumn(status, 1);
        var box = new CheckBox
        {
            IsChecked = on, IsEnabled = enabled, MinWidth = 0,
            Content = new TextBlock
            {
                Text = name, Foreground = new SolidColorBrush(Look.Text), FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Look.UiFont,
            },
        };
        row.Children.Add(box);
        row.Children.Add(status);
        return (row, box, status);
    }

    /// <summary>
    /// Install extensions from a list in a file: all that are absent here, or disabled while enabled in the list, are checked.
    /// Already downloaded ones (files are shared by profiles) are not downloaded again, only enabled.
    /// </summary>
    public async Task InstallExtensionList(string fileName, ExtensionListFile.Content content, ProfileExtensions set)
    {
        if (content.Items.Count == 0)
        {
            await Info(L.T("extensions.from_list.empty_title"), L.T("extensions.from_list.empty_text", ("file", fileName)));
            return;
        }
        if (set.Runtime is not { } running) { await Info(L.T("extensions.from_list.loading_title"), L.T("extensions.from_list.loading_text")); return; }

        var stack = new StackPanel();
        stack.Children.Add(Heading(L.T("extensions.from_list.title")));
        stack.Children.Add(new TextBlock
        {
            Text = L.T("extensions.from_list.text") +
                   (content.Unread > 0 ? " " + L.T("extensions.from_list.unread_lines", ("count", content.Unread)) : ""),
            FontSize = 12, Foreground = new SolidColorBrush(Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), FontFamily = Look.UiFont,
        });

        var list = new StackPanel();
        var boxes = new List<(CheckBox Box, ExtensionListFile.Item Item, TextBlock Status)>();
        foreach (var item in content.Items)
        {
            var (state, can) = StateOf(item);
            var (row, box, status) = ExtensionCheck(item.Name + "  " + item.Version + (item.Folder != null ? "  " + L.T("extensions.unpacked_note") : ""), state, on: can, enabled: can);
            ToolTipService.SetToolTip(row, item.Folder ?? item.Id);
            list.Children.Add(row);
            if (can) boxes.Add((box, item, status));
        }
        stack.Children.Add(new ScrollViewer { Content = list, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) });
        var progress = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont };
        if (boxes.Count == 0) progress.Text = L.T("extensions.from_list.nothing_new");
        stack.Children.Add(progress);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var close = ButtonOf(L.T("common.close"), false, () => Finish(null, stack));
        if (boxes.Count > 0)
        {
            FrameworkElement go = null!;
            go = ButtonOf(L.T("common.install"), true, () => _ = Go(go));
            buttons.Children.Add(go);
        }
        buttons.Children.Add(close);
        stack.Children.Add(buttons);

        (string State, bool Can) StateOf(ExtensionListFile.Item item)
        {
            if (item.Id == ExtensionLibrary.ManagerExtensionId) return (L.T("extensions.install_state.built_in"), false);
            if (ExtensionListFile.Installed(item) is { } have)
            {
                if (set.IsOn(have.Id) || (!item.Enabled && !set.IsHidden(have.Id))) return (L.T("extensions.install_state.already"), false);
                return (item.Enabled ? L.T("extensions.install_state.will_turn_on") : L.T("extensions.install_state.present_off"), true);
            }
            if (item.Folder != null && !File.Exists(Path.Combine(item.Folder, "manifest.json"))) return (L.T("extensions.install_state.folder_missing"), false);
            return (item.Enabled ? "" : L.T("extensions.install_state.off"), true);
        }

        async Task Go(FrameworkElement go)
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).ToList();
            if (chosen.Count == 0) return;
            go.IsHitTestVisible = false;
            go.Opacity = 0.4;
            foreach (var b in boxes) b.Box.IsEnabled = false;
            int ok = 0, failed = 0;
            for (var i = 0; i < chosen.Count; i++)
            {
                var (_, item, status) = chosen[i];
                progress.Text = L.T("extensions.install_state.progress", ("index", i + 1), ("total", chosen.Count), ("name", item.Name));
                status.Text = L.T("extensions.install_state.installing");
                try
                {
                    var entry = ExtensionListFile.Installed(item) ?? await ExtensionListFile.InstallAsync(item);
                    // While downloading, the profile could have been switched: we enable nothing in another profile.
                    if (set.Runtime != running) return;
                    if (item.Enabled) await set.InstalledAsync(entry);
                    else
                    {
                        running.StateOf(entry.Id).Hidden = false;
                        set.Save();
                        await ExtensionsHub.SyncAsync();
                    }
                    status.Text = L.T("extensions.install_state.done");
                    ok++;
                }
                catch (Exception ex)
                {
                    Journal.Log(new Exception("Install from list of \"" + item.Name + "\": " + ex.Message, ex));
                    status.Text = ex is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NoContent } or InvalidDataException && item.Id != null
                        ? L.T("extensions.install_state.not_in_store") : L.T("extensions.install_state.failed", ("error", ex.Message));
                    failed++;
                }
            }
            ExtensionsHub.WatchUnpacked();
            ExtensionsHub.RaiseChanged();
            LabelOf(close).Text = L.T("common.done");
            progress.Text = (failed > 0 ? L.T("extensions.install_result_failed", ("ok", ok), ("failed", failed)) : L.T("extensions.install_result", ("ok", ok))) +
                (set.Paused ? " " + L.T("extensions.from_list.paused_note") : "");
        }

        _nextWidth = 560;
        await Run<object?>(stack, _ => { }, () => null);
    }
}
