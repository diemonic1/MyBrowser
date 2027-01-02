using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>MyBrowser tabs and windows for extensions (see shim.js): what the engine considers tabs and where they are.</summary>
public sealed class ExtensionTabsState
{
    /// <summary>Engine window of a tab → (MyBrowser window, whether active, position).</summary>
    public Dictionary<int, (int Vw, bool Active, int Index)> Tabs { get; } = new();
    public List<(int Id, bool Focused, string Type, int Left, int Top, int Width, int Height)> Windows { get; } = new();
    /// <summary>Engine window of an extension popup → the MyBrowser window it was opened from.</summary>
    public Dictionary<int, int> Popups { get; } = new();
    public int Focused { get; set; }
    /// <summary>State for incognito extensions: their tabs and windows are marked incognito.</summary>
    public bool Incognito { get; set; }

    public JsonObject ToJson()
    {
        var tabs = new JsonObject();
        foreach (var (w, t) in Tabs) tabs[w.ToString()] = new JsonObject { ["vw"] = t.Vw, ["active"] = t.Active, ["index"] = t.Index };
        var wins = new JsonArray();
        foreach (var w in Windows)
            wins.Add(new JsonObject
            {
                ["id"] = w.Id, ["focused"] = w.Focused, ["type"] = w.Type,
                ["left"] = w.Left, ["top"] = w.Top, ["width"] = w.Width, ["height"] = w.Height,
            });
        var popups = new JsonObject();
        foreach (var (w, owner) in Popups) popups[w.ToString()] = owner;
        return new JsonObject { ["tabs"] = tabs, ["wins"] = wins, ["popups"] = popups, ["focused"] = Focused, ["incognito"] = Incognito };
    }
}

/// <summary>Extension icon on the panel: picture, badge, title, popup, common and per tab.</summary>
public sealed class ExtensionActionState
{
    public sealed class Part
    {
        /// <summary>Icon: a data: address or a path inside the extension.</summary>
        public string? Icon;
        public string? IconBase;
        public string? BadgeText;
        public string? BadgeColor;
        public string? BadgeTextColor;
        public string? Title;
        /// <summary>null: not set; "": there is no popup (then a click is action.onClicked).</summary>
        public string? Popup;
        public bool? Enabled;
    }

    public Part Global { get; } = new();
    public Dictionary<int, Part> PerTab { get; } = new();
    public bool ListensClick;
    /// <summary>chrome.contextMenus items (as the extension's service page keeps them, see bridge.js).</summary>
    public JsonArray Menus = new();
    public bool SidePanelOnAction;
    public string? SidePanelPath;
    public Dictionary<int, string> SidePanelPathPerTab { get; } = new();

    public T? Get<T>(int? w, Func<Part, T?> pick) where T : class =>
        (w is { } k && PerTab.TryGetValue(k, out var p) ? pick(p) : null) ?? pick(Global);

    public bool IsEnabled(int? w) =>
        (w is { } k && PerTab.TryGetValue(k, out var p) ? p.Enabled : null) ?? Global.Enabled ?? true;
}

/// <summary>What the extension environment asks of MyBrowser windows (implemented by MainWindow).</summary>
public interface IExtensionUi
{
    ExtensionTabsState BuildState(int bridgeWindow);
    Task<int> CreateTabAsync(string url, bool active, int? vw);
    void CloseTabs(IReadOnlyList<int> windows);
    void ActivateTab(int window);
    Task<int> CreateWindowAsync(IReadOnlyList<string> urls, string type, int? width, int? height, int? left, int? top, bool focused);
    void CloseWindow(int vw);
    void FocusWindow(int? vw);
    void OpenPopup(string extId, int? callerWindow);
    void OpenOptions(string extId);
    void OpenSidePanel(string extId, string url);
    Task<string> CaptureAsync(string format, int? quality);
    /// <summary>"Save as…" (downloads.download with saveAs): the path chosen in the save dialog, or null if cancelled.</summary>
    Task<string?> ChooseSavePathAsync(string suggestedName);
    /// <summary>An extension started downloading an address: the row goes to the download list. false: there is nowhere to download to anymore.</summary>
    bool DownloadStarted(DownloadRecord record);
    /// <summary>A file put together by an extension is ready.</summary>
    void DownloadFinished(string extId, string path);
    void ShowNotification(string extId, string id, string title, string message, string? iconDataUrl, IReadOnlyList<string> buttons,
        Action click, Action<int> button, Action closed);
    void CloseNotification(string extId, string id);
    void ActionChanged(string extId);
    /// <summary>Bookmarks of the extensions' profile (for chrome.bookmarks); read-only for incognito extensions.</summary>
    BookmarkStore Bookmarks { get; }
    /// <summary>An extension added a bookmark: give it the icon of an open page of that site.</summary>
    void BookmarkCreated(string url);
}

/// <summary>
/// Extensions of the open profile or an incognito session (<see cref="SessionExtensions"/>): each environment has its own engine and pages, it does
/// not see others', and tab and window numbers of different engines may coincide. Reconciles the engine with the library (install, reload, enable,
/// disable, remove) and keeps a hidden page https://mybrowser-bridge.internal with the bridge of each
/// enabled extension: requests from shim.js come through it and events go out (icon click,
/// tab switching, notifications, downloads).
/// </summary>
public sealed class ExtensionRuntime
{
    private readonly CoreWebView2 _bridge;
    private readonly IExtensionUi _ui;
    private readonly Dictionary<string, ExtensionProfileState> _states;
    private readonly Action _save;
    private readonly string _token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
    private readonly HashSet<string> _bridged = new();
    private readonly Dictionary<string, ExtensionActionState> _actions = new();
    private bool _hostReady;
    private int _bridgeWindow;
    private bool _disposed;

