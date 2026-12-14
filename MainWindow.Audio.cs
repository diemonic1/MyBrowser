using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser;

/// <summary>
/// Звук вкладок. Пока со вкладки идёт звук (и ещё 2 секунды после), слева от крестика виден динамик.
/// Щелчок — выключить/включить звук вкладки (значок перечёркнут, пока выключен). Правой кнопкой — меню
/// «Отключить звук насовсем» для сайта: запоминается домен (vk.com — вместе с m.vk.com, vk.com/mail…),
/// и на всех вкладках этого сайта звук выключен сразу при открытии. Щелчок по перечёркнутому динамику такого
/// сайта включает звук и снимает «насовсем».
/// </summary>
public partial class MainWindow
{
    private static readonly TimeSpan AudioLinger = TimeSpan.FromSeconds(2);
    private readonly DispatcherTimer _audioTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private bool _audioTimerWired;

    /// <summary>Подключает звук вкладки (из WireAsync). Работает в том окне, где вкладка сейчас.</summary>
    private void WireAudio(BrowserTab tab, CoreWebView2 cw)
    {
        cw.IsDocumentPlayingAudioChanged += (_, _) =>
        {
            if (!cw.IsDocumentPlayingAudio) tab.AudioStoppedUtc = DateTime.UtcNow;
            (WindowOf(tab) ?? this).UpdateAudio(tab);
        };
        cw.IsMutedChanged += (_, _) =>
        {
            tab.IsMuted = ShownMuted(tab, cw);
            (WindowOf(tab) ?? this).UpdateAudio(tab);
        };
        cw.SourceChanged += (_, _) => ApplySiteMute(tab);
        ApplySiteMute(tab);
    }

    /// <summary>Домен сайта для «отключить звук насовсем»: последние две части имени (три — для co.uk, com.ru и т. п.).</summary>
    public static string? SiteKey(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return null;
        var parts = u.Host.ToLowerInvariant().Split('.');
        if (parts.Length <= 2) return u.Host.ToLowerInvariant();
        var second = parts[^2];
        var take = parts[^1].Length == 2 && second is "co" or "com" or "org" or "net" or "gov" or "edu" or "ac" or "msk" or "spb" ? 3 : 2;
        return string.Join('.', parts[^Math.Min(take, parts.Length)..]);
    }

    private static bool IsSiteMuted(string? url) => SiteKey(url) is { } key && _ui.MutedSites.Contains(key);

    /// <summary>Правило «насовсем» для открытого во вкладке сайта: выключить звук или снять выключение, сделанное правилом.</summary>
    private static void ApplySiteMute(BrowserTab tab)
    {
        var cw = tab.View.CoreWebView2;
        if (cw == null) return;
        if (IsSiteMuted(cw.Source))
        {
            tab.MutedBySite = true;
            if (!cw.IsMuted) cw.IsMuted = true;
        }
        else if (tab.MutedBySite)
        {
            tab.MutedBySite = false;
            if (cw.IsMuted && !tab.Held) cw.IsMuted = false;
        }
        tab.IsMuted = ShownMuted(tab, cw);
    }

    /// <summary>
    /// Выключен ли звук вкладки — для значка. Пока фоновую вкладку не открыли, звук в движке выключен всегда
    /// (PreloadTabAsync), а на значке — так, как будет после открытия.
    /// </summary>
    private static bool ShownMuted(BrowserTab tab, CoreWebView2 cw) => tab.Held ? tab.MuteAfterHold || tab.MutedBySite : cw.IsMuted;

    /// <summary>Виден ли динамик: звук идёт, недавно шёл или выключен.</summary>
    private void UpdateAudio(BrowserTab tab)
    {
        var cw = tab.View.CoreWebView2;
        var playing = cw?.IsDocumentPlayingAudio == true;
        tab.AudioVisible = tab.IsMuted || playing || DateTime.UtcNow - tab.AudioStoppedUtc < AudioLinger;
        if (!_audioTimerWired)
        {
            _audioTimerWired = true;
            _audioTimer.Tick += (_, _) =>
            {
                var waiting = false;
                foreach (var t in _tabs)
                {
                    if (!t.AudioVisible || t.IsMuted || t.View.CoreWebView2?.IsDocumentPlayingAudio == true) continue;
                    if (DateTime.UtcNow - t.AudioStoppedUtc >= AudioLinger) t.AudioVisible = false;
                    else waiting = true;
                }
                if (!waiting) _audioTimer.Stop();
            };
        }
        if (tab.AudioVisible && !playing && !tab.IsMuted) _audioTimer.Start(); // через 2 секунды значок уйдёт
    }

    /// <summary>Щелчок по динамику (и Ctrl+M): выключить или включить звук вкладки. Включение снимает «насовсем».</summary>
    private void ToggleTabMute(BrowserTab tab)
    {
        var cw = tab.View.CoreWebView2;
        if (cw == null) return;
        if (ShownMuted(tab, cw))
        {
            if (SiteKey(cw.Source) is { } key && _ui.MutedSites.Remove(key))
            {
                RequestSave();
                ForEachSiteTab(key, t =>
                {
                    t.MutedBySite = false;
                    if (t != tab && t.View.CoreWebView2 is { } other) { other.IsMuted = t.Held; t.IsMuted = ShownMuted(t, other); }
                });
            }
            tab.MutedBySite = false;
            tab.MuteAfterHold = false;
            if (!tab.Held) cw.IsMuted = false;
        }
        else if (tab.Held) tab.MuteAfterHold = true;
        else cw.IsMuted = true;
        tab.IsMuted = ShownMuted(tab, cw);
        UpdateAudio(tab);
    }

    /// <summary>Галочка «Отключить звук насовсем» в меню динамика.</summary>
    private void SetSiteMuted(BrowserTab tab, bool muted)
    {
        if (SiteKey(tab.View.CoreWebView2?.Source ?? tab.Url) is not { } key) return;
        if (muted) { if (!_ui.MutedSites.Contains(key)) _ui.MutedSites.Add(key); }
        else _ui.MutedSites.Remove(key);
        RequestSave();
        ForEachSiteTab(key, t =>
        {
            if (t.View.CoreWebView2 is not { } cw) return;
            t.MutedBySite = muted;
            cw.IsMuted = muted || t.Held;
            t.IsMuted = ShownMuted(t, cw);
        });
    }

    private static void ForEachSiteTab(string key, Action<BrowserTab> act)
    {
        foreach (var w in AllWindows)
            foreach (var t in w._tabs.ToList())
                if (SiteKey(t.View.CoreWebView2?.Source ?? t.Url) == key) act(t);
    }

    private void TabAudio_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BrowserTab tab) ToggleTabMute(tab);
    }

    private void TabAudio_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (sender is not FrameworkElement button || button.DataContext is not BrowserTab tab) return;
        var key = SiteKey(tab.View.CoreWebView2?.Source ?? tab.Url);
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        var mute = new MenuItem { Header = tab.IsMuted ? "Включить звук вкладки" : "Выключить звук вкладки" };
        mute.Click += (_, _) => ToggleTabMute(tab);
        menu.Items.Add(mute);
        if (key != null)
        {
            var forever = new MenuItem
            {
                Header = $"Отключить звук насовсем ({key})", IsCheckable = true, IsChecked = _ui.MutedSites.Contains(key),
            };
            forever.Click += (_, _) => SetSiteMuted(tab, forever.IsChecked);
            menu.Items.Add(forever);
        }
        menu.IsOpen = true;
    }
}
