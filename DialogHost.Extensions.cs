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
    /// Карточка «i» расширения (как ExtensionInfoCard WPF-версии): описание, версия, тип, ссылка в Web Store, скачать, параметры,
    /// включить, удалить. Возвращает, куда уйти: «store» (открыть в Web Store), «options» (параметры) или null.
    /// </summary>
    public Task<string?> ExtensionInfo(ExtensionEntry e)
    {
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
            Text = "Версия " + e.Version + (e.IsDev ? " · dev" : ""), FontSize = 12, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 3, 0, 0), FontFamily = Look.UiFont,
        });
        Grid.SetColumn(names, 1);
        head.Children.Add(names);
        // Крестик в правом верхнем углу вместо кнопки «Закрыть» (закрывает и щелчок на фон, и Esc).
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
                // «Копировать»: значок на миг меняется на галочку — видно, что скопировалось.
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
        Line("Тип", ExtensionsHub.TypeText(e));
        Line("Состояние", (ExtensionsHub.IsOn(e.Id) ? "Включено в этом профиле" : "Выключено в этом профиле")
            + (ExtensionsHub.Paused ? " (сейчас отключены все расширения)" : ""));
        Line("ID", e.Id, copy: true);
        Line("Обновлено", e.UpdatedUtc.ToLocalTime().ToString("d MMMM yyyy, HH:mm"));
        if (e.IsDev && e.SourcePath != null) Line("Папка", e.SourcePath, copy: true);
        var store = ExtensionLibrary.StoreUrl(e.Id);
        var inStore = e.FromStore || info.UpdateUrl?.Contains("google.com") == true || e.Source == ExtensionSource.Imported;
        if (inStore) Line("Web Store", store, copy: true);
        if (info.Permissions.Count > 0) Line("Разрешения", string.Join(", ", info.Permissions));

        var incognito = IncognitoCheck.Create(e, about: true);
        incognito.Margin = new Thickness(0, 4, 0, 8);
        stack.Children.Add(incognito);

        var wrap = new WrapPanel { Margin = new Thickness(0, 6, 0, 0) };
        var on = ExtensionsHub.IsOn(e.Id);
        void Btn(string caption, Action click, bool primary = false, bool enabled = true)
        {
            var b = ButtonOf(caption, primary, click);
            b.Margin = new Thickness(0, 0, 8, 8);
            if (!enabled) { b.Opacity = 0.4; b.IsHitTestVisible = false; }
            wrap.Children.Add(b);
        }
        if (inStore) Btn("Открыть в Web Store", () => Finish("store"));
        if (e.IsDev && e.SourcePath != null) Btn("Открыть папку", () => System.Diagnostics.Process.Start("explorer.exe", "\"" + e.SourcePath + "\""));
        if (ExtensionsHub.HasOptions(e)) Btn("Параметры", () => Finish("options"), enabled: ExtensionsHub.IsEnabled(e.Id));
        Btn("Скачать CRX", () => _ = ExtensionsHub.DownloadPackageAsync(e, true));
        Btn("Скачать ZIP", () => _ = ExtensionsHub.DownloadPackageAsync(e, false));
        Btn(on ? "Выключить" : "Включить", () => { _ = ExtensionsHub.SetEnabledAsync(e.Id, !on); Finish(null); });
        Btn("Удалить…", () => { Finish(null); _ = ExtensionsHub.AskRemoveAsync(e); });
        stack.Children.Add(wrap);

        _nextWidth = 520;
        return Run<object?>(stack, _ => { }, () => null, dismissOnClick: true)
            .ContinueWith(t => t.Result as string, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Импорт расширений из Яндекс Браузера или Google Chrome: выбрать, какие, и поставить (как ExtensionImportDialog WPF-версии).</summary>
    public async Task ImportExtensions(ExtensionImport.Source source)
    {
        List<ExtensionImport.Item> items;
        try { items = await Task.Run(() => ExtensionImport.ReadItems(source)); }
        catch (Exception ex) { await Info("Не удалось прочитать расширения", ex.Message); return; }
        if (items.Count == 0) { await Info(source.Title, "В этом профиле нет расширений, которые можно перенести."); return; }

        var stack = new StackPanel();
        stack.Children.Add(Heading("Импорт расширений: " + source.Title));
        stack.Children.Add(new TextBlock
        {
            Text = "Расширения из Web Store ставятся свежими оттуда, остальные копируются. Включены будут те, что включены там. " +
                   "У уже установленных можно перенести только настройки — отметьте их.",
            FontSize = 12, Foreground = new SolidColorBrush(Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), FontFamily = Look.UiFont,
        });

        var list = new StackPanel();
        var boxes = new List<(CheckBox Box, ExtensionImport.Item Item, TextBlock Status)>();
        foreach (var item in items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var installed = ExtensionLibrary.Find(item.Id) != null;
            var (row, box, status) = ExtensionCheck(item.Name + "  " + item.Version + (item.UnpackedPath != null ? "  (распакованное)" : ""),
                installed ? "уже есть" : item.Enabled ? "" : "выключено",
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
                Text = "Перенести и настройки расширений (их chrome.storage). Они заменят здешние и применятся при следующем запуске браузера.",
                Foreground = new SolidColorBrush(Look.Text), FontSize = 12.5, TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont,
            },
        };
        stack.Children.Add(withData);
        var progress = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont };
        stack.Children.Add(progress);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var close = ButtonOf("Закрыть", false, () => Finish(null));
        FrameworkElement go = null!;
        go = ButtonOf("Импортировать", true, () => _ = Go());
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
                    status.Text = withData.IsChecked == true ? "только настройки" : "уже есть";
                    continue;
                }
                progress.Text = $"Ставится {i + 1} из {chosen.Count}: {item.Name}…";
                status.Text = "ставится…";
                try
                {
                    var entry = await ExtensionImport.ImportAsync(item);
                    if (item.Enabled) await ExtensionsHub.InstalledAsync(entry);
                    else if (ExtensionsHub.Runtime is { } rt) { rt.StateOf(entry.Id).Hidden = false; await ExtensionsHub.SyncAsync(); }
                    status.Text = "готово";
                    ok++;
                }
                catch (Exception ex)
                {
                    Journal.Log(new Exception("Импорт «" + item.Name + "»: " + ex.Message, ex));
                    status.Text = "не получилось: " + ex.Message;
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
                progress.Text = "Копируются настройки расширений…";
                try { data = await Task.Run(() => ExtensionImport.StageData(source, ids, profile)); }
                catch (Exception ex) { Journal.Log(new Exception("Настройки расширений не скопировались: " + ex.Message, ex)); }
            }
            LabelOf(close).Text = "Готово"; // как в WPF: после импорта «Закрыть» → «Готово»
            progress.Text = $"Готово: {ok}" + (failed > 0 ? $", не получилось: {failed}" : "") + "." +
                (data > 0 ? $" Настройки {data} расширений применятся при следующем запуске браузера (Выход в трее и запустить снова)." : "");
        }

        _nextWidth = 560;
        await Run<object?>(stack, _ => { }, () => null);
    }

    /// <summary>Строка с расширением в окне установки: галочка с именем и состояние справа.</summary>
    private static (Grid Row, CheckBox Box, TextBlock Status) ExtensionCheck(string name, string state, bool on, bool enabled)
    {
        var row = new Grid { Margin = new Thickness(0, 0, 0, 2) };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var status = new TextBlock
        {
            FontSize = 11, Foreground = new SolidColorBrush(Muted), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), FontFamily = Look.UiFont,
            MaxWidth = 240, TextWrapping = TextWrapping.Wrap, // длинная причина неудачи переносится, а не вылезает за окно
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
    /// Установка расширений из списка в файле: отмечены все, которых здесь нет или которые выключены, а в списке включены.
    /// Уже скачанные (файлы у профилей общие) заново не скачиваются, а только включаются.
    /// </summary>
    public async Task InstallExtensionList(string fileName, ExtensionListFile.Content content)
    {
        if (content.Items.Count == 0)
        {
            await Info("Расширений не нашлось", $"В файле «{fileName}» нет ни ссылок на Chrome Web Store, ни id расширений, ни папок.");
            return;
        }
        if (ExtensionsHub.Runtime == null) { await Info("Расширения ещё загружаются", "Подождите несколько секунд и выберите файл снова."); return; }

        var stack = new StackPanel();
        stack.Children.Add(Heading("Установка расширений из списка"));
        stack.Children.Add(new TextBlock
        {
            Text = "Расширения получат все права, которые запрашивают: ставьте только из списка, которому доверяете. Включены будут те, что включены в списке." +
                   (content.Unread > 0 ? $" Строк, которые не удалось разобрать: {content.Unread}." : ""),
            FontSize = 12, Foreground = new SolidColorBrush(Muted), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10), FontFamily = Look.UiFont,
        });

        var list = new StackPanel();
        var boxes = new List<(CheckBox Box, ExtensionListFile.Item Item, TextBlock Status)>();
        foreach (var item in content.Items)
        {
            var (state, can) = StateOf(item);
            var (row, box, status) = ExtensionCheck(item.Name + "  " + item.Version + (item.Folder != null ? "  (распакованное)" : ""), state, on: can, enabled: can);
            ToolTipService.SetToolTip(row, item.Folder ?? item.Id);
            list.Children.Add(row);
            if (can) boxes.Add((box, item, status));
        }
        stack.Children.Add(new ScrollViewer { Content = list, MaxHeight = 380, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) });
        var progress = new TextBlock { FontSize = 12, Foreground = new SolidColorBrush(Muted), Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont };
        if (boxes.Count == 0) progress.Text = "Ставить нечего: всё, что можно, уже есть.";
        stack.Children.Add(progress);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Spacing = 8 };
        var close = ButtonOf("Закрыть", false, () => Finish(null, stack));
        if (boxes.Count > 0)
        {
            FrameworkElement go = null!;
            go = ButtonOf("Установить", true, () => _ = Go(go));
            buttons.Children.Add(go);
        }
        buttons.Children.Add(close);
        stack.Children.Add(buttons);

        static (string State, bool Can) StateOf(ExtensionListFile.Item item)
        {
            if (item.Id == ExtensionLibrary.ManagerExtensionId) return ("встроено в браузер", false);
            if (ExtensionListFile.Installed(item) is { } have)
            {
                if (ExtensionsHub.IsOn(have.Id) || (!item.Enabled && !ExtensionsHub.IsHidden(have.Id))) return ("уже есть", false);
                return (item.Enabled ? "есть, включится" : "есть, выключено", true);
            }
            if (item.Folder != null && !File.Exists(Path.Combine(item.Folder, "manifest.json"))) return ("папки нет на этом компьютере", false);
            return (item.Enabled ? "" : "выключено", true);
        }

        async Task Go(FrameworkElement go)
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).ToList();
            if (chosen.Count == 0) return;
            go.IsHitTestVisible = false;
            go.Opacity = 0.4;
            foreach (var b in boxes) b.Box.IsEnabled = false;
            var profile = ExtensionsHub.ProfileId;
            int ok = 0, failed = 0;
            for (var i = 0; i < chosen.Count; i++)
            {
                var (_, item, status) = chosen[i];
                progress.Text = $"Ставится {i + 1} из {chosen.Count}: {item.Name}…";
                status.Text = "ставится…";
                try
                {
                    var entry = ExtensionListFile.Installed(item) ?? await ExtensionListFile.InstallAsync(item);
                    // Пока скачивалось, профиль могли сменить: в чужом профиле ничего не включаем.
                    if (ExtensionsHub.ProfileId != profile || ExtensionsHub.Runtime is not { } rt) return;
                    if (item.Enabled) await ExtensionsHub.InstalledAsync(entry);
                    else
                    {
                        rt.StateOf(entry.Id).Hidden = false;
                        ExtensionsHub.Save();
                        await ExtensionsHub.SyncAsync();
                    }
                    status.Text = "готово";
                    ok++;
                }
                catch (Exception ex)
                {
                    Journal.Log(new Exception("Установка из списка «" + item.Name + "»: " + ex.Message, ex));
                    status.Text = ex is System.Net.Http.HttpRequestException { StatusCode: System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.NoContent } or InvalidDataException && item.Id != null
                        ? "нет в Web Store" : "не получилось: " + ex.Message;
                    failed++;
                }
            }
            ExtensionsHub.WatchUnpacked();
            ExtensionsHub.RaiseChanged();
            LabelOf(close).Text = "Готово";
            progress.Text = $"Готово: {ok}" + (failed > 0 ? $", не получилось: {failed}" : "") + "." +
                (ExtensionsHub.Paused ? " Сейчас отключены все расширения: заработают, когда включите их обратно в менеджере." : "");
        }

        _nextWidth = 560;
        await Run<object?>(stack, _ => { }, () => null);
    }
}
