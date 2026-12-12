using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Раздел настроек «Расширения»: менеджер расширений (значок, вид попапа, группы), установка и весь список.</summary>
public partial class SettingsView
{
    private bool _extSubscribed;
    private Border? _dropOverlay;

    /// <summary>Переходит на страницу «Расширения».</summary>
    public void ShowExtensionsPage()
    {
        var index = Array.FindIndex(_pages, p => p.Build == BuildExtensions);
        if (index < 0 || Nav.Children[index] is not RadioButton item) return;
        if (Searching) ClearSearch();
        if (item.IsChecked == true) Rebuild();
        else item.IsChecked = true;
    }

    // ───────────── папку перетащили на вкладку настроек — это распакованное расширение ─────────────

    private void InitExtensionDrop()
    {
        AllowDrop = true;
        if (Content is not UIElement root) return;
        Content = null;
        _dropOverlay = new Border
        {
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            Background = new SolidColorBrush(Color.FromArgb(0xD8, 0x10, 0x10, 0x10)),
            BorderBrush = (Brush)FindResource("AccentBrush"), BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(14),
            Margin = new Thickness(12),
            Child = new StackPanel
            {
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Children =
                {
                    new TextBlock { Text = "\uEA86", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 44, Foreground = (Brush)FindResource("AccentBrush"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 0, 0, 14) },
                    new TextBlock { Text = "Отпустите, чтобы добавить распакованное расширение", FontSize = 20, FontWeight = FontWeights.SemiBold, Foreground = (Brush)FindResource("TextBrush"), HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock { Text = "Оно появится с пометкой dev, правки в его папке будут подхватываться сами", FontSize = 13, Foreground = (Brush)FindResource("MutedBrush"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0) },
                },
            },
        };
        var grid = new Grid();
        grid.Children.Add(root);
        grid.Children.Add(_dropOverlay);
        Content = grid;

        DragEnter += OnFolderDrag;
        DragOver += OnFolderDrag;
        DragLeave += (_, e) =>
        {
            var p = e.GetPosition(this);
            if (p.X <= 0 || p.Y <= 0 || p.X >= ActualWidth || p.Y >= ActualHeight) _dropOverlay.Visibility = Visibility.Collapsed;
        };
        Drop += async (_, e) =>
        {
            _dropOverlay.Visibility = Visibility.Collapsed;
            var folders = DroppedFolders(e);
            if (folders.Count == 0) return;
            e.Handled = true;
            ShowExtensionsPage();
            await ExtensionsHub.LoadUnpackedFoldersAsync(folders, Window.GetWindow(this));
        };
    }

    private static List<string> DroppedFolders(DragEventArgs e) =>
        e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] paths
            ? paths.Where(ExtensionsHub.LooksLikeExtension).ToList()
            : new();