    public CoreWebView2Profile Profile => _bridge.Profile;
    public int BridgeWindow => _bridgeWindow;

    /// <summary>The environment of an incognito session.</summary>
    public bool IsIncognito { get; }
    /// <summary>Tells environments apart: empty for the open profile, the id for another one.</summary>
    public string Tag { get; init; } = "";
    /// <summary>How many times extensions were installed or reloaded in this environment.</summary>
    public int InstalledNow { get; private set; }
    /// <summary>The extension is not in the engine yet and is about to be (its id): a chance to prepare data.</summary>
    public Func<string, Task>? BeforeInstall { get; init; }

    public ExtensionRuntime(CoreWebView2 bridge, IExtensionUi ui, Dictionary<string, ExtensionProfileState> states, Action save, bool incognito = false)
    {
        IsIncognito = incognito;
        _bridge = bridge;
        _ui = ui;
        _states = states;
        _save = save;
    }

    public ExtensionProfileState StateOf(string id) =>
        _states.TryGetValue(id, out var s) ? s : _states[id] = new ExtensionProfileState();

    /// <summary>All extensions are temporarily turned off: disabled in the engine, but their own states (Enabled) do not change.</summary>
    public bool Paused { get; set; }

    /// <summary>Working now: enabled by the user and not turned off together with all.</summary>
    public bool IsEnabled(string id) => !Paused && IsOn(id);
    /// <summary>Enabled by the user (the extension's own switch), even if all are turned off now.</summary>
    public bool IsOn(string id) => _states.TryGetValue(id, out var s) && s.Enabled && !s.Hidden;
    public bool IsHidden(string id) => _states.TryGetValue(id, out var s) && s.Hidden;

    public ExtensionActionState Action(string id) =>
        _actions.TryGetValue(id, out var a) ? a : _actions[id] = new ExtensionActionState();

    // ───────────────────────────── start ─────────────────────────────

    public async Task StartAsync()
    {
        _bridge.AddWebResourceRequestedFilter(ExtensionPackage.BridgeOrigin + "/*", CoreWebView2WebResourceContext.All);
        _bridge.WebResourceRequested += (_, e) =>
        {
            var html = ExtensionPackage.Asset("host.html");
            var stream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(html));
            e.Response = _bridge.Environment.CreateWebResourceResponse(System.IO.WindowsRuntimeStreamExtensions.AsRandomAccessStream(stream), 200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
        };
        _bridge.WebMessageReceived += OnBridgeMessage;
        _bridge.NewWindowRequested += (_, e) => e.Handled = true;
        _bridge.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
        try { _bridgeWindow = await WindowIdAsync(_bridge) ?? 0; } catch { /* without it extensions see the service tab */ }
        _bridge.Navigate(ExtensionPackage.BridgeOrigin + "/?token=" + _token);
        await SyncAsync();
    }

    public void Dispose()
    {
        _disposed = true;
        _bridge.WebMessageReceived -= OnBridgeMessage;
        _bookmarksApi?.Flush();
    }

    /// <summary>A tab was closed: icons, badges and side panels that extensions set for it are no longer needed.</summary>
    public void TabClosed(int window)
    {
        foreach (var a in _actions.Values)
        {
            a.PerTab.Remove(window);
            a.SidePanelPathPerTab.Remove(window);
        }
    }

    /// <summary>The engine window a page belongs to (extension tabs have their own windowId).</summary>
    public static async Task<int?> WindowIdAsync(CoreWebView2 cw)
    {
        var json = await cw.CallDevToolsProtocolMethodAsync("Browser.getWindowForTarget", "{}");
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.TryGetProperty("windowId", out var w) ? w.GetInt32() : null;
    }

    // ───────────────────────────── reconciliation with the library ─────────────────────────────

    private readonly SemaphoreSlim _syncGate = new(1, 1);

    /// <summary>Brings the profile engine in line with the library and the profile states.</summary>
    public async Task SyncAsync()
    {
        await _syncGate.WaitAsync();
        try
        {
            if (_disposed) return;
            var installed = (await Profile.GetBrowserExtensionsAsync()).ToDictionary(x => x.Id);
            var changed = false;
            foreach (var e in ExtensionLibrary.Entries)
            {
                var st = StateOf(e.Id);
                installed.TryGetValue(e.Id, out var ext);
                try
                {
                    if (st.Hidden)
                    {
                        if (ext != null) { await ext.RemoveAsync(); changed = true; }
                        if (IsIncognito) _actions.Remove(e.Id); // when it returns, it will have another profile's data
                        st.Folder = null;
                        RemoveBridge(e.Id);
                        continue;
                    }
                    if (st.Enabled && !Paused)
                    {
                        if (ext == null || st.Folder != e.Folder)
                        {
                            if (ext == null && BeforeInstall != null)
                            {
                                await BeforeInstall(e.Id);
                                if (_disposed) return;
                                if (!st.Enabled || st.Hidden || Paused) continue; // disabled while preparing: the next reconciliation is already waiting
                            }
                            _installedAt[e.Id] = DateTime.UtcNow;
                            InstalledNow++;
                            ext = await Profile.AddBrowserExtensionAsync(ExtensionLibrary.PathOf(e));
                            st.Folder = e.Folder;
                            changed = true;
                            RemoveBridge(e.Id); // the old bridge was reloaded together with the extension
                        }
                        if (!ext.IsEnabled) await ext.EnableAsync(true);
                        AddBridge(e.Id);
                    }
                    else
                    {
                        if (ext != null && ext.IsEnabled) await ext.EnableAsync(false);
                        RemoveBridge(e.Id);
                    }
                }
                catch (Exception ex)
                {
                    Journal.Log(new Exception("Extension \"" + e.Name + "\" did not load: " + ex.Message, ex));
                }
            }
            // Removed from the library ("everywhere" in another profile): remove from here too.
            var known = ExtensionLibrary.Entries.Select(e => e.Id).ToHashSet();
            foreach (var id in _states.Keys.Where(id => !known.Contains(id)).ToList())
            {
                if (installed.TryGetValue(id, out var ext)) try { await ext.RemoveAsync(); } catch (Exception ex) { Journal.Log(ex); }
                _states.Remove(id);
                RemoveBridge(id);
                changed = true;
            }
            if (changed) _save();
        }
        finally { _syncGate.Release(); }
    }

