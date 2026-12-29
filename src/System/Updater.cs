using System.Diagnostics;
using System.Net.Http;

namespace MyBrowser.Next;

/// <summary>
/// Updating the program (<see cref="AppUpdates"/>): the check at startup, "Check for updates" in settings, the window with the new version.
/// The new version unpacks next to the program and replaces its files itself, once this one has closed (<see cref="Program.ApplyUpdate"/>).
/// </summary>
internal static class Updater
{
    private static Task _cleanUp = Task.CompletedTask;
    /// <summary>The window with the new version is open or a check started by hand is running.</summary>
    private static bool _busy;

    private static Version Current => AppUpdates.Normal(typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0));

    public static void Start()
    {
        if (Environment.ProcessPath is { } exe)
            _cleanUp = Task.Run(async () =>
            {
                await Task.Delay(TimeSpan.FromSeconds(3)); // the process that replaced the files is just closing
                AppUpdates.CleanUp(exe);
            });
        if (Session.Config.CheckUpdates) _ = CheckAtStartAsync();
    }

    /// <summary>Quietly: no network and other failures say nothing. The window waits until the browser is on screen (it may have started in the tray).</summary>
    private static async Task CheckAtStartAsync()
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(8)); // pages, apps and extensions come first
            if (await AppUpdates.LatestAsync() is not { } release || release.Version <= Current) return;
            while (!App.IsExiting && Session.Config.CheckUpdates)
            {
                if (_busy) return; // it has been found by hand
                if ((MainWindow.Focused ?? MainWindow.Primary) is { IsOnScreen: true } window && !window.Dialogs.IsOpen)
                {
                    await OfferAsync(window.Dialogs, release);
                    return;
                }
                await Task.Delay(TimeSpan.FromSeconds(1));
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { /* no network, at the next start */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>"Check for updates": says the result in any case.</summary>
    public static async Task CheckNowAsync(DialogHost dialogs)
    {
        if (_busy) return;
        _busy = true;
        AppRelease? release;
        try
        {
            var (_, close) = dialogs.Progress(L.T("updates.check_title"), L.T("updates.checking"));
            try { release = await AppUpdates.LatestAsync(); }
            finally { close(); }
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            await dialogs.Info(L.T("updates.check_failed_title"), L.T("updates.check_failed_text"));
            return;
        }
        finally { _busy = false; }
        if (release != null && release.Version > Current) await OfferAsync(dialogs, release);
        else await dialogs.Info(L.T("updates.up_to_date_title"), L.T("updates.up_to_date_text", ("version", Current)));
    }

    private static async Task OfferAsync(DialogHost dialogs, AppRelease release)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (await dialogs.Update(release, Current, (progress, cancel) => InstallAsync(release, progress, cancel))) App.ExitApp();
        }
        finally { _busy = false; }
    }

    /// <summary>Downloads the new version and starts it: it waits until this one closes. Returns what went wrong, for the user; null: it is waiting.</summary>
    private static async Task<string?> InstallAsync(AppRelease release, Action<double> progress, CancellationToken cancel)
    {
        try
        {
            var exe = Environment.ProcessPath!;
            await _cleanUp;
            var fresh = await AppUpdates.PrepareAsync(release, exe, Current, progress, cancel);
            cancel.ThrowIfCancellationRequested();
            using var process = Process.Start(new ProcessStartInfo(fresh) { UseShellExecute = false, ArgumentList = { Program.ApplyUpdateArgument, exe } });
            return null;
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { throw; }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return ex switch
            {
                BadPackageException => L.T("updates.error.bad_package"),
                UnauthorizedAccessException => L.T("updates.error.no_access"),
                HttpRequestException or TimeoutException => L.T("updates.error.download"),
                _ => L.T("updates.error.other", ("error", ex.Message)),
            };
        }
    }
}
