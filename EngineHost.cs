using System.Diagnostics;
using System.Text.RegularExpressions;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Запущенные движки по папкам. На папку — один движок: у второго с другими параметрами WebView2 не подключит страницы (0x8007139F),
/// а запечатывать и удалять папку можно, только когда её отпустил последний. Все вызовы — из потока интерфейса.
/// </summary>
internal static class EngineHosts
{
    /// <summary>Последний движок папки: работающий или ещё завершающийся.</summary>
    private static readonly Dictionary<string, EngineHost> ByFolder = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Движок папки: уже работает — тот же самый, иначе новый (прежний ещё завершается — новый дождётся его). Каждый вызов кончается своим
    /// <see cref="EngineHost.Release"/>: движок живёт, пока им кто-то пользуется.
    /// </summary>
    /// <param name="isPrivate">Заголовки и адреса страниц нельзя писать в журнал (инкогнито, чужой профиль с паролем).</param>
    /// <param name="ready">Папка ещё готовится: движок запускается после неё, страницы ждут.</param>
    /// <param name="beforeStart">Что сделать с папкой, пока движок не запущен; у уже работающего не вызывается.</param>
    /// <param name="incognito">Движок сессии инкогнито и как она хранит страницы; null — движок профиля.</param>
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

    /// <summary>Движок закрыт и завершился — помнить о нём незачем.</summary>
    internal static void Forget(EngineHost host)
    {
        if (ByFolder.TryGetValue(host.Folder, out var last) && last == host) ByFolder.Remove(host.Folder);
    }

    /// <summary>Закрытый движок этой папки завершился и отпустил файлы (или прошло <paramref name="seconds"/>) — перед удалением папки.</summary>
    public static Task ExitedAsync(string folder, int seconds) =>
        ByFolder.TryGetValue(Normal(folder), out var host) ? host.ExitedAsync(seconds) : Task.CompletedTask;

    private static string Normal(string folder) => System.IO.Path.TrimEndingDirectorySeparator(System.IO.Path.GetFullPath(folder));

    /// <summary>Выход из программы: окна, которые движки открыли сами, закрываются — иначе движки не завершатся.</summary>
    public static void CloseWindows()
    {
        foreach (var host in ByFolder.Values.ToList()) host.CloseWindows();
    }
}

/// <summary>Один движок: папка, окружение, процесс, завершение и падение. Получают его через <see cref="EngineHosts.Open"/>.</summary>
public sealed class EngineHost
{
    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
    /// <summary>Аргументы, с которыми движок запущен: настройку могли сменить, пока он работает.</summary>
    private string _args = "";
    private EngineHost? _previous;
    private int _users = 1;
    /// <summary>Сколько страниц подключается прямо сейчас: движок уже запускается, а номера его процесса ещё нет.</summary>
    private int _attaching;
    private bool _leaving, _dead, _watched;
    private readonly UnpackProgress? _progress;
    private readonly IncognitoStorage? _incognito;
    private EngineWindows? _windows;
    private int _windowsPid;
    /// <summary>Завершение движка (и того, что был в папке до него); есть после закрытия.</summary>
    private Task? _exited;
    /// <summary>Номер процесса выяснен: после закрытия подключавшиеся страницы закончили.</summary>
    private Task? _settled;
    private Process? _process;

    public string Folder { get; }
    internal bool IsPrivate { get; private set; }
    internal Task<CoreWebView2Environment> Env { get; }
    internal int BrowserPid { get; private set; }
    /// <summary>Последний пользователь отпустил движок: страницы больше не подключаются.</summary>
    public bool IsClosed { get; private set; }
    /// <summary>Папка ещё готовится: страницы ждут, пока не подключится первая.</summary>
    public bool Preparing { get; private set; }
    public event Action? PreparingChanged;
    /// <summary>Ход распаковки; null — распаковывать нечего.</summary>
    public UnpackProgress? Unpacking => Preparing ? _progress : null;
    /// <summary>Движок завершился сам, пока им пользовались: все его страницы мертвы, нужен новый.</summary>
    public event Action? Died;