    public async Task SetEnabledAsync(string id, bool on)
    {
        var st = StateOf(id);
        st.Enabled = on;
        st.Hidden = false;
        _save();
        await SyncAsync();
        RaiseAction(id);
    }

    /// <summary>Remove from this profile: extension data is erased, it is no longer in the profile's list.</summary>
    public async Task HideAsync(string id)
    {
        var st = StateOf(id);
        st.Enabled = false;
        st.Hidden = true;
        st.Incognito = false; // if installed again, permission is needed anew
        _save();
        await SyncAsync();
    }

    /// <summary>The extension was installed in this profile: enable and show it (if it was removed from here).</summary>
    public async Task InstalledAsync(string id)
    {
        var st = StateOf(id);
        st.Enabled = true;
        st.Hidden = false;
        _save();
        await SyncAsync();
    }

    // ───────────────────────────── bridge ─────────────────────────────

    private void AddBridge(string id)
    {
        if (!_bridged.Add(id) || !_hostReady) return;
        Post(new JsonObject { ["cmd"] = "add", ["id"] = id });
    }

    private void RemoveBridge(string id)
    {
        if (!_bridged.Remove(id) || !_hostReady) return;
        Post(new JsonObject { ["cmd"] = "remove", ["id"] = id });
    }

    private void Post(JsonObject o)
    {
        if (_disposed) return;
        try { _bridge.PostWebMessageAsJson(o.ToJsonString()); } catch { /* the page is reloading */ }
    }

    private void Send(string id, JsonObject m) => Post(new JsonObject { ["cmd"] = "to", ["id"] = id, ["m"] = m });

    /// <summary>An event to an extension (icon click, notification, download…).</summary>
    public void SendEvent(string id, string kind, JsonObject data) =>
        Send(id, new JsonObject { ["t"] = "event", ["kind"] = kind, ["data"] = data });

    /// <summary>An event to all extensions (tab or window switch).</summary>
    public void Broadcast(string kind, JsonObject data) =>
        Post(new JsonObject { ["cmd"] = "all", ["m"] = new JsonObject { ["t"] = "event", ["kind"] = kind, ["data"] = data } });

    private bool _statePending;

    /// <summary>Tabs or windows changed: the new state goes to the bridges (with a small delay, as a batch).</summary>
    public void StateChanged()
    {
        if (_statePending || _disposed) return;
        _statePending = true;
        _ = Task.Delay(40).ContinueWith(_ => UiThread.Post(PushState));
    }

    /// <summary>The open page in a tab changed: first the new state, then the tabs.onActivated event.</summary>
    public void TabActivated(int window)
    {
        if (_disposed) return;
        PushState();
        Broadcast("tabActivated", new JsonObject { ["w"] = window });
    }

    /// <summary>Focus moved to another browser window (or left the program: WINDOW_ID_NONE = -1).</summary>
    public void WindowFocused(int vw)
    {
        if (_disposed) return;
        PushState();
        Broadcast("windowFocus", new JsonObject { ["vw"] = vw });
    }

