using System.Collections.Concurrent;

namespace MyBrowser.Next;

/// <summary>
/// Incognito session, one for all its windows and tabs: a shared engine in its own folder, its own download list, nothing on disk. Starts with the first
/// user (<see cref="Enter"/>), ends with the last (<see cref="Leave"/>), then the folder is deleted. The profile and its switching do not affect it.
/// All calls are from the UI thread.
/// </summary>
internal static class IncognitoSession
{
    private static readonly SessionUsers Users = new();
    /// <summary>Folders of this run: cleanup of leftovers from earlier ones (<see cref="CleanUp"/>) does not touch them.</summary>
    private static readonly ConcurrentDictionary<string, bool> Mine = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Finished sessions whose engine is still shutting down and folder not deleted.</summary>
    private static readonly List<Task> Ending = new();
    private static readonly List<DateTime> Deaths = new();

    /// <summary>Page owner of the running session; null: incognito is not open.</summary>
    public static TabContext? Current { get; private set; }

    /// <summary>Whether at least one extension is allowed in incognito: WebView2 private mode does not run them, then the session uses a temporary folder.</summary>
    private static bool AnyExtensionAllowed => IncognitoExtensions.AnyAllowed(Session.Profile != null ? Session.Data : null, Forbids);

    /// <summary>The extension itself forbids incognito; null: there is no such extension.</summary>
    internal static bool? Forbids(string id) => ExtensionLibrary.Find(id) is { } e ? ExtensionLibrary.Info(e).ForbidsIncognito : null;

    /// <summary>Checkboxes, extensions or profile changed: the running session is brought in line.</summary>
    public static Task RefreshExtensionsAsync()
    {
        IncognitoTemplates.Later(TimeSpan.FromSeconds(15)); // and the template too
        return Current?.SessionExtensions?.RefreshAsync() ?? Task.CompletedTask;
    }

    /// <summary>
    /// An incognito window or an incognito tab in an ordinary window is opening: the running session or a new one. Every <paramref name="user"/> later leaves
    /// (<see cref="Leave"/>). Tabs in an incognito window are not counted here: the window holds them.
    /// </summary>
    public static TabContext Enter(object user)
    {
        Current ??= Start();
        Users.Enter(user);
        return Current;
    }

    /// <summary>The last one closed: the session is gone. Pages of the closed one are closed by now. If it never entered, nothing happens.</summary>
    public static void Leave(object user)
    {
        if (!Users.Leave(user) || Current is not { } context) return;
        Current = null;
        OpenTrace.Begin("closing incognito");
        End(context);
    }

    /// <summary>If all these leave, the session ends.</summary>
    public static bool EndsWithout(IEnumerable<object> leaving) => Current != null && Users.EndsWithout(leaving);

    /// <summary>
    /// These are about to close. The session ends with them: downloads are cancelled while their pages are alive, or the engine would leave partial files
    /// as they are.
    /// </summary>
    public static void CancelDownloadsWithout(IEnumerable<object> leaving)
    {
        if (EndsWithout(leaving)) Current!.Downloads.Reload(null);
    }

    /// <summary>There are unfinished downloads: ending the session will break them.</summary>
    public static bool HasDownloads => Current?.Downloads.Items.Any(d => d.IsActive) == true;

    private static TabContext Start()
    {
        PrivateJournal.Incognito = true;
        try
        {
            var storage = IncognitoFolders.Choose(AnyExtensionAllowed); // does not change until the session ends
            var folder = NewFolder();
            IncognitoFolders.Create(folder, storage);
            var prepared = storage == IncognitoStorage.TempFolder ? SessionExtensions.PrepareAsync(folder) : null;
            var engine = EngineHosts.Open(folder, isPrivate: true, ready: prepared, incognito: storage);
            var downloads = new DownloadList();
            var context = downloads.Owner = new TabContext(new IncognitoPageStore(() => Session.Ui.MutedSites), engine, downloads, null);
            engine.Died += () => OnDied(context);
            if (prepared != null)
            {
                context.SessionExtensions = new SessionExtensions(context, prepared);
                context.SessionExtensions.Start();
            }
            UiThread.Post(ExtensionsHub.RaiseChanged); // open settings say whether the checkbox already works now
            return context;
        }
        catch
        {
            StopHiding();
            throw;
        }
    }

