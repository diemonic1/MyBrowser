using System.IO;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Keeps the incognito template of the open profile fresh (<see cref="IncognitoTemplate"/>): in the background, without windows and without a single site, installs
/// the allowed extensions into it when their set, their copies or the engine itself changed, and prepares a spare copy instead of the taken one. The engine
/// is started for this briefly and only when there is something to change. All calls are from the UI thread.
/// </summary>
internal static class IncognitoTemplates
{
    /// <summary>How long extensions work after installation: the first run (lists, rules) must stay in the template, not repeat every session.</summary>
    private static readonly TimeSpan FirstRun = TimeSpan.FromSeconds(15);

    private static int _planned;
    private static bool _working, _again;

    /// <summary>Check the template after <paramref name="delay"/>. A new call cancels the previous one not yet started.</summary>
    public static async void Later(TimeSpan delay)
    {
        var plan = ++_planned;
        await Task.Delay(delay);
        if (plan != _planned) return;
        if (_working) { _again = true; return; }
        _working = true;
        try { await UpdateAsync(); }
        catch (OperationCanceledException) { /* the profile was closed or the program is exiting */ }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _working = false; }
        if (!_again) return;
        _again = false;
        Later(TimeSpan.FromSeconds(5));
    }

    /// <summary>A profile can keep a template: it exists and has no password.</summary>
    private static bool Allowed(ProfileInfo p) => !p.HasPassword && Session.Config.Profiles.ToArray().Contains(p);

    private static async Task UpdateAsync()
    {
        // There is no profile now: the check happens when it opens; extensions turned off by the switch may come back, let the template stay.
        if (App.IsExiting || App.IsSwitching || Session.Profile is not { HasPassword: false } p || Session.Data.ExtensionsPaused) return;
        var wanted = IncognitoExtensions.Wanted(Session.Data, IncognitoSession.Forbids, id => ExtensionLibrary.Find(id)?.Folder);
        if (wanted.Count == 0)
        {
            await Task.Run(() => IncognitoTemplate.Remove(p.Id));
            return;
        }
        var engine = await Task.Run(() => CoreWebView2Environment.GetAvailableBrowserVersionString());
        var now = await Task.Run(() => IncognitoTemplate.Read(p.Id));
        if (now?.Matches(wanted, engine) != true)
        {
            // Incognito is open: this is no time for a second installation of the same extensions, the check repeats when it is closed.
            if (IncognitoSession.IsUsed || App.IsExiting) return;
            await BuildAsync(p, wanted, engine);
        }
        if (App.IsExiting) return;
        var folder = IncognitoSession.NewFolder();
        var placed = false;
        try { placed = await Task.Run(() => IncognitoTemplate.Refill(p.Id, folder, () => Allowed(p))); }
        finally { if (!placed) await RemoveAsync(folder); }
    }

    private static Task RemoveAsync(string folder) => Task.Run(() => IncognitoFolders.Remove(folder, TimeSpan.FromSeconds(10)));

    /// <summary>A new template: from the previous one if it has nothing extra (only the difference is installed), otherwise from an empty folder.</summary>
    private static async Task BuildAsync(ProfileInfo p, Dictionary<string, string> wanted, string version)
    {
        var folder = IncognitoSession.NewFolder();
        var published = false;
        try
        {
            var states = new Dictionary<string, ExtensionProfileState>();
            await Task.Run(() =>
            {
                IncognitoFolders.Create(folder, IncognitoStorage.TempFolder);
                foreach (var (id, copy) in IncognitoTemplate.Take(p.Id, folder, wanted.Keys, useSpare: false)?.Extensions ?? []) states[id] = new() { Enabled = true, Folder = copy };
            });
            foreach (var id in wanted.Keys) states.TryAdd(id, new() { Enabled = true });
            var engine = EngineHosts.Open(folder, isPrivate: true, incognito: IncognitoStorage.TempFolder);
            var bridge = new ExtensionBridge();
            ExtensionRuntime? runtime = null;
            try
            {
                var env = await engine.Env;
                runtime = new ExtensionRuntime(await engine.TrackAsync(() => bridge.StartAsync(env)), new NoWindows(), states, () => { }, incognito: true);
                await runtime.StartAsync();
                await Task.Delay(FirstRun);
            }
            finally
            {
                runtime?.Dispose();
                bridge.Shutdown();
                engine.Release();
            }
            await engine.ExitedAsync(30);
            // The extension was updated while installing, the copies differ: the next check fixes it. Not loaded: the session tries itself and says so in the log.
            var contents = new IncognitoTemplate.Contents(wanted.ToDictionary(x => x.Key, x => states[x.Key].Folder ?? x.Value), version);
            published = await Task.Run(() => EngineFolders.WaitReleased(folder, TimeSpan.FromSeconds(10))
                && IncognitoTemplate.Publish(folder, p.Id, contents, () => Allowed(p)));
        }
        finally { if (!published) await RemoveAsync(folder); }
    }

    /// <summary>The template is built without windows: no tabs or pages ("Thanks for installing") open for extensions.</summary>
    private sealed class NoWindows : IExtensionUi
    {
        private static InvalidOperationException No() => new("Tabs cannot be created right now.");

        public ExtensionTabsState BuildState(int bridgeWindow) => new() { Incognito = true };
        public Task<int> CreateTabAsync(string url, bool active, int? vw) => throw No();
        public Task<int> CreateWindowAsync(IReadOnlyList<string> urls, string type, int? width, int? height, int? left, int? top, bool focused) => throw No();
        public void CloseTabs(IReadOnlyList<int> windows) { }
        public void ActivateTab(int window) { }
        public void CloseWindow(int vw) { }
        public void FocusWindow(int? vw) { }
        public void OpenPopup(string extId, int? callerWindow) => throw No();
        public void OpenOptions(string extId) => throw No();
        public void OpenSidePanel(string extId, string url) => throw No();
        public Task<string> CaptureAsync(string format, int? quality) => throw No();
        public Task<string?> ChooseSavePathAsync(string suggestedName) => Task.FromResult<string?>(null);
        public bool DownloadStarted(DownloadRecord record) => false;
        public void DownloadFinished(string extId, string path) { }
        public void ShowNotification(string extId, string id, string title, string message, string? iconDataUrl, IReadOnlyList<string> buttons,
            Action click, Action<int> button, Action closed) { }
        public void CloseNotification(string extId, string id) { }
        public void ActionChanged(string extId) { }
        public BookmarkStore Bookmarks => throw No();
        public void BookmarkCreated(string url) { }
    }
}
