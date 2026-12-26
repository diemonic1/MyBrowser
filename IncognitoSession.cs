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
    public static Task RefreshExtensionsAsync()
    {
        IncognitoTemplates.Later(TimeSpan.FromSeconds(15)); // и заготовка — к ним же
        return Current?.SessionExtensions?.RefreshAsync() ?? Task.CompletedTask;
    }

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
        OpenTrace.Begin("закрытие инкогнито");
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
        var ending = RemoveFolderAsync(context);
        if (ending.IsCompleted) return;
        Ending.Add(ending);
        _ = ForgetAsync(ending);
    }

    private static async Task RemoveFolderAsync(TabContext context)
    {
        try
        {
            if (context.SessionExtensions is { } extensions) await extensions.Prepared; // закрыли раньше, чем папка подготовилась
            await context.Engine.ExitedAsync(30);
            OpenTrace.Step("инкогнито: движок завершился");
            var removed = await Task.Run(() => IncognitoFolders.Remove(context.Engine.Folder, TimeSpan.FromSeconds(10)));
            OpenTrace.Step(removed ? "инкогнито: всё удалено" : "инкогнито: папка занята, удалит следующий запуск");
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

    /// <summary>Место для папки этого запуска; на диске её ещё нет.</summary>
    internal static string NewFolder()
    {
        var folder = IncognitoFolders.NewPath();
        Mine[folder] = true; // раньше, чем папка появится на диске
        return folder;
    }

    /// <summary>Удаляет папки, оставшиеся от прошлых запусков, и заготовки, которых быть не должно (в фоне).</summary>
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
