using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Импорт расширений из Яндекс Браузера или Google Chrome: выбрать, какие, и поставить.</summary>
public static class ExtensionImportDialog
{
    public static void Show(ExtensionImport.Source source, Window? owner) => _ = ShowAsync(source, owner);

    private static async Task ShowAsync(ExtensionImport.Source source, Window? owner)
    {
        try { await ShowCoreAsync(source, owner); }
        catch (Exception ex) { App.Log(ex); }
    }

    private static async Task ShowCoreAsync(ExtensionImport.Source source, Window? owner)
    {
        List<ExtensionImport.Item> items;
        // Чтение профиля другого браузера (манифесты, локали) — в фоне: окно не замирает.
        try { items = await Task.Run(() => ExtensionImport.ReadItems(source)); }
        catch (Exception ex) { Dialogs.Info(owner, "Не удалось прочитать расширения", ex.Message); return; }
        if (items.Count == 0) { Dialogs.Info(owner, source.Title, "В этом профиле нет расширений, которые можно перенести."); return; }

        var w = Dialogs.Frame(owner, out var stack, 520);
        var text = (Brush)w.FindResource("TextBrush");
        var muted = (Brush)w.FindResource("MutedBrush");
        stack.Children.Add(new TextBlock { Text = "Импорт расширений: " + source.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, Foreground = text, Margin = new Thickness(0, 0, 0, 6), TextWrapping = TextWrapping.Wrap });
        stack.Children.Add(new TextBlock
        {
            Text = "Расширения из Web Store ставятся свежими оттуда, остальные копируются. Включены будут те, что включены там. " +
                   "У уже установленных можно перенести только настройки — отметьте их.",
            FontSize = 12, Foreground = muted, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10),
        });

        var list = new StackPanel();
        var boxes = new List<(CheckBox Box, ExtensionImport.Item Item, TextBlock Status)>();
        foreach (var item in items.OrderBy(i => i.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var installed = ExtensionLibrary.Find(item.Id) != null;
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
            var status = new TextBlock { FontSize = 11, Foreground = muted, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
            status.Text = installed ? "уже есть" : item.Enabled ? "" : "выключено";
            DockPanel.SetDock(status, Dock.Right);
            row.Children.Add(status);
            var box = new CheckBox
            {
                IsChecked = !installed && item.Id != ExtensionLibrary.ManagerExtensionId,
                IsEnabled = item.Id != ExtensionLibrary.ManagerExtensionId,
                Foreground = text, VerticalContentAlignment = VerticalAlignment.Center,
                Content = new TextBlock { Text = item.Name + "  " + item.Version + (item.UnpackedPath != null ? "  (распакованное)" : ""), Foreground = text, FontSize = 13, TextTrimming = TextTrimming.CharacterEllipsis },
            };
            row.Children.Add(box);
            list.Children.Add(row);
            boxes.Add((box, item, status));
        }
        stack.Children.Add(new ScrollViewer { Content = list, MaxHeight = 420, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, 0, 12) });

        var withData = new CheckBox
        {
            IsChecked = true, Foreground = text, Margin = new Thickness(0, 0, 0, 10), VerticalContentAlignment = VerticalAlignment.Center,
            Content = new TextBlock
            {
                Text = "Перенести и настройки расширений (их chrome.storage). Они заменят здешние и применятся при следующем запуске браузера.",
                Foreground = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap,
            },
        };
        stack.Children.Add(withData);
        var progress = new TextBlock { FontSize = 12, Foreground = muted, Margin = new Thickness(0, 0, 0, 10), TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(progress);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var go = new Button { Style = (Style)w.FindResource("PrimaryButton"), Content = "Импортировать", IsDefault = true };
        var close = new Button { Style = (Style)w.FindResource("DialogButton"), Content = "Закрыть", Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        close.Click += (_, _) => w.Close();
        buttons.Children.Add(go);
        buttons.Children.Add(close);
        stack.Children.Add(buttons);

        go.Click += async (_, _) =>
        {
            var chosen = boxes.Where(b => b.Box.IsChecked == true).ToList();
            if (chosen.Count == 0) return;
            go.IsEnabled = false;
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
                    else if (ExtensionsHub.Runtime is { } rt) { rt.StateOf(entry.Id).Hidden = false; await rt.SyncAsync(); }
                    status.Text = "готово";
                    ok++;
                }
                catch (Exception ex)
                {
                    App.Log(new Exception("Импорт «" + item.Name + "»: " + ex.Message, ex));
                    status.Text = "не получилось";
                    status.ToolTip = ex.Message;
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
                catch (Exception ex) { App.Log(new Exception("Настройки расширений не скопировались: " + ex.Message, ex)); }
            }
            progress.Text = $"Готово: {ok}" + (failed > 0 ? $", не получилось: {failed} (наведите на «не получилось», чтобы увидеть причину)" : "") + "." +
                (data > 0 ? $" Настройки {data} расширений применятся при следующем запуске браузера (Выход в трее и запустить снова)." : "");
            close.Content = "Готово";
        };
        w.ShowDialog();
    }
}
