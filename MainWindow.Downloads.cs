using System.Windows;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser;

/// <summary>
/// Кнопка менеджера загрузок справа от расширений (счётчик — сколько файлов качается сейчас) и подключение загрузок
/// страниц к менеджеру (Downloads).
/// </summary>
public partial class MainWindow
{
    /// <summary>Фоновые вкладки, открытые только ради «Скачать снова»: закрываются, когда загрузка началась.</summary>
    private static readonly HashSet<BrowserTab> _retryTabs = new();

    private void InitDownloads()
    {
        Action changed = () => Dispatcher.BeginInvoke(UpdateDownloadsButton);
        Downloads.Changed += changed;
        Closed += (_, _) => Downloads.Changed -= changed;
        if (_isPrimary)
        {
            Downloads.Ui = () => _ui;
            Downloads.Retry = url => (FocusedWindow() ?? this).RetryDownload(url);
            Downloads.Notice += (d, finished) => (FocusedWindow() ?? this).ShowDownloadNotice(d, finished);
        }
        UpdateDownloadsButton();
    }

    /// <summary>Загрузки страницы — в менеджер (из WireAsync).</summary>
    private void WireDownloads(PageHost host, CoreWebView2 cw)
    {
        if (host is BrowserTab tab)
            Downloads.Attach(cw, () => _retryTabs.Contains(tab), () =>
            {
                _retryTabs.Remove(tab);
                Dispatcher.BeginInvoke(() => (WindowOf(tab) ?? this).RemoveTab(tab, dispose: true));
            });
        else Downloads.Attach(cw, () => false, () => { });
    }

    private void RetryDownload(string url)
    {
        var tab = CreateTab(insertAfter: _active as BrowserTab);
        _retryTabs.Add(tab);
        _ = InitAsync(tab, url);
    }

    private void UpdateDownloadsButton()
    {
        var active = Downloads.ActiveCount;
        DownloadsButton.Visibility = _ui.DownloadButton switch
        {
            DownloadButtonMode.Never => Visibility.Collapsed,
            DownloadButtonMode.WhenActive => active > 0 || Downloads.AnyNew ? Visibility.Visible : Visibility.Collapsed,
            _ => Visibility.Visible,
        };
        DownloadsBadge.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
        DownloadsBadgeText.Text = active > 99 ? "99+" : active.ToString();
        DownloadsButton.ToolTip = active > 0 ? $"Загрузки: качается {active}" : "Загрузки";
    }

    private static System.Windows.Media.ImageSource? _defaultDownloadIcon;

    /// <summary>Значок кнопки загрузок: своя картинка пользователя (data-адрес) или стандартная стрелка Assets/download.png.</summary>
    public static System.Windows.Media.ImageSource? DownloadButtonIcon(string? custom)
    {
        if (SearchIcons.Image(custom) is { } own) return own;
        if (_defaultDownloadIcon == null)
        {
            try
            {
                var img = new System.Windows.Media.Imaging.BitmapImage(new Uri("pack://application:,,,/Assets/download.png"));
                img.Freeze();
                _defaultDownloadIcon = img;
            }
            catch (Exception ex) { App.Log(ex); }
        }
        return _defaultDownloadIcon;
    }

    private void ApplyDownloadButtonSize()
    {
        var size = _ui.AddressBarIconSize;
        DownloadsGlyph.FontSize = size;
        var icon = DownloadButtonIcon(_ui.DownloadButtonIcon);
        DownloadsImage.Source = icon;
        DownloadsImage.Width = DownloadsImage.Height = size + 2; // как значок менеджера расширений
        DownloadsImage.Visibility = icon != null ? Visibility.Visible : Visibility.Collapsed;
        DownloadsGlyph.Visibility = icon != null ? Visibility.Collapsed : Visibility.Visible;
        DownloadsButton.Width = Math.Max(32, size + 16);
        DownloadsButton.Height = Math.Max(30, size + 14);
        DownloadsButton.Margin = new Thickness(_ui.AddressBarIconSpacing, 0, 0, 0);
    }