    internal bool CanShare => !IsClosed && !_leaving && !_dead && !Env.IsFaulted && !Env.IsCanceled;

    internal EngineHost(string folder, bool isPrivate, EngineHost? previous, Task? ready, UnpackProgress? progress, Action? beforeStart, IncognitoStorage? incognito = null)
    {
        Folder = folder;
        _incognito = incognito;
        IsPrivate = isPrivate;
        _previous = previous;
        _progress = progress;
        Preparing = ready is { IsCompleted: false } && incognito == null; // папка инкогнито готова за доли секунды: сообщать не о чем
        Env = CreateAsync(ready, beforeStart);
        StopWaitingOnError();
    }

    /// <summary>Движка нет (профиль ещё не открывали): страницы не подключаются.</summary>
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

    /// <summary>Окружение не создалось — ждать больше нечего: снять «готовится». Отмену (не распаковалось, профиль закрыт) обрабатывает App.</summary>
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
            // Не распаковалась или из профиля ушли — для ждущих страниц это одно и то же: открывать их негде (об ошибке скажет App).
            try { await ready; } catch { throw new OperationCanceledException(L.T("engine.folder_not_ready")); }
            ThrowIfClosed();
        }
        _args = Engine.Args;
        // Вернулись в папку, чей движок ещё завершается: новый запускаем после него. Закрыли и этот — ждать незачем.
        if (_previous is { } previous)
        {
            await Task.WhenAny(previous.ExitedAsync(15), _closed.Task);
            ThrowIfClosed();
            // Так и не завершился — подключиться к нему можно только с его же параметрами.
            if (previous._exited is { IsCompleted: false }) _args = previous._args;
            else _previous = null;
        }
        OpenTrace.Step("движок: папка свободна, создаю окружение");
        try { beforeStart?.Invoke(); }
        catch (Exception ex) { Journal.Log(ex); }
        EngineSettings.StayOutOfBackground(Folder);
        var creating = CreateEnvironmentAsync();
        if (!await Steps.WithinAsync(creating, StartLimit))
        {
            _ = creating.ContinueWith(t => _ = t.Exception, TaskScheduler.Default); // ответа уже никто не ждёт
            OpenTrace.Step("движок: окружение так и не создалось");
            throw new TimeoutException(L.T("engine.start_timeout", ("seconds", (int)StartLimit.TotalSeconds)));
        }
        var env = await creating;
        OpenTrace.Step("движок: окружение создано");
        env.BrowserProcessExited += (_, e) => { var (kind, pid) = (e.BrowserProcessExitKind, (int)e.BrowserProcessId); UiThread.Post(() => ProcessExited(kind, pid)); };
        ControllerCatch.Watch(env);
        return env;
    }

    /// <summary>Дольше окружение не создаётся — WebView2 завис. Обычно это доли секунды; распаковка папки и ожидание прежнего движка сюда не входят.</summary>
    private static readonly TimeSpan StartLimit = TimeSpan.FromSeconds(30);

    /// <summary>Не дождались (<see cref="StartLimit"/>) — папка всё равно считается открываемой, пока WebView2 не ответит.</summary>
    private async Task<CoreWebView2Environment> CreateEnvironmentAsync()
    {
        using var opening = Opening(); // закрытие профиля дождётся: папку нельзя запечатывать, пока её открывает WebView2
        // Параметры у всех движков одни (меняются только аргументы — настройкой): от них зависит, пустит ли WebView2 в занятую папку.
        return await CoreWebView2Environment.CreateWithOptionsAsync("", Folder,
            new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = _args, AreBrowserExtensionsEnabled = true });
    }

    /// <summary>WebView2 открывает папку: и сам движок, и все, кто её запечатывает или удаляет (<see cref="EngineFolders"/>), ждут конца.</summary>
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

    /// <summary>Человек ждёт страницу, а движок не запустился: сказать один раз, а не по разу на каждую страницу.</summary>
    private void SayNotStarted(string text)
    {
        if (_toldNotStarted || IsClosed || App.IsExiting) return;
        _toldNotStarted = true;
        _ = Notice.Info(L.T("app.engine_dead_title"), text);
    }

    /// <summary>Пока ждали движок, его закрыли: запускать его в этой папке уже нельзя.</summary>
    private void ThrowIfClosed()
    {
        if (IsClosed || _leaving) throw new OperationCanceledException(L.T("engine.profile_closed"));
    }

    private void ProcessExited(CoreWebView2BrowserProcessExitKind kind, int pid)
    {
        if (IsClosed || _dead) return; // отпустили — так и должно быть
        // Новая страница могла запустить движок заново раньше, чем дошла весть о конце прежнего: сам хост тогда жив, а прежние страницы — нет.
        _dead = BrowserPid == 0 || pid == BrowserPid;
        if (!_watched) return; // у фоновых профилей страниц на экране нет: движок запустится заново вместе с профилем
        var died = new Exception("Браузерный движок завершился при открытых страницах: " + kind);
        Journal.Log(died);
        if (kind == CoreWebView2BrowserProcessExitKind.Failed && !IsPrivate) ErrorReports.Report(died, kind: "EngineDied");
        Died?.Invoke();
    }

    // ───────────────────────────── страницы ─────────────────────────────

    /// <summary>Подключает страницу, у которой свой порядок подключения (мост расширений), — с тем же учётом, что <see cref="AttachAsync"/>.</summary>
    internal async Task<CoreWebView2> TrackAsync(Func<Task<CoreWebView2>> attach)
    {
        ThrowIfClosed();
        using var opening = Opening();
        var cw = await attach();
        // Мост бывает единственной страницей движка: без номера процесса закрытие решило бы, что движка нет, и не стало бы его ждать.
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
        if (pid != BrowserPid) _dead = false; // после падения окружение запустило новый процесс: его падение тоже надо заметить
        BrowserPid = pid;
        Engine.FixUserAgent(cw);
        if (_incognito == null) return;
        // Автозаполнение движок включает сам в обоих способах хранения, пароли — нет, но полагаться на это нельзя.
        try { cw.Profile.IsPasswordAutosaveEnabled = cw.Profile.IsGeneralAutofillEnabled = false; }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Невидимая страница внутри окна <paramref name="parent"/> (приложения фоновых профилей).</summary>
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

    /// <summary>Дольше страница не подключается — что-то сломалось: первый раз — запись в журнал и ещё одна попытка, потом — ошибка.</summary>
    private static readonly TimeSpan AttachLimit = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Подключает страницу к движку в профиле «main». Профиль или страницу закрыли, пока движок готовился, — <see cref="OperationCanceledException"/>:
    /// это не ошибка. Любой другой исход — либо подключённая страница, либо исключение: ждать вечно вызвавший не будет.
    /// </summary>
    internal async Task AttachAsync(PageView view)
    {
        if (IsClosed) throw new OperationCanceledException(L.T("engine.profile_closed_page"));
        // Уже подключена (OpenBlankAsync отдаёт готовую страницу вкладке или окну): повторное подключение WebView2 считает ошибкой —
        // параметры каждый раз новый объект, и он говорит «already initialized with different options».
        // Подключилась позже, чем её ждали, — тоже: всё нужное сделал SetUp.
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
            if (!IsClosed) SetPreparing(false); // движок не запустился: папка уже готова, ждать нечего
            throw;
        }
        if (view.CoreWebView2 == null) throw new OperationCanceledException(L.T("engine.page_closed_attaching"));
    }

    /// <summary>
    /// Всё, что нужно каждой странице, — сразу, как она подключилась, даже если ждать её уже перестали (<see cref="ConnectAsync"/>): повторный
    /// <see cref="AttachAsync"/> увидит готовую страницу и выйдет.
    /// </summary>
    /// <param name="window">Окно страницы и окна движка в нём (<paramref name="hosts"/>) до подключения.</param>
    private void SetUp(PageView view, nint window, HashSet<nint> hosts)
    {
        OpenTrace.Once("движок: первая страница подключена");
        if (window != 0) PageHost.Claim(view, window, hosts);
        view.AfterAttach();
        if (window != 0 && PageHost.WindowOf(view) is not 0 and var now && now != window) PageHost.MoveTo(view, now); // перенесли, пока подключалась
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
        // Сайт без своего фона рассчитывает на белый, как в Chrome. Тёмный — только пока данных сайта ещё нет и под страницей ошибки.
        // Тёмные сайты белым не вспыхивают (docs/ARCHITECTURE.md, «Фон под страницей»).
        view.CoreWebView2.ContentLoading += (_, e) =>
        {
            var color = e.IsErrorPage || view.AlwaysDark ? Look.ContentBg : Microsoft.UI.Colors.White;
            if (view.DefaultBackgroundColor != color) view.DefaultBackgroundColor = color;
        };
        view.SetConnected();
    }

    /// <summary>
    /// Дождаться, пока страница встанет в окно. Её только что добавили — до первой раскладки окна у неё нет ни окна, ни даже Parent, и по ним
    /// её не отличить от закрытой (docs/ARCHITECTURE.md, п. 73): закрытая говорит о себе сама (<see cref="PageView.Gone"/>).
    /// </summary>
    private async Task InWindowAsync(PageView view)
    {
        if (view.IsLoaded || view.Gone.IsCompleted) return;
        var loaded = new TaskCompletionSource();
        void OnLoaded(object sender, Microsoft.UI.Xaml.RoutedEventArgs e) => loaded.TrySetResult();
        view.Loaded += OnLoaded;
        try
        {
            // Не встала в окно за это время (такого не бывает) — подключиться она может и так.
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
            // Страница есть, а настроить её не вышло: подключать второй раз WebView2 не даст.
            if (last || problem is OperationCanceledException || view.CoreWebView2 != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(problem);
            Journal.Log(problem);
            OpenTrace.Step("движок: страница не подключилась, ещё одна попытка");
            if (connecting.IsCompleted) connecting = null; // ещё подключается — второй раз не начать, только подождать ещё
        }
    }

    /// <summary>Считается подключающейся, пока не кончит на самом деле: папку, которую открывает WebView2, запечатывать нельзя.</summary>
    private async Task CreateCoreAsync(PageView view, CoreWebView2Environment env)
    {
        using var opening = Opening();
        try
        {
            // Чьё окно движка какое — сразу, пока страница ни с кем не делила фокус (PageHost).
            var window = PageHost.WindowOf(view);
            var hosts = PageHost.HostsIn(window);
            await view.EnsureCoreWebView2Async(env, MainProfile(env));
            if (view.CoreWebView2 is not { } created) return;
            PageCreated(created);
            // Закрыли раньше, чем подключилась: прежнее закрытие её не коснулось, и она держала бы движок и его папку. Закрыть ещё раз.
            if (view.Gone.IsCompleted) view.Close();
            else SetUp(view, window, hosts);
        }
        // Ответа уже никто не ждёт — ошибка не должна остаться незамеченной и всплыть потом как чужая.
        catch (Exception) when (view.Gone.IsCompleted || IsClosed) { }
    }

    // ───────────────────────────── завершение ─────────────────────────────

    /// <summary>
    /// Дождаться страниц, которые подключаются прямо сейчас (недолго), и больше не подключать новых: закрытая посреди подключения страница
    /// могла бы запустить движок уже после того, как папку начали запечатывать. Папка ещё не готова — ждать нечего.
    /// </summary>
    internal async Task SettleAsync()
    {
        _leaving = true;
        for (var i = 0; i < 100 && _attaching > 0; i++) await Task.Delay(30);
    }

    /// <summary>Движок больше не нужен. Отпустил последний — страницы к этому моменту закрыты, и движок завершится сам.</summary>
    internal void Release()
    {
        if (IsClosed || --_users > 0) return;
        IsClosed = true;
        _closed.TrySetResult();
        CloseWindows();
        SetPreparing(false);
        _process = ProcessOf(BrowserPid); // сразу: потом номер мог бы достаться другой программе
        _settled = FindProcessAsync();
        _exited = WaitExitAsync();
    }

    internal void CloseWindows()
    {
        _windows?.Close();
        _windows = null;
    }

    /// <summary>
    /// Ждёт, пока закрытый движок завершится и отпустит файлы, но не дольше <paramref name="seconds"/> (после того как подключавшиеся страницы закончат).
    /// Движок, которым ещё пользуются, не ждёт.
    /// </summary>
    internal async Task ExitedAsync(int seconds)
    {
        if (_settled is not { } settled || _exited is not { } exited) return;
        await settled;
        if (await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(seconds))) != exited)
            Journal.Log(new TimeoutException($"Движок не завершился за {seconds} с."));
    }

    /// <summary>Страница как раз подключалась — номер процесса станет известен, когда закончит.</summary>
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
                // Дольше полуминуты: запустится ли движок, ещё не известно — считать его завершившимся рано.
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
        catch (ArgumentException) { return null; /* уже завершился */ }
        catch (Exception ex) { Journal.Log(ex); return null; }
    }

    /// <summary>Номер процесса движка, если он запущен, а ни одна страница его не сообщила; 0 — не запущен.</summary>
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
/// Браузерный движок открытого профиля. Все страницы профиля — в одном профиле WebView2 «main» (как в WPF-версии):
/// вошли в аккаунт один раз — вход работает и в приложениях, и во вкладках. Страницы подключаются не здесь, а через своего
/// владельца (<see cref="TabContext.Engine"/>).
/// </summary>
public static class Engine
{
    /// <summary>Те же аргументы движка, что у WPF-версии (MainWindow.BaseBrowserArgs + Gpu.BrowserArgs).</summary>
    private const string BaseArgs =
        "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
        "--disable-features=HardwareMediaKeyHandling";

