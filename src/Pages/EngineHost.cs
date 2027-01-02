using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Running engines by folder. One engine per folder: WebView2 will not attach pages to a second one with different parameters (0x8007139F),
/// and a folder can be sealed and deleted only when the last one has released it. All calls are from the UI thread.
/// </summary>
internal static class EngineHosts
{
    /// <summary>The last engine of a folder: running or still shutting down.</summary>
    private static readonly Dictionary<string, EngineHost> ByFolder = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The folder's engine: if running, the same one, otherwise a new one (if the previous is still shutting down, the new one waits). Each call ends with its own
    /// <see cref="EngineHost.Release"/>: the engine lives while someone uses it.
    /// </summary>
    /// <param name="isPrivate">Page titles and addresses must not be written to the log (incognito, another password-protected profile).</param>
    /// <param name="ready">The folder is still being prepared: the engine starts after it, pages wait.</param>
    /// <param name="beforeStart">What to do with the folder while the engine is not running; not called for a running one.</param>
    /// <param name="incognito">Engine of an incognito session and how it stores pages; null is a profile engine.</param>
    public static EngineHost Open(string folder, bool isPrivate, Task? ready = null, UnpackProgress? progress = null, Action? beforeStart = null, IncognitoStorage? incognito = null)
    {
        folder = Normal(folder);
        ByFolder.TryGetValue(folder, out var last);
        if (last is { CanShare: true })
        {
            last.AddUser(isPrivate);
            return last;
        }
        var host = new EngineHost(folder, isPrivate, last, ready, progress, beforeStart, incognito);
        ByFolder[folder] = host;
        return host;
    }

    /// <summary>The engine is closed and has shut down: no need to remember it.</summary>
    internal static void Forget(EngineHost host)
    {
        if (ByFolder.TryGetValue(host.Folder, out var last) && last == host) ByFolder.Remove(host.Folder);
    }

    /// <summary>The closed engine of this folder has shut down and released the files (or <paramref name="seconds"/> passed), before deleting the folder.</summary>
    public static Task ExitedAsync(string folder, int seconds) =>
        ByFolder.TryGetValue(Normal(folder), out var host) ? host.ExitedAsync(seconds) : Task.CompletedTask;

    private static string Normal(string folder) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));

    /// <summary>Program exit: windows that engines opened themselves are closed, or the engines will not shut down.</summary>
    public static void CloseWindows()
    {
        foreach (var host in ByFolder.Values.ToList()) host.CloseWindows();
    }
}

