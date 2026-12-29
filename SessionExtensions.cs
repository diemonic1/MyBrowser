using System.IO;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Extensions of one incognito session: its own bridge and environment in its engine, separate from the profile's extensions. Those enabled and allowed
/// in the open profile work (<see cref="IncognitoExtensions"/>); their data is a copy of the profile data, nothing is written back. Exists only when
/// the session runs in a temporary folder: WebView2 private mode does not run extensions. They almost never need installing: they are already in
/// the copy of the template (<see cref="IncognitoTemplate"/>), only the difference is installed here. All calls come from the UI thread.
/// </summary>
/// <param name="prepared">What is already in the session folder (<see cref="PrepareAsync"/>).</param>
internal sealed class SessionExtensions(TabContext owner, Task<SessionExtensions.Ready?> prepared)
{
    /// <summary>A page waits for extensions no longer than this.</summary>
    private static readonly TimeSpan PageWait = TimeSpan.FromSeconds(3);

    private readonly Dictionary<string, ExtensionProfileState> _states = new();
    private readonly TaskCompletionSource _ready = new();
    private ExtensionBridge? _bridge;
    /// <summary>The profile whose permissions and data are in the session now.</summary>
    private string? _from;
    private bool _stopped;
    /// <summary>Reconciliations run one at a time, each with what the profile has now.</summary>
    private Task _work = Task.CompletedTask;

    /// <summary>null: still starting or the session has ended.</summary>
    public ExtensionRuntime? Runtime { get; private set; }

    /// <summary>The session folder is ready or cannot be prepared: the engine may be started and the folder of a closed session deleted. Never ends with an error.</summary>
    public Task Prepared => prepared;

    /// <param name="Profile">Whose template it is from.</param>
    internal sealed record Ready(string Profile, IncognitoTemplate.Contents Contents);

    /// <summary>
    /// Puts the open profile's template and fresh data of its extensions into the new session folder, while the engine is not started. null: there is
    /// no template (password-protected profile, not made yet, or it has an extension that was unchecked): extensions are installed from scratch in this session.
    /// </summary>
    public static Task<Ready?> PrepareAsync(string folder)
    {
        if (TabContext.Open is not { IsOpenProfile: true, Profile: { HasPassword: false } p } profile) return Task.FromResult<Ready?>(null);
        var allowed = IncognitoExtensions.Wanted(Session.Data, IncognitoSession.Forbids, id => ExtensionLibrary.Find(id)?.Folder).Keys.ToList();
        var from = Path.Combine(profile.Engine.Folder, "EBWebView", "WV2Profile_main");
        return Task.Run(() =>
        {
            try
            {
                var contents = IncognitoTemplate.Take(p.Id, folder, allowed);
                OpenTrace.Step(contents != null ? "incognito: template taken" : "incognito: no template");
                if (contents == null) return null;
                var to = Path.Combine(folder, "EBWebView", "WV2Profile_main");
                Parallel.ForEach(allowed.Where(id => contents.Extensions.ContainsKey(id) && ExtensionImport.HasData(from, id)), id => ExtensionImport.CopyData(from, id, to));
                OpenTrace.Step("incognito: extension data copied");
                return new Ready(p.Id, contents);
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                return null;
            }
        });
    }

    public void Start() => _work = StartAsync();

    /// <summary>The first page waits for extensions: otherwise the ad blocker would miss it.</summary>
    public Task ReadyAsync() => _ready.Task.IsCompleted ? Task.CompletedTask : Task.WhenAny(_ready.Task, Task.Delay(PageWait));

    /// <summary>Something changed in the profile: checkboxes, the extension set or the profile itself. Waiting is needed only if extension folders are deleted next.</summary>
    public Task RefreshAsync()
    {
        if (_stopped) return Task.CompletedTask;
        // The profile is another already: the running reconciliation will not install the previous one's extension (ExtensionRuntime.SyncAsync checks the state right before installing).
        if (_from != null && _from != Session.Profile?.Id) IncognitoExtensions.Apply(_states, null, IncognitoSession.Forbids);
        return _work = NextAsync(_work);
    }

    /// <summary>The session ends; extension pages are already closed.</summary>
    public void Stop()
    {
        _stopped = true;
        Runtime?.Dispose();
        Runtime = null;
        _bridge?.Shutdown();
        _bridge = null;
        _ready.TrySetResult();
    }

    private async Task StartAsync()
    {
        try
        {
            var env = await owner.Engine.Env;
            if (_stopped) return;
            if (await prepared is { } ready)
            {
                _from = ready.Profile; // the profile was changed meanwhile: the very first reconciliation removes these extensions with their data
                foreach (var (id, copy) in ready.Contents.Extensions) _states[id] = new() { Enabled = true, Folder = copy };
            }
            var bridge = _bridge = new ExtensionBridge();
            var cw = await owner.Engine.TrackAsync(() => bridge.StartAsync(env));
            if (_stopped) return; // Stop closed the bridge
            Runtime = new ExtensionRuntime(cw, MainWindow.ExtensionUiFor(owner), _states, () => { }, incognito: true) { BeforeInstall = CopyDataAsync };
            await SyncAsync(Runtime.StartAsync);
            OpenTrace.Step($"incognito: extensions ready, installed anew: {Runtime?.InstalledNow ?? 0}");
            IncognitoTemplates.Later(TimeSpan.FromSeconds(10)); // a spare copy instead of the taken one: incognito can be reopened just as fast
            if (!_stopped) MainWindow.RunWaitingClick();
        }
        catch (OperationCanceledException) { /* the session was closed before the engine got ready */ }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _ready.TrySetResult(); }
    }

    private async Task NextAsync(Task previous)
    {
        await previous;
        try { if (!_stopped && Runtime is { } rt) await SyncAsync(rt.SyncAsync); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async Task SyncAsync(Func<Task> sync)
    {
        if (_from != null && _from != Session.Profile?.Id)
        {
            // First remove everything of the previous profile with its data: the new one's same extensions start from their own.
            IncognitoExtensions.Apply(_states, null, IncognitoSession.Forbids);
            _from = null;
            await sync();
            if (_stopped) return;
        }
        var data = Session.Profile != null ? Session.Data : null;
        _from = Session.Profile?.Id;
        IncognitoExtensions.Apply(_states, data, IncognitoSession.Forbids);
        if (Runtime is not { } rt) return;
        rt.Paused = data?.ExtensionsPaused == true;
        await sync();
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Extension data from the open profile. If not copied, it starts with empty data.</summary>
    private async Task CopyDataAsync(string id)
    {
        try
        {
            var to = Path.Combine(owner.Engine.Folder, "EBWebView", "WV2Profile_main");
            await Task.Run(() => ExtensionImport.DropData(to, id)); // leftovers of the previous installation
            var profile = TabContext.Open;
            if (!profile.IsOpenProfile || profile.Profile is not { } p || p.Id != _from) return;
            await Task.WhenAny(profile.Engine.Env, Task.Delay(TimeSpan.FromSeconds(20))); // a password-protected profile is still unpacking
            if (_stopped || !profile.Engine.Env.IsCompletedSuccessfully || !profile.IsOpenProfile) return;
            var from = Path.Combine(profile.Engine.Folder, "EBWebView", "WV2Profile_main");
            // Windows without file encryption: data of a password-protected profile is not written to disk in the open.
            if (p.HasPassword && !File.GetAttributes(to).HasFlag(FileAttributes.Encrypted)) return;
            await Task.Run(() => ExtensionImport.CopyData(from, id, to));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
