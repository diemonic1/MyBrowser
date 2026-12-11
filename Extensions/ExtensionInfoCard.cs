using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Карточка «i»: описание, версия, тип, ссылка в Web Store, скачать, параметры, удалить.</summary>
public static class ExtensionInfoCard
{
    /// <summary>Показывает карточку; <paramref name="onLeave"/> — перед уходом на другую страницу (Web Store, параметры).</summary>
    public static Window Show(ExtensionEntry e, Window? owner, Action? onLeave = null)
    {
        var info = ExtensionLibrary.Info(e);
        var w = Dialogs.Frame(owner, out var stack, 480);
        w.Title = ExtensionsHub.DisplayName(e);
        var text = (Brush)w.FindResource("TextBrush");
        var muted = (Brush)w.FindResource("MutedBrush");

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 12) };
        if (ExtensionsHub.Icon(e, 96) is { } icon)
        {
            var img = new Image { Source = icon, Width = 48, Height = 48, Margin = new Thickness(0, 0, 14, 0), VerticalAlignment = VerticalAlignment.Top };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            head.Children.Add(img);
        }
        var names = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        names.Children.Add(new TextBlock { Text = ExtensionsHub.DisplayName(e), FontSize = 17, FontWeight = FontWeights.SemiBold, Foreground = text, TextWrapping = TextWrapping.Wrap });
        names.Children.Add(new TextBlock { Text = "Версия " + e.Version + (e.IsDev ? " · dev" : ""), FontSize = 12, Foreground = muted, Margin = new Thickness(0, 3, 0, 0) });
        head.Children.Add(names);
        stack.Children.Add(head);

        if (info.Description.Length > 0)
            stack.Children.Add(new TextBlock { Text = info.Description, FontSize = 13, Foreground = text, TextWrapping = TextWrapping.Wrap, LineHeight = 19, Margin = new Thickness(0, 0, 0, 12) });

        void Line(string label, string value, Action? copy = null)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            row.Children.Add(new TextBlock { Text = label, Width = 110, FontSize = 12, Foreground = muted });
            if (copy != null)
            {
                var b = new Button { Style = (Style)w.FindResource("LinkButton"), Content = "Копировать", FontSize = 12, Margin = new Thickness(8, 0, 0, 0) };
                b.Click += (_, _) => copy();
                DockPanel.SetDock(b, Dock.Right);
                row.Children.Add(b);
            }
            row.Children.Add(new TextBlock { Text = value, FontSize = 12, Foreground = text, TextWrapping = TextWrapping.Wrap });
            stack.Children.Add(row);
        }
        Line("Тип", ExtensionsHub.TypeText(e));
        Line("Состояние", ExtensionsHub.IsEnabled(e.Id) ? "Включено в этом профиле" : "Выключено в этом профиле");
        Line("ID", e.Id, () => Copy(e.Id));
        Line("Обновлено", e.UpdatedUtc.ToLocalTime().ToString("d MMMM yyyy, HH:mm"));
        if (e.IsDev && e.SourcePath != null) Line("Папка", e.SourcePath, () => Copy(e.SourcePath));
        var store = ExtensionLibrary.StoreUrl(e.Id);
        var inStore = e.FromStore || info.UpdateUrl?.Contains("google.com") == true || e.Source == ExtensionSource.Imported;
        if (inStore) Line("Web Store", store, () => Copy(store));
        if (info.Permissions.Count > 0) Line("Разрешения", string.Join(", ", info.Permissions));

        var buttons = new WrapPanel { Margin = new Thickness(0, 10, 0, 0) };
        Button Btn(string caption, Action click, bool primary = false)
        {
            var b = new Button { Style = (Style)w.FindResource(primary ? "PrimaryButton" : "DialogButton"), Content = caption, Margin = new Thickness(0, 0, 8, 8), Padding = new Thickness(14, 7, 14, 7) };
            b.Click += (_, _) => click();
            buttons.Children.Add(b);
            return b;
        }
        if (inStore) Btn("Открыть в Web Store", () => { w.Close(); onLeave?.Invoke(); ExtensionsHub.OpenUrl(store); });
        if (e.IsDev && e.SourcePath != null) Btn("Открыть папку", () => Process.Start("explorer.exe", "\"" + e.SourcePath + "\""));
        if (ExtensionsHub.HasOptions(e)) Btn("Параметры", () => { w.Close(); onLeave?.Invoke(); ExtensionsHub.OpenOptions(e.Id); }).IsEnabled = ExtensionsHub.IsEnabled(e.Id);
        Btn("Скачать CRX", () => _ = ExtensionsHub.DownloadPackageAsync(e, true, w));
        Btn("Скачать ZIP", () => _ = ExtensionsHub.DownloadPackageAsync(e, false, w));
        var on = ExtensionsHub.IsEnabled(e.Id);
        Btn(on ? "Выключить" : "Включить", () => { _ = ExtensionsHub.SetEnabledAsync(e.Id, !on); w.Close(); });
        Btn("Удалить…", async () => { w.Hide(); await ExtensionsHub.AskRemoveAsync(e, owner); w.Close(); });
        stack.Children.Add(buttons);

        var close = new Button { Style = (Style)w.FindResource("DialogButton"), Content = "Закрыть", HorizontalAlignment = HorizontalAlignment.Right, IsCancel = true };
        close.Click += (_, _) => w.Close();
        stack.Children.Add(close);
        w.Show();
        w.Activate();
        return w;
    }

    private static void Copy(string text)
    {
        try { Clipboard.SetText(text); } catch { /* буфер занят */ }
    }
}
