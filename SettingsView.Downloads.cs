using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Страница «Загрузки»: кнопка менеджера, папка для файлов и сам список загрузок.</summary>
public partial class SettingsView
{
    public void ShowDownloadsPage()
    {
        var index = Array.FindIndex(_pages, p => p.Build == BuildDownloads);
        if (index < 0 || Nav.Children[index] is not RadioButton item) return;
        if (Searching) ClearSearch();
        if (item.IsChecked == true) Rebuild();
        else item.IsChecked = true;
    }

    private void BuildDownloads()
    {
        var s = _settings;
        Chips("Кнопка у строки адреса", "Кнопка со стрелкой справа от расширений открывает менеджер загрузок. Если её скрыть, загрузки видны только здесь.",
            s.DownloadButton, v => s.DownloadButton = v,
            (DownloadButtonMode.Always, "Всегда"), (DownloadButtonMode.WhenActive, "Пока качается или есть новые файлы"), (DownloadButtonMode.Never, "Не показывать"));

        // Значок кнопки: стандартная стрелка или своя картинка.
        var iconRow = new StackPanel { Orientation = Orientation.Horizontal };
        FrameworkElement preview;
        if (MainWindow.DownloadButtonIcon(s.DownloadButtonIcon) is { } own)
        {
            var img = new Image { Source = own, Width = 22, Height = 22 };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            preview = img;
        }
        else
        {
            var glyph = new TextBlock { Text = "", FontSize = 18, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
            glyph.SetResourceReference(TextBlock.FontFamilyProperty, "IconFont");
            glyph.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
            preview = glyph;
        }
        iconRow.Children.Add(new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(8), Margin = new Thickness(0, 0, 10, 0),
            Background = (Brush)FindResource("BarBrush"), Child = preview,
        });
        var pickIcon = new Button
        {
            Style = (Style)FindResource("DialogButton"), Content = "Своя картинка…", VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "PNG, JPG, ICO, BMP или GIF — лучше квадратная, с прозрачным фоном",
        };
        pickIcon.Click += (_, _) =>
        {
            if (PickIconFile() is not { } icon) return;
            s.DownloadButtonIcon = icon;
            Notify();
            Rebuild();
        };
        iconRow.Children.Add(pickIcon);
        if (s.DownloadButtonIcon != null)
        {
            var std = new Button { Style = (Style)FindResource("DialogButton"), Content = "Стандартный", Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            std.Click += (_, _) => { s.DownloadButtonIcon = null; Notify(); Rebuild(); };
            iconRow.Children.Add(std);
        }
        Row("Значок кнопки", "Кнопка менеджера загрузок справа от строки адреса.", iconRow);

        var folderText = new TextBlock
        {
            Text = Downloads.Folder(), Foreground = (Brush)FindResource("MutedBrush"), FontSize = 12.5, MaxWidth = 260,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
        };
        folderText.ToolTip = folderText.Text;
        var change = new Button { Style = (Style)FindResource("DialogButton"), Content = "Изменить…" };
        change.Click += (_, _) =>
        {
            var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "Папка для загрузок", InitialDirectory = Downloads.Folder() };
            if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
            s.DownloadFolder = dialog.FolderName;
            Notify();
            Rebuild();
        };
        var folderRow = new StackPanel { Orientation = Orientation.Horizontal };
        folderRow.Children.Add(folderText);
        folderRow.Children.Add(change);
        if (!string.IsNullOrWhiteSpace(s.DownloadFolder))
        {
            var reset = new Button { Style = (Style)FindResource("DialogButton"), Content = "По умолчанию", Margin = new Thickness(8, 0, 0, 0), ToolTip = Downloads.DefaultFolder() };
            reset.Click += (_, _) => { s.DownloadFolder = null; Notify(); Rebuild(); };
            folderRow.Children.Add(reset);
        }
        Row("Папка для загрузок", "Куда сохраняются скачанные файлы — со страниц и из расширений.", folderRow);
        Switch("Спрашивать, куда сохранить", "Перед каждой загрузкой выбирать папку и имя файла.", s.DownloadAsk, v => s.DownloadAsk = v);

        Group("Загрузки");
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var open = new Button { Style = (Style)FindResource("DialogButton"), Content = "Открыть папку" };
        open.Click += (_, _) => Downloads.OpenFolder();
        var clear = new Button { Style = (Style)FindResource("DialogButton"), Content = "Очистить список", Margin = new Thickness(8, 0, 0, 0) };
        clear.Click += (_, _) => Downloads.Clear();
        actions.Children.Add(open);
        actions.Children.Add(clear);
        Row("Список загрузок", "Щелчок по файлу открывает его. Очистка убирает законченные загрузки из списка (сами файлы остаются).", actions);
        Body.Children.Add(new Border
        {
            Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F)), CornerRadius = new CornerRadius(10),
            Padding = new Thickness(8), Margin = new Thickness(0, 8, 0, 0), Child = DownloadsView.Build(),
        });
    }
}
