using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Extensions of one profile: which are on, hidden and pinned, and the environment that runs them (docs/ARCHITECTURE.md, item 77). Files of extensions are
/// shared by all profiles (<see cref="ExtensionLibrary"/>), this is the rest. The open profile's is <see cref="ExtensionsHub.Open"/>, its environment is started by the
/// primary window; another profile's belongs to <see cref="OtherProfile"/> and starts with its first window (<see cref="Start"/>). All calls come from the UI thread.
/// </summary>
public sealed class ProfileExtensions
{
    /// <summary>null: this is the open profile.</summary>
    private readonly TabContext? _owner;
    private readonly ProfileFiles? _files;
    /// <summary>Another profile's part of profile.json, read by <see cref="Loaded"/>.</summary>
    private ProfileData? _data;
    private ExtensionBridge? _bridge;
    private ExtensionRuntime? _runtime;
    private bool _started, _stopped;

    internal static ProfileExtensions OfOpenProfile() => new(null, null);

    internal ProfileExtensions(TabContext? owner, ProfileFiles? files)
    {
        _owner = owner;
        _files = files;
    }

    /// <summary>Of the profile open in the program.</summary>
    public bool IsOpenProfile => _owner == null;

    /// <summary>null: not started yet or already stopped.</summary>
    public ExtensionRuntime? Runtime
    {
        get => _runtime;
        internal set => _runtime = value;
    }

    private ProfileData? Data => _owner != null ? _data : Session.Profile != null ? Session.Data : null;

    /// <summary>Pinned extensions in order (the very list from the profile data).</summary>
    public List<string> Pinned => Data?.PinnedExtensions ?? [];

    // ───────────────────────────── state ─────────────────────────────

    /// <summary>Extensions of this profile (those removed from here are not visible; the manager itself is not in the library).</summary>
    public IReadOnlyList<ExtensionEntry> Visible =>
        ExtensionLibrary.Entries.Where(e => !IsHidden(e.Id) && e.Id != ExtensionLibrary.ManagerExtensionId).ToList();

    /// <summary>Working now.</summary>
    public bool IsEnabled(string id) => Runtime?.IsEnabled(id) ?? (!Paused && IsOn(id));
    /// <summary>Enabled by the user, even if all are turned off now (<see cref="Paused"/>).</summary>
    public bool IsOn(string id) => Runtime?.IsOn(id) ?? (State(id) is { Enabled: true, Hidden: false });
    /// <summary>Removed from this profile (files are shared by all profiles and stay).</summary>
    public bool IsHidden(string id) => Runtime?.IsHidden(id) ?? (State(id)?.Hidden == true);
    /// <summary>While the environment is starting, the state comes from the profile data: icons show at once, not after seconds.</summary>
    internal ExtensionProfileState? State(string id) => Data?.Extensions.GetValueOrDefault(id);
    /// <summary>All extensions are temporarily turned off.</summary>
    public bool Paused => Runtime?.Paused ?? (Data?.ExtensionsPaused == true);
    public bool IsPinned(string id) => Pinned.Contains(id);

    /// <summary>Order as in D!EMONIC Extension Manager: enabled first, then dev, then alphabetically.</summary>
    private IEnumerable<ExtensionEntry> Sorted(IEnumerable<ExtensionEntry> list) =>
        list.OrderByDescending(e => IsOn(e.Id)).ThenByDescending(e => e.IsDev)
            .ThenBy(ExtensionsHub.DisplayName, StringComparer.CurrentCultureIgnoreCase);

    /// <summary>List sections: first groups by keywords (in order), then all the rest.
    /// A section title is the group's keywords ("Other" for the rest; null if there are no groups).</summary>
    public List<(string? Title, List<ExtensionEntry> Items)> Sections(string? filter = null)
    {
        var list = Visible.Where(e => string.IsNullOrWhiteSpace(filter)
            || SearchText.Contains(ExtensionsHub.DisplayName(e), filter.Trim())).ToList();
        var result = new List<(string?, List<ExtensionEntry>)>();
        foreach (var g in ExtensionsHub.Ui().ExtGroups ?? new())
        {
            var words = ExtensionsHub.Keywords(g.Keywords);
            if (words.Count == 0) continue;
            var matched = list.Where(e => words.Any(w => SearchText.Contains(ExtensionsHub.DisplayName(e), w))).ToList();
            if (matched.Count == 0) continue;
            result.Add((string.Join(", ", words), Sorted(matched).ToList()));
            list.RemoveAll(matched.Contains);
        }
        if (list.Count > 0) result.Add((result.Count > 0 ? L.T("extensions.menu_other") : null, Sorted(list).ToList()));
        return result;
    }

    // ───────────────────────────── actions ─────────────────────────────

    /// <summary>
    /// Writes the state. Another profile's profile.json has several writers, so each reads the file, replaces its own part and writes at once.
    /// </summary>
    public void Save()
    {
        if (_owner == null) { ExtensionsHub.Save(); return; }
        if (_stopped || _data is not { } own || _files is not { } files) return;
        SaveQueue.Flush();
        var data = ProfileStore.LoadData(files);
        (data.Extensions, data.PinnedExtensions, data.ExtensionsPaused) = (own.Extensions, own.PinnedExtensions, own.ExtensionsPaused);
        ProfileStore.SaveData(files, data);
        if (_owner.Profile is { HasPassword: false } profile) SyncHub.OtherChanged(profile.Id);
    }

    /// <summary>Incognito takes its extensions from the open profile.</summary>
    private Task RefreshIncognitoAsync() => _owner == null ? IncognitoSession.RefreshExtensionsAsync() : Task.CompletedTask;

