using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

// Incognito windows (docs/ARCHITECTURE.md, item 69). Such a window is an extra one, but not the profile's: pages are opened by the incognito session
// (IncognitoSession), a profile change does not close it, it is not remembered and remembers nothing itself. Bookmarks, apps and extension permissions are the open
// profile's. The program itself opens nothing in it: Focused and Regular do not see it.
// An incognito tab also occurs in a regular window (item 70): while it is open, the window shows its downloads and extensions, hides its title from
// the taskbar, and what is typed in the address bar stays in incognito (ActiveContext).
public sealed partial class MainWindow
{
    /// <summary>Title of all incognito windows: the taskbar and Alt+Tab show neither the site nor the program.</summary>
    internal static readonly string IncognitoTitle = L.T("incognito.title");

    /// <summary>
    /// Page owner of an incognito window or another profile's window (MainWindow.ProfileWindow.cs); null — a regular window of the open profile. Changes
    /// only after an engine crash.
    /// </summary>
    private TabContext? _owner;
    internal bool IsIncognito => _owner is { IsIncognito: true };
    /// <summary>Window of the open profile: it is saved, and the program itself opens pages only in such a one.</summary>
    internal bool IsRegular => _owner == null;
    /// <summary>This window's place at its owner: <see cref="IncognitoSession.Enter"/> or <see cref="OtherProfile.Enter"/>.</summary>
    private object? _seat;

    /// <summary>The incognito session whose page is open in the window now: in a regular one — when an incognito tab is open; null — a profile page.</summary>
    private TabContext? ActiveIncognito => IsIncognito ? _owner : (_active is { IsSettings: false, Context: { IsIncognito: true } context } ? context : null);

    /// <summary>Whose page is open. What the person does with it from the window belongs to it: a typed address, a search, a link to a program.</summary>
    private TabContext ActiveContext => ActiveIncognito ?? ActiveOther ?? WindowContext;

    /// <summary>Incognito tabs in a regular window: each holds the session itself.</summary>
    private List<BrowserTab> IncognitoTabs => IsIncognito ? [] : _strip.Tabs.Where(t => !t.IsSettings && t.Context.IsIncognito).ToList();

    /// <summary>Who leaves the session together with this window.</summary>
    private IEnumerable<object> SessionSeats => IsIncognito && _seat is { } seat ? [seat] : IncognitoTabs;

    /// <summary>Windows of the open profile — all except incognito and other profiles' windows.</summary>
    private static IEnumerable<MainWindow> Regular => All.Where(w => w.IsRegular);

    /// <summary>No regular window is visible (all in the tray).</summary>
    private static bool RegularHidden => Regular.All(w => w._closed || !w.AppWindow.IsVisible);

    /// <summary>The window in use now — any one, incognito and another profile's too. For program dialogs and placing a new window; do not open pages in it.</summary>
    internal static MainWindow? FocusedAny => _lastActive is { _closed: false } w && w.AppWindow.IsVisible ? w : Focused;

    /// <summary>
    /// Window for pages of this owner when they have no window of their own: for incognito and another profile — where they already are (preferably their own),
    /// for the open one — a regular window.
    /// </summary>
    private static MainWindow? HostFor(TabContext context)
    {
        if (context.Kind == PageOwnerKind.OpenProfile) return Focused;
        // The profile itself is compared, not its owner: after an engine crash the owner is already new.
        bool Own(MainWindow w) => !w._closed && (context.Other is { } other ? w._owner?.Other?.Profile == other.Profile : w.IsIncognito);
        bool Has(MainWindow w) => Own(w) || !w._closed && w._strip.Tabs.Any(t => t.Context == context);
        return FocusedAny is { } w && Has(w) ? w : All.LastOrDefault(Own) ?? All.LastOrDefault(Has) ?? Focused;
    }

    /// <summary>Incognito is being opened: from here open-trace.log gets the time to each step, without addresses or titles.</summary>
    private static void TraceIncognito() => OpenTrace.Begin(IncognitoSession.Current == null ? "opening incognito: new session" : "opening incognito: session already running");

    private static void OpenIncognito(MainWindow? from) => OpenWindow(from, incognito: true);

    // ───────────────────────────── link to incognito ─────────────────────────────

    /// <summary>"Open in Incognito window" — always a new window.</summary>
    private void OpenInIncognitoWindow(string url) => OpenWindow(this, [url], incognito: true);

    /// <summary>"Open in Incognito tab" — in this window, after <paramref name="after"/> (without it — after the open one), on screen at once.</summary>
    private void OpenInIncognitoTab(string url, BrowserTab? after = null)
    {
        if (_closed || Session.Profile == null || App.IsExiting || App.IsSwitching) return;
        if (IsOther) // in another profile's window — only its tabs
        {
            if (Focused is not { _closed: false } window) return;
            window.BringToFront();
            window.OpenInIncognitoTab(url);
            return;
        }
        TraceIncognito();
        var seat = new object(); // holds the new session while it has no tab
        try { OpenTab(url, IncognitoSession.Enter(seat), activate: true, after: after); }
        catch (Exception ex)
        {
            // Never open in the profile instead of incognito.
            Journal.Log(ex);
            SayIncognitoFailed(this);
        }
        finally { IncognitoSession.Leave(seat); }
    }