/// <summary>One engine: folder, environment, process, shutdown and crash. Obtained via <see cref="EngineHosts.Open"/>.</summary>
public sealed class EngineHost
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Arguments the engine was started with: the setting could have changed while it runs.</summary>
    private string _args = "";
    private EngineHost? _previous;
    private int _users = 1;
    /// <summary>How many pages are attaching right now: the engine is starting but has no process number yet.</summary>
    private int _attaching;
    private bool _leaving, _dead, _watched;
    private readonly UnpackProgress? _progress;
    private readonly IncognitoStorage? _incognito;
    private EngineWindows? _windows;
    private int _windowsPid;
    /// <summary>Shutdown of the engine (and of the one that was in the folder before it); exists after closing.</summary>
    private Task? _exited;
    /// <summary>The process number is known: after closing, attaching pages have finished.</summary>
    private Task? _settled;
    private Process? _process;

    public string Folder { get; }
    internal bool IsPrivate { get; private set; }
    internal Task<CoreWebView2Environment> Env { get; }
    internal int BrowserPid { get; private set; }
    /// <summary>The last user released the engine: pages no longer attach.</summary>
    public bool IsClosed { get; private set; }
    /// <summary>The folder is still being prepared: pages wait until the first one attaches.</summary>
    public bool Preparing { get; private set; }
    public event Action? PreparingChanged;
    /// <summary>Unpacking progress; null means nothing to unpack.</summary>
    public UnpackProgress? Unpacking => Preparing ? _progress : null;
    /// <summary>The engine shut down by itself while in use: all its pages are dead, a new one is needed.</summary>
    public event Action? Died;

    internal bool CanShare => !IsClosed && !_leaving && !_dead && !Env.IsFaulted && !Env.IsCanceled;

    internal EngineHost(string folder, bool isPrivate, EngineHost? previous, Task? ready, UnpackProgress? progress, Action? beforeStart, IncognitoStorage? incognito = null)
    {
        Folder = folder;
        _incognito = incognito;
        IsPrivate = isPrivate;
        _previous = previous;
        _progress = progress;
        Preparing = ready is { IsCompleted: false } && incognito == null; // an incognito folder is ready in a split second: nothing to report
        Env = CreateAsync(ready, beforeStart);
        StopWaitingOnError();
    }

    /// <summary>No engine (the profile was not opened yet): pages do not attach.</summary>
    internal static EngineHost None { get; } = new();

    private EngineHost()
    {
        Folder = "";
        IsClosed = true;
        Env = Task.FromCanceled<CoreWebView2Environment>(new CancellationToken(true));
    }

    internal void AddUser(bool isPrivate)
    {
        _users++;
        IsPrivate |= isPrivate;
    }

    private void SetPreparing(bool on)
    {
        if (Preparing == on) return;
        Preparing = on;
        PreparingChanged?.Invoke();
    }

    /// <summary>The environment was not created, nothing more to wait for: clear "preparing". Cancellation (not unpacked, profile closed) is handled by App.</summary>
    private async void StopWaitingOnError()
    {
        try { await Env; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (!IsClosed) SetPreparing(false);
        }
    }

    private async Task<CoreWebView2Environment> CreateAsync(Task? ready, Action? beforeStart)
    {
        if (ready != null)
        {
            // Not unpacked or the profile was left: for waiting pages it is the same, there is nowhere to open them (App reports the error).
            try { await ready; } catch { throw new OperationCanceledException(L.T("engine.folder_not_ready")); }
            ThrowIfClosed();
        }
        _args = Engine.Args;
        // Returned to a folder whose engine is still shutting down: start the new one after it. If this one is closed too, there is no point waiting.
        if (_previous is { } previous)
        {
            await Task.WhenAny(previous.ExitedAsync(15), _closed.Task);
            ThrowIfClosed();
            // It never shut down: one can connect to it only with its own parameters.
            if (previous._exited is { IsCompleted: false }) _args = previous._args;
            else _previous = null;
        }
        OpenTrace.Step("engine: folder is free, creating the environment");
        try { beforeStart?.Invoke(); }
        catch (Exception ex) { Journal.Log(ex); }
        EngineSettings.StayOutOfBackground(Folder);
        var creating = CreateEnvironmentAsync();
        if (!await Steps.WithinAsync(creating, StartLimit))
        {
            _ = creating.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // nobody waits for the answer anymore
            OpenTrace.Step("engine: the environment was never created");
            throw new TimeoutException(L.T("engine.start_timeout", ("seconds", (int)StartLimit.TotalSeconds)));
        }
        var env = await creating;
        OpenTrace.Step("engine: environment created");
        env.BrowserProcessExited += (_, e) => { var (kind, pid) = (e.BrowserProcessExitKind, (int)e.BrowserProcessId); UiThread.Post(() => ProcessExited(kind, pid)); };
        ControllerCatch.Watch(env);
        return env;
    }

    /// <summary>The environment is not created for longer: WebView2 hung. Usually a split second; unpacking the folder and waiting for the previous engine are not included.</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    /// <summary>Not waited out (<see cref="StartLimit"/>): the folder is still considered being opened until WebView2 answers.</summary>
    private async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        using var opening = Opening(); // closing the profile waits: the folder cannot be sealed while WebView2 is opening it
        // All engines have the same parameters (only the arguments change, by a setting): whether WebView2 lets into a busy folder depends on them.
        return await CoreWebView2Environment.CreateWithOptionsAsync("", Folder,
            new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = _args, AreBrowserExtensionsEnabled = true });
    }

    /// <summary>WebView2 opens the folder: both the engine itself and everyone who seals or deletes it (<see cref="EngineFolders"/>) wait for the end.</summary>
    private IDisposable Opening()
    {
        _attaching++;
        return new Attaching(this, EngineFolders.Open(Folder));
    }

    private sealed class Attaching(EngineHost host, IDisposable folder) : IDisposable
    {
        public void Dispose()
        {
            host._attaching--;
            folder.Dispose();
        }
    }

    private bool _toldNotStarted;

    /// <summary>The person is waiting for a page and the engine did not start: say it once, not once per page.</summary>
    private void SayNotStarted(string text)
    {
        if (_toldNotStarted || IsClosed || App.IsExiting) return;
        _toldNotStarted = true;
        _ = Notice.Info(L.T("app.engine_dead_title"), text);
    }

    /// <summary>The engine was closed while we were waiting for it: it must not be started in this folder anymore.</summary>
    private void ThrowIfClosed()
    {
        if (IsClosed || _leaving) throw new OperationCanceledException(L.T("engine.profile_closed"));
    }

    private void ProcessExited(CoreWebView2BrowserProcessExitKind kind, int pid)
    {
        if (IsClosed || _dead) return; // released: as it should be
        // A new page could have started the engine again before the news of the old one's end arrived: then the host is alive but the old pages are not.
        _dead = BrowserPid == 0 || pid == BrowserPid;
        if (!_watched) return; // background profiles have no pages on screen: the engine starts again together with the profile
        var died = new Exception("The browser engine shut down with pages open: " + kind);
        Journal.Log(died);
        if (kind == CoreWebView2BrowserProcessExitKind.Failed && !IsPrivate) ErrorReports.Report(died, kind: "EngineDied");
        Died?.Invoke();
    }

    // ───────────────────────────── pages ─────────────────────────────

    /// <summary>Attaches a page that has its own attach procedure (extension bridge), with the same accounting as <see cref="AttachAsync"/>.</summary>
    internal async Task<CoreWebView2> TrackAsync(Func<Task<CoreWebView2>> attach)
    {
        ThrowIfClosed();
        using var opening = Opening();
        var cw = await attach();
        // The bridge can be the only page of the engine: without a process number closing would decide there is no engine and not wait for it.
        if (BrowserPid == 0) BrowserPid = (int)cw.BrowserProcessId;
        return cw;
    }

    private CoreWebView2ControllerOptions MainProfile(CoreWebView2Environment env)
    {
        var options = env.CreateCoreWebView2ControllerOptions();
        options.ProfileName = "main";
        if (_incognito == IncognitoStorage.Private) options.IsInPrivateModeEnabled = true;
        return options;
    }

    private void PageCreated(CoreWebView2 cw)
    {
        var pid = (int)cw.BrowserProcessId;
        if (pid != BrowserPid) _dead = false; // after a crash the environment started a new process: its crash must be noticed too
        BrowserPid = pid;
        Engine.FixUserAgent(cw);
#if DEMO
        DemoPages.Attach(cw);
#endif
        if (_incognito == null) return;
        // The engine enables autofill itself in both storage modes, passwords not, but that cannot be relied on.
        try { cw.Profile.IsPasswordAutosaveEnabled = cw.Profile.IsGeneralAutofillEnabled = false; }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>An invisible page inside window <paramref name="parent"/> (apps of background profiles).</summary>
    internal async Task<CoreWebView2Controller> CreatePageAsync(nint parent)
    {
        var env = await Env;
        ThrowIfClosed();
        CoreWebView2Controller page;
        using (Opening())
        {
            page = await env.CreateCoreWebView2ControllerAsync(CoreWebView2ControllerWindowReference.CreateFromWindowHandle((ulong)parent), MainProfile(env));
            PageCreated(page.CoreWebView2);
        }
        if (!IsClosed) return page;
        page.Close();
        throw new OperationCanceledException(L.T("engine.profile_closed"));
    }

    /// <summary>A page does not attach for longer: something broke. First time, a log entry and one more attempt, then an error.</summary>
    private static readonly TimeSpan AttachLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Attaches a page to the engine in profile "main". The profile or page was closed while the engine was preparing: <see cref="OperationCanceledException"/>,
    /// which is not an error. Any other outcome is either an attached page or an exception: the caller will not wait forever.
    /// </summary>
    internal async Task AttachAsync(PageView view)
    {
        if (IsClosed) throw new OperationCanceledException(L.T("engine.profile_closed_page"));
        // Already attached (OpenBlankAsync gives a ready page to a tab or window): WebView2 treats a repeated attach as an error,
        // as the parameters are a new object each time and it says "already initialized with different options".
        // Attached later than awaited: also fine, SetUp did everything needed.
        if (view.CoreWebView2 != null) return;
        try { await Env; }
        catch (TimeoutException ex)
        {
            SayNotStarted(ex.Message);
            throw;
        }
        await InWindowAsync(view);
        ThrowIfClosed();
        ThrowIfGone(view);
        try { await ConnectAsync(view); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!IsClosed) SetPreparing(false); // the engine did not start: the folder is ready, nothing to wait for
            throw;
        }
        if (view.CoreWebView2 == null) throw new OperationCanceledException(L.T("engine.page_closed_attaching"));
    }

    /// <summary>
    /// Everything every page needs, right when it attaches, even if nobody waits for it anymore (<see cref="ConnectAsync"/>): a repeated
    /// <see cref="AttachAsync"/> sees the ready page and returns.
    /// </summary>
    /// <param name="window">The page window and the engine windows in it (<paramref name="hosts"/>) before attaching.</param>
    private void SetUp(PageView view, nint window, HashSet<nint> hosts)
    {
        OpenTrace.Once("engine: first page attached");
        if (window != 0) PageHost.Claim(view, window, hosts);
        view.AfterAttach();
        if (window != 0 && PageHost.WindowOf(view) is not 0 and var now && now != window) PageHost.MoveTo(view, now); // moved while attaching
        if (!IsClosed)
        {
            SetPreparing(false);
            if (!_watched || _windowsPid != BrowserPid)
            {
                CloseWindows();
                _watched = true;
                _windowsPid = BrowserPid;
                _windows = new EngineWindows((uint)BrowserPid, view.CoreWebView2, () => IsPrivate);
            }
        }
        ErrorPage.Attach(view.CoreWebView2);
        view.DefaultBackgroundColor = Look.ContentBg;
        // A site without its own background expects white, as in Chrome. Dark only while there is no site data yet and under the error page.
        // Dark sites do not flash white (docs/ARCHITECTURE.md, "Background under the page").
        view.CoreWebView2.ContentLoading += (_, e) =>
        {
            var color = e.IsErrorPage || view.AlwaysDark ? Look.ContentBg : Microsoft.UI.Colors.White;
            if (view.DefaultBackgroundColor != color) view.DefaultBackgroundColor = color;
        };
        view.SetConnected();
    }

    /// <summary>
    /// Wait until the page is in the window. It has just been added: before the first window layout it has neither a window nor even a Parent, and by them
    /// it cannot be told from a closed one (docs/ARCHITECTURE.md, item 73): a closed one says so itself (<see cref="PageView.Gone"/>).
    /// </summary>
    private async Task InWindowAsync(PageView view)
    {
        if (view.IsLoaded || view.Gone.IsCompleted) return;
        var loaded = new TaskCompletionSource();
        void OnLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => loaded.TrySetResult();
        view.Loaded += OnLoaded;
        try
        {
            // It did not get into the window in this time (does not happen): it can attach anyway.
            if (!view.IsLoaded) await Task.WhenAny(loaded.Task, view.Gone, _closed.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        }
        finally { view.Loaded -= OnLoaded; }
    }

    private static void ThrowIfGone(PageView view)
    {
        if (view.Gone.IsCompleted) throw new OperationCanceledException(L.T("engine.page_closed_early"));
    }

    private async Task ConnectAsync(PageView view)
    {
        Task? connecting = null;
        for (var last = false; ; last = true)
        {
            connecting ??= CreateCoreAsync(view, await Env);
            await Task.WhenAny(connecting, view.Gone, _closed.Task, Task.Delay(AttachLimit));
            if (connecting.IsCompletedSuccessfully) return;
            ThrowIfGone(view);
            if (IsClosed) throw new OperationCanceledException(L.T("engine.profile_closed"));
            var problem = connecting.IsCompleted ? connecting.Exception?.GetBaseException() ?? new OperationCanceledException()
                : new TimeoutException(L.T("engine.attach_timeout", ("seconds", (int)AttachLimit.TotalSeconds)));
            // The page exists but could not be set up: WebView2 will not allow attaching a second time.
            if (last || problem is OperationCanceledException || view.CoreWebView2 != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(problem);
            Journal.Log(problem);
            OpenTrace.Step("engine: the page did not attach, one more attempt");
            if (connecting.IsCompleted) connecting = null; // still attaching: cannot start a second time, only wait more
        }
    }

    /// <summary>Counts as attaching until it really finishes: a folder WebView2 is opening must not be sealed.</summary>
    private async Task CreateCoreAsync(PageView view, CoreWebView2Environment env)
    {
        using var opening = Opening();
        try
        {
            // Which engine window is whose: at once, while the page has not shared focus with anyone (PageHost).
            var window = PageHost.WindowOf(view);
            var hosts = PageHost.HostsIn(window);
            await view.EnsureCoreWebView2Async(env, MainProfile(env));
            if (view.CoreWebView2 is not { } created) return;
            PageCreated(created);
            // Closed before it attached: the earlier close did not touch it, and it would keep the engine and its folder. Close once more.
            if (view.Gone.IsCompleted) view.Close();
            else SetUp(view, window, hosts);
        }
        // Nobody waits for the answer anymore: the error must not go unnoticed and surface later as someone else's.
        catch (Exception) when (view.Gone.IsCompleted || IsClosed) { }
    }

    // ───────────────────────────── shutdown ─────────────────────────────

    /// <summary>
    /// Wait for pages attaching right now (briefly) and attach no new ones: a page closed mid-attach
    /// could start the engine after the folder began to be sealed. The folder is not ready yet: nothing to wait for.
    /// </summary>
    internal async Task SettleAsync()
    {
        _leaving = true;
        for (var i = 0; i < 100 && _attaching > 0; i++) await Task.Delay(30);
    }

    /// <summary>The engine is no longer needed. The last one released: the pages are closed by now, and the engine shuts down by itself.</summary>
    internal void Release()
    {
        if (IsClosed || --_users > 0) return;
        IsClosed = true;
        _closed.TrySetResult();
        CloseWindows();
        SetPreparing(false);
        _process = ProcessOf(BrowserPid); // at once: later the number could go to another program
        _settled = FindProcessAsync();
        _exited = WaitExitAsync();
    }

    internal void CloseWindows()
    {
        _windows?.Close();
        _windows = null;
    }

    /// <summary>
    /// Waits until the closed engine shuts down and releases the files, but no longer than <paramref name="seconds"/> (after attaching pages finish).
    /// Does not wait for an engine still in use.
    /// </summary>
    internal async Task ExitedAsync(int seconds)
    {
        if (_settled is not { } settled || _exited is not { } exited) return;
        await settled;
        if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(seconds))) != exited)
            Journal.Log(new TimeoutException($"The engine did not shut down in {seconds} s."));
    }

    /// <summary>A page was just attaching: the process number will be known when it finishes.</summary>
    private async Task FindProcessAsync()
    {
        for (var i = 0; i < 300 && _attaching > 0; i++) await Task.Delay(100);
        await TakeProcessAsync();
    }

    private async Task TakeProcessAsync()
    {
        if (_process != null) return;
        if (BrowserPid == 0) BrowserPid = await FindBrowserAsync();
        _process = ProcessOf(BrowserPid);
    }

    private async Task WaitExitAsync()
    {
        try
        {
            await _settled!;
            if (_attaching > 0)
            {
                // Longer than half a minute: whether the engine will start is still unknown, too early to consider it finished.
                while (_attaching > 0) await Task.Delay(500);
                await TakeProcessAsync();
            }
            if (_process is { } process)
                using (process) await process.WaitForExitAsync();
            _process = null;
            if (_previous?._exited is { } before) await before;
            _previous = null;
        }
        catch (Exception ex) { Journal.Log(ex); }
        EngineHosts.Forget(this);
    }

    private static Process? ProcessOf(int pid)
    {
        if (pid == 0) return null;
        try { return Process.GetProcessById(pid); }
        catch (ArgumentException) { return null; /* already finished */ }
        catch (Exception ex) { Journal.Log(ex); return null; }
    }

    /// <summary>Engine process number if it is running and no page reported it; 0: not running.</summary>
    private async Task<int> FindBrowserAsync()
    {
        try
        {
            if (!Env.IsCompletedSuccessfully) return 0;
            var env = await Env;
            return env.GetProcessInfos().FirstOrDefault(p => p.Kind == CoreWebView2ProcessKind.Browser)?.ProcessId ?? 0;
        }
        catch (Exception ex) { Journal.Log(ex); return 0; }
    }
}