    private void PushState()
    {
        _statePending = false;
        if (!_hostReady || _disposed) return;
        try
        {
            var st = _ui.BuildState(_bridgeWindow).ToJson();
            Post(new JsonObject { ["cmd"] = "all", ["m"] = new JsonObject { ["t"] = "state", ["state"] = st } });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void OnBridgeMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string json, source;
        try { json = e.WebMessageAsJson; source = e.Source; } catch { return; }
        if (!source.StartsWith(ExtensionPackage.BridgeOrigin + "/", StringComparison.Ordinal)) return;
        if (json.Length < 256 * 1024)
        {
            JsonObject? small;
            try { small = JsonNode.Parse(json) as JsonObject; } catch { return; }
            if (small != null) OnBridgeMessage(small);
            return;
        }
        // A large message (a 4 MB chunk of a download file) is parsed in the background so the interface does not freeze.
        // Order is not a concern: shim.js sends the next chunk only after getting the answer to this one.
        _ = Task.Run(() => { try { return JsonNode.Parse(json) as JsonObject; } catch { return null; } })
            .ContinueWith(t =>
            {
                if (t.Result is { } big) UiThread.Post(() => { if (!_disposed) OnBridgeMessage(big); });
            }, TaskScheduler.Default);
    }

    private void OnBridgeMessage(JsonObject msg)
    {

        if (msg["host"]?.ToString() == "ready")
        {
            _hostReady = true;
            foreach (var id in _bridged) Post(new JsonObject { ["cmd"] = "add", ["id"] = id });
            return;
        }
        var ext = msg["ext"]?.ToString();
        if (ext == null || msg["m"] is not JsonObject m || !_bridged.Contains(ext)) return;
        switch (m["t"]?.ToString())
        {
            case "ready":
                PushStateTo(ext);
                break;
            case "report":
                OnReport(ext, m["kind"]?.ToString() ?? "", m["data"] as JsonObject ?? new JsonObject());
                break;
            case "req":
                _ = AnswerAsync(ext, m);
                break;
        }
    }

    private void PushStateTo(string ext)
    {
        try { Send(ext, new JsonObject { ["t"] = "state", ["state"] = _ui.BuildState(_bridgeWindow).ToJson() }); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void OnReport(string ext, string kind, JsonObject d)
    {
        var a = Action(ext);
        switch (kind)
        {
            case "listen":
                if (d["kind"]?.ToString() == "actionClick") a.ListensClick = true;
                break;
            case "action":
            {
                var w = d["w"]?.GetValueKind() == JsonValueKind.Number ? d["w"]!.GetValue<int>() : (int?)null;
                var part = w is { } k ? (a.PerTab.TryGetValue(k, out var p) ? p : a.PerTab[k] = new()) : a.Global;
                // The value did not change (an extension sets the same badge every second): do not redraw the button.
                var changed = false;
                void Set<T>(ref T field, T value)
                {
                    if (EqualityComparer<T>.Default.Equals(field, value)) return;
                    field = value;
                    changed = true;
                }
                switch (d["op"]?.ToString())
                {
                    case "setIcon":
                        Set(ref part.Icon, d["icon"]?["data"]?.ToString() ?? d["icon"]?["path"]?.ToString());
                        Set(ref part.IconBase, d["icon"]?["base"]?.ToString());
                        break;
                    case "setBadgeText": Set(ref part.BadgeText, d["text"]?.ToString()); break;
                    case "setBadgeBackgroundColor": Set(ref part.BadgeColor, ColorOf(d["color"])); break;
                    case "setBadgeTextColor": Set(ref part.BadgeTextColor, ColorOf(d["color"])); break;
                    case "setTitle": Set(ref part.Title, d["title"]?.ToString()); break;
                    case "setPopup": Set(ref part.Popup, d["popup"]?.ToString()); break;
                    case "enable": Set(ref part.Enabled, true); break;
                    case "disable": Set(ref part.Enabled, false); break;
                }
                if (changed) RaiseActionSoon(ext);
                break;
            }
            case "menus":
                a.Menus = d["items"] is JsonArray items ? (JsonArray)items.DeepClone() : new JsonArray();
                break;
            case "sidePanel":
                if (d.ContainsKey("openOnAction")) a.SidePanelOnAction = d["openOnAction"]?.GetValue<bool>() == true;
                if (d["path"]?.ToString() is { Length: > 0 } path)
                {
                    if (d["w"]?.GetValueKind() == JsonValueKind.Number) a.SidePanelPathPerTab[d["w"]!.GetValue<int>()] = path;
                    else a.SidePanelPath = path;
                }
                break;
        }
    }

    private static string? ColorOf(JsonNode? n)
    {
        if (n is JsonArray arr && arr.Count >= 3)
        {
            int C(int i) => Math.Clamp(arr[i]?.GetValue<int>() ?? 0, 0, 255);
            var alpha = arr.Count > 3 ? C(3) : 255;
            return $"#{alpha:X2}{C(0):X2}{C(1):X2}{C(2):X2}";
        }
        return n?.ToString();
    }

    private void RaiseAction(string ext)
    {
        try { _ui.ActionChanged(ext); } catch (Exception ex) { Journal.Log(ex); }
    }

    private readonly HashSet<string> _actionPending = new();

    /// <summary>Icon or badge changed: the button is redrawn no more than once in ~100 ms (animated icons).</summary>
    private void RaiseActionSoon(string ext)
    {
        if (!_actionPending.Add(ext)) return;
        _ = Task.Delay(100).ContinueWith(_ => UiThread.Post(() =>
            {
                _actionPending.Remove(ext);
                if (!_disposed) RaiseAction(ext);
            }), TaskScheduler.Default);
    }

    private async Task AnswerAsync(string ext, JsonObject m)
    {
        var rid = m["rid"]?.GetValue<int>() ?? 0;
        var op = m["op"]?.ToString() ?? "";
        var args = m["args"] as JsonObject ?? new JsonObject();
        int? cw = m["cw"]?.GetValueKind() == JsonValueKind.Number ? m["cw"]!.GetValue<int>() : null;
        JsonObject res;
        try
        {
            var result = await HandleAsync(ext, op, args, cw);
            res = new JsonObject { ["t"] = "res", ["rid"] = rid, ["ok"] = true, ["result"] = result };
        }
        catch (Exception ex)
        {
            res = new JsonObject { ["t"] = "res", ["rid"] = rid, ["ok"] = false, ["error"] = ex.Message };
        }
        Send(ext, res);
    }

    private static int? Int(JsonObject o, string k) => o[k]?.GetValueKind() == JsonValueKind.Number ? o[k]!.GetValue<int>() : null;

    private readonly Dictionary<string, DateTime> _installedAt = new();

    /// <summary>
    /// An extension opens a tab by itself after installation ("Thanks for installing"). In incognito it is installed when there is no ready template,
    /// and such tabs do not open. On a person's click or from a page they see (<paramref name="cw"/>) they open. A minute is
    /// with a margin: AdBlock installs in 9 seconds and opens a tab one or two later, Distill in 6–9.
    /// </summary>
    private bool IsWelcome(string ext, int? cw)
    {
        if (!IsIncognito || !_installedAt.TryGetValue(ext, out var at) || DateTime.UtcNow - at > TimeSpan.FromSeconds(60)) return false;
        if (cw is not { } window) return true;
        var state = _ui.BuildState(_bridgeWindow);
        return !state.Tabs.ContainsKey(window) && !state.Popups.ContainsKey(window); // an invisible extension page
    }

    private async Task<JsonNode?> HandleAsync(string ext, string op, JsonObject a, int? cw)
    {
        if (op is "tabCreate" or "windowCreate" && IsWelcome(ext, cw)) throw new InvalidOperationException("Tabs cannot be created right now.");
        switch (op)
        {
            case "tabCreate":
            {
                var url = a["url"]?.ToString();
                if (string.IsNullOrEmpty(url)) url = "about:blank";
                var w = await _ui.CreateTabAsync(url, a["active"]?.GetValue<bool>() != false, Int(a, "vw"));
                StateChanged();
                await Task.Delay(60);
                PushState();
                return w;
            }
            case "tabRemove":
                _ui.CloseTabs((a["ws"] as JsonArray)?.Select(x => x!.GetValue<int>()).ToList() ?? new());
                return null;
            case "tabActivate":
                if (Int(a, "w") is { } aw) _ui.ActivateTab(aw);
                return null;
            case "windowCreate":
            {
                var urls = (a["urls"] as JsonArray)?.Select(x => x?.ToString() ?? "").Where(x => x.Length > 0).ToList() ?? new();
                var vw = await _ui.CreateWindowAsync(urls, a["type"]?.ToString() ?? "normal", Int(a, "width"), Int(a, "height"), Int(a, "left"), Int(a, "top"), a["focused"]?.GetValue<bool>() != false);
                StateChanged();
                await Task.Delay(60);
                PushState();
                return vw;
            }
            case "windowRemove":
                if (Int(a, "vw") is { } rv) _ui.CloseWindow(rv);
                return null;
            case "windowUpdate":
                if (a["focused"]?.GetValue<bool>() == true || a["drawAttention"]?.GetValue<bool>() == true) _ui.FocusWindow(Int(a, "vw"));
                return null;
            case "openPopup":
                _ui.OpenPopup(ext, cw);
                return null;
            case "openOptions":
                _ui.OpenOptions(ext);
                return null;
            case "sidePanel":
            {
                var act = Action(ext);
                var path = (Int(a, "w") is { } sw && act.SidePanelPathPerTab.TryGetValue(sw, out var p) ? p : null)
                           ?? act.SidePanelPath
                           ?? (ExtensionLibrary.Find(ext) is { } entry && ExtensionLibrary.Info(entry).SidePanelPath is { } dp
                               ? $"chrome-extension://{ext}/{dp.TrimStart('/')}" : null);
                if (path == null) throw new InvalidOperationException("The extension has no side panel.");
                _ui.OpenSidePanel(ext, path);
                return null;
            }
            case "capture":
                return await _ui.CaptureAsync(a["format"]?.ToString() ?? "jpeg", Int(a, "quality"));
            case "download":
                return await DownloadUrlAsync(ext, a);
            case "downloadData":
                return await DownloadDataAsync(ext, a);
            case "downloadOpen":
                if (Int(a, "id") is { } oid && _downloads.TryGetValue(oid, out var od) && File.Exists(od.Path))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(od.Path) { UseShellExecute = true });
                return null;
            case "downloadShow":
                if (Int(a, "id") is { } sid && _downloads.TryGetValue(sid, out var sd) && File.Exists(sd.Path))
                    System.Diagnostics.Process.Start("explorer.exe", "/select,\"" + sd.Path + "\"");
                else System.Diagnostics.Process.Start("explorer.exe", "\"" + DownloadsFolder() + "\"");
                return null;
            case "downloadSearch":
            {
                var list = new JsonArray();
                foreach (var (id, d) in _downloads.Where(x => x.Value.Ext == ext))
                {
                    if (Int(a, "id") is { } qid && qid != id) continue;
                    list.Add(DownloadItem(id, d));
                }
                return list;
            }
            case "bm":
            {
                var store = _ui.Bookmarks;
                // A bookmark created by an extension without the person knowing would remain in the profile as a trace of incognito.
                if (IsIncognito && a["m"]?.ToString() is "create" or "move" or "update" or "remove" or "removeTree")
                    throw new InvalidOperationException("Bookmarks are read-only in incognito.");
                if (_bookmarksOf != store) (_bookmarksOf, _bookmarksApi) = (store, new ExtensionBookmarks(store, FireBookmarkEvent, _ui.BookmarkCreated)); // the profile changed
                return _bookmarksApi!.Handle(a["m"]?.ToString() ?? "", a["a"] as JsonArray ?? new JsonArray());
            }
            case "notify":
                return Notify(ext, a);
            case "notifyClear":
            {
                var id = a["id"]?.ToString() ?? "";
                var had = _notifications.Remove(ext + "\n" + id);
                _ui.CloseNotification(ext, id);
                return had;
            }
            case "notifyAll":
            {
                var o = new JsonObject();
                foreach (var key in _notifications.Where(k => k.StartsWith(ext + "\n"))) o[key[(ext.Length + 1)..]] = true;
                return o;
            }
            default:
                throw new NotSupportedException(L.T("extensions.not_supported", ("operation", op)));
        }
    }

    private ExtensionBookmarks? _bookmarksApi;
    private BookmarkStore? _bookmarksOf;

    /// <summary>chrome.bookmarks.on* to extensions with the bookmarks permission (no need to wake the service worker of the rest).</summary>
    private void FireBookmarkEvent(string kind, JsonArray args)
    {
        foreach (var id in _bridged.ToList())
        {
            if (ExtensionLibrary.Find(id) is not { } e || !ExtensionLibrary.Info(e).Permissions.Contains("bookmarks")) continue;
            SendEvent(id, "bookmark", new JsonObject { ["kind"] = kind, ["args"] = args.DeepClone() });
        }
    }

    // ───────────────────────────── downloads ─────────────────────────────

    private sealed record Download(string Ext, string Url, string Path, long Size, DownloadRecord? Record = null)
    {
        public string State => Record?.State switch
        {
            null or DownloadState.Completed => "complete",
            DownloadState.InProgress or DownloadState.Paused => "in_progress",
            _ => "interrupted",
        };
        public long Received => Record is { } r ? Math.Max(r.PendingBytes, r.ReceivedBytes) : Size;
        /// <summary>-1: unknown, as in Chrome.</summary>
        public long Total => Record is { } r ? r.TotalBytes > 0 ? r.TotalBytes : -1 : Size;
    }
    private readonly Dictionary<int, Download> _downloads = new();
    private readonly Dictionary<string, string> _partial = new();
    private int _downloadSeq;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = true, UseCookies = false }) { Timeout = TimeSpan.FromMinutes(30) };