    private static void End(TabContext context)
    {
        void Do(Action step) { try { step(); } catch (Exception ex) { Journal.Log(ex); } }
        context.Store.Close();
        Do(() => PageWindow.CloseAll(context));
        Do(() => MainWindow.CloseExtensionPages(context));
        Do(() => context.SessionExtensions?.Stop());
        Do(() => context.Downloads.Reload(null)); // downloaded files stay, the list does not
        Do(context.Engine.Release);
        Do(() => ImageDrag.Forget(context));
        UiThread.Post(ExtensionsHub.RaiseChanged);
        var ending = RemoveFolderAsync(context);
        if (ending.IsCompleted) return;
        Ending.Add(ending);
        _ = ForgetAsync(ending);
    }

    private static async Task RemoveFolderAsync(TabContext context)
    {
        try
        {
            if (context.SessionExtensions is { } extensions) await extensions.Prepared; // closed before the folder was prepared
            await context.Engine.ExitedAsync(30);
            OpenTrace.Step("incognito: engine shut down");
            var removed = await Task.Run(() => IncognitoFolders.Remove(context.Engine.Folder, TimeSpan.FromSeconds(10)));
            OpenTrace.Step(removed ? "incognito: everything deleted" : "incognito: folder is busy, the next start deletes it");
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static async Task ForgetAsync(Task ending)
    {
        await ending;
        Ending.Remove(ending);
        StopHiding();
        IncognitoTemplates.Later(TimeSpan.FromSeconds(3));
    }

    /// <summary>No sessions and no engine of theirs: the log and error reports are ordinary again.</summary>
    private static void StopHiding()
    {
        if (Current == null && Ending.Count == 0) PrivateJournal.Incognito = false;
    }

    /// <summary>
    /// The engine crashed: pages are dead, and logins and cookies are gone with it. A new session starts, tabs are reopened in it. The crash
    /// is not reported (<see cref="EngineHost"/>). If it crashes again and again, it stays as is.
    /// </summary>
    private static void OnDied(TabContext dead)
    {
        if (dead != Current || App.IsExiting) return;
        Deaths.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(5));
        Deaths.Add(DateTime.UtcNow);
        if (Deaths.Count > 3)
        {
            MainWindow.SayIncognitoBroken(dead);
            return;
        }
        try
        {
            var next = Current = Start();
            MainWindow.MoveIncognito(dead, next);
            End(dead);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Program exit: wait for finished sessions to clean up, but not long; the next start cleans the rest.</summary>
    public static Task EndedAsync(TimeSpan limit) => Task.WhenAny(Task.WhenAll(Ending.ToList()), Task.Delay(limit));

    /// <summary>There is something to clean up on exit.</summary>
    public static bool IsUsed => Current != null || Ending.Count > 0;

    /// <summary>Place for this run's folder; it is not on disk yet.</summary>
    internal static string NewFolder()
    {
        var folder = IncognitoFolders.NewPath();
        Mine[folder] = true; // before the folder appears on disk
        return folder;
    }

    /// <summary>Deletes folders left from earlier runs, and templates that must not exist (in the background).</summary>
    public static Task CleanUp()
    {
        var plain = Session.Config.Profiles.Where(p => !p.HasPassword).Select(p => p.Id).ToHashSet();
        return Task.Run(() =>
        {
            IncognitoFolders.CleanUp(Mine.ContainsKey);
            IncognitoTemplate.CleanUp(plain);
        });
    }
}
