using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Звук вкладок. Пока со вкладки идёт звук (и ещё 2 секунды после), слева от крестика виден динамик.
/// Щелчок — выключить/включить звук вкладки (значок перечёркнут, пока выключен). Правой кнопкой — меню
/// «Отключить звук насовсем» для сайта: запоминается домен (vk.com — вместе с m.vk.com, vk.com/mail…),
/// и на всех вкладках этого сайта звук выключен сразу при открытии. Щелчок по перечёркнутому динамику такого
/// сайта включает звук и снимает «насовсем». (Порт MainWindow.Audio WPF-версии.)
/// </summary>
public sealed partial class MainWindow
{
    private static readonly TimeSpan AudioLinger = TimeSpan.FromSeconds(2);
    private DispatcherQueueTimer? _audioTimer;

    /// <summary>Подключает звук вкладки (после подключения страницы к движку).</summary>
    private void WireTabAudio(BrowserTab tab, CoreWebView2 cw)
    {
        cw.IsDocumentPlayingAudioChanged += (_, _) =>
        {
            if (!cw.IsDocumentPlayingAudio) tab.AudioStoppedUtc = DateTime.UtcNow;
            Host(tab).UpdateAudio(tab);
        };
        cw.IsMutedChanged += (_, _) =>
        {
            tab.IsMuted = cw.IsMuted;
            Host(tab).UpdateAudio(tab);
        };
        cw.SourceChanged += (_, _) => Host(tab).ApplySiteMute(tab);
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

    private bool IsSiteMuted(BrowserTab tab, string? url) => SiteKey(url) is { } key && tab.Context.Store.IsMuted(key);

    /// <summary>Правило «насовсем» для открытого во вкладке сайта: выключить звук или снять выключение, сделанное правилом.</summary>
    private void ApplySiteMute(BrowserTab tab)
    {
        if (tab.View.CoreWebView2 is not { } cw) return;
        if (IsSiteMuted(tab, cw.Source))
        {
            tab.MutedBySite = true;
            if (!cw.IsMuted) cw.IsMuted = true;
        }
        else if (tab.MutedBySite)
        {
            tab.MutedBySite = false;
            if (cw.IsMuted) cw.IsMuted = false;
        }
        tab.IsMuted = cw.IsMuted;
        _strip.Refresh(tab);
    }

    /// <summary>Виден ли динамик: звук идёт, недавно шёл или выключен.</summary>
    private void UpdateAudio(BrowserTab tab)
    {
        var playing = SafePlaying(tab);
        tab.AudioVisible = tab.IsMuted || playing || DateTime.UtcNow - tab.AudioStoppedUtc < AudioLinger;
        _strip.Refresh(tab);
        if (!tab.AudioVisible || playing || tab.IsMuted) return;
        // Через 2 секунды после конца звука значок уйдёт.
        _audioTimer ??= CreateAudioTimer();
        if (!_audioTimer.IsRunning) _audioTimer.Start();
    }

    private static bool SafePlaying(BrowserTab tab)
    {
        try { return tab.View.CoreWebView2?.IsDocumentPlayingAudio == true; }
        catch { return false; }
    }

    private DispatcherQueueTimer CreateAudioTimer()
    {
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(250);
        timer.Tick += (_, _) =>
        {
            var waiting = false;
            foreach (var t in _strip.Tabs.ToList())
            {
                if (!t.AudioVisible || t.IsMuted || SafePlaying(t)) continue;
                if (DateTime.UtcNow - t.AudioStoppedUtc >= AudioLinger)
                {
                    t.AudioVisible = false;
                    _strip.Refresh(t);
                }
                else waiting = true;
            }
            if (!waiting) timer.Stop();
        };
        return timer;
    }

    /// <summary>Щелчок по динамику (и Ctrl+M): выключить или включить звук вкладки. Включение снимает «насовсем».</summary>
    private void ToggleTabMute(BrowserTab tab)
    {
        if (tab.View.CoreWebView2 is not { } cw) return;
        if (cw.IsMuted)
        {
            if (SiteKey(cw.Source) is { } key && tab.Context.Store.SetMuted(key, false))
            {
                ForEachSiteTab(key, tab, t =>
                {
                    t.MutedBySite = false;
                    if (t != tab && t.View.CoreWebView2 is { } other) { other.IsMuted = false; t.IsMuted = false; }
                });
            }
            tab.MutedBySite = false;
            cw.IsMuted = false;
        }
        else cw.IsMuted = true;
        tab.IsMuted = cw.IsMuted;
        UpdateAudio(tab);
    }

    /// <summary>Галочка «Отключить звук насовсем» в меню динамика.</summary>
    private void SetSiteMuted(BrowserTab tab, bool muted)
    {
        if (SiteKey(tab.View.CoreWebView2?.Source ?? tab.Url) is not { } key) return;
        tab.Context.Store.SetMuted(key, muted);
        ForEachSiteTab(key, tab, t =>
        {
            if (t.View.CoreWebView2 is not { } cw) return;
            t.MutedBySite = muted;
            cw.IsMuted = muted;
            t.IsMuted = muted;
            _strip.Refresh(t);
        });
    }

    /// <summary>Вкладки этого сайта, для которых правило то же, что у <paramref name="like"/> (у профилей оно общее, у инкогнито своё).</summary>
    private void ForEachSiteTab(string key, BrowserTab like, Action<BrowserTab> act)
    {
        var muted = like.Context.Store.IsMuted(key);
        foreach (var t in _strip.Tabs.ToList())
            if (SiteKey(t.View.CoreWebView2?.Source ?? t.Url) == key && t.Context.Store.IsMuted(key) == muted) act(t);
    }

    /// <summary>Правая кнопка по динамику: выключить звук вкладки и «Отключить звук насовсем (сайт)».</summary>
    private void ShowAudioMenu(BrowserTab tab, FrameworkElement button)
    {
        var key = SiteKey(tab.View.CoreWebView2?.Source ?? tab.Url);
        var items = new List<Look.MenuItem>
        {
            new(tab.IsMuted ? "Включить звук вкладки" : "Выключить звук вкладки", false, () => ToggleTabMute(tab)),
        };
        if (key != null)
        {
            var already = tab.Context.Store.IsMuted(key);
            items.Add(new($"Отключить звук насовсем ({key})", already, () => SetSiteMuted(tab, !already)));
        }
        Look.Menu(items).ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
    }

    /// <summary>Звук и медиапанель: окно, события полосы вкладок, звуковые сеансы Windows. Зовётся один раз из BuildPageExtras.</summary>
    private void InitAudio()
    {
        _strip.AudioClicked += ToggleTabMute;
        _strip.AudioMenuRequested += ShowAudioMenu;
        Closed += (_, _) => _audioTimer?.Stop();
        if (!_isPrimary) return; // медиапанель Windows и звуковые сеансы — одни на программу
        AppIdentity.Register();
        MediaControls.Init();
        AudioSessions.Start();
        Site.PageClosing += OnSitePageClosing;
        Closed += (_, _) =>
        {
            Site.PageClosing -= OnSitePageClosing;
            _audioTimer?.Stop();
        };
    }

    private static void OnSitePageClosing(Site site, CoreWebView2 cw)
    {
        MediaControls.Detach(cw);
        UnregisterExtApp(site); // расширения больше не видят страницу приложения как вкладку
    }
}
