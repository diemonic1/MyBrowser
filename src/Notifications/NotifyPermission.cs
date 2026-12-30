using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// May a site send notifications: our question instead of the engine's one, and the list for settings. The answer is stored by the engine in the
/// profile, so it is per profile. A question closed without an answer refuses only this time: the site may ask again.
/// App pages do not get here: their Notification API is ours and always allowed (<see cref="NotifyScripts"/>).
/// </summary>
public static class NotifyPermission
{
    /// <summary>Questions on screen: several tabs of one site ask once.</summary>
    private static readonly Dictionary<(DialogHost, string), Task<int>> Asking = new();

    public static void Attach(CoreWebView2 cw, Func<DialogHost?> host)
    {
        cw.PermissionRequested += async (_, e) =>
        {
            if (e.PermissionKind != CoreWebView2PermissionKind.Notifications) return; // the rest is asked by the engine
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
            }
            catch (Exception ex) { Journal.Log(ex); /* the page was closed while we asked */ }
            finally
            {
                try { deferral.Complete(); } catch (Exception ex) { Journal.Log(ex); }
            }
        };
    }

    /// <summary>Sites with a saved answer, by name.</summary>
    public static async Task<List<(string Origin, bool Allowed)>> LoadAsync(CoreWebView2 cw) =>
        (await cw.Profile.GetNonDefaultPermissionSettingsAsync())
            .Where(s => s.PermissionKind == CoreWebView2PermissionKind.Notifications && s.PermissionOrigin.StartsWith("http", StringComparison.OrdinalIgnoreCase))
            .Select(s => (Origin: s.PermissionOrigin, Allowed: s.PermissionState == CoreWebView2PermissionState.Allow))
            .OrderBy(s => UrlUtil.HostOf(s.Origin), StringComparer.OrdinalIgnoreCase).ThenBy(s => s.Origin, StringComparer.Ordinal).ToList();

    public static async Task SetAsync(CoreWebView2 cw, string origin, bool allowed) =>
        await cw.Profile.SetPermissionStateAsync(CoreWebView2PermissionKind.Notifications, origin, allowed ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny);
}