    private static EngineHost? _open;
    private static bool _preparing;

    /// <summary>Движок открытого профиля завершился сам (упал): профиль надо открыть заново.</summary>
    public static event Action? Died;

    /// <summary>Папка движка ещё распаковывается: страницы ждут, пока не подключится первая.</summary>
    public static bool Preparing => _open?.Preparing == true;
    public static event Action? PreparingChanged;

    /// <summary>Ход распаковки у открытого сейчас профиля; у каждого открытия свой объект.</summary>
    public static UnpackProgress? Unpacking => _open?.Unpacking;

    public static bool HardwareAcceleration { get; set; } = true;

    /// <summary>Аргументы движка — одни у всех профилей.</summary>
    internal static string Args => BaseArgs + (HardwareAcceleration
        ? " --enable-prefer-compositing-to-lcd-text --enable-features=CompositeBackgroundAttachmentFixed"
        : " --disable-gpu --disable-gpu-compositing --disable-gpu-rasterization");

    /// <summary>Движок этого профиля: у каждого профиля своя папка — входы одного профиля не видны другим.</summary>
    /// <param name="ready">Папка ещё готовится (профиль с паролем распаковывается): движок запускается после неё, страницы ждут.</param>
    public static EngineHost Open(ProfileInfo profile, string? folder = null, Task? ready = null, UnpackProgress? progress = null)
    {
        Close();
        folder ??= ProfileStore.PlainWebDir(profile);
        // Настройки расширений, перенесённые из другого браузера, — пока движок этого профиля не запущен.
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

    /// <summary>Все страницы профиля закрыты: движок завершится сам. Ждать его не надо — следующий профиль в другой папке.</summary>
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
    /// Закрывает движок и ждёт, пока он завершится и отпустит файлы (профилю с паролем после этого запечатывают рабочую папку).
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
    /// Браузер представляется сайтам без «Edg/» (WPF: WireAsync): иначе Google на главной предлагает «Выбирайте Chrome»,
    /// а часть сайтов ведёт себя как в Edge. Для вкладок, приложений и фоновых профилей.
    /// </summary>
    internal static void FixUserAgent(CoreWebView2 cw)
    {
        try { cw.Settings.UserAgent = EdgeToken.Replace(cw.Settings.UserAgent ?? "", ""); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static readonly Regex EdgeToken = new(@"\s+Edg/[\d.]+", RegexOptions.Compiled);
}
