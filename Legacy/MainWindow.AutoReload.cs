using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Автообновление вкладки: в меню вкладки «Обновлять автоматически» → 5 с … 5 мин (галочка у выбранного, повторный
/// щелчок выключает). Пока включено, справа от кнопки «Обновить» виден обратный отсчёт открытой вкладки; щелчок по
/// нему выключает автообновление. Таймер один на все окна — вкладка может переехать в другое окно.
/// </summary>
public partial class MainWindow
{
    private static readonly (int Seconds, string Text)[] AutoReloadChoices =
    [
        (5, "Каждые 5 секунд"), (10, "Каждые 10 секунд"), (30, "Каждые 30 секунд"),
        (60, "Каждую минуту"), (300, "Каждые 5 минут"),
    ];

    private static DispatcherTimer? _autoReloadTimer;

    /// <summary>Подменю «Обновлять автоматически» в меню вкладки.</summary>
    private void AddAutoReloadMenu(ContextMenu menu, BrowserTab tab)
    {
        var parent = AddMenuItem(menu, "", "Обновлять автоматически", null, () => { });
        foreach (var (seconds, text) in AutoReloadChoices)
        {
            var item = new MenuItem
            {
                Style = (Style)FindResource("BookmarkMenuItem"),
                Header = new TextBlock { Text = text, VerticalAlignment = VerticalAlignment.Center },
                Cursor = Cursors.Hand,
                IsChecked = tab.AutoReloadSeconds == seconds,
            };
            var s = seconds;
            item.Click += (_, _) => SetAutoReload(tab, tab.AutoReloadSeconds == s ? 0 : s);
            parent.Items.Add(item);
        }
    }

    /// <summary>Включает автообновление вкладки с заданным промежутком (0 — выключает).</summary>
    private static void SetAutoReload(BrowserTab tab, int seconds)
    {
        tab.AutoReloadSeconds = seconds;
        tab.AutoReloadAtUtc = DateTime.UtcNow.AddSeconds(seconds);
        if (seconds > 0) EnsureAutoReloadTimer().Start();
        foreach (var w in AllWindows) w.UpdateAutoReloadLabel();
    }

    private static DispatcherTimer EnsureAutoReloadTimer()
    {
        if (_autoReloadTimer != null) return _autoReloadTimer;
        _autoReloadTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _autoReloadTimer.Tick += (_, _) => AutoReloadTick();
        return _autoReloadTimer;
    }

    private static void AutoReloadTick()
    {
        var now = DateTime.UtcNow;
        var any = false;
        foreach (var w in AllWindows)
        {
            foreach (var t in w._tabs)
            {
                if (t.AutoReloadSeconds <= 0) continue;
                any = true;
                if (now < t.AutoReloadAtUtc) continue;
                t.AutoReloadAtUtc = now.AddSeconds(t.AutoReloadSeconds);
                t.View.CoreWebView2?.Reload(); // фоновая вкладка без страницы движка (ещё не открывали) — просто ждёт
            }
            w.UpdateAutoReloadLabel();
        }
        if (!any) _autoReloadTimer?.Stop();
    }

    /// <summary>Отсчёт до обновления открытой вкладки справа от кнопки «Обновить».</summary>
    private void UpdateAutoReloadLabel()
    {
        if (_active is BrowserTab { AutoReloadSeconds: > 0 } tab && _tabs.Contains(tab))
        {
            var left = (int)Math.Ceiling((tab.AutoReloadAtUtc - DateTime.UtcNow).TotalSeconds);
            if (left < 0) left = 0;
            var text = $"{left / 60}:{left % 60:00}";
            if (!Equals(AutoReloadButton.Content, text)) AutoReloadButton.Content = text;
            AutoReloadButton.Visibility = Visibility.Visible;
        }
        else if (AutoReloadButton.Visibility != Visibility.Collapsed) AutoReloadButton.Visibility = Visibility.Collapsed;
    }

    private void AutoReload_Click(object sender, RoutedEventArgs e)
    {
        if (_active is BrowserTab tab) SetAutoReload(tab, 0);
    }
}
