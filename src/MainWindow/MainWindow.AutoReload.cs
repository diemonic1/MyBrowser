using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// Tab auto-reload: the tab menu "Reload automatically" → 5 s … 5 min (the chosen one is checked, clicking it
/// again turns it off). While on, a countdown for the open tab shows right of the reload button; clicking it
/// turns auto-reload off. (Port of MainWindow.AutoReload of the WPF version.)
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

    /// <summary>The reload button with the auto-reload countdown to its right (called from BuildToolbar).</summary>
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

    /// <summary>The "Reload automatically" item of the tab menu: opens a second menu with the intervals.</summary>
    private Look.MenuItem AutoReloadMenuItem(BrowserTab tab) => AutoReloadMenuItem(tab.AutoReloadSeconds, s => SetAutoReload(tab, s));

    /// <summary>The same item for a tab and for a separate app window (<see cref="SiteWindow"/>): <paramref name="set"/> receives the interval, 0 — turn off.</summary>
    internal static Look.MenuItem AutoReloadMenuItem(int current, Action<int> set)
    {
        // Submenu — the interval choice: the shared Look.Menu submenu (hover or click opens it, hovering
        // another item closes it; the tab menu keeps responding to the cursor meanwhile).
        var choices = AutoReloadChoices.Select(c =>
            new Look.MenuItem(c.Text, current == c.Seconds, () => set(current == c.Seconds ? 0 : c.Seconds))).ToList();
        return new(L.T("auto_reload.menu"), false, () => { }) { Glyph = "\uE72C", Sub = choices };
    }

    /// <summary>Turns on tab auto-reload with the given interval (0 — turns it off).</summary>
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
                if (EcoMode.IsOn && t != _active) continue; // waits until the tab is opened
                t.AutoReloadAtUtc = now.AddSeconds(t.AutoReloadSeconds);
                try { t.View.CoreWebView2?.Reload(); } // a tab with no engine page (not opened yet) just waits
                catch (Exception ex) { Journal.Log(ex); }
            }
            UpdateAutoReloadLabel();
            if (!any) timer.Stop();
        };
        return timer;
    }

    /// <summary>Time left until reload: "0:27".</summary>
    internal static string AutoReloadLeft(DateTime atUtc)
    {
        var left = Math.Max(0, (int)Math.Ceiling((atUtc - DateTime.UtcNow).TotalSeconds));
        return $"{left / 60}:{left % 60:00}";
    }

    /// <summary>Countdown to the reload of the open tab, right of the reload button.</summary>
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
