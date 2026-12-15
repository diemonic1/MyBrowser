using System.Collections.Specialized;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shell;

namespace MyBrowser;

/// <summary>Список загрузок (в попапе менеджера загрузок и на странице настроек): обновляется сам.</summary>
public static class DownloadsView
{
    private static readonly Brush Text = Frozen(0xE8, 0xE8, 0xE8);
    private static readonly Brush Muted = Frozen(0x9A, 0x9A, 0x9A);
    private static readonly Brush ErrorBrush = Frozen(0xF0, 0x7A, 0x7A);
    private static readonly Brush Hover = Frozen(0x2C, 0x2C, 0x2C);
    private static readonly Brush Track = Frozen(0x3A, 0x3A, 0x3A);
    private static readonly Brush NewDot = Frozen(0x4C, 0xA8, 0xFF);
    private static readonly IValueConverter BoolToVisibility = new BooleanToVisibilityConverter();

    private static Brush Frozen(byte r, byte g, byte b)
    {
        var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
        brush.Freeze();
        return brush;
    }

    /// <summary>Список загрузок; <paramref name="beforeOpen"/> — перед открытием файла (закрыть попап).</summary>
    public static FrameworkElement Build(Action? beforeOpen = null)
    {
        var list = new StackPanel();
        var empty = new TextBlock
        {
            Text = "Загрузок пока нет", Foreground = Muted, FontSize = 13, Margin = new Thickness(8, 18, 8, 18),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        // Строки по загрузкам не пересоздаются при каждой правке списка — только новые; лишние уходят.
        var rows = new Dictionary<DownloadRecord, FrameworkElement>();
        void Fill()
        {
            var target = new List<UIElement>();
            foreach (var d in Downloads.Items)
            {
                if (!rows.TryGetValue(d, out var row)) rows[d] = row = Row(d, beforeOpen);
                target.Add(row);
            }
            if (Downloads.Items.Count == 0) target.Add(empty);
            var wanted = new HashSet<UIElement>(target);
            foreach (var gone in rows.Where(r => !wanted.Contains(r.Value)).Select(r => r.Key).ToList()) rows.Remove(gone);
            for (var i = list.Children.Count - 1; i >= 0; i--)
                if (!wanted.Contains(list.Children[i])) list.Children.RemoveAt(i);
            for (var i = 0; i < target.Count; i++)
            {
                if (i < list.Children.Count && list.Children[i] == target[i]) continue;
                if (list.Children.Contains(target[i])) list.Children.Remove(target[i]);
                list.Children.Insert(Math.Min(i, list.Children.Count), target[i]);
            }
        }
        // Несколько правок подряд (очистка, повтор) — одно обновление списка.
        var pending = false;
        NotifyCollectionChangedEventHandler changed = (_, _) =>
        {
            if (pending) return;
            pending = true;
            list.Dispatcher.BeginInvoke(() => { pending = false; Fill(); }, System.Windows.Threading.DispatcherPriority.Background);
        };
        list.Loaded += (_, _) =>
        {
            Downloads.Items.CollectionChanged -= changed;
            Downloads.Items.CollectionChanged += changed;
            Fill();
            Downloads.CheckFiles(); // на месте ли скачанные файлы — в фоне
        };
        list.Unloaded += (_, _) => Downloads.Items.CollectionChanged -= changed;
        Fill();
        return list;
    }

    private static FrameworkElement Row(DownloadRecord d, Action? beforeOpen)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new Image { Width = 28, Height = 28, Source = FileIcon(d.Path), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        grid.Children.Add(icon);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var nameLine = new DockPanel();
        var dot = new Ellipse(6, NewDot) { Margin = new Thickness(0, 0, 6, 0), ToolTip = "Новый файл: ещё не открывали" };
        dot.SetBinding(UIElement.VisibilityProperty, new Binding(nameof(DownloadRecord.IsNew)) { Source = d, Converter = BoolToVisibility });
        DockPanel.SetDock(dot, Dock.Left);
        nameLine.Children.Add(dot);
        var name = new TextBlock { Text = d.FileName, Foreground = Text, FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = d.Path };
        nameLine.Children.Add(name);
        info.Children.Add(nameLine);
        var status = new TextBlock { FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        status.SetBinding(TextBlock.TextProperty, new Binding(nameof(DownloadRecord.StatusText)) { Source = d, Mode = BindingMode.OneWay });
        info.Children.Add(status);
        var bar = new ProgressBar { Height = 4, Margin = new Thickness(0, 5, 0, 0), Minimum = 0, Maximum = 1, Background = Track, BorderThickness = new Thickness(0), Foreground = NewDot };
        bar.SetBinding(System.Windows.Controls.Primitives.RangeBase.ValueProperty, new Binding(nameof(DownloadRecord.Progress)) { Source = d, Mode = BindingMode.OneWay });
        info.Children.Add(bar);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);

        var row = new Border
        {
            Child = grid, Padding = new Thickness(10, 8, 8, 8), Margin = new Thickness(0, 0, 0, 2), CornerRadius = new CornerRadius(8),
            Background = Brushes.Transparent,
        };

        void Refresh()
        {
            var active = d.IsActive;
            bar.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
            bar.IsIndeterminate = active && !d.HasTotal && d.State == DownloadState.InProgress;
            status.Foreground = d.State is DownloadState.Failed || d.State == DownloadState.Completed && !d.FileExists ? ErrorBrush : Muted;
            name.FontWeight = d.IsNew ? FontWeights.SemiBold : FontWeights.Normal;
            name.Opacity = d.State is DownloadState.Cancelled or DownloadState.Failed || d.State == DownloadState.Completed && !d.FileExists ? 0.6 : 1;
            row.Cursor = d.FileExists ? Cursors.Hand : null;
            buttons.Children.Clear();
            switch (d.State)
            {
                case DownloadState.InProgress:
                    buttons.Children.Add(Glyph("", "Пауза", () => Downloads.Pause(d)));
                    buttons.Children.Add(Glyph("", "Отменить", () => Downloads.Cancel(d)));
                    break;
                case DownloadState.Paused:
                    buttons.Children.Add(Glyph("", "Продолжить", () => Downloads.Resume(d)));
                    buttons.Children.Add(Glyph("", "Отменить", () => Downloads.Cancel(d)));
                    break;
                case DownloadState.Completed when d.FileExists:
                    buttons.Children.Add(Glyph("", "Показать в папке", () => Downloads.ShowInFolder(d)));
                    break;
                default:
                    buttons.Children.Add(Glyph("", "Скачать снова", () => Downloads.Again(d)));
                    buttons.Children.Add(Glyph("", "Убрать из списка", () => Downloads.Remove(d)));
                    break;
            }
        }
        // Подписка — только пока строка на экране: загрузки живут всё время работы программы, и подписки строк
        // закрытых попапов копились бы (а с ними и сами строки).
        System.ComponentModel.PropertyChangedEventHandler changed = (_, e) =>
        {
            if (e.PropertyName is nameof(DownloadRecord.State) or nameof(DownloadRecord.IsNew) or nameof(DownloadRecord.HasTotal)
                or nameof(DownloadRecord.FileExists))
                row.Dispatcher.BeginInvoke(Refresh);
        };
        var subscribed = false;
        row.Loaded += (_, _) =>
        {
            if (subscribed) return;
            subscribed = true;
            d.PropertyChanged += changed;
            Refresh(); // пока строки не было на экране, загрузка могла поменяться
        };
        row.Unloaded += (_, _) =>
        {
            if (!subscribed) return;
            subscribed = false;
            d.PropertyChanged -= changed;
        };
        Refresh();

        row.MouseEnter += (_, _) => row.Background = Hover;
        row.MouseLeave += (_, _) => row.Background = Brushes.Transparent;
        row.MouseLeftButtonUp += (_, e) =>
        {
            if (e.Handled || !d.FileExists) return;
            beforeOpen?.Invoke();
            Downloads.Open(d);
        };
        row.MouseRightButtonUp += (_, e) => { e.Handled = true; Menu(d, row, beforeOpen); };
        return row;
    }

    private static void Menu(DownloadRecord d, FrameworkElement target, Action? beforeOpen)
    {
        var menu = new ContextMenu { PlacementTarget = target };
        void Item(string text, Action act, bool enabled = true)
        {
            var mi = new MenuItem { Header = text, IsEnabled = enabled };
            mi.Click += (_, _) => act();
            menu.Items.Add(mi);
        }
        Item("Открыть", () => { beforeOpen?.Invoke(); Downloads.Open(d); }, d.FileExists);
        Item("Показать в папке", () => Downloads.ShowInFolder(d));
        menu.Items.Add(new Separator());
        Item("Скачать снова", () => Downloads.Again(d), d.Url.Length > 0);
        Item("Копировать ссылку", () => { try { Clipboard.SetText(d.Url); } catch { /* буфер занят */ } }, d.Url.Length > 0);
        menu.Items.Add(new Separator());
        if (d.IsActive) Item("Отменить загрузку", () => Downloads.Cancel(d));
        Item("Убрать из списка", () => Downloads.Remove(d));
        menu.IsOpen = true;
    }

    private static Button Glyph(string glyph, string tip, Action click)
    {
        var b = new Button
        {
            Style = (Style)Application.Current.FindResource("IconButton"), Width = 30, Height = 30, ToolTip = tip,
            Content = new TextBlock { Text = glyph, FontFamily = (FontFamily)Application.Current.FindResource("IconFont"), FontSize = 13 },
        };
        b.Click += (_, e) => { e.Handled = true; click(); };
        b.MouseLeftButtonUp += (_, e) => e.Handled = true;
        b.PreviewMouseLeftButtonUp += (_, e) => e.Handled = false;
        return b;
    }

    private sealed class Ellipse : Border
    {
        public Ellipse(double size, Brush fill)
        {
            Width = Height = size;
            CornerRadius = new CornerRadius(size / 2);
            Background = fill;
            VerticalAlignment = VerticalAlignment.Center;
        }
    }

    // ───────────────────────────── значки файлов ─────────────────────────────

    private static readonly Dictionary<string, ImageSource?> Icons = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    /// <summary>Значок типа файла из Windows (по расширению; сам файл может ещё не существовать).</summary>
    public static ImageSource? FileIcon(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) ext = ".file";
        if (Icons.TryGetValue(ext, out var cached)) return cached;
        ImageSource? result = null;
        try
        {
            var info = new SHFILEINFO();
            const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0, SHGFI_USEFILEATTRIBUTES = 0x10;
            SHGetFileInfo("x" + ext, 0x80, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON | SHGFI_USEFILEATTRIBUTES);
            if (info.hIcon != IntPtr.Zero)
            {
                var src = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                src.Freeze();
                result = src;
                DestroyIcon(info.hIcon);
            }
        }
        catch { /* без значка */ }
        return Icons[ext] = result;
    }
}

