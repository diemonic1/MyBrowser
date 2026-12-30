using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// A site or a proxy asks for a name and password by HTTP itself (Basic, Digest: the answer 401 or 407, no page yet): our dialog instead of the engine's one.
/// Nothing is saved by us: the engine remembers the answer until it is closed, as before.
/// </summary>
public static class SiteSignIn
{
    public static void Attach(CoreWebView2 cw, Func<DialogHost?> host)
    {
        // Asked again for the same site right after an answer: it did not fit.
        string? triedSite = null, triedName = null;
        cw.NavigationCompleted += (_, e) => { if (e.HttpStatusCode is not (401 or 407)) triedSite = triedName = null; };
        cw.BasicAuthenticationRequested += async (_, e) =>
        {
            var deferral = e.GetDeferral();
            try
            {
                var site = UrlUtil.SiteName(e.Uri);
                var insecure = Uri.TryCreate(e.Uri, UriKind.Absolute, out var u) && u.Scheme == "http" && !u.IsLoopback;
                var again = triedSite == site;
                var input = host() is { } dialogs ? await dialogs.ForPage().SignIn(site, insecure, again ? triedName : null, again) : null;
                (triedSite, triedName) = input == null ? (null, null) : (site, input.Name);
                if (input == null) e.Cancel = true;
                else
                {
                    e.Response.UserName = input.Name;
                    e.Response.Password = input.Password;
                }
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                try { e.Cancel = true; } catch { /* the page was closed while we asked */ }
            }
            finally
            {
                try { deferral.Complete(); } catch (Exception ex) { Journal.Log(ex); }
            }
        };
    }
}
