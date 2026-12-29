using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Plan stage 7: downloads. Manager — Downloads.cs (data and engine), list — DownloadsPanel.cs, here: the button right of the address
// bar with a counter of running downloads, the short "Downloading / Downloaded" notice, hooking pages to the manager.
public sealed partial class MainWindow
{
    private Grid _downloadsButton = null!;
    private FontIcon _downloadsGlyph = null!;
    private Border _downloadsBadge = null!;
    private TextBlock _downloadsBadgeText = null!;
    private DownloadsPanel _downloadsPanel = null!;
    private Border _downloadNotice = null!;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _noticeTimer;
    private int _noticeVersion;
    private bool _noticeHovered;

    /// <summary>Background tabs opened only for "Download again": closed once the download starts.</summary>
    private readonly HashSet<BrowserTab> _retryTabs = new();

    /// <summary>Button in the navigation bar (after the address bar). Called from BuildToolbar with the ready bar.</summary>
    private void BuildDownloadsButton(Grid bar)
    {
        var size = _ui.AddressBarIconSize;
        _downloadsGlyph = new FontIcon
        {
            Glyph = "", FontFamily = Look.IconFont, FontSize = size, Foreground = new SolidColorBrush(Look.Text),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        _downloadsBadgeText = new TextBlock
        {
            FontSize = 9.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White),
            FontFamily = new FontFamily("Segoe UI"), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        _downloadsBadge = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0xE5, 0x48, 0x4D)), CornerRadius = new CornerRadius(7), MinWidth = 14, Height = 14,
            Padding = new Thickness(3, 0, 3, 0), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, -8, -6), Visibility = Visibility.Collapsed, IsHitTestVisible = false, Child = _downloadsBadgeText,
        };
        var content = new Grid();
        content.Children.Add(_downloadsGlyph);
        content.Children.Add(_downloadsBadge);
        _downloadsButton = Look.Button(content, Math.Max(32, size + 16), Math.Max(30, size + 14), "", ToggleDownloads);
        _downloadsButton.VerticalAlignment = VerticalAlignment.Center;
        _downloadsButton.Margin = new Thickness(_ui.AddressBarIconSpacing, 0, 0, 0);
        Grid.SetColumn(_downloadsButton, 6);
        bar.Children.Add(_downloadsButton);
        Hint.Attach(_downloadsButton, () => WindowDownloads.ActiveCount > 0 ? L.T("downloads.button_active_tip", ("count", WindowDownloads.ActiveCount)) : L.T("downloads.title"), this, () => HintSide.Below);
    }

    /// <summary>Layers above the page: the downloads list and the short notice. Called from BuildOverlays.</summary>
    private void BuildDownloadsOverlay()
    {
        if (_isPrimary) // one download manager per program
        {
            Downloads.Init(DispatcherQueue);
            Downloads.Hwnd = _hwnd;
            Downloads.Ui = () => _ui;
            Downloads.Retry = (url, context) => (HostFor(context) ?? this).RetryDownload(url, context);
        }
        Downloads.Notice += ShowDownloadNotice;
        WatchDownloads();
        Closed += (_, _) =>
        {
            if (_watchedDownloads != null) _watchedDownloads.Changed -= UpdateDownloadsButton;
            Downloads.Notice -= ShowDownloadNotice;
        };

        _downloadNotice = new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(255, 0x24, 0x24, 0x24)), BorderBrush = new SolidColorBrush(Color.FromArgb(255, 0x3A, 0x3A, 0x3A)),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9, 16, 9), MinWidth = 220,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 14, 0),
            Visibility = Visibility.Collapsed,
        };
        Grid.SetRow(_downloadNotice, 3);
        Grid.SetColumn(_downloadNotice, 1);
        Root.Children.Add(_downloadNotice);
        // The notice does not disappear under the cursor (as in the WPF version): it goes a second after the cursor leaves.
        _downloadNotice.PointerEntered += (_, _) => _noticeHovered = true;
        _downloadNotice.PointerExited += (_, _) =>
        {
            _noticeHovered = false;
            if (_noticeTimer is { IsRunning: false } t && _downloadNotice.Visibility == Visibility.Visible) { t.Interval = TimeSpan.FromSeconds(1); t.Start(); }
        };

        _downloadsPanel = new DownloadsPanel(this, () => WindowDownloads);
        _downloadsPanel.SettingsRequested += () => OpenSettings("downloads");
        Grid.SetRow(_downloadsPanel, 3);
        Grid.SetColumn(_downloadsPanel, 1);
        Root.Children.Add(_downloadsPanel);
        UpdateDownloadsButton();
    }

    /// <summary>Downloads this window shows: of the open profile, or, while an incognito or other profile page is open, of its owner.</summary>
    private DownloadList WindowDownloads => ActiveOther?.Downloads ?? ActiveIncognito?.Downloads ?? Downloads.Open;
    private DownloadList? _watchedDownloads;

    /// <summary>Follow the list the window shows; incognito has a new one after an engine crash.</summary>
    private void WatchDownloads()
    {
        if (_watchedDownloads != null) _watchedDownloads.Changed -= UpdateDownloadsButton;
        _watchedDownloads = WindowDownloads;
        _watchedDownloads.Changed += UpdateDownloadsButton;
    }

    private void ToggleDownloads()
    {
        if (_downloadsPanel.IsOpen)
        {
            _downloadsPanel.Hide();
            return;
        }
        CloseOverlays();
        HideDownloadNotice();
        _downloadsPanel.Show(_ui);
    }

    private Image? _downloadsImage;
    private string? _downloadsIconKey = "";

    /// <summary>Button icon: the user's own picture (data address) or the standard arrow Assets\download.png; no file — a glyph.</summary>
    private async void ApplyDownloadsIcon()
    {
        var key = _ui.DownloadButtonIcon ?? "";
        var size = _ui.AddressBarIconSize;
        if (_downloadsImage != null) _downloadsImage.Width = _downloadsImage.Height = size + 2;
        _downloadsGlyph.FontSize = size;
        if (key == _downloadsIconKey) return;
        _downloadsIconKey = key;
        try
        {
            ImageSource? source = null;
            if (key.IndexOf("base64,", StringComparison.Ordinal) is var i and >= 0)
                source = await TabIcons.DecodeAsync(Convert.FromBase64String(key[(i + 7)..]));
            else
            {
                var file = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "download.png");
                if (System.IO.File.Exists(file)) source = new BitmapImage(new Uri(file));
            }
            if (key != _downloadsIconKey) return; // the setting changed while loading
            if (source == null) { if (_downloadsImage != null) _downloadsImage.Visibility = Visibility.Collapsed; _downloadsGlyph.Visibility = Visibility.Visible; return; }
            if (_downloadsImage == null)
            {
                _downloadsImage = new Image { Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false };
                ((Grid)_downloadsGlyph.Parent).Children.Insert(0, _downloadsImage);
            }
            _downloadsImage.Width = _downloadsImage.Height = size + 2;
            _downloadsImage.Source = source;
            _downloadsImage.Visibility = Visibility.Visible;
            _downloadsGlyph.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void UpdateDownloadsButton()
    {
        ApplyDownloadsIcon();
        var active = WindowDownloads.ActiveCount;
        _downloadsButton.Visibility = _ui.DownloadButton switch
        {
            DownloadButtonMode.Never => Visibility.Collapsed,
            DownloadButtonMode.WhenActive => active > 0 || WindowDownloads.AnyNew ? Visibility.Visible : Visibility.Collapsed,
            _ => Visibility.Visible,
        };
        _downloadsBadge.Visibility = active > 0 ? Visibility.Visible : Visibility.Collapsed;
        _downloadsBadgeText.Text = active > 99 ? "99+" : active.ToString();
    }

    // ───────────────────────────── pages ─────────────────────────────

    /// <summary>Page downloads go to the manager. A tab opened for "Download again" is closed once the download starts.</summary>
    private void WireDownloads(CoreWebView2 cw, TabContext context, BrowserTab? tab, Func<nint>? window = null)
    {
        // The primary window, from which "Save as" usually opens, is sometimes hidden when working in incognito or in another profile's window.
        if (window == null && !context.IsOpenProfile) window = () => Host(tab)._hwnd;
        if (tab == null)
        {
            Downloads.Attach(cw, context, () => false, () => { }, window);
            return;
        }
        Downloads.Attach(cw, context, () => Host(tab)._retryTabs.Contains(tab), () =>
        {
            Host(tab)._retryTabs.Remove(tab);
            DispatcherQueue.TryEnqueue(() => { if (!tab.Removed) Host(tab).CloseTab(tab); });
        }, window);
    }

    private void RetryDownload(string url, TabContext context)
    {
        var tab = OpenTab(url, context, activate: false, after: _active);
        _retryTabs.Add(tab);
    }

    // ───────────────────────────── notice ─────────────────────────────

    /// <summary>Short notice at the top right of the page: download started / finished (click to open).</summary>
    private void ShowDownloadNotice(DownloadRecord d, bool finished)
    {
        // The notice is in one window only: the one in use, and for an incognito download in the incognito window.
        if ((d.List?.Owner is { } owner ? HostFor(owner) : Focused) != this || !AppWindow.IsVisible || _presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized || _downloadsPanel.IsOpen) return;
        var (glyph, title) = !finished ? ("", L.T("downloads.toast_started"))
            : d.State == DownloadState.Completed ? ("", L.T("downloads.toast_completed")) : ("", L.T("downloads.toast_failed"));
        var text = new StackPanel { Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = title, Foreground = new SolidColorBrush(Look.Muted), FontSize = 12, FontFamily = Look.UiFont });
        text.Children.Add(new TextBlock
        {
            Text = d.FileName, Foreground = new SolidColorBrush(Look.Text), FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 260, FontFamily = Look.UiFont,
        });
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(FileIcons.For(d.Path) is { } icon
            ? new Image { Source = icon, Width = 24, Height = 24, VerticalAlignment = VerticalAlignment.Center }
            : new FontIcon { Glyph = glyph, FontFamily = Look.IconFont, FontSize = 18, Foreground = new SolidColorBrush(Look.Text), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(text);
        _downloadNotice.Child = row;
        _downloadNotice.Tag = d;
        _downloadNotice.Tapped -= NoticeTapped;
        _downloadNotice.Tapped += NoticeTapped;
        _downloadNotice.Visibility = Visibility.Visible;
        Motion.SetOpacity(_downloadNotice, 0);
        Motion.SetTranslation(_downloadNotice, new System.Numerics.Vector3(0, -6, 0));
        Motion.Fade(_downloadNotice, 1, Motion.Show);
        Motion.Translate(_downloadNotice, System.Numerics.Vector3.Zero, Motion.Show);

        var version = ++_noticeVersion;
        _noticeTimer?.Stop();
        _noticeTimer = DispatcherQueue.CreateTimer();
        _noticeTimer.Interval = TimeSpan.FromSeconds(finished ? 4 : 2.5);
        _noticeTimer.IsRepeating = false;
        _noticeTimer.Tick += (_, _) => { if (version == _noticeVersion && !_noticeHovered) HideDownloadNotice(); };
        _noticeTimer.Start();
    }

    private void NoticeTapped(object sender, Microsoft.UI.Xaml.Input.TappedRoutedEventArgs e)
    {
        var d = _downloadNotice.Tag as DownloadRecord;
        _noticeHovered = false;
        HideDownloadNotice();
        if (d == null) return;
        if (d.FileExists) Downloads.OpenFile(d);
        else ToggleDownloads();
    }

    private void HideDownloadNotice()
    {
        var version = ++_noticeVersion;
        _noticeTimer?.Stop();
        if (_downloadNotice.Visibility != Visibility.Visible) return;
        Motion.Fade(_downloadNotice, 0, TimeSpan.FromMilliseconds(250), () =>
        {
            if (version == _noticeVersion) _downloadNotice.Visibility = Visibility.Collapsed; // a new one was shown meanwhile — leave it
        });
    }
}
