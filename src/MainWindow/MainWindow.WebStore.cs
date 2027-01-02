using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Chrome Web Store: the native "Install" button installs the extension into MyBrowser. The store page calls chrome.webstorePrivate,
// its methods are replaced by Core/Extensions/Bridge/webstore.js, which sends requests here (docs/ARCHITECTURE.md, item 26).
public sealed partial class MainWindow
{
    private const string StoreOrigin = "https://chromewebstore.google.com/";
    private const string StorePrefix = "extstore|";
    private static readonly string StoreScript = ExtensionPackage.Asset("webstore.js");

    /// <summary>Extensions the user agreed to install: completeInstall installs nothing without the question.</summary>
    private static readonly HashSet<string> StoreApproved = new();

    private static void AttachStore(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(StoreScript);
        // The store recognises WebView2 by the Sec-CH-UA header and asks to "switch to Chrome" — for it we call ourselves Chrome.
        cw.AddWebResourceRequestedFilter(StoreOrigin + "*", CoreWebView2WebResourceContext.Document);
        cw.WebResourceRequested += (_, e) =>
        {
            try
            {
                if (!e.Request.Uri.StartsWith(StoreOrigin, StringComparison.Ordinal)) return;
                var headers = e.Request.Headers;
                foreach (var name in new[] { "sec-ch-ua", "sec-ch-ua-full-version-list" })
                    if (headers.Contains(name)) headers.SetHeader(name, headers.GetHeader(name).Replace("Microsoft Edge WebView2", "Google Chrome"));
            }
            catch (Exception ex) { Journal.Log(ex); }
        };
    }

    /// <summary>A store page request. Foreign messages and other sites are skipped.</summary>
    /// <param name="set">Extensions of the page's profile.</param>
    private static async void HandleStoreMessage(CoreWebView2 cw, ProfileExtensions set, string source, string message)
    {
        if (!message.StartsWith(StorePrefix, StringComparison.Ordinal) || !source.StartsWith(StoreOrigin, StringComparison.Ordinal)) return;
        set.Start(); // another profile's tab in a regular window: its extensions may be not running yet
        try
        {
            if (JsonNode.Parse(message[StorePrefix.Length..]) is not JsonObject m || m["n"] is not { } n) return;
            var id = m["id"]?.ToString() ?? "";
            JsonNode? result;
            try
            {
                result = m["op"]?.ToString() switch
                {
                    "all" => new JsonArray(set.Visible.Select(e => (JsonNode)StoreInfo(set, e)).ToArray()),
                    _ when !ExtensionPackage.IsValidId(id) => "invalid_id",
                    "status" => StoreEntry(set, id) == null ? "installable" : set.IsOn(id) ? "enabled" : "disabled",
                    "begin" => await StoreBeginAsync(set, id, m["name"]?.ToString() ?? "", m["manifest"]?.ToString() ?? ""),
                    "complete" => await StoreCompleteAsync(cw, set, id),
                    "enable" => await StoreEnableAsync(cw, set, id, m["on"]?.GetValue<bool>() == true),
                    "uninstall" => await StoreUninstallAsync(cw, set, id),
                    _ => null,
                };
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                result = "unknown_error"; // the page waits for an answer: without it the button would stay disabled
            }
            StorePost(cw, new JsonObject { ["n"] = n.DeepClone(), ["result"] = result });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>An extension present in this profile.</summary>
    private static ExtensionEntry? StoreEntry(ProfileExtensions set, string id) => set.Visible.FirstOrDefault(e => e.Id == id);

    private static async Task<string> StoreBeginAsync(ProfileExtensions set, string id, string name, string manifest)
    {
        if (set.Runtime == null || ExtensionsHub.Dialogs() is not { } dialogs) return "unknown_error";
        if (StoreEntry(set, id) != null && set.IsOn(id)) return "already_installed";
        var rights = PermissionText.Describe(manifest);
        var text = rights.Count == 0 ? L.T("extensions.web_store.no_rights") : L.T("extensions.web_store.rights", ("rights", string.Join("\n", rights.Select(r => "•  " + r))));
        if (set.Paused) text += "\n\n" + L.T("extensions.web_store.paused_note");
        if (await dialogs.Choose(L.T("extensions.web_store.install_title", ("name", (name.Length > 0 ? name : id))), text, L.T("common.install")) != 0) return "user_cancelled";
        StoreApproved.Add(id);
        return "success";
    }

    private static async Task<string> StoreCompleteAsync(CoreWebView2 cw, ProfileExtensions set, string id)
    {
        if (!StoreApproved.Remove(id)) return "unknown_error";
        var entry = ExtensionLibrary.Find(id);
        if (entry != null) await set.InstalledAsync(entry); // files already exist (another profile) — just enable here
        else entry = await ExtensionsHub.InstallFromStoreAsync(id, set); // reports the error itself
        if (entry == null) return "install_error";
        StoreEvent(cw, "installed", StoreInfo(set, entry));
        return "success";
    }

    private static async Task<JsonNode?> StoreEnableAsync(CoreWebView2 cw, ProfileExtensions set, string id, bool on)
    {
        if (StoreEntry(set, id) is not { } entry) return null;
        await set.SetEnabledAsync(id, on);
        StoreEvent(cw, on ? "enabled" : "disabled", StoreInfo(set, entry));
        return null;
    }

    private static async Task<JsonNode?> StoreUninstallAsync(CoreWebView2 cw, ProfileExtensions set, string id)
    {
        if (StoreEntry(set, id) is not { } entry) return null;
        await set.AskRemoveAsync(entry);
        if (StoreEntry(set, id) == null) StoreEvent(cw, "uninstalled", id);
        return null;
    }

    /// <summary>Extension info as chrome.management.ExtensionInfo.</summary>
    private static JsonObject StoreInfo(ProfileExtensions set, ExtensionEntry e)
    {
        var info = ExtensionLibrary.Info(e);
        return new JsonObject
        {
            ["id"] = e.Id, ["name"] = ExtensionsHub.DisplayName(e), ["shortName"] = info.ShortName, ["description"] = info.Description,
            ["version"] = e.Version, ["enabled"] = set.IsOn(e.Id), ["mayDisable"] = true, ["isApp"] = false, ["type"] = "extension",
            ["installType"] = e.IsDev ? "development" : "normal", ["offlineEnabled"] = false, ["optionsUrl"] = "",
            ["permissions"] = new JsonArray(info.Permissions.Select(p => (JsonNode)p).ToArray()), ["hostPermissions"] = new JsonArray(),
        };
    }

    private static void StoreEvent(CoreWebView2 cw, string kind, JsonNode data) => StorePost(cw, new JsonObject { ["event"] = kind, ["data"] = data });

    private static void StorePost(CoreWebView2 cw, JsonObject message)
    {
        try
        {
            if (cw.Source.StartsWith(StoreOrigin, StringComparison.Ordinal)) cw.PostWebMessageAsString(StorePrefix + message.ToJsonString());
        }
        catch { /* the page was closed */ }
    }
}