    public static string DownloadsFolder()
    {
        return Downloads.Folder();
    }

    private JsonObject DownloadItem(int id, Download d) => new()
    {
        ["id"] = id, ["url"] = d.Url, ["finalUrl"] = d.Url, ["filename"] = d.Path, ["state"] = d.State,
        ["exists"] = File.Exists(d.Path), ["totalBytes"] = d.Total, ["fileSize"] = d.Total, ["bytesReceived"] = d.Received,
        ["mime"] = "", ["paused"] = false, ["canResume"] = false, ["danger"] = "safe", ["incognito"] = IsIncognito,
    };

    private async Task<string?> TargetAsync(string? filename, string fallback, bool saveAs, string conflict)
    {
        var name = string.IsNullOrWhiteSpace(filename) ? fallback : filename.Replace('/', Path.DirectorySeparatorChar);
        var parts = name.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
            .Select(p => string.Concat(p.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c)))
            .Where(p => p is not ("." or ".."))
            .ToArray();
        if (parts.Length == 0) parts = ["download"];
        var rel = Path.Combine(parts);
        if (saveAs) return await _ui.ChooseSavePathAsync(Path.GetFileName(rel));
        var path = Path.Combine(DownloadsFolder(), rel);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        bool Busy(string p) => _downloads.Values.Any(d => d.State == "in_progress" && string.Equals(d.Path, p, StringComparison.OrdinalIgnoreCase));
        if (Busy(path) || File.Exists(path) && conflict != "overwrite")
        {
            var dir = Path.GetDirectoryName(path)!; var stem = Path.GetFileNameWithoutExtension(path); var ext = Path.GetExtension(path);
            for (var i = 1; File.Exists(path) || Busy(path); i++) path = Path.Combine(dir, $"{stem} ({i}){ext}");
        }
        return path;
    }

    private int Finish(string ext, string url, string path)
    {
        var id = ++_downloadSeq;
        var size = new FileInfo(path).Length;
        _downloads[id] = new Download(ext, url, path, size);
        _ui.DownloadFinished(ext, path);
        TellFinished(ext, id, path, null);
        return id;
    }

    /// <summary>chrome.downloads.onChanged: the download ended. A little later, so that the extension knows its number by then.</summary>
    /// <param name="error">Chrome's error code; null means complete.</param>
    private void TellFinished(string ext, int id, string path, string? error) =>
        _ = Task.Delay(50).ContinueWith(_ => UiThread.Post(() =>
        {
            if (_disposed) return;
            var change = new JsonObject
            {
                ["id"] = id,
                ["state"] = new JsonObject { ["previous"] = "in_progress", ["current"] = error == null ? "complete" : "interrupted" },
            };
            if (error == null) change["filename"] = new JsonObject { ["current"] = path };
            else change["error"] = new JsonObject { ["current"] = error };
            SendEvent(ext, "download", change);
        }));

    /// <summary>
    /// chrome.downloads.download by address. As in Chrome, the number is returned as soon as the download has started, not when it ends:
    /// extensions wait for it only seconds and then consider the download failed.
    /// </summary>
    private async Task<JsonNode?> DownloadUrlAsync(string ext, JsonObject a)
    {
        var url = a["url"]?.ToString() ?? throw new ArgumentException("No address");
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        var cookies = await Profile.CookieManager.GetCookiesAsync(url);
        if (cookies.Count > 0) request.Headers.TryAddWithoutValidation("Cookie", string.Join("; ", cookies.Select(c => c.Name + "=" + c.Value)));
        request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/" + ExtensionLibrary.ProdVersion + " Safari/537.36");
        if (a["headers"] is JsonArray hs)
            foreach (var h in hs.OfType<JsonObject>())
                if (h["name"]?.ToString() is { } hn) request.Headers.TryAddWithoutValidation(hn, h["value"]?.ToString());
        var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        try
        {
            response.EnsureSuccessStatusCode();
            return await BeginAsync(ext, url, a, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    /// <summary>The server has answered: the row goes to the list, the file is downloaded in the background.</summary>
    private async Task<int> BeginAsync(string ext, string url, JsonObject a, HttpResponseMessage response)
    {
        var fallback = response.Content.Headers.ContentDisposition?.FileNameStar?.Trim('"')
                       ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"')
                       ?? Uri.UnescapeDataString(Path.GetFileName(new Uri(url).LocalPath));
        if (string.IsNullOrWhiteSpace(fallback)) fallback = "download";
        var path = await TargetAsync(a["filename"]?.ToString(), fallback, a["saveAs"]?.GetValue<bool>() == true, a["conflictAction"]?.ToString() ?? "uniquify")
                   ?? throw new OperationCanceledException("Download cancelled");
        var stop = new CancellationTokenSource();
        var again = (JsonObject)a.DeepClone();
        var record = new DownloadRecord
        {
            Url = url, Path = path, TotalBytes = Math.Max(0, response.Content.Headers.ContentLength ?? 0), Stop = stop.Cancel,
            Restart = () => _ = RestartAsync(ext, again),
        };
        if (!_ui.DownloadStarted(record)) throw new OperationCanceledException("The profile is closed.");
        var id = ++_downloadSeq;
        _downloads[id] = new Download(ext, url, path, 0, record);
        _ = ReceiveAsync(ext, id, record, response, stop);
        return id;
    }

    private async Task RestartAsync(string ext, JsonObject a)
    {
        try { if (!_disposed) await DownloadUrlAsync(ext, a); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>How long the server may send nothing before the download is considered broken.</summary>
    private static readonly TimeSpan ServerSilence = TimeSpan.FromSeconds(60);

    private async Task ReceiveAsync(string ext, int id, DownloadRecord record, HttpResponseMessage response, CancellationTokenSource stop)
    {
        // Under another name until the end: a part must not look like a whole file.
        var (path, part) = (record.Path, record.Path + ".part");
        string? error = null, code = null;
        var cancelled = false;
        try
        {
            await Task.Run(async () =>
            {
                using (response)
                {
                    await using var input = await response.Content.ReadAsStreamAsync(stop.Token);
                    await using var output = File.Create(part);
                    using var silence = CancellationTokenSource.CreateLinkedTokenSource(stop.Token);
                    var buffer = new byte[128 * 1024];
                    while (true)
                    {
                        silence.CancelAfter(ServerSilence);
                        var n = await input.ReadAsync(buffer, silence.Token);
                        if (n == 0) break;
                        await output.WriteAsync(buffer.AsMemory(0, n), stop.Token);
                        record.PendingBytes += n;
                    }
                }
                stop.Token.ThrowIfCancellationRequested();
                File.Move(part, path, true);
            });
        }
        catch (Exception ex)
        {
            cancelled = stop.IsCancellationRequested;
            (error, code) = cancelled ? ("downloads.errors.cancelled", "USER_CANCELED")
                : ex is OperationCanceledException ? ("downloads.errors.timeout", "NETWORK_TIMEOUT")
                : ex is UnauthorizedAccessException ? ("downloads.errors.access_denied", "FILE_ACCESS_DENIED")
                : ex is HttpRequestException or HttpIOException || ex.InnerException is System.Net.Sockets.SocketException ? ("downloads.errors.network", "NETWORK_FAILED")
                : ex is IOException && (ex.HResult & 0xFFFF) is 0x70 or 0x27 ? ("downloads.errors.no_space", "FILE_NO_SPACE")
                : ("downloads.errors.other", "FILE_FAILED");
            if (!cancelled) Journal.Log(ex);
            await Task.Run(() => { try { File.Delete(part); } catch { /* busy or absent */ } });
        }
        UiThread.Post(() =>
        {
            Downloads.End(record, error == null ? DownloadState.Completed : cancelled ? DownloadState.Cancelled : DownloadState.Failed, error);
            TellFinished(ext, id, path, code);
        });
    }

    private async Task<JsonNode?> DownloadDataAsync(string ext, JsonObject a)
    {
        var key = ext + "\n" + (a["key"]?.ToString() ?? "");
        if (!_partial.TryGetValue(key, out var temp)) _partial[key] = temp = IsIncognito
            ? Path.Combine(_bridge.Environment.UserDataFolder, Guid.NewGuid().ToString("N") + ".part") // a partial file disappears together with the session
            : Path.GetTempFileName();
        // A chunk of up to 4 MB: base64 decoding and appending to the file in the background (chunks arrive one at a time, order is kept).
        var data = a["data"]?.ToString() ?? "";
        await Task.Run(async () =>
        {
            var bytes = Convert.FromBase64String(data);
            await using var fs = new FileStream(temp, FileMode.Append);
            await fs.WriteAsync(bytes).ConfigureAwait(false);
        });
        if (a["last"]?.GetValue<bool>() != true) return null;
        _partial.Remove(key);
        var mime = a["mime"]?.ToString() ?? "";
        var fallback = "download" + (mime.Contains("zip") ? ".zip" : mime.Contains("json") ? ".json" : mime.Contains("text") ? ".txt" : mime.Contains("png") ? ".png" : "");
        var path = await TargetAsync(a["filename"]?.ToString(), fallback, a["saveAs"]?.GetValue<bool>() == true, a["conflictAction"]?.ToString() ?? "uniquify");
        if (path == null) { File.Delete(temp); throw new OperationCanceledException("Download cancelled"); }
        if (IsIncognito)
        {
            // Not by moving: the file would stay encrypted, like the whole session folder.
            await Task.Run(async () =>
            {
                await using (var input = File.OpenRead(temp))
                await using (var output = File.Create(path)) await input.CopyToAsync(output);
                File.Delete(temp);
            });
        }
        else File.Move(temp, path, true);
        return Finish(ext, a["url"]?.ToString() ?? "", path);
    }

    // ───────────────────────────── notifications ─────────────────────────────

    private readonly HashSet<string> _notifications = new();

    private JsonNode? Notify(string ext, JsonObject a)
    {
        var id = a["id"]?.ToString();
        if (string.IsNullOrEmpty(id)) id = Guid.NewGuid().ToString("N");
        var o = a["opts"] as JsonObject ?? new JsonObject();
        var key = ext + "\n" + id;
        if (a["update"]?.GetValue<bool>() == true && !_notifications.Contains(key)) return false;
        var title = o["title"]?.ToString() ?? "";
        var message = o["message"]?.ToString() ?? "";
        if (o["contextMessage"]?.ToString() is { Length: > 0 } ctx) message += (message.Length > 0 ? "\n" : "") + ctx;
        var buttons = (o["buttons"] as JsonArray)?.Select(b => b?["title"]?.ToString() ?? "").ToList() ?? new();
        string? icon = null;
        if (o["iconUrl"]?.ToString() is { } iu) icon = IconAsDataUrl(ext, iu);
        _notifications.Add(key);
        var nid = id;
        _ui.ShowNotification(ext, id, title, message, icon, buttons,
            click: () => SendEvent(ext, "notification", new JsonObject { ["kind"] = "click", ["id"] = nid }),
            button: i => SendEvent(ext, "notification", new JsonObject { ["kind"] = "button", ["id"] = nid, ["index"] = i }),
            closed: () =>
            {
                if (_notifications.Remove(key))
                    SendEvent(ext, "notification", new JsonObject { ["kind"] = "close", ["id"] = nid, ["byUser"] = true });
            });
        return id;
    }

    /// <summary>A picture from an extension (chrome-extension://id/…) or a data: address, as a data: address.</summary>
    public static string? IconAsDataUrl(string ext, string url)
    {
        if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return url;
        var file = ExtensionFile(ext, url);
        if (file == null || !File.Exists(file)) return null;
        var mime = Path.GetExtension(file).ToLowerInvariant() switch { ".svg" => "image/svg+xml", ".jpg" or ".jpeg" => "image/jpeg", ".gif" => "image/gif", ".webp" => "image/webp", _ => "image/png" };
        return "data:" + mime + ";base64," + Convert.ToBase64String(File.ReadAllBytes(file));
    }

    /// <summary>A file in the extension copy by its chrome-extension://id/path address (or a path from the root).</summary>
    public static string? ExtensionFile(string ext, string url, string? baseUrl = null)
    {
        if (ExtensionLibrary.Find(ext) is not { } entry) return null;
        var root = Path.GetFullPath(ExtensionLibrary.PathOf(entry));
        string rel;
        var prefix = "chrome-extension://" + ext + "/";
        if (url.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) rel = url[prefix.Length..];
        else if (baseUrl != null && Uri.TryCreate(new Uri(baseUrl), url, out var u) && u.AbsoluteUri.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            // First from the root (like Chrome for action.setIcon), then from the calling page.
            var fromRoot = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(url.TrimStart('/')).Replace('/', Path.DirectorySeparatorChar)));
            if (File.Exists(fromRoot) && fromRoot.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return fromRoot;
            rel = u.AbsoluteUri[prefix.Length..];
        }
        else rel = url.TrimStart('/');
        var q = rel.IndexOfAny(['?', '#']);
        if (q >= 0) rel = rel[..q];
        var path = Path.GetFullPath(Path.Combine(root, Uri.UnescapeDataString(rel).Replace('/', Path.DirectorySeparatorChar)));
        return path.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? path : null;
    }

    // ───────────────────────────── icon ─────────────────────────────

    /// <summary>A click on the extension icon: popup, side panel or action.onClicked.</summary>
    public void ClickAction(string ext, int? tabWindow, int? callerWindow)
    {
        var entry = ExtensionLibrary.Find(ext);
        if (entry == null || !IsEnabled(ext)) return;
        _installedAt.Remove(ext); // from now on tabs are by click
        var info = ExtensionLibrary.Info(entry);
        var a = Action(ext);
        if (!a.IsEnabled(tabWindow)) return;
        var popup = PopupUrl(ext, tabWindow);
        if (popup != null) { _ui.OpenPopup(ext, callerWindow); return; }
        if (a.SidePanelOnAction && (a.SidePanelPath ?? info.SidePanelPath) is { } sp)
        {
            _ui.OpenSidePanel(ext, sp.StartsWith("chrome-extension:") ? sp : $"chrome-extension://{ext}/{sp.TrimStart('/')}");
            return;
        }
        SendEvent(ext, "actionClick", new JsonObject { ["w"] = tabWindow });
    }

    /// <summary>
    /// A click on a chrome.contextMenus item: an onClicked event to the extension. <paramref name="tabWindow"/> is the engine window
    /// of the tab the menu was opened for (shim.js finds the tab for the second argument by it).
    /// </summary>
    public void MenuClicked(string ext, JsonObject item, int? tabWindow, JsonObject info)
    {
        if (!IsEnabled(ext)) return;
        _installedAt.Remove(ext);
        info["menuItemId"] = item["id"]?.DeepClone();
        if (item["parentId"] is { } parent) info["parentMenuItemId"] = parent.DeepClone();
        var type = item["type"]?.ToString();
        if (type is "checkbox" or "radio")
        {
            var was = item["checked"]?.GetValueKind() == JsonValueKind.True;
            var now = type == "checkbox" ? !was : true;
            if (type == "radio")
                foreach (var other in Action(ext).Menus.OfType<JsonObject>())
                    if (other != item && other["type"]?.ToString() == "radio" && other["parentId"]?.ToString() == item["parentId"]?.ToString())
                        other["checked"] = false;
            item["checked"] = now;
            info["wasChecked"] = was;
            info["checked"] = now;
        }
        SendEvent(ext, "menuClick", new JsonObject { ["w"] = tabWindow, ["info"] = info });
    }

    /// <summary>Address of the extension popup (for a tab or common), null: no popup.</summary>
    public string? PopupUrl(string ext, int? tabWindow)
    {
        var a = Action(ext);
        var set = a.Get(tabWindow, p => p.Popup);
        if (set != null) return set.Length == 0 ? null : set;
        var entry = ExtensionLibrary.Find(ext);
        var page = entry != null ? ExtensionLibrary.Info(entry).ActionPopup : null;
        return string.IsNullOrEmpty(page) ? null : $"chrome-extension://{ext}/{page.TrimStart('/')}";
    }
}
