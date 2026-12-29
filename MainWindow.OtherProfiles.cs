using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Tabs of another profile in the open one's windows (docs/ARCHITECTURE.md, item 72; its own windows — MainWindow.ProfileWindow.cs): the page lives in the engine and data of its profile (OtherProfile),
// the window remains the open one's window. While such a tab is on screen, downloads are its profile's, and there are no extension buttons.
public sealed partial class MainWindow
{
    /// <summary>Owner of the page open in the window, if it is another profile's page (in its own window — any, the start one too).</summary>
    private TabContext? ActiveOther => _active is { IsSettings: false, Context: { Other: not null } context } ? context : IsOther ? _owner : null;

    /// <summary>A tab holds its owner until closed (<see cref="RemoveTab"/>): another profile, and in a regular window the incognito session too.</summary>
    private void Hold(BrowserTab tab)
    {
        if (tab.Context.Other is { } other) other.Enter(tab);
        else if (tab.Context.IsIncognito && !IsIncognito) IncognitoSession.Enter(tab);
    }

    /// <summary>Opens an address as a tab of this profile in a regular window and shows it; if the profile is the open one — a regular tab.</summary>
    /// <param name="after">After which tab; null or it is in another window — after the open one.</param>
    private void OpenInOtherProfile(string url, ProfileInfo profile, BrowserTab? after = null)
    {
        if (App.IsExiting || App.IsSwitching || Session.Profile == null) return;
        if (IsOther && !_closed && WindowContext.Profile == profile) // a window of this very profile
        {
            OpenTab(url, WindowContext, activate: true, after: after is { Removed: false } && after.Owner == this ? after : null);
            return;
        }
        if (!IsRegular || _closed) // profile tabs do not belong in an incognito window, and another profile's window takes only its own
        {
            if (Focused is not { IsRegular: true, _closed: false } window) return;
            window.BringToFront();
            window.OpenInOtherProfile(url, profile);
            return;
        }
        if (after is not { Removed: false } || after.Owner != this) after = null;
        if (profile == Session.Profile)
        {
            OpenTab(url, WindowContext, activate: true, after: after);
            return;
        }
        var seat = new object(); // holds the profile while it has no tab
        if (OtherProfiles.Enter(profile, seat) is not { } context)
        {
            if (profile.HasPassword) _ = UnlockAndOpenAsync(url, profile, after, seat);
            return;
        }
        try { OpenTab(url, context, activate: true, after: after); }
        finally { context.Other!.Leave(seat); }
    }

    /// <summary>The same with a profile whose password was not entered yet: password first, then the tab — at once, while data is unpacked.</summary>
    private async Task UnlockAndOpenAsync(string url, ProfileInfo profile, BrowserTab? after, object seat)
    {
        try
        {
            if (await OtherProfiles.UnlockAsync(profile, seat) is not { Other: { } other } context) return;
            try
            {
                // While the password was being typed, the window could be closed or the program asked to exit: then the profile is just sealed.
                var window = _closed ? Focused is { _closed: false } w ? w : Primary : this;
                if (App.IsExiting || context.IsClosed || window is not { _closed: false }) return;
                window.OpenTab(url, context, activate: true, after: after is { Removed: false } && after.Owner == window ? after : null);
            }
            finally { other.Leave(seat); }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Whether the owner of this page can be named in shared settings: for incognito and a password-protected profile the site address must not stay there.</summary>
    private static bool KeepsAddresses(TabContext context) =>
        context.Kind != PageOwnerKind.Incognito && (context.Other is not { } other || OtherProfileTabs.CanRemember(other.Profile));

    /// <summary>Unpacking of this profile progressed — update windows where its tab is on screen.</summary>
    internal static void UpdateLoadingOf(TabContext context)
    {
        foreach (var w in All.Where(w => w._active?.Context == context || w._owner == context).ToList()) w.UpdateLoading();
    }

    /// <summary>Closes this owner's windows and its tabs in all the others.</summary>
    internal static void CloseTabsOf(TabContext context)
    {
        CloseWindows(WindowsOf(context));
        foreach (var w in All.ToList())
            foreach (var tab in w._strip.Tabs.Where(t => t.Context == context).OrderBy(t => t == w._active).ToList()) // the open one last: otherwise its neighbours would be opened
                try { w.CloseTabNow(tab); }
                catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Another profile's engine crashed: its windows and tabs are reopened, each in its place. Others are not touched.</summary>
    internal static void MoveOther(TabContext dead, TabContext next)
    {
        foreach (var w in All.Where(w => !w._closed && (w.IsRegular || w._owner == dead)).ToList())
            try
            {
                if (w.IsRegular) w.MoveTabsToSession(dead, next);
                else w.MoveToSession(next);
            }
            catch (Exception ex) { Journal.Log(ex); }
        Session.SaveSoon();
    }

    internal static void SayOtherBroken(TabContext context, bool closed) => _ = HostFor(context)?._dialogs.ForPage().Info(L.T("app.engine_dead_title"),
        closed ? L.T("app.engine_dead_profile_closed_text", ("name", context.Name)) : L.T("app.engine_dead_profile_text", ("name", context.Name)));

    // ───────────────────────────── link menu ─────────────────────────────

    /// <summary>"Open in another profile": all profiles except the page's own. No others — null.</summary>
    /// <param name="open">Open in the profile; called already on the UI thread, not from inside an engine event.</param>
    private CoreWebView2ContextMenuItem? OtherProfilesItem(CoreWebView2 cw, TabContext page, Action<ProfileInfo> open)
    {
        var current = page.Profile ?? Session.Profile;
        var profiles = Session.Config.Profiles.Where(p => p != current).ToList();
        if (profiles.Count == 0 || Session.Profile == null) return null;
        var menu = PageMenu.Item(cw, L.T("page_menu.open_in_other_profile"), CoreWebView2ContextMenuItemKind.Submenu);
        foreach (var p in profiles)
        {
            // Lock — the password is still to be asked: the one open in the window and one that already has a tab have none.
            var locked = p.HasPassword && p != Session.Profile && !OtherProfiles.IsUnlocked(p.Id);
            var item = PageMenu.Item(cw, p.Name.Replace("&", "&&"), CoreWebView2ContextMenuItemKind.Command, () => ProfileBadge.Create(p, 16), locked);
            item.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                try { open(p); }
                catch (Exception ex) { Journal.Log(ex); }
            });
            menu.Children.Add(item);
        }
        return menu;
    }
}