/// <summary>
/// Browser engine of the open profile. All profile pages are in one WebView2 profile "main" (as in the WPF version):
/// signed into an account once, the sign-in works in apps and tabs. Pages are attached not here but through their
/// owner (<see cref="TabContext.Engine"/>).
/// </summary>
public static class Engine
{
    /// <summary>The same engine arguments as the WPF version (MainWindow.BaseBrowserArgs + Gpu.BrowserArgs).</summary>
    private const string BaseArgs =
        "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
        "--disable-features=HardwareMediaKeyHandling";

    private static EngineHost? _open;
    private static bool _preparing;

    /// <summary>The open profile's engine shut down by itself (crashed): the profile must be reopened.</summary>
    public static event Action? Died;

    /// <summary>The engine folder is still being unpacked: pages wait until the first one attaches.</summary>
    public static bool Preparing => _open?.Preparing == true;
    public static event Action? PreparingChanged;

    /// <summary>Unpacking progress of the currently open profile; each opening has its own object.</summary>
    public static UnpackProgress? Unpacking => _open?.Unpacking;

    public static bool HardwareAcceleration { get; set; } = true;

    /// <summary>Engine arguments, the same for all profiles.</summary>
    internal static string Args => BaseArgs + (HardwareAcceleration
        ? " --enable-prefer-compositing-to-lcd-text --enable-features=CompositeBackgroundAttachmentFixed"
        : " --disable-gpu --disable-gpu-compositing --disable-gpu-rasterization");

