using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Chrome Web Store: родная кнопка «Установить» ставит расширение в MyBrowser. Страница магазина зовёт chrome.webstorePrivate,
// его методы заменяет Core/Extensions/Bridge/webstore.js и присылает запросы сюда (docs/ARCHITECTURE.md, п. 26).
public sealed partial class MainWindow
{
    private const string StoreOrigin = "https://chromewebstore.google.com/";
    private const string StorePrefix = "extstore|";
    private static readonly string StoreScript = ExtensionPackage.Asset("webstore.js");

    /// <summary>Расширения, на установку которых пользователь согласился: completeInstall без вопроса ничего не ставит.</summary>
    private static readonly HashSet<string> StoreApproved = new();

    private static void AttachStore(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(StoreScript);
        // Магазин узнаёт WebView2 по заголовку Sec-CH-UA и просит «перейдите на браузер Chrome» — для него называемся Chrome.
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

    /// <summary>Запрос страницы магазина. Чужие сообщения и другие сайты пропускаются.</summary>
    private static async void HandleStoreMessage(CoreWebView2 cw, string source, string message)
    {
        if (!message.StartsWith(StorePrefix, StringComparison.Ordinal) || !source.StartsWith(StoreOrigin, StringComparison.Ordinal)) return;
        try
        {
            if (JsonNode.Parse(message[StorePrefix.Length..]) is not JsonObject m || m["n"] is not { } n) return;
            var id = m["id"]?.ToString() ?? "";
            JsonNode? result;
            try
            {
                result = m["op"]?.ToString() switch
                {
                    "all" => new JsonArray(ExtensionsHub.Visible.Select(e => (JsonNode)StoreInfo(e)).ToArray()),
                    _ when !ExtensionPackage.IsValidId(id) => "invalid_id",
                    "status" => StoreEntry(id) == null ? "installable" : ExtensionsHub.IsOn(id) ? "enabled" : "disabled",
                    "begin" => await StoreBeginAsync(id, m["name"]?.ToString() ?? "", m["manifest"]?.ToString() ?? ""),
                    "complete" => await StoreCompleteAsync(cw, id),
                    "enable" => await StoreEnableAsync(cw, id, m["on"]?.GetValue<bool>() == true),
                    "uninstall" => await StoreUninstallAsync(cw, id),
                    _ => null,
                };
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                result = "unknown_error"; // страница ждёт ответа: без него кнопка осталась бы неактивной
            }
            StorePost(cw, new JsonObject { ["n"] = n.DeepClone(), ["result"] = result });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Расширение, которое есть в этом профиле.</summary>
    private static ExtensionEntry? StoreEntry(string id) => ExtensionsHub.Visible.FirstOrDefault(e => e.Id == id);

    private static async Task<string> StoreBeginAsync(string id, string name, string manifest)
    {
        if (ExtensionsHub.Runtime == null || ExtensionsHub.Dialogs() is not { } dialogs) return "unknown_error";
        if (StoreEntry(id) != null && ExtensionsHub.IsOn(id)) return "already_installed";
        var rights = PermissionText.Describe(manifest);
        var text = rights.Count == 0 ? L.T("extensions.web_store.no_rights") : L.T("extensions.web_store.rights", ("rights", string.Join("\n", rights.Select(r => "•  " + r))));
        if (ExtensionsHub.Paused) text += "\n\n" + L.T("extensions.web_store.paused_note");
        if (await dialogs.Choose(L.T("extensions.web_store.install_title", ("name", (name.Length > 0 ? name : id))), text, L.T("common.install")) != 0) return "user_cancelled";
        StoreApproved.Add(id);
        return "success";
    }

    private static async Task<string> StoreCompleteAsync(CoreWebView2 cw, string id)
    {
        if (!StoreApproved.Remove(id)) return "unknown_error";
        var entry = ExtensionLibrary.Find(id);
        if (entry != null) await ExtensionsHub.InstalledAsync(entry); // файлы уже есть (другой профиль) — только включить здесь
        else entry = await ExtensionsHub.InstallFromStoreAsync(id); // об ошибке скажет сам
        if (entry == null) return "install_error";
        StoreEvent(cw, "installed", StoreInfo(entry));
        return "success";
    }

    private static async Task<JsonNode?> StoreEnableAsync(CoreWebView2 cw, string id, bool on)
    {
        if (StoreEntry(id) is not { } entry) return null;
        await ExtensionsHub.SetEnabledAsync(id, on);
        StoreEvent(cw, on ? "enabled" : "disabled", StoreInfo(entry));
        return null;
    }

    private static async Task<JsonNode?> StoreUninstallAsync(CoreWebView2 cw, string id)
    {
        if (StoreEntry(id) is not { } entry) return null;
        await ExtensionsHub.AskRemoveAsync(entry);
        if (StoreEntry(id) == null) StoreEvent(cw, "uninstalled", id);
        return null;
    }

    /// <summary>Сведения о расширении в виде chrome.management.ExtensionInfo.</summary>
    private static JsonObject StoreInfo(ExtensionEntry e)
    {
        var info = ExtensionLibrary.Info(e);
        return new JsonObject
        {
            ["id"] = e.Id, ["name"] = ExtensionsHub.DisplayName(e), ["shortName"] = info.ShortName, ["description"] = info.Description,
            ["version"] = e.Version, ["enabled"] = ExtensionsHub.IsOn(e.Id), ["mayDisable"] = true, ["isApp"] = false, ["type"] = "extension",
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
        catch { /* страница закрылась */ }
    }
}