    public async Task SetEnabledAsync(string id, bool on)
    {
        if (Runtime == null) return;
        await Task.WhenAll(Runtime.SetEnabledAsync(id, on), RefreshIncognitoAsync());
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Turn off all extensions or restore as before: only those that were enabled get enabled.</summary>
    public async Task SetPausedAsync(bool paused)
    {
        if (Runtime is not { } rt || rt.Paused == paused || Data is not { } data) return;
        rt.Paused = paused;
        data.ExtensionsPaused = paused;
        Save();
        ExtensionsHub.RaiseChanged();
        await Task.WhenAll(rt.SyncAsync(), RefreshIncognitoAsync());
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Pin or unpin. false: <see cref="ExtensionsHub.MaxPinned"/> are already pinned (tell the user).</summary>
    public bool TogglePin(string id)
    {
        if (!Pinned.Remove(id))
        {
            if (Pinned.Count >= ExtensionsHub.MaxPinned) return false;
            Pinned.Add(id);
        }
        Save();
        ExtensionsHub.RaiseChanged();
        return true;
    }

    public async Task TogglePinWithMessageAsync(string id)
    {
        if (TogglePin(id)) return;
        if (ExtensionsHub.Dialogs() is { } d) await d.Info(L.T("extensions.pin_limit_title", ("count", ExtensionsHub.MaxPinned)), L.T("extensions.pin_limit_text"));
    }

    public void MovePin(string id, int index)
    {
        var from = Pinned.IndexOf(id);
        if (from < 0) return;
        Pinned.RemoveAt(from);
        Pinned.Insert(Math.Clamp(index, 0, Pinned.Count), id);
        Save();
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Removal with a question: from this profile or from all.</summary>
    public async Task AskRemoveAsync(ExtensionEntry e)
    {
        if (ExtensionsHub.Dialogs() is not { } d) return;
        var choice = await d.Choose(L.T("extensions.delete_title", ("name", ExtensionsHub.DisplayName(e))),
            L.T("extensions.delete_text"),
            L.T("extensions.delete_here_button"), L.T("extensions.delete_everywhere_button"));
        if (choice == 0) await RemoveAsync(e.Id, everywhere: false);
        else if (choice == 1) await RemoveAsync(e.Id, everywhere: true);
    }

    public async Task RemoveAsync(string id, bool everywhere)
    {
        if (Pinned.Remove(id)) Save();
        if (everywhere)
        {
            await Task.Run(() => ExtensionLibrary.Remove(id)); // folder deletion is not on the UI thread
            await ExtensionsHub.SyncAsync();
        }
        else if (Runtime != null) await Task.WhenAll(Runtime.HideAsync(id), RefreshIncognitoAsync());
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>An extension was installed (or updated): enable it in this profile.</summary>
    public async Task InstalledAsync(ExtensionEntry e)
    {
        if (Runtime != null) await Task.WhenAll(Runtime.InstalledAsync(e.Id), RefreshIncognitoAsync());
        ExtensionsHub.RaiseChanged();
    }

    // ───────────────────────────── another profile ─────────────────────────────

    /// <summary>The profile data is read: pinned icons can be shown.</summary>
    internal void Loaded(ProfileData data)
    {
        _data = new ProfileData { Extensions = data.Extensions, PinnedExtensions = data.PinnedExtensions, ExtensionsPaused = data.ExtensionsPaused };
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Starts the environment in the profile's engine; once, further calls do nothing. Errors go to the log.</summary>
    internal void Start()
    {
        if (_owner == null || _started || _stopped) return;
        _started = true;
        _ = StartAsync(_owner);
    }

    private async Task StartAsync(TabContext owner)
    {
        try
        {
            var env = await owner.Engine.Env;
            await owner.ReadyAsync();
            if (_stopped || _data is not { } data) return;
            var bridge = new ExtensionBridge();
            CoreWebView2 cw;
            try { cw = await owner.Engine.TrackAsync(() => bridge.StartAsync(env)); }
            catch { bridge.Shutdown(); throw; }
            // Closed meanwhile: a page that connects late would hold the engine, and the folder could not be sealed.
            if (_stopped) { bridge.Shutdown(); return; }
            _bridge = bridge;
            var rt = new ExtensionRuntime(cw, MainWindow.ExtensionUiFor(owner), data.Extensions, Save) { Paused = data.ExtensionsPaused, Tag = owner.Profile?.Id ?? "" };
            Runtime = rt;
            await rt.StartAsync();
            if (_stopped) return;
            MainWindow.RunWaitingClick();
            ExtensionsHub.RaiseChanged();
        }
        catch (OperationCanceledException) { /* the profile was closed before the engine was ready */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>The profile is closing: extension pages and the bridge go away, otherwise they would hold its engine. Nothing is written after this.</summary>
    internal void Stop()
    {
        if (_owner == null || _stopped) return;
        var (runtime, bridge) = (_runtime, _bridge);
        Steps.Each(
            () => MainWindow.CloseExtensionPages(_owner),
            () => runtime?.Dispose(), // writes deferred bookmark edits
            () => { if (runtime != null) ExtensionsHub.ForgetIcons(runtime); },
            () => bridge?.Shutdown());
        _stopped = true;
        _runtime = null;
        _bridge = null;
    }

    /// <summary>Sync wrote this profile's extensions to disk: take them, the running environment too.</summary>
    internal void Synced(ProfileData from)
    {
        if (_stopped || _data is not { } data) return;
        if (!SyncedExtensions.Take(data, from)) return;
        ExtensionsHub.RaiseChanged();
        _ = SyncAsync();

        async Task SyncAsync()
        {
            try { if (Runtime is { } rt) await rt.SyncAsync(); }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }
}
