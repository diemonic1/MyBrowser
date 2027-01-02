using System.Runtime.CompilerServices;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// May a site send notifications: our question instead of the engine's one, and the list for settings. The answer is kept in the profile data, from there it is
/// synced (<see cref="NotifySites"/>), and the engine's own copy is brought to it. A question closed without an answer refuses only this time: the site may ask again.
/// App pages do not get here: their Notification API is ours and always allowed (<see cref="NotifyScripts"/>).
/// </summary>
public static class NotifyPermission
{
    /// <summary>Questions on screen: several tabs of one site ask once.</summary>
    private static readonly Dictionary<(DialogHost, string), Task<int>> Asking = new();

    public static void Attach(CoreWebView2 cw, TabContext context, Func<DialogHost?> host)
    {
        cw.PermissionRequested += async (_, e) =>
        {
            if (e.PermissionKind != CoreWebView2PermissionKind.Notifications) return; // the rest: SitePermission
            var deferral = e.GetDeferral();
            try
            {
                e.State = CoreWebView2PermissionState.Deny;
                e.SavesInProfile = false;
                if (host() is not { } dialogs) return;
                var key = (dialogs, e.Uri);
                if (!Asking.TryGetValue(key, out var question))
                {
                    question = Asking[key] = dialogs.ForPage().Ask(L.T("notify_permission.title", ("site", UrlUtil.SiteName(e.Uri))), L.T("notify_permission.text"), 460,
                        L.T("notify_permission.allow"), L.T("notify_permission.block"), L.T("notify_permission.not_now"));
                }
                int answer;
                try { answer = await question; }
                finally { Asking.Remove(key); }
                if (answer is not (0 or 1)) return;
                e.State = answer == 0 ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                e.SavesInProfile = true;
                Remember(context, e.Uri, answer == 0);
            }
            catch (Exception ex) { Journal.Log(ex); /* the page was closed while we asked */ }
            finally
            {
                try { deferral.Complete(); } catch (Exception ex) { Journal.Log(ex); }
            }
        };
    }

    /// <summary>Sites with a saved answer, as the engine has them, by name.</summary>
    public static async Task<List<(string Origin, bool Allowed)>> LoadAsync(CoreWebView2 cw) =>
        (await cw.Profile.GetNonDefaultPermissionSettingsAsync())
            .Where(s => s.PermissionKind == CoreWebView2PermissionKind.Notifications)
            .Select(s => (Origin: NotifySites.Origin(s.PermissionOrigin)!, Allowed: s.PermissionState == CoreWebView2PermissionState.Allow))
            .Where(s => s.Origin != null).DistinctBy(s => s.Origin)
            .OrderBy(s => UrlUtil.HostOf(s.Origin), StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Origin, StringComparer.Ordinal).ToList();

    /// <summary>The answer was changed in settings.</summary>
    public static async Task ChangeAsync(TabContext context, CoreWebView2 cw, string origin, bool allowed)
    {
        Remember(context, origin, allowed);
        await SetAsync(cw, origin, allowed);
    }

    private static async Task SetAsync(CoreWebView2 cw, string origin, bool allowed) =>
        await cw.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Notifications, origin, allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny);

    // ───────────────────────────── the profile's answers ─────────────────────────────

    /// <summary>Profile files of another profile's page; null: they must not be touched now.</summary>
    private static ProfileFiles? FilesOf(OtherProfile other) =>
        (ProfileFiles?)other.PrivateFiles ?? (other.Profile.HasPassword ? null : new FolderFiles(ProfileStore.ProfileDir(other.Profile.Id)));

    /// <summary>The person allowed this site to send notifications. For another profile it reads its files.</summary>
    internal static bool IsAllowed(TabContext context, string origin) => Read(context) is { } sites && sites.TryGetValue(origin, out var allowed) && allowed;

    private static Dictionary<string, bool>? Read(TabContext context)
    {
        if (context.IsClosed) return null;
        if (context.IsOpenProfile) return Session.Data.NotifySites;
        if (context.Other is not { } other || FilesOf(other) is not { } files) return null; // incognito keeps nothing
        SaveQueue.Flush(); // the profile may have just been left
        return ProfileStore.LoadData(files).NotifySites;
    }

    private static void Write(TabContext context, Dictionary<string, bool> answers)
    {
        if (context.IsClosed) return;
        if (context.IsOpenProfile)
        {
            Session.Data.NotifySites = answers;
            Session.SaveSoon();
            return;
        }
        if (context.Other is not { } other || FilesOf(other) is not { } files) return;
        SaveQueue.Flush();
        var data = ProfileStore.LoadData(files);
        data.NotifySites = answers;
        ProfileStore.SaveData(files, data);
        if (!other.Profile.HasPassword) SyncHub.OtherChanged(other.Profile.Id);
    }

    private static void Remember(TabContext context, string url, bool allowed)
    {
        if (NotifySites.Origin(url) is not { } origin || Read(context) is not { } saved) return;
        if (saved.TryGetValue(origin, out var was) && was == allowed) return;
        Write(context, new(saved) { [origin] = allowed });
    }

    private static readonly ConditionalWeakTable<TabContext, object> Started = new();

    /// <summary>The first page of a profile is connected: the answers could have arrived from another device while its engine was not running.</summary>
    public static void EngineStarted(TabContext context, CoreWebView2 cw)
    {
        if (context.IsIncognito || Started.TryGetValue(context, out _)) return;
        Started.Add(context, new());
        _ = ApplyAsync(context, cw);
    }

    /// <summary>Brings the engine to the profile's answers; what only the engine knows is added to them.</summary>
    public static async Task ApplyAsync(TabContext context, CoreWebView2 cw)
    {
        try
        {
            var engine = (await LoadAsync(cw)).ToDictionary(s => s.Origin, s => s.Allowed);
            if (Read(context) is not { } saved) return;
            var (all, forEngine) = NotifySites.Reconcile(saved, engine);
            if (all.Count != saved.Count) Write(context, all);
            foreach (var (origin, allowed) in forEngine) await SetAsync(cw, origin, allowed);
            if (forEngine.Count > 0) MainWindow.RefreshSettingsPages();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