    /// <summary>This profile's engine: each profile has its own folder, so sign-ins of one profile are not visible to others.</summary>
    /// <param name="ready">The folder is still being prepared (a password-protected profile is unpacking): the engine starts after it, pages wait.</param>
    public static EngineHost Open(ProfileInfo profile, string? folder = null, Task? ready = null, UnpackProgress? progress = null)
    {
        Close();
        folder ??= ProfileStore.PlainWebDir(profile);
        // Extension settings moved from another browser, while this profile's engine is not running.
        var opened = _open = EngineHosts.Open(folder, isPrivate: false, ready, progress,
            () => ExtensionImport.ApplyPendingData(profile.Id, System.IO.Path.Combine(folder, "EBWebView", "WV2Profile_main")));
        opened.PreparingChanged += UpdatePreparing;
        opened.Died += OnDied;
        UpdatePreparing();
        return opened;
    }

    private static void OnDied() => Died?.Invoke();

    private static void UpdatePreparing()
    {
        if (_preparing == Preparing) return;
        _preparing = Preparing;
        PreparingChanged?.Invoke();
    }

    /// <summary>All profile pages are closed: the engine shuts down by itself. No need to wait, the next profile is in another folder.</summary>
    public static void Close()
    {
        if (_open is not { } closing) return;
        _open = null;
        closing.PreparingChanged -= UpdatePreparing;
        closing.Died -= OnDied;
        closing.Release();
        UpdatePreparing();
    }

    /// <summary>
    /// Closes the engine and waits until it shuts down and releases the files (for a password-protected profile the work folder is sealed after that).
    /// </summary>
    public static Task CloseAndWaitAsync()
    {
        var closing = _open;
        Close();
        return closing?.ExitedAsync(30) ?? Task.CompletedTask;
    }

    /// <inheritdoc cref="EngineHost.SettleAsync"/>
    public static Task SettleAsync() => _open?.SettleAsync() ?? Task.CompletedTask;

    /// <summary>
    /// The browser presents itself to sites without "Edg/" (WPF: WireAsync): otherwise Google's home page suggests "Get Chrome",
    /// and some sites behave as in Edge. For tabs, apps and background profiles.
    /// </summary>
    internal static void FixUserAgent(CoreWebView2 cw)
    {
        try { cw.Settings.UserAgent = EdgeToken.Replace(cw.Settings.UserAgent ?? "", ""); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static readonly Regex EdgeToken = new(@"\s+Edg/[\d.]+", RegexOptions.Compiled);
}
