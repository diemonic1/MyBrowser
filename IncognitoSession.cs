using System.Collections.Concurrent;

namespace MyBrowser.Next;

/// <summary>
/// Сессия инкогнито — одна на все его окна и вкладки: общий движок в своей папке, свой список загрузок, ничего на диске. Начинается с первым
/// пользователем (<see cref="Enter"/>), кончается с последним (<see cref="Leave"/>) — тогда папка удаляется. Профиль и его смена на неё не влияют.
/// Все вызовы — из потока интерфейса.
/// </summary>
internal static class IncognitoSession
{
    private static readonly SessionUsers Users = new();
    /// <summary>Папки этого запуска: уборка остатков прошлых (<see cref="CleanUp"/>) их не трогает.</summary>
    private static readonly ConcurrentDictionary<string, bool> Mine = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Законченные сессии, чей движок ещё завершается, а папка не удалена.</summary>
    private static readonly List<Task> Ending = new();
    private static readonly List<DateTime> Deaths = new();

    /// <summary>Владелец страниц идущей сессии; null — инкогнито не открыто.</summary>
    public static TabContext? Current { get; private set; }

    /// <summary>Разрешено ли инкогнито хотя бы одному расширению: приватный режим WebView2 их не запускает, и тогда сессия идёт во временной папке.</summary>
    private static bool AnyExtensionAllowed => IncognitoExtensions.AnyAllowed(Session.Profile != null ? Session.Data : null, Forbids);

    /// <summary>Расширение само запрещает инкогнито; null — такого расширения нет.</summary>
    internal static bool? Forbids(string id) => ExtensionLibrary.Find(id) is { } e ? ExtensionLibrary.Info(e).ForbidsIncognito : null;

    /// <summary>Галочки, расширения или профиль поменялись: идущая сессия приводится к ним.</summary>
    public static Task RefreshExtensionsAsync() => Current?.SessionExtensions?.RefreshAsync() ?? Task.CompletedTask;

    /// <summary>
    /// Окно инкогнито или вкладка инкогнито в обычном окне открывается: идущая сессия или новая. Каждый <paramref name="user"/> потом уходит
    /// (<see cref="Leave"/>). Вкладки в окне инкогнито сюда не входят: их держит окно.
    /// </summary>
    public static TabContext Enter(object user)
    {
        Current ??= Start();
        Users.Enter(user);
        return Current;
    }

    /// <summary>Закрыто последнее — сессии больше нет. Страницы закрывшегося к этому моменту закрыты. Не входил — ничего не происходит.</summary>
    public static void Leave(object user)
    {
        if (!Users.Leave(user) || Current is not { } context) return;
        Current = null;
        End(context);
    }

    /// <summary>Уйдут все эти — сессия кончится.</summary>
    public static bool EndsWithout(IEnumerable<object> leaving) => Current != null && Users.EndsWithout(leaving);

    /// <summary>
    /// Эти сейчас закроются. С ними кончится и сессия — загрузки отменяются, пока их страницы живы: иначе движок бросил бы недокачанные файлы
    /// как есть.
    /// </summary>
    public static void CancelDownloadsWithout(IEnumerable<object> leaving)
    {
        if (EndsWithout(leaving)) Current!.Downloads.Reload(null);
    }

    /// <summary>Есть незаконченные загрузки: конец сессии их оборвёт.</summary>
    public static bool HasDownloads => Current?.Downloads.Items.Any(d => d.IsActive) == true;

    private static TabContext Start()
    {
        PrivateJournal.Incognito = true;
        try
        {
            var storage = IncognitoFolders.Choose(AnyExtensionAllowed); // до конца сессии не меняется
            var folder = IncognitoFolders.NewPath();
            Mine[folder] = true; // раньше, чем папка появится на диске
            IncognitoFolders.Create(folder, storage);
            var engine = EngineHosts.Open(folder, isPrivate: true, incognito: storage);
            var downloads = new DownloadList();
            var context = downloads.Owner = new TabContext(new IncognitoPageStore(() => Session.Ui.MutedSites), engine, downloads, null);
            engine.Died += () => OnDied(context);
            if (storage == IncognitoStorage.TempFolder)
            {
                context.SessionExtensions = new SessionExtensions(context);
                context.SessionExtensions.Start();
            }
            UiThread.Post(ExtensionsHub.RaiseChanged); // в открытых настройках сказано, работает ли галочка уже сейчас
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
        Do(() => context.Downloads.Reload(null)); // скачанные файлы остаются, список — нет
        Do(context.Engine.Release);
        Do(() => ImageDrag.Forget(context));
        UiThread.Post(ExtensionsHub.RaiseChanged);
        var ending = RemoveFolderAsync(context.Engine);
        if (ending.IsCompleted) return;
        Ending.Add(ending);
        _ = ForgetAsync(ending);
    }

    private static async Task RemoveFolderAsync(EngineHost engine)
    {
        try
        {
            await engine.ExitedAsync(30);
            await Task.Run(() => IncognitoFolders.Remove(engine.Folder, TimeSpan.FromSeconds(10)));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static async Task ForgetAsync(Task ending)
    {
        await ending;
        Ending.Remove(ending);
        StopHiding();
    }

    /// <summary>Ни одной сессии и ни одного её движка — журнал и отчёты об ошибках снова обычные.</summary>
    private static void StopHiding()
    {
        if (Current == null && Ending.Count == 0) PrivateJournal.Incognito = false;
    }

    /// <summary>
    /// Движок упал: страницы мертвы, а входы и cookie пропали вместе с ним. Начинается новая сессия, вкладки открываются в ней заново. О падении
    /// не сообщается (<see cref="EngineHost"/>). Падает раз за разом — остаётся как есть.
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

    /// <summary>Выход из программы: дождаться, пока законченные сессии уберут за собой, но недолго — остальное уберёт следующий запуск.</summary>
    public static Task EndedAsync(TimeSpan limit) => Task.WhenAny(Task.WhenAll(Ending.ToList()), Task.Delay(limit));

    /// <summary>Есть что убирать при выходе.</summary>
    public static bool IsUsed => Current != null || Ending.Count > 0;

    /// <summary>Удаляет папки, оставшиеся от прошлых запусков (в фоне).</summary>
    public static Task CleanUp() => Task.Run(() => IncognitoFolders.CleanUp(Mine.ContainsKey));
}