    private void OnFolderDrag(object sender, DragEventArgs e)
    {
        var ok = DroppedFolders(e).Count > 0;
        e.Effects = ok ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (_dropOverlay != null) _dropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BuildExtensions()
    {
        if (!_extSubscribed)
        {
            // Подписка на общее (static) событие живёт, только пока настройки на экране: закрытые настройки не держатся в памяти.
            _extSubscribed = true;
            Action changed = () => Dispatcher.BeginInvoke(() =>
            {
                if (IsVisible && !Searching && _pages[_page].Build == BuildExtensions && !Body.IsKeyboardFocusWithin) Rebuild();
            });
            if (IsLoaded) ExtensionsHub.Changed += changed;
            Loaded += (_, _) => { ExtensionsHub.Changed -= changed; ExtensionsHub.Changed += changed; };
            Unloaded += (_, _) => ExtensionsHub.Changed -= changed;
        }
        var owner = Window.GetWindow(this);

        Group("Менеджер расширений");
        Row("Значок кнопки", "Кнопка менеджера справа от строки адреса.", ManagerIconPicker());
        Slider("Размер значков у строки адреса", "Закреплённые расширения, кнопки менеджера расширений и менеджера загрузок.",
            12, 28, 1, _settings.AddressBarIconSize, v => _settings.AddressBarIconSize = v, v => v.ToString("0"));
        Slider("Отступ между значками у строки адреса", "Промежуток между закреплёнными расширениями и кнопками менеджеров.",
            0, 16, 1, _settings.AddressBarIconSpacing, v => _settings.AddressBarIconSpacing = v, v => v.ToString("0"));
        Chips("Вид попапа", "Профессиональный — подробный список с кнопками. Компактный — короткий, как в Яндекс Браузере.",
            _settings.ExtPopupMode, v => _settings.ExtPopupMode = v,
            (ExtPopupMode.Professional, "Профессиональный"), (ExtPopupMode.Compact, "Компактный"));
        GroupsEditor();

        Group("Установка");
        ButtonRow("Chrome Web Store", "На странице расширения появится кнопка «Установить в MyBrowser».", "Открыть магазин",
            () => ExtensionsHub.OpenUrl("https://chromewebstore.google.com/"));
        ButtonRow("Загрузить распакованное", "Папка с manifest.json. Расширение помечается dev, правки в его папке подхватываются сами.",
            "Выбрать папку…", () => _ = ExtensionsHub.LoadUnpackedAsync(owner));
        ImportRow(owner);
        Switch("Обновлять автоматически", "Раз в 6 часов проверять обновления расширений из Chrome Web Store.",
            _settings.ExtAutoUpdate, v => _settings.ExtAutoUpdate = v);
        var check = new Button { Style = (Style)FindResource("DialogButton"), Content = "Проверить сейчас" };
        check.Click += async (_, _) =>
        {
            check.IsEnabled = false;
            check.Content = "Проверяется…";
            var updated = await ExtensionsHub.CheckUpdatesAsync();
            check.Content = updated.Count == 0 ? "Всё обновлено" : "Обновлено: " + updated.Count;
            check.IsEnabled = true;
        };
        Row("Проверить обновления", "Обновления берутся только с сервера Chrome Web Store.", check);

        var visible = ExtensionsHub.Visible;
        Group("Расширения (" + visible.Count + ")");
        if (ExtensionsHub.Runtime == null)
        {
            Note("Расширения ещё загружаются…");
            return;
        }
        Body.Children.Add(new Border
        {
            Background = ExtensionList.Bg, CornerRadius = new CornerRadius(12), Padding = new Thickness(10, 10, 10, 4),
            Child = ExtensionList.Build(true, new ExtensionList.Context { Owner = owner }),
        });
        Note("Включено, закреплено и данные расширений — свои в каждом профиле. Файлы расширений общие: поставили один раз — " +
             "в другом профиле расширение появится выключенным.");
    }

    private FrameworkElement ManagerIconPicker()
    {
        var panel = new WrapPanel { MaxWidth = 430, HorizontalAlignment = HorizontalAlignment.Right };
        var variants = ExtensionsHub.ManagerIconVariants.ToList();
        if (SearchIcons.Image(_settings.ExtButtonCustomIcon) != null) variants.Add("custom");
        foreach (var v in variants)
        {
            var selected = string.Equals(v, _settings.ExtButtonIcon, StringComparison.OrdinalIgnoreCase);
            var img = new Image { Source = ExtensionsHub.ManagerIcon(v, _settings.ExtButtonCustomIcon), Width = 22, Height = 22 };
            RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
            var tile = new Border
            {
                Width = 36, Height = 36, CornerRadius = new CornerRadius(8), Margin = new Thickness(3), Cursor = Cursors.Hand,
                Background = (Brush)FindResource(selected ? "ActiveCardBrush" : "BarBrush"),
                BorderBrush = selected ? (Brush)FindResource("AccentBrush") : Brushes.Transparent, BorderThickness = new Thickness(1.5),
                Child = img, ToolTip = v == "outline" ? "Контур (по умолчанию)" : v == "custom" ? "Своя картинка" : "Вариант " + v[1..],
            };
            var value = v;
            tile.MouseLeftButtonUp += (_, _) =>
            {
                _settings.ExtButtonIcon = value;
                Notify();
                Rebuild();
            };
            panel.Children.Add(tile);
        }
        var pick = new Button
        {
            Style = (Style)FindResource("DialogButton"), Content = "Своя картинка…", Margin = new Thickness(3),
            VerticalAlignment = VerticalAlignment.Center, ToolTip = "PNG, JPG, ICO, BMP или GIF — лучше квадратная, с прозрачным фоном",
        };
        pick.Click += (_, _) =>
        {
            if (PickIconFile() is not { } icon) return;
            _settings.ExtButtonCustomIcon = icon;
            _settings.ExtButtonIcon = "custom";
            Notify();
            Rebuild();
        };
        panel.Children.Add(pick);
        return panel;
    }

    /// <summary>Своя картинка для значка у строки адреса: выбор файла, уменьшение до 96 пикселей. null — отменили или не прочиталась.</summary>
    private string? PickIconFile()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog { Title = "Картинка для значка", Filter = "Картинки|*.png;*.jpg;*.jpeg;*.ico;*.bmp;*.gif" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return null;
        try { return SearchIcons.FromFile(dialog.FileName, 96); }
        catch (Exception ex)
        {
            App.Log(ex);
            Dialogs.Info(Window.GetWindow(this), "Картинка не открылась", "Этот файл не удалось прочитать как картинку. Попробуйте PNG.");
            return null;
        }
    }

    /// <summary>Группы: имена с одним из ключевых слов идут своим разделом (по порядку групп), остальные — в конце.</summary>
    private void GroupsEditor()
    {
        _settings.ExtGroups ??= new();
        var list = new StackPanel { Width = 430 };
        for (var i = 0; i < _settings.ExtGroups.Count; i++)
        {
            var index = i;
            var g = _settings.ExtGroups[i];
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            Button Icon(string glyph, string tip, Action click, bool enabled = true)
            {
                var b = new Button { Style = (Style)FindResource("IconButton"), Content = glyph, ToolTip = tip, FontSize = 11, Width = 28, Height = 28, IsEnabled = enabled };
                b.Click += (_, _) => click();
                buttons.Children.Add(b);
                return b;
            }
            Icon("", "Выше", () => MoveGroup(index, -1), index > 0);
            Icon("", "Ниже", () => MoveGroup(index, 1), index < _settings.ExtGroups.Count - 1);
            Icon("", "Удалить группу", () => { _settings.ExtGroups.RemoveAt(index); GroupsChanged(); });
            DockPanel.SetDock(buttons, Dock.Right);
            row.Children.Add(buttons);
            var box = new TextBox
            {
                Text = g.Keywords, Padding = new Thickness(8, 5, 8, 5), FontSize = 13, VerticalContentAlignment = VerticalAlignment.Center,
                Background = (Brush)FindResource("BarBrush"), Foreground = (Brush)FindResource("TextBrush"),
                BorderBrush = (Brush)FindResource("LineBrush"), CaretBrush = (Brush)FindResource("TextBrush"),
                SelectionBrush = (Brush)FindResource("AccentBrush"), ToolTip = "Ключевые слова через запятую, например: D!EMONIC, YouTube",
            };
            void Commit()
            {
                if (box.Text.Trim() == g.Keywords) return;
                g.Keywords = box.Text.Trim();
                GroupsChanged(rebuild: false);
            }
            box.LostKeyboardFocus += (_, _) => Commit();
            box.KeyDown += (_, e) => { if (e.Key == Key.Enter) { Commit(); Keyboard.ClearFocus(); e.Handled = true; } };
            row.Children.Add(box);
            list.Children.Add(row);
        }
        var add = new Button { Style = (Style)FindResource("DialogButton"), Content = "Добавить группу", HorizontalAlignment = HorizontalAlignment.Left };
        add.Click += (_, _) => { _settings.ExtGroups.Add(new ExtGroup()); GroupsChanged(); };
        list.Children.Add(add);
        Row("Группы", "Расширения, в названии которых есть одно из ключевых слов, идут своим разделом. Порядок групп — порядок разделов.", list);
    }

    private void MoveGroup(int index, int delta)
    {
        var to = index + delta;
        if (to < 0 || to >= _settings.ExtGroups.Count) return;
        (_settings.ExtGroups[index], _settings.ExtGroups[to]) = (_settings.ExtGroups[to], _settings.ExtGroups[index]);
        GroupsChanged();
    }

    private void GroupsChanged(bool rebuild = true)
    {
        Notify();
        ExtensionsHub.RaiseChanged();
        if (rebuild) Rebuild();
    }

    private void ImportRow(Window? owner)
    {
        var b = new Button { Style = (Style)FindResource("DialogButton"), Content = "Выбрать браузер…" };
        b.Click += (_, _) =>
        {
            var sources = ExtensionImport.FindSources();
            var menu = new ContextMenu { PlacementTarget = b, Placement = PlacementMode.Bottom };
            if (sources.Count == 0) menu.Items.Add(new MenuItem { Header = "Яндекс Браузер и Google Chrome не найдены", IsEnabled = false });
            foreach (var s in sources)
            {
                var item = new MenuItem { Header = s.Title };
                item.Click += (_, _) => ExtensionImportDialog.Show(s, owner);
                menu.Items.Add(item);
            }
            menu.IsOpen = true;
        };
        Row("Импорт из другого браузера", "Расширения из Яндекс Браузера или Google Chrome (их настройки не переносятся).", b);
    }
}