/// <summary>Менеджер загрузок — попап под кнопкой со стрелкой справа от строки адреса (как у Chrome).</summary>
public sealed class DownloadsPopup : Window
{
    private static DownloadsPopup? _open;
    private static FrameworkElement? _closedAnchor;
    private static DateTime _closedUtc;

    private readonly FrameworkElement _anchor;
    private bool _closing;

    public static void Toggle(FrameworkElement anchor, Window owner)
    {
        if (_open is { } o)
        {
            var same = o._anchor == anchor;
            o.CloseNow();
            if (same) return;
        }
        else if (_closedAnchor == anchor && DateTime.UtcNow - _closedUtc < TimeSpan.FromMilliseconds(350)) return;
        _open = new DownloadsPopup(anchor, owner);
        _open.Show();
    }

    private DownloadsPopup(FrameworkElement anchor, Window owner)
    {
        _anchor = anchor;
        Owner = owner;
        Title = "Загрузки";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResize;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(8), UseAeroCaptionButtons = false,
        });
        MinWidth = 320;
        MinHeight = 200;
        var ui = Downloads.Ui();
        Width = Math.Max(MinWidth, ui.DownloadsWidth);
        Height = Math.Max(MinHeight, ui.DownloadsHeight);

        var root = new DockPanel();
        var head = new DockPanel { Margin = new Thickness(16, 12, 10, 8) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var folder = new Button
        {
            Style = (Style)FindResource("IconButton"), Width = 32, Height = 30, ToolTip = "Открыть папку загрузок",
            Content = new TextBlock { Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 15 },
        };
        folder.Click += (_, _) => { CloseNow(); Downloads.OpenFolder(); };
        var clear = new Button { Style = (Style)FindResource("LinkButton"), Content = "Очистить список", FontSize = 13, Margin = new Thickness(8, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        clear.Click += (_, _) => Downloads.Clear();
        buttons.Children.Add(folder);
        buttons.Children.Add(clear);
        DockPanel.SetDock(buttons, Dock.Right);
        head.Children.Add(buttons);
        head.Children.Add(new TextBlock { Text = "Загрузки", Foreground = (Brush)FindResource("TextBrush"), FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        var settings = new Button { Style = (Style)FindResource("LinkButton"), Content = "Настройки загрузок", FontSize = 12.5, Margin = new Thickness(16, 6, 16, 12), HorizontalAlignment = HorizontalAlignment.Left };
        settings.Click += (_, _) => { CloseNow(); (owner as MainWindow)?.OpenDownloadsSettings(); };
        DockPanel.SetDock(settings, Dock.Bottom);
        root.Children.Add(settings);

        root.Children.Add(new ScrollViewer
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(8, 0, 8, 0), Content = DownloadsView.Build(CloseNow),
        });

        var slide = new TranslateTransform(0, -8);
        Opacity = 0;
        Loaded += (_, _) =>
        {
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        };
        Content = new Border
        {
            RenderTransform = slide,
            Background = new SolidColorBrush(Color.FromRgb(0x1F, 0x1F, 0x1F)), CornerRadius = new CornerRadius(12), Margin = new Thickness(8),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)), BorderThickness = new Thickness(1),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.5 },
            Child = root,
        };

        Place();
        Deactivated += (_, _) => CloseNow();
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; CloseNow(); } };
        Closed += (_, _) => { if (_open == this) _open = null; };
    }

    private void Place()
    {
        var source = PresentationSource.FromVisual(_anchor);
        if (source?.CompositionTarget == null) return;
        var toDip = source.CompositionTarget.TransformFromDevice;
        var br = toDip.Transform(_anchor.PointToScreen(new Point(_anchor.ActualWidth, _anchor.ActualHeight)));
        var work = SystemParameters.WorkArea;
        try
        {
            var px = _anchor.PointToScreen(new Point(0, 0));
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)px.X, (int)px.Y)).WorkingArea;
            work = new Rect(toDip.Transform(new Point(screen.Left, screen.Top)), toDip.Transform(new Point(screen.Right, screen.Bottom)));
        }
        catch { /* основной экран */ }
        Height = Math.Min(Height, work.Height - 20);
        Left = Math.Max(work.Left, Math.Min(br.X - Width + 8, work.Right - Width));
        Top = Math.Min(br.Y - 2, work.Bottom - Height);
    }

    private void CloseNow()
    {
        if (_closing) return;
        _closing = true;
        _closedAnchor = _anchor;
        _closedUtc = DateTime.UtcNow;
        var ui = Downloads.Ui();
        ui.DownloadsWidth = Math.Round(Width);
        ui.DownloadsHeight = Math.Round(Height);
        ExtensionsHub.SaveUi();
        Dispatcher.BeginInvoke(() => { try { Close(); } catch { /* уже */ } });
    }
}