    private Window? _downloadNotice;
    private System.Windows.Threading.DispatcherTimer? _downloadNoticeTimer;

    /// <summary>Короткое сообщение в правом верхнем углу окна: загрузка началась / закончилась (щелчок — открыть).</summary>
    private void ShowDownloadNotice(DownloadRecord d, bool finished)
    {
        if (!IsVisible || WindowState == WindowState.Minimized) return;
        var (glyph, title) = !finished ? ("\uE896", "Скачивается")
            : d.State == DownloadState.Completed ? ("\uE73E", "Скачано") : ("\uE783", "Не удалось скачать");
        var text = new System.Windows.Controls.StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new System.Windows.Controls.TextBlock { Text = title, Foreground = (System.Windows.Media.Brush)FindResource("MutedBrush"), FontSize = 12 });
        text.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = d.FileName, Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"), FontSize = 13.5,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 260,
        });
        var row = new System.Windows.Controls.StackPanel { Orientation = System.Windows.Controls.Orientation.Horizontal };
        var icon = DownloadsView.FileIcon(d.Path);
        row.Children.Add(icon != null
            ? new System.Windows.Controls.Image { Source = icon, Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center }
            : new System.Windows.Controls.TextBlock { Text = glyph, FontFamily = (System.Windows.Media.FontFamily)FindResource("IconFont"), FontSize = 18, Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(text);

        _downloadNotice?.Close();
        var w = new Window
        {
            WindowStyle = WindowStyle.None, AllowsTransparency = true, Background = System.Windows.Media.Brushes.Transparent,
            ShowInTaskbar = false, ShowActivated = false, ResizeMode = ResizeMode.NoResize, SizeToContent = SizeToContent.WidthAndHeight,
            Owner = this, Opacity = 0, Cursor = finished && d.FileExists ? System.Windows.Input.Cursors.Hand : null,
            Content = new System.Windows.Controls.Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x24, 0x24, 0x24)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x3A, 0x3A, 0x3A)),
                BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 16, 9),
                Margin = new Thickness(10), MinWidth = 220, Child = row,
                Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 14, ShadowDepth = 2, Opacity = 0.5 },
            },
        };
        w.MouseLeftButtonUp += (_, _) =>
        {
            w.Close();
            if (d.FileExists) Downloads.Open(d);
            else DownloadsPopup.Toggle(DownloadsButton, this);
        };
        w.Loaded += (_, _) =>
        {
            // Под кнопкой загрузок (или под правым краем строки адреса, если кнопка скрыта), по правому краю окна.
            var anchor = DownloadsButton.IsVisible ? (FrameworkElement)DownloadsButton : ExtBar;
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget == null) return;
            var toDip = source.CompositionTarget.TransformFromDevice;
            var bottom = toDip.Transform(anchor.PointToScreen(new Point(0, anchor.ActualHeight))).Y;
            var right = toDip.Transform(PointToScreen(new Point(ActualWidth, 0))).X;
            w.Left = right - w.ActualWidth - 4;
            w.Top = bottom - 4;
            w.BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)));
        };
        _downloadNotice = w;
        w.Closed += (_, _) => { if (_downloadNotice == w) _downloadNotice = null; };
        w.Show();

        _downloadNoticeTimer?.Stop();
        _downloadNoticeTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(finished ? 4 : 2.5) };
        _downloadNoticeTimer.Tick += (_, _) =>
        {
            _downloadNoticeTimer?.Stop();
            if (w.IsMouseOver) { _downloadNoticeTimer?.Start(); return; }
            var fade = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(250));
            fade.Completed += (_, _) => w.Close();
            w.BeginAnimation(OpacityProperty, fade);
        };
        _downloadNoticeTimer.Start();
    }

    private void Downloads_Click(object sender, RoutedEventArgs e) => DownloadsPopup.Toggle(DownloadsButton, this);

    /// <summary>Страница «Загрузки» в настройках (из попапа менеджера).</summary>
    public void OpenDownloadsSettings()
    {
        OpenSettings(null);
        SettingsPage.ShowDownloadsPage();
    }
}