    private static void SayIncognitoFailed(MainWindow? window)
    {
        window ??= FocusedAny ?? Primary;
        window?.RevealForDialog();
        _ = window?._dialogs.ForPage().Info(L.T("incognito.failed_title"), L.T("incognito.failed_text"));
    }

    /// <summary>
    /// Another page was opened: the window shows what belongs to its owner — its downloads and its extension buttons.
    /// </summary>
    private void ShowOwnerParts()
    {
        ShowExtensionButtons();
        if (_watchedDownloads == WindowDownloads) return;
        WatchDownloads();
        UpdateDownloadsButton();
    }

    /// <summary>A profile was chosen in the menu or by shortcut. Incognito and other profile windows stay as they are, so the chosen one is shown in a regular window.</summary>
    /// <param name="showRegular">Chosen not in a regular window: that one must be shown.</param>
    private static async Task ChooseProfileAsync(ProfileInfo p, bool showRegular)
    {
        try
        {
            await App.SwitchProfileAsync(p);
            if (showRegular && Session.Profile == p && !App.IsExiting) Focused?.BringToFront();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── profile change ─────────────────────────────

    /// <summary>
    /// A profile was closed or opened: in incognito and other profile windows only what was its changes — bookmarks, apps, tablo. No waits: closing and
    /// opening fit into one frame.
    /// </summary>
    internal static void ProfileChangedInIncognito()
    {
        _ = IncognitoSession.RefreshExtensionsAsync();
        var windows = All.Where(w => !w.IsRegular && !w._closed).ToList();
        if (windows.Count == 0) return;
        foreach (var w in windows)
            try { w.ShowProfileParts(); }
            catch (Exception ex) { Journal.Log(ex); }
        if (Session.Profile != null) TabloPage.ProfileChanged();
        // Usually the new profile opens next. If it did not (password change), the previous tablo does not stay on screen.
        else UiThread.Post(() => { if (Session.Profile == null && !App.IsExiting) TabloPage.ProfileChanged(); });
    }

    private void ShowProfileParts()
    {
        HideSuggestions();
        CloseBookmarkPanels();
        var opened = Session.Profile != null;
        if (!opened) _dialogs?.Dismiss(keepPages: true); // a dialog may hold a bookmark of the closed profile; page dialogs are not its
        _sites = AppsHere;
        RebuildSidebar();
        RenderBookmarks(force: true);
        UpdateStar();
        RenderExtensionsBar();
        if (!opened) return;
        var loaded = _startLoadedAt;
        OpenFrame(); // tablo wallpaper is the profile's too
        _startLoadedAt = loaded;
        QueueTint();
    }

    // ───────────────────────────── closing ─────────────────────────────

    /// <summary>Profile windows are about to close together with their incognito tabs.</summary>
    internal static void ProfileIsClosing() => IncognitoSession.CancelDownloadsWithout(Regular.SelectMany(w => w.IncognitoTabs));

    private static bool _asking;

    /// <summary>The last window with incognito is being closed while a download is unfinished: true — the window stays for now, the question is asked.</summary>
    private bool AsksBeforeClose() => AsksBefore(SessionSeats, () => { if (!_closed) Close(); });

    /// <summary>These will leave the session, it will end, and a download is unfinished: true — the question is asked, <paramref name="close"/> runs if they agree.</summary>
    private bool AsksBefore(IEnumerable<object> leaving, Action close)
    {
        if (App.IsExiting || !IncognitoSession.HasDownloads || !IncognitoSession.EndsWithout(leaving)) return false;
        Ask(this, close);
        return true;
    }

    /// <summary>
    /// Profile change: incognito tabs close with the windows. If they are the last and a download is unfinished — a question; false — do not change the profile.
    /// </summary>
    internal static async Task<bool> MayLeaveProfileAsync()
    {
        if (!IncognitoSession.HasDownloads || !IncognitoSession.EndsWithout(Regular.SelectMany(w => w.IncognitoTabs))) return true;
        return FocusedAny is not { } window || await AskAsync(window);
    }

    /// <summary>"Exit MyBrowser" in the menu and the tray: an unfinished incognito download would vanish without a trace — the list does not remember it.</summary>
    private void AskAndExit()
    {
        if (IncognitoSession.HasDownloads && IncognitoSession.Current is { } context) Ask(HostFor(context) ?? this, App.ExitApp);
        else App.ExitApp();
    }

    private static async void Ask(MainWindow window, Action close)
    {
        try { if (await AskAsync(window)) close(); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <returns>true — "Stop and close". A question is already on screen — no second one, the answer is "no".</returns>
    private static async Task<bool> AskAsync(MainWindow window)
    {
        if (_asking) return false;
        _asking = true;
        try
        {
            window.RevealForDialog();
            return await window._dialogs.ForPage().Ask(L.T("incognito.downloads_title"),
                L.T("incognito.downloads_text"), 420,
                L.T("incognito.keep_open_button"), L.T("incognito.close_anyway_button")) == 1;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return false;
        }
        finally { _asking = false; }
    }

    /// <summary>Program exit: close incognito windows and tabs and other profile windows (their profiles are sealed) and wait a little for its folder to be deleted. Windows are already hidden.</summary>
    internal static async Task EndIncognitoAsync()
    {
        IncognitoSession.CancelDownloadsWithout(All.SelectMany(w => w.SessionSeats));
        foreach (var w in All.Where(w => !w._closed).ToList())
            try
            {
                if (!w.IsRegular) w.Close();
                else w.DropIncognitoTabs();
            }
            catch (Exception ex) { Journal.Log(ex); }
        await IncognitoSession.EndedAsync(TimeSpan.FromSeconds(5));
    }

    /// <summary>The window was closed (<see cref="HideInsteadOfClose"/>) but is only hidden: a regular tab takes the place of an open incognito one.</summary>
    private void CloseIncognitoTabs()
    {
        foreach (var tab in IncognitoTabs.OrderBy(t => t == _active)) // the open one last: otherwise its incognito neighbours would be opened
            try { CloseTabNow(tab); }
            catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>The program is closing: do not open another tab in place of the open one.</summary>
    private void DropIncognitoTabs()
    {
        foreach (var tab in IncognitoTabs)
        {
            _recent.Remove(tab);
            if (_active == tab) _active = null;
            RemoveTab(tab);
        }
    }

    // ───────────────────────────── engine crash ─────────────────────────────

    /// <summary>The incognito engine crashed: windows and tabs move into a new session and are reopened in it.</summary>
    internal static void MoveIncognito(TabContext dead, TabContext next)
    {
        foreach (var w in All.ToList())
            try
            {
                if (w._owner == dead) w.MoveToSession(next);
                else if (!w._closed && w.IsRegular) w.MoveTabsToSession(dead, next);
            }
            catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Incognito (or other profile) tabs of a regular window: each in its place, loads when opened. Profile tabs are not touched.</summary>
    private void MoveTabsToSession(TabContext dead, TabContext next)
    {
        using var instantly = Motion.Instantly();
        foreach (var old in _strip.Tabs.Where(t => !t.IsSettings && t.Context == dead).ToList())
        {
            if (!IsSaved(old.Url)) // empty: nothing to reopen
            {
                CloseTabNow(old);
                continue;
            }
            var tab = new BrowserTab(next) { Url = old.Url, Title = old.Title, PendingUrl = old.Url, Reaction = old.Reaction, Owner = this };
            Hold(tab); // before the previous one leaves: the session does not end
            _pages.Children.Add(tab.View);
            _strip.Add(tab, _strip.Tabs.ToList().IndexOf(old) + 1);
            _strip.SetIcon(tab, old.Icon.Source as Microsoft.UI.Xaml.Media.Imaging.BitmapImage);
            if (_recent.IndexOf(old) is >= 0 and var i) _recent[i] = tab;
            if (_active == old) Activate(tab);
            RemoveTab(old);
        }
    }

    /// <summary>A whole window moves to a new owner replacing the crashed one: incognito or another profile.</summary>
    private void MoveToSession(TabContext next)
    {
        if (_closed) return;
        var dead = _owner?.Other;
        if (_seat != null) next.Other?.Enter(_seat); // before leaving the previous one; incognito's place in the session stays the same
        try { ReopenIn(next); }
        finally
        {
            _owner = next;
            if (_seat != null) dead?.Leave(_seat);
        }
    }

    private void ReopenIn(TabContext next)
    {
        using var instantly = Motion.Instantly();
        var kept = _strip.Tabs.Where(t => !t.IsSettings && IsSaved(t.Url)).ToList();
        var active = _active != null ? kept.IndexOf(_active) : -1;
        var tabs = kept.Select(t => new TabState { Id = t.Id, Url = t.Url, Title = t.Title, Reaction = t.Reaction }).ToList();
        // As on profile close: first "nothing is open", then the pages close.
        var home = _home;
        _home = null;
        _recent.Clear();
        Activate(null);
        _home = home;
        ReleasePages();
        _owner = next;
        WatchDownloads();
        UpdateDownloadsButton();
        _history?.Hide(); // both show lists of the former owner
        _notifyPanel?.Hide();
        WatchBookmarks();
        OnBookmarksChanged();
        RenderExtensionsBar();
        var fresh = CreateHome();
        StartOpening();
        OpenFrame();
        RestoreTabs(tabs, active);
        _ = StartHomeAsync(fresh);
    }

    internal static void SayIncognitoBroken(TabContext context) => _ = HostFor(context)?._dialogs.ForPage().Info(L.T("app.engine_dead_title"),
        L.T("incognito.engine_dead_text"));
}
