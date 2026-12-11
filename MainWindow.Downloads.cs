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

    private void ApplyDownloadButtonSize()
    {
        var size = _ui.AddressBarIconSize;
        DownloadsGlyph.FontSize = size;
        DownloadsButton.Width = Math.Max(32, size + 16);
        DownloadsButton.Height = Math.Max(30, size + 14);
        DownloadsButton.Margin = new Thickness(_ui.AddressBarIconSpacing, 0, 0, 0);
    }

    private void Downloads_Click(object sender, RoutedEventArgs e) => DownloadsPopup.Toggle(DownloadsButton, this);

    /// <summary>Страница «Загрузки» в настройках (из попапа менеджера).</summary>
    public void OpenDownloadsSettings()
    {
        OpenSettings(null);
        SettingsPage.ShowDownloadsPage();
    }
}
