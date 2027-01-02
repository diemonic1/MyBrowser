using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Power saving mode (EcoMode): tabs and apps nobody looks at fall asleep, forgotten tabs are unloaded (docs/ARCHITECTURE.md, item 88).
// The rules are in Core/TabSleep.cs.
public sealed partial class MainWindow
{
    private static DispatcherQueueTimer? _sleepTimer;
    private static bool _sleepBusy, _sleepFailed;

    /// <summary>
    /// Text typed by the person that unloading would lose. Forms are not compared with their initial values: sites set those from scripts.
    /// A frame of another site cannot tell the page, such text is not noticed.
    /// </summary>
    private const string TypedScript = """
        addEventListener('input', function (e) {
          if (!e.isTrusted) return;
          window.__mbTyped = true;
          try { top.__mbTyped = true; } catch (x) { }
        }, true);
        """;

    /// <summary>The page would lose something if it is unloaded: typed text or the link with the page that opened it.</summary>
    private const string LosesWorkScript = "!!(window.__mbTyped || window.opener)";

    private static async Task AddTypedScriptAsync(CoreWebView2 cw)
    {
        try { await cw.AddScriptToExecuteOnDocumentCreatedAsync(TypedScript); }
        catch { /* the page was closed */ }
    }

    /// <summary>The mode was turned on or off, or the program has started.</summary>
    internal static void ApplySleep()
    {
        if (!EcoMode.IsOn)
        {
            _sleepTimer?.Stop();
            foreach (var w in All.ToList())
                foreach (var tab in w._strip.Tabs.ToList()) w.Wake(tab);
            foreach (var site in Primary?._sites ?? []) site.Wake();
            return;
        }
        if (_sleepTimer == null)
        {
            if (Primary is not { } primary) return;
            _sleepTimer = primary.DispatcherQueue.CreateTimer();
            _sleepTimer.Interval = TimeSpan.FromSeconds(30);
            _sleepTimer.Tick += async (_, _) =>
            {
                if (_sleepBusy) return;
                _sleepBusy = true;
                try { await RestAsync(); }
                catch (Exception ex) { Journal.Log(ex); }
                finally { _sleepBusy = false; }
            };
        }
        _sleepTimer.Start();
    }

    private static async Task RestAsync()
    {
        var load = EcoMode.MemoryLoad();
        foreach (var w in All.ToList())
            foreach (var tab in w._strip.Tabs.ToList())
            {
                if (!EcoMode.IsOn || App.IsExiting || App.IsSwitching) return;
                try { await Host(w, tab).RestAsync(tab, load); }
                catch (Exception ex) { Journal.Log(ex); }
            }
        foreach (var site in Primary?._sites ?? [])
            if (EcoMode.IsOn && !App.IsExiting && !App.IsSwitching) await site.RestAsync();

        static MainWindow Host(MainWindow w, BrowserTab tab) => w.Host(tab);
    }

    private async Task RestAsync(BrowserTab tab, int memoryLoad)
    {
        if (tab.Removed || tab.IsActive || tab == _active || tab.IsSettings || tab.PendingUrl != null || tab.View.CoreWebView2 is not { } cw) return;
        var asleep = cw.IsSuspended;
        if (tab.Asleep && !asleep) tab.Asleep = false; // an extension or a navigation woke it
        var rest = TabSleep.Decide(DateTime.UtcNow - tab.HiddenSinceUtc, IsBusy(tab, cw), asleep, tab.LosesWork || !CanUnload(tab), memoryLoad);
        if (rest == TabRest.Unload) { Unload(tab); return; }
        if (rest == TabRest.Sleep && !asleep)
        {
            // Asked while it can answer: a sleeping page does not.
            var answer = cw.ExecuteScriptAsync(LosesWorkScript).AsTask();
            if (await Task.WhenAny(answer, Task.Delay(2000)) != answer)
            {
                _ = answer.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                return; // the page is busy with something
            }
            tab.LosesWork = await answer != "false";
            if (tab.Removed || tab.IsActive || !EcoMode.IsOn) return;
            asleep = await SuspendAsync(cw);
            if (tab.Removed) return;
            if (asleep && (tab.IsActive || !EcoMode.IsOn)) { tab.Asleep = true; Wake(tab); return; } // opened meanwhile
        }
        if (tab.Asleep == asleep) return;
        tab.Asleep = asleep;
        Host(tab)._strip.Refresh(tab);
    }

    /// <summary>The engine puts a hidden page to sleep; false: it refused (a call, recording…).</summary>
    internal static async Task<bool> SuspendAsync(CoreWebView2 cw)
    {
        try
        {
            if (!await cw.TrySuspendAsync()) return false;
            cw.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Low;
            return true;
        }
        catch (Exception ex)
        {
            // The engine considers the page visible, or it was closed meanwhile. It repeats twice a minute: one record is enough.
            if (!_sleepFailed) Journal.Log(ex);
            _sleepFailed = true;
            return false;
        }
    }

    internal static void Resume(CoreWebView2 cw)
    {
        try
        {
            cw.MemoryUsageTargetLevel = CoreWebView2MemoryUsageTargetLevel.Normal;
            if (cw.IsSuspended) cw.Resume();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>The tab is opened, or the mode is off. An unloaded one is loaded by <see cref="LoadPending"/>.</summary>
    private void Wake(BrowserTab tab)
    {
        if (!tab.Asleep) return;
        tab.Asleep = false;
        if (TryCore(tab.View) is { } cw) Resume(cw);
        Host(tab)._strip.Refresh(tab);
    }

    private bool IsBusy(BrowserTab tab, CoreWebView2 cw) =>
        tab.Loading || tab.Settling || tab.Capturing || SafePlaying(tab) || _retryTabs.Contains(tab) || PageWindow.HasOpenedBy(tab.View)
        || tab.Translation?.State == TranslateState.Working || WheelGlide.Excluded(_ui.EcoExcept, tab.Url) || MayNotify(tab);

    /// <summary>A sleeping page notifies of nothing: a site allowed to notify stays awake. The answer of another profile is read from its files, so it is kept.</summary>
    private static bool MayNotify(BrowserTab tab)
    {
        var origin = NotifySites.Origin(tab.Url);
        if (origin == null) return false;
        if (tab.Context.IsOpenProfile) return NotifyPermission.IsAllowed(tab.Context, origin);
        if (tab.NotifyOrigin.Origin != origin) tab.NotifyOrigin = (origin, NotifyPermission.IsAllowed(tab.Context, origin));
        return tab.NotifyOrigin.Allowed;
    }

    /// <summary>
    /// Only tabs of the open profile: incognito keeps its sign-ins in the engine, and the engine of another profile shuts down with its last page.
    /// A tab muted by hand would sound after loading again; an unfinished download may belong to the page.
    /// </summary>
    private static bool CanUnload(BrowserTab tab) =>
        IsSaved(tab) && (!tab.IsMuted || tab.MutedBySite) && !Downloads.Open.HasUnfinished;

    /// <summary>The page is closed, the tab stays as after a restart of the program: an address that loads when it is opened (<see cref="LoadPending"/>).</summary>
    private void Unload(BrowserTab tab)
    {
        var old = tab.View;
        var next = new PageView(tab.Context) { Visibility = Visibility.Collapsed };
        _pages.Children.Add(next);
        UnregisterExtTab(tab);
        Steps.Each(
            () => MediaControls.Detach(TryCore(old)),
            () => tab.Unload(next),
            () => _pages.Children.Remove(old),
            () => old.Close());
        _strip.Refresh(tab);
    }
}
