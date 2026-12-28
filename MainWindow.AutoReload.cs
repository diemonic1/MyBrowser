using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// Автообновление вкладки: в меню вкладки «Обновлять автоматически» → 5 с … 5 мин (галочка у выбранного, повторный
/// щелчок выключает). Пока включено, справа от кнопки «Обновить» виден обратный отсчёт открытой вкладки; щелчок по
/// нему выключает автообновление. (Порт MainWindow.AutoReload WPF-версии.)
/// </summary>
public sealed partial class MainWindow
{
    private static readonly (int Seconds, string Text)[] AutoReloadChoices =
    [
        (5, L.T("auto_reload.every_5_seconds")), (10, L.T("auto_reload.every_10_seconds")), (30, L.T("auto_reload.every_30_seconds")),
        (60, L.T("auto_reload.every_minute")), (300, L.T("auto_reload.every_5_minutes")),
    ];

    private DispatcherQueueTimer? _autoReloadTimer;
    private Grid _autoReloadButton = null!;
    private TextBlock _autoReloadText = null!;

    /// <summary>Кнопка «Обновить» вместе с отсчётом автообновления справа от неё (зовётся из BuildToolbar).</summary>
    private void WrapReloadButton(Grid bar)
    {
        bar.Children.Remove(_reload);
        var cell = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(cell, 2);
        cell.Children.Add(_reload);
        _autoReloadText = new TextBlock
        {
            FontSize = 12, Foreground = new SolidColorBrush(Look.Text), FontFamily = Look.UiFont,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        _autoReloadButton = Look.Button(_autoReloadText, 40, 30, "", () =>
        {
            if (_active != null) SetAutoReload(_active, 0);
        });
        _autoReloadButton.VerticalAlignment = VerticalAlignment.Center;
        _autoReloadButton.Visibility = Visibility.Collapsed;
        Hint.Attach(_autoReloadButton, L.T("auto_reload.on_tip"), this, HintSide.Below);
        cell.Children.Add(_autoReloadButton);
        bar.Children.Add(cell);
    }

    /// <summary>Пункт «Обновлять автоматически» в меню вкладки: открывает второе меню с промежутками.</summary>
    private Look.MenuItem AutoReloadMenuItem(BrowserTab tab) => AutoReloadMenuItem(tab.AutoReloadSeconds, s => SetAutoReload(tab, s));

    /// <summary>Тот же пункт для вкладки и для отдельного окна приложения (<see cref="SiteWindow"/>): <paramref name="set"/> получает промежуток, 0 — выключить.</summary>
    internal static Look.MenuItem AutoReloadMenuItem(int current, Action<int> set)
    {
        // Подменю — выбор промежутка: общее подменю Look.Menu (наведение или щелчок открывают его, наведение на
        // другой пункт закрывает; меню вкладки при этом продолжает откликаться на курсор).
        var choices = AutoReloadChoices.Select(c =>
            new Look.MenuItem(c.Text, current == c.Seconds, () => set(current == c.Seconds ? 0 : c.Seconds))).ToList();
        return new(L.T("auto_reload.menu"), false, () => { }) { Glyph = "\uE72C", Sub = choices };
    }

    /// <summary>Включает автообновление вкладки с заданным промежутком (0 — выключает).</summary>
    private void SetAutoReload(BrowserTab tab, int seconds)
    {
        tab.AutoReloadSeconds = seconds;
        tab.AutoReloadAtUtc = DateTime.UtcNow.AddSeconds(seconds);
        if (seconds > 0)
        {
            _autoReloadTimer ??= CreateAutoReloadTimer();
            if (!_autoReloadTimer.IsRunning) _autoReloadTimer.Start();
        }
        UpdateAutoReloadLabel();
    }

    private DispatcherQueueTimer CreateAutoReloadTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250);
        timer.Tick += (_, _) =>
        {
            var now = DateTime.UtcNow;
            var any = false;
            foreach (var t in _strip.Tabs)
            {
                if (t.AutoReloadSeconds <= 0) continue;
                any = true;
                if (now < t.AutoReloadAtUtc) continue;
                t.AutoReloadAtUtc = now.AddSeconds(t.AutoReloadSeconds);
                try { t.View.CoreWebView2?.Reload(); } // вкладка без страницы движка (ещё не открывали) просто ждёт
                catch (Exception ex) { Journal.Log(ex); }
            }
            UpdateAutoReloadLabel();
            if (!any) timer.Stop();
        };
        return timer;
    }

    /// <summary>Сколько осталось до обновления: «0:27».</summary>
    internal static string AutoReloadLeft(DateTime atUtc)
    {
        var left = Math.Max(0, (int)Math.Ceiling((atUtc - DateTime.UtcNow).TotalSeconds));
        return $"{left / 60}:{left % 60:00}";
    }

    /// <summary>Отсчёт до обновления открытой вкладки справа от кнопки «Обновить».</summary>
    private void UpdateAutoReloadLabel()
    {
        if (_autoReloadButton == null) return;
        if (_active is { AutoReloadSeconds: > 0 } tab)
        {
            var text = AutoReloadLeft(tab.AutoReloadAtUtc);
            if (_autoReloadText.Text != text) _autoReloadText.Text = text;
            _autoReloadButton.Visibility = Visibility.Visible;
        }
        else if (_autoReloadButton.Visibility != Visibility.Collapsed) _autoReloadButton.Visibility = Visibility.Collapsed;
    }
}
