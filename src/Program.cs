using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

/// <summary>
/// Entry point. The program runs as a single instance: a second launch shows the window of the running one,
/// and <c>MyBrowser.exe --exit</c> closes it properly and waits until it has closed (release.ps1 closes it that way).
/// Do not force-kill the program: the browser engine finishes writing site data only on a normal exit.
/// </summary>
public static class Program
{
    /// <summary>The screenshots build (src/Demo) runs beside the real program and must not be taken for it.</summary>
#if DEMO
    private const string Scope = "MyBrowserDemo";
#else
    private const string Scope = "MyBrowser";
#endif
    private const string MutexName = @"Local\" + Scope + ".SingleInstance";
    private const string ShowEventName = @"Local\" + Scope + ".Show";
    private const string ExitEventName = @"Local\" + Scope + ".Exit";
    private const string NewWindowEventName = @"Local\" + Scope + ".NewWindow";

    private const string RelaunchName = @"Local\" + Scope + ".Relaunch";

    [STAThread]
    private static int Main(string[] args)
    {
        AppIdentity.ApplyToProcess(); // before the first window
        WinRT.ComWrappersSupport.InitializeComWrappers();
#if DEMO
        if (!DemoMode.Prepare()) return 2; // invented data in its own folder, before anything is read
#endif
        L.Start(); // interface language, before the first text
        args = LaunchOptions.Clean(args);
        var exit = args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));
        if (args.Length >= 3 && args[0] == "--guard")
        {
            // Watchdog: after a program crash it seals the work folder of a password-protected profile.
            if (int.TryParse(args[1], out var pid)) ProfileRecovery.RunGuard(pid, args[2]);
            return 0;
        }
        if (args.Length >= 2 && (args[0] is "--export" or "--import"))
        {
            // Data transfer is its own launch with a progress window (App.RunTransferAsync), without the program mutex: the previous copy holds it while closing.
            Transfer = (args[0], args[1]);
            Application.Start(_p =>
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new App();
            });
            return 0;
        }

        if (args.Length >= 2 && args[0] == ApplyUpdateArgument)
        {
            ApplyUpdate(args[1]);
            return 0;
        }

        var relaunched = Mutex.TryOpenExisting(RelaunchName, out var mark);
        mark?.Dispose();
        using var single = new Mutex(true, MutexName, out var first);
        if (!first && args.Contains(RestartArgument)) first = WaitForPrevious(single);
        if (!first)
        {
            // The running copy may be allowed to bring its window to the foreground (Windows lets only the process the user started do this).
            Native.AllowSetForegroundWindow(-1 /* ASFW_ANY */);
            // "--monitor N", "--window …", URLs, "--window-per-monitor", "--new-window" (the "New window" item of the taskbar icon) go to the running
            // copy over the pipe; without them "show yourself" is enough. The pipe did not answer: at least a new window or "show yourself".
            if (exit)
            {
                Signal(ExitEventName);
                WaitForExit();
                return 0;
            }
            var options = LaunchOptions.Current;
            if (!options.HasWindowRequest || !SendToRunning(args)) Signal(options.NewWindow ? NewWindowEventName : ShowEventName);
            return 0;
        }
        if (exit)
        {
            single.ReleaseMutex();
            return 0;
        }
        if (!relaunched && Scope == "MyBrowser" && Native.InsidePackage())
        {
            // A link opened from a program in a Windows sandbox (MSIX, e.g. Claude): the process it starts sees not the real AppData
            // but a copy. Explorer starts the program, and the link is passed to it over the pipe.
            single.ReleaseMutex();
            single.Dispose();
            RelaunchOutside(args);
            return 0;
        }

        Application.Start(_p =>
        {
            SynchronizationContext.SetSynchronizationContext(
                new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });

        try { single.ReleaseMutex(); } catch (ApplicationException) { /* not ours */ }
        return 0;
    }

    /// <summary>"--restart": the program restarts itself (<see cref="Restart"/>): the new copy waits until the previous one closes properly.</summary>
    private const string RestartArgument = "--restart";

    /// <summary>Proper restart: the new copy already waits, this one closes as usual, keeping tabs and site data.</summary>
    public static void Restart()
    {
        if (Environment.ProcessPath is not { } exe) return;
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = false, ArgumentList = { RestartArgument } });
        App.ExitApp();
    }

    /// <summary>The previous copy has closed and its engine released the folders. false: timed out, it is still running.</summary>
    private static bool WaitForPrevious(Mutex single)
    {
        try { if (!single.WaitOne(TimeSpan.FromSeconds(60))) return false; }
        catch (AbandonedMutexException) { /* closed without releasing: the mutex is ours now */ }
        DataTransfer.WaitForBrowserExit(TimeSpan.FromSeconds(30));
        return true;
    }

    /// <summary>"--apply-update exe": how the program starts the downloaded new version (<see cref="Updater"/>).</summary>
    public const string ApplyUpdateArgument = "--apply-update";

    /// <summary>
    /// This is the new version, unpacked next to the installed one: waits until that one closes, puts itself in its place and starts it. While the mutex is
    /// held, nobody can start the program with half of its files replaced. Failed: the previous version starts and shows why.
    /// </summary>
    private static void ApplyUpdate(string exe)
    {
        using (var single = new Mutex(false, MutexName))
        {
            // Closing with a password-protected profile open may take minutes: it is being encrypted.
            try { if (!single.WaitOne(TimeSpan.FromMinutes(12))) return; }
            catch (AbandonedMutexException) { /* closed without releasing: the mutex is ours now */ }
            try
            {
                DataTransfer.WaitForBrowserExit(TimeSpan.FromSeconds(30));
                AppUpdates.Replace(Environment.ProcessPath!, exe);
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                try { File.WriteAllText(TransferResultFile, L.T("updates.replace_failed_title") + "\n" + L.T("updates.replace_failed_text", ("error", ex.Message))); }
                catch (Exception e) { Journal.Log(e); }
            }
            finally { single.ReleaseMutex(); }
        }
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe)
            {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(exe)!, ArgumentList = { RestartArgument },
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static void RelaunchOutside(string[] args)
    {
        if (Environment.ProcessPath is not { } exe) return;
        using var mark = new Mutex(false, RelaunchName); // by it the new copy sees that it was already relaunched, so no loop
        System.Diagnostics.Process.Start("explorer.exe", $"\"{exe}\"");
        if (LaunchOptions.Current.HasWindowRequest) { SendToRunning(args, 30000); return; }
        for (var i = 0; i < 100; i++)
        {
            Thread.Sleep(100);
            if (!Mutex.TryOpenExisting(MutexName, out var running)) continue;
            running.Dispose();
            return;
        }
    }

    /// <summary>File with the result of an export or import: the new launch shows it in a window and deletes it.</summary>
    public static string TransferResultFile => Path.Combine(Store.Dir, "transfer-result.txt");

    /// <summary>"--export / --import archive" launch: what and where (null: ordinary launch).</summary>
    public static (string Command, string Path)? Transfer { get; private set; }

    /// <summary>
    /// "--export / --import archive": wait until the previous copy closes and its engine releases the folders, save or
    /// load the data (while nothing is open) and start the program again; it shows the result in a window.
    /// Called off the UI thread (the mutex is taken and released on one thread); <paramref name="progress"/> is bytes: done, total.
    /// </summary>
    public static void RunTransfer(string command, string path, Action<string>? stage = null, Action<long, long>? progress = null)
    {
        var export = command == "--export";
        string message;
        using var single = new Mutex(false, MutexName);
        var owned = false;
        try
        {
            stage?.Invoke(L.T("transfer.waiting_app_close"));
            try { owned = single.WaitOne(TimeSpan.FromSeconds(60)); }
            catch (AbandonedMutexException) { owned = true; }
            if (owned) stage?.Invoke(L.T("transfer.waiting_engine"));
            if (!owned) message = L.T("transfer.app_not_closed");
            else if (!DataTransfer.WaitForBrowserExit(TimeSpan.FromSeconds(30))) message = L.T("transfer.engine_still_working");
            else if (export)
            {
                stage?.Invoke(L.T("transfer.saving"));
                DataTransfer.Export(path, progress);
                message = L.T("transfer.saved_text", ("path", path));
            }
            else
            {
                stage?.Invoke(L.T("transfer.loading"));
                var backup = DataTransfer.Import(path);
                message = L.T("transfer.loaded_text", ("folder", backup));
            }
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            message = export ? L.T("transfer.save_failed_text", ("error", ex.Message)) : L.T("transfer.load_failed_text", ("error", ex.Message));
        }
        finally
        {
            if (owned) try { single.ReleaseMutex(); } catch { /* not ours */ }
        }
        try
        {
            Directory.CreateDirectory(Store.Dir);
            File.WriteAllText(TransferResultFile, message);
            if (Environment.ProcessPath is { } exe) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>The pipe by which a second launch passes window arguments (one per user and Windows session).</summary>
    private static string PipeName => $"{Scope}.Launch.{Environment.UserName}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

    private static bool SendToRunning(string[] args, int timeout = 3000)
    {
        try
        {
            using var pipe = new System.IO.Pipes.NamedPipeClientStream(".", PipeName, System.IO.Pipes.PipeDirection.Out, System.IO.Pipes.PipeOptions.CurrentUserOnly);
            pipe.Connect(timeout);
            using var writer = new StreamWriter(pipe);
            writer.Write(string.Join('\n', args));
            writer.Flush();
            return true;
        }
        catch { return false; }
    }

    /// <summary>
    /// Listens for second launches: "show", "close", "new window" and window arguments over the pipe
    /// (<paramref name="launch"/>: --monitor, --window, --window-per-monitor, --new-window, URLs).
    /// </summary>
    public static void Listen(DispatcherQueue ui, Action show, Action exit, Action newWindow, Action<LaunchOptions> launch)
    {
        new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var pipe = new System.IO.Pipes.NamedPipeServerStream(PipeName, System.IO.Pipes.PipeDirection.In, 1,
                        System.IO.Pipes.PipeTransmissionMode.Byte, System.IO.Pipes.PipeOptions.CurrentUserOnly);
                    pipe.WaitForConnection();
                    using var reader = new StreamReader(pipe);
                    var options = LaunchOptions.Parse(reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries));
                    ui.TryEnqueue(() => launch(options));
                }
                catch (Exception ex)
                {
                    Journal.Log(ex);
                    Thread.Sleep(1000);
                }
            }
        }) { IsBackground = true, Name = "launch-args" }.Start();

        var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        var exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        var newWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, NewWindowEventName);
        new Thread(() =>
        {
            var handles = new WaitHandle[] { showEvent, exitEvent, newWindowEvent };
            while (true)
            {
                var which = WaitHandle.WaitAny(handles);
                ui.TryEnqueue(which switch { 0 => () => show(), 1 => () => exit(), _ => () => newWindow() });
                if (which == 1) return;
            }
        }) { IsBackground = true, Name = "single-instance" }.Start();
    }

    private static void Signal(string name)
    {
        try
        {
            using var e = EventWaitHandle.OpenExisting(name);
            e.Set();
        }
        catch (WaitHandleCannotBeOpenedException) { /* the running copy is not ready to listen yet */ }
    }

    /// <summary>"--exit": wait until the running copy closes itself (up to 2 minutes).</summary>
    private static void WaitForExit()
    {
        try
        {
            using var m = Mutex.OpenExisting(MutexName);
            if (m.WaitOne(TimeSpan.FromSeconds(120))) m.ReleaseMutex();
        }
        catch (WaitHandleCannotBeOpenedException) { }
        catch (AbandonedMutexException) { }
    }
}
