using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Tab sound. While a tab plays sound (and 2 more seconds after), a speaker shows left of the close cross.
/// Click — mute/unmute the tab (the icon is crossed out while muted). Right click — the menu item
/// "Always mute" for the site: the domain is remembered (vk.com — together with m.vk.com, vk.com/mail…),
/// and all tabs of that site are muted right when they open. A click on the crossed-out speaker of such
/// a site unmutes and removes the permanent mute. (Port of MainWindow.Audio of the WPF version.)
/// </summary>
public sealed partial class MainWindow
{
    private static readonly TimeSpan AudioLinger = TimeSpan.FromSeconds(2);
    private DispatcherQueueTimer? _audioTimer;

    /// <summary>Hooks up tab sound (after the page is connected to the engine).</summary>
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

    /// <summary>Site domain for "Always mute": the last two parts of the name (three for co.uk, com.ru, etc.).</summary>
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

    /// <summary>The permanent rule for the site open in the tab: mute, or lift a mute the rule made.</summary>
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

    /// <summary>Whether the speaker shows: sound is playing, played recently, or is muted.</summary>
    private void UpdateAudio(BrowserTab tab)
    {
        var playing = SafePlaying(tab);
        tab.AudioVisible = tab.IsMuted || playing || DateTime.UtcNow - tab.AudioStoppedUtc < AudioLinger;
        _strip.Refresh(tab);
        if (!tab.AudioVisible || playing || tab.IsMuted) return;
        // The icon goes away 2 seconds after the sound ends.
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

    /// <summary>Speaker click (and Ctrl+M): mute or unmute the tab. Unmuting removes the permanent mute.</summary>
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

    /// <summary>The "Always mute" check item in the speaker menu.</summary>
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

    /// <summary>Tabs of this site that share the rule with <paramref name="like"/> (profiles share it, incognito has its own).</summary>
    private void ForEachSiteTab(string key, BrowserTab like, Action<BrowserTab> act)
    {
        var muted = like.Context.Store.IsMuted(key);
        foreach (var t in _strip.Tabs.ToList())
            if (SiteKey(t.View.CoreWebView2?.Source ?? t.Url) == key && t.Context.Store.IsMuted(key) == muted) act(t);
    }

    /// <summary>Right click on the speaker: mute the tab and "Always mute (site)".</summary>
    private void ShowAudioMenu(BrowserTab tab, FrameworkElement button)
    {
        var key = SiteKey(tab.View.CoreWebView2?.Source ?? tab.Url);
        var items = new List<Look.MenuItem>
        {
            new(tab.IsMuted ? L.T("tabs.unmute") : L.T("tabs.mute"), false, () => ToggleTabMute(tab)),
        };
        if (key != null)
        {
            var already = tab.Context.Store.IsMuted(key);
            items.Add(new(L.T("tabs.mute_site_forever", ("site", key)), already, () => SetSiteMuted(tab, !already)));
        }
        Look.Menu(items).ShowAt(button, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
    }

    /// <summary>Sound and media panel: window, tab strip events, Windows audio sessions. Called once from BuildPageExtras.</summary>
    private void InitAudio()
    {
        _strip.AudioClicked += ToggleTabMute;
        _strip.AudioMenuRequested += ShowAudioMenu;
        Closed += (_, _) => _audioTimer?.Stop();
        if (!_isPrimary) return; // the Windows media panel and audio sessions are one per program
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
        UnregisterExtApp(site); // extensions no longer see the app page as a tab
    }
}
