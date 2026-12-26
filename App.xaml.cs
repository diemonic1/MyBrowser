using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

public partial class App : Application
{
    private static MainWindow? _main;
    private static EdgeController? _edge;
    private static bool _exiting, _switching;
    public static bool IsExiting => _exiting;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            Journal.Log(e.Exception);
            ErrorReports.Report(e.Exception);
            e.Handled = true;
        };
        // Ошибки фоновых потоков и забытых задач — тоже в журнал (иначе программа может пропасть без записи).
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            var ex = e.ExceptionObject as Exception ?? new Exception(e.ExceptionObject?.ToString());
            Journal.Log(ex);
            ErrorReports.Report(ex, fatal: e.IsTerminating);
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            Journal.Log(e.Exception);
            ErrorReports.Report(e.Exception);
            e.SetObserved();
        };
    }

    /// <summary>Окно браузера не создалось — сказать об этом своим окном и выйти (WPF: FailStart), а не пропасть молча.</summary>
    private static async Task FailStartAsync(string heading, string text)
    {
        try { await DialogWindow.RunAsync(d => d.Info(heading, text)); }
        catch (Exception ex) { Journal.Log(ex); }
        _exiting = true;
        try { Session.Close(); } catch { /* данных могло не быть */ }
        Current.Exit();
    }

    /// <summary>
    /// «--export / --import»: окно хода работы с мегабайтами и процентами (как в WPF-версии), сам перенос — в фоне; потом программа
    /// запускается заново и показывает итог (<see cref="Program.RunTransfer"/>).
    /// </summary>
    private static async Task RunTransferAsync(string command, string path)
    {
        var export = command == "--export";
        var title = export ? "Сохраняю все данные в архив" : "Загружаю данные из архива";
        var done = false;
        try
        {
            var window = await DialogWindow.OpenAsync();
            var (status, _) = window.Dialogs.Progress(title, "Жду, пока программа закроется…");
            var ui = DispatcherQueue.GetForCurrentThread();
            var lastPercent = -1;
            await Task.Run(() => Program.RunTransfer(command, path,
                text => ui.TryEnqueue(() => status.Text = text),
                (bytes, total) =>
                {
                    var percent = total > 0 ? (int)(bytes * 100 / total) : 100;
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    ui.TryEnqueue(() => status.Text = $"{bytes / (1024 * 1024):N0} из {total / (1024 * 1024):N0} МБ ({percent} %)");
                }));
            done = true;
            window.Close();
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            // Окно не открылось — перенос всё равно делается.
            if (!done) await Task.Run(() => Program.RunTransfer(command, path));
        }
        Current.Exit();
    }

    /// <summary>Установлен ли браузерный движок WebView2 Runtime.</summary>
    private static bool HasWebView2()
    {
        try { return !string.IsNullOrEmpty(Microsoft.Web.WebView2.Core.CoreWebView2Environment.GetAvailableBrowserVersionString()); }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return false;
        }
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        if (Program.Transfer is { } transfer)
        {
            await RunTransferAsync(transfer.Command, transfer.Path);
            return;
        }
        Program.Listen(DispatcherQueue.GetForCurrentThread(), () => _main?.BringToFront(), ExitApp, MainWindow.NewWindowFromLaunch, MainWindow.HandleLaunch);
        if (!HasWebView2())
        {
            await FailStartAsync("Не удалось запустить WebView2",
                "Нужен Microsoft Edge WebView2 Runtime — браузерный движок, на котором работают страницы. Установите его с сайта Microsoft " +
                "(«WebView2 Runtime», Evergreen) и запустите MyBrowser снова.\n\nПодробности — в errors.log.");
            return;
        }
        try
        {
            using (var me = System.Diagnostics.Process.GetCurrentProcess())
                OpenTrace.Begin("запуск программы", System.Diagnostics.Stopwatch.GetTimestamp() - (long)((DateTime.Now - me.StartTime).TotalSeconds * System.Diagnostics.Stopwatch.Frequency));
            OpenTrace.Step("интерфейс Windows App SDK готов");
            // Первый запуск после переезда с WPF-версии: резервная копия данных рядом с ними.
            await NextStore.EnsureBackupAsync();
            // Рабочие папки профилей с паролем, оставшиеся после падения, — запечатать до всего остального.
            // Потом — закончить прерванную установку или снятие пароля.
            await Task.Run(() =>
            {
                ProfileRecovery.SealOrphans();
                PasswordChange.SettleAll();
            });
            if (_exiting) return;
            OpenTrace.Step("прошлый сеанс проверен (резервная копия, незапечатанные папки)");
            Session.Load();
            OpenTrace.Step("настройки прочитаны");
            if (Session.Config.ErrorReports == true) ErrorReports.Allow(ErrorConsent.Version);
            Engine.HardwareAcceleration = Session.Ui.HardwareAcceleration;

            UiThread.Init();
            Engine.Died += () => _ = RecoverEngineAsync();
            Engine.PreparingChanged += () => { foreach (var w in MainWindow.All) try { w.UpdateLoading(); } catch (Exception ex) { Journal.Log(ex); } };
            // Данные профиля читаются, пока строится окно.
            var start = Session.StartProfile();
            var ready = start != null ? Session.PrepareAsync(start) : null;
            try { _main = new MainWindow(Session.Ui); }
            catch (Exception ex)
            {
                Journal.Log(ex);
                ErrorReports.Report(ex, fatal: true);
                await FailStartAsync("MyBrowser не смог запуститься", ex.Message + "\n\nПодробности — в errors.log в папке данных.");
                return;
            }
            OpenTrace.Step("окно построено");
            // «Запускаться свёрнутым в трей»: окно строится (страницам нужен хозяин), но на экран не выходит.
            // «--monitor N», «--window», «--window-per-monitor» и адреса показывают окно всё равно.
            if (MainWindow.StartsHidden) _main.ActivateHidden(); else _main.Activate();
            OpenTrace.Step(MainWindow.StartsHidden ? "окно создано скрытым (трей)" : "окно показано");
            MainWindow.TraceFrame("первый кадр окна нарисован");
            // Порядок запуска (docs/ARCHITECTURE.md, п. 62): вид окна, закладки, вкладки — первым кадром, всё остальное после него.
            if (start != null)
            {
                var prepared = await ready!;
                if (_exiting || _finishing) return;
                OpenProfile(start, ready: prepared);
            }
            _main.RevealWhenDrawn(front: MainWindow.All.Count == 1); // окон несколько — какое поверх, решил RestoreWindows
            await MainWindow.NextFrameAsync();
            if (_exiting || _finishing) return;
            MainWindow.ApplyLaunchArgsAfterStart(); // «--window …», адреса, «--window-per-monitor»
            // Панель у края строится до секунды в потоке интерфейса, а он нужен и странице (стартовую отдаёт сама программа), — поэтому после неё.
            // Нажали приложение или профиль раньше — дождутся (MainWindow.EdgeReadyAsync).
            await Task.WhenAny(MainWindow.FirstPageShown, Task.Delay(2500));
            await MainWindow.NextFrameAsync();
            OpenTrace.Step("строю панель у края экрана");
            if (_exiting || _finishing) return;
            _edge = new EdgeController(Session.Ui, url => (MainWindow.Focused ?? _main).OpenUrl(url), () => (MainWindow.Focused ?? _main).BringToFront());
            Downloads.OpenPopup = () => _edge?.OpenPopup ?? 0;
            Apps.Edge = _edge;
            MainWindow.SetEdge(_edge);
            if (Session.Profile != null) _edge.SetSites(Apps.All);
            OpenTrace.Step("панель у края экрана построена");
            SyncHub.Start();
            _ = IncognitoSession.CleanUp();
            IncognitoTemplates.Later(TimeSpan.FromSeconds(30)); // когда открытая страница, приложения и расширения уже запустились
            _ = Task.Run(() => ImageDrag.CleanUp(TimeSpan.Zero)); // картинки, которые перетаскивали в прошлый раз
            // Первый запуск: у готовых приложений — логотипы с их сайтов (как при добавлении из каталога).
            if (Session.FirstRun) foreach (var site in Apps.All.ToList()) _ = Apps.FetchIconAsync(site);
            // Уведомления других профилей — чуть позже, чтобы не замедлять запуск открытого.
            BackgroundProfiles.ParentWindow = () => MainWindow.Primary?.WindowHandle ?? 0;
            RefreshBackgroundLater(TimeSpan.FromSeconds(5));
            // Пункт «Новое окно» у значка на панели задач (ставится и после запуска движка — он ставит свой список).
            AppIdentity.SetJumpList();
            _ = Task.Run(DefaultBrowser.Refresh);
            AppIdentity.ReapplyJumpListLater(DispatcherQueue.GetForCurrentThread());
            // Файл настроек был испорчен и восстановлен — сказать, чтобы пропажа чего-то не была загадкой.
            if (Store.LoadProblem is { } problem)
                DispatcherQueue.GetForCurrentThread().TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = Notice.Info("Настройки восстановлены", problem));
            if (Session.ReadOnly)
                DispatcherQueue.GetForCurrentThread().TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _ = Notice.Info("Настройки не прочитались",
                    "Файл настроек занят другой программой (антивирус, синхронизация облака) или недоступен. Чтобы не затереть его, " +
                    "изменения за этот запуск не сохранятся. Выйдите из MyBrowser через трей и запустите снова.\n\nПодробности — в errors.log."));
            else if (Session.Config.ErrorReports == null) ErrorConsent.AskWhenVisible();
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            ErrorReports.Report(ex);
            _main?.RevealWhenDrawn(); // окно не должно остаться невидимым
        }
    }

    /// <summary>Фоновые профили — после открытой страницы, приложений и расширений открытого профиля (не дольше 15 с).</summary>
    private static async void RefreshBackgroundLater(TimeSpan atLeast = default)
    {
        try
        {
            await Task.WhenAll(Task.Delay(atLeast), Task.WhenAny(MainWindow.RestLoaded, Task.Delay(TimeSpan.FromSeconds(15))));
            BackgroundProfiles.Refresh(); // сама увидит, если профиль снова меняют или программа выходит
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Окна-вопросы — в окне браузера, с которым сейчас работают.</summary>
    private static DialogHost Dialogs => (MainWindow.FocusedAny ?? _main!).Dialogs;

    /// <summary>Профиль с паролем, открытый в окнах как основной.</summary>
    private static OpenedVault? _sealed;

    /// <summary>Открывает профиль: его данные, свой движок, приложения на панелях и вкладки.</summary>
    private static void OpenProfile(ProfileInfo profile, VaultFiles? files = null, WorkFolder? work = null, Session.Prepared? ready = null)
    {
        using var instantly = Motion.Instantly(); // весь новый вид — одним кадром
        OpenTrace.Step($"открываю профиль: основной — {(profile.IsDefault ? "да" : "нет")}, с паролем — {(profile.HasPassword ? "да" : "нет")}");
        // Ошибки, пока открыт профиль с паролем, пишутся в его зашифрованные файлы, а не в общий журнал, и не отправляются.
        PrivateJournal.Opened(files);
        Session.Open(profile, files, ready);
        OpenTrace.Step($"данные профиля прочитаны: вкладок {Session.Data.Tabs.Count}, окон {Session.Data.Windows.Count}, приложений {Session.Data.Sites.Count}");
        TabContext.OpenProfile(profile, Session.Files!, Engine.Open(profile, work?.Path, work?.Unpacked, work?.Progress));
        Apps.Load(TabContext.Open, Session.Data.Sites);
        _main!.OpenProfile(profile, Apps.All, ready?.Frames ?? SavedFrames.None);
        _edge?.SetSites(Apps.All); // при запуске панель строится позже и берёт приложения сама
        OpenTrace.Step("приложения, закладки и вкладки построены");
        MainWindow.TraceFrame("кадр с вкладками нарисован");
        MainWindow.RestoreWindows();
        MainWindow.ProfileChangedInIncognito();
        SyncHub.ProfileChanged(profile.Id);
    }

    /// <summary>
    /// Открывает профиль: без пароля — из его папок, с паролем — из расшифрованных файлов <paramref name="files"/> (их прочитали заранее);
    /// его движок распаковывается в фоне, страницы ждут. Прежний профиль уже закрыт.
    /// </summary>
    /// <param name="ready">Прочитанное заранее (<see cref="Session.PrepareAsync"/>). Есть — профиль открывается без единого ожидания: прежний
    /// интерфейс сменяется новым за один кадр.</param>
    /// <param name="live">Профиль с паролем уже расшифрован — был открыт вкладками (<see cref="OtherProfiles.Take"/>): дальше за него отвечает окно.</param>
    private static async Task<bool> OpenAnyAsync(ProfileInfo p, byte[]? key, VaultFiles? files = null, Session.Prepared? ready = null, OpenedVault? live = null)
    {
        var opened = live;
        if (live != null) (_sealed, files) = (live, live.Files); // до первого ожидания: выход его не пропустит
        try
        {
            OtherProfiles.Release(p.Id); // его файлы дальше ведёт Session
            if (!p.HasPassword)
            {
                if (ready == null)
                {
                    var switching = _switching;
                    _switching = true; // профиля сейчас нет: пока читаем, другой никто не откроет
                    try { ready = await Session.PrepareAsync(p); }
                    finally { _switching = switching; }
                    if (_exiting) return false;
                }
                OpenProfile(p, ready: ready);
                return true;
            }
            if (key == null) return false;
            files ??= await ProfileSealing.OpenFilesAsync(p, key);
            if (files == null) return false;
            ready ??= await Session.PrepareAsync(p, files);
            if (_exiting)
            {
                if (opened == null) await Task.Run(files.Close); // уже расшифрованный запечатает сам выход
                return false;
            }
            // Отсюда и до конца — без ожиданий: рабочая папка заводится только вместе с открытым профилем, и выход её не пропустит.
            _sealed = opened ??= OpenedVault.Open(p, files, key);
            SyncHub.SetKey(p.Id, key);
            opened.ForgetKey(); // дальше ключ нужен только синхронизации
            OpenProfile(p, files, opened.Work, ready);
            WatchUnpack(opened);
            return true;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (opened != null && _sealed == opened) await CloseCurrentAsync();
            else if (opened == null && files != null) await Task.Run(files.Close);
            return false;
        }
    }

    /// <summary>Интерфейс профиля уже открыт, а папка движка распаковывается: не вышло — в профиле оставаться нельзя, открывается основной.</summary>
    private static async void WatchUnpack(OpenedVault opened)
    {
        try
        {
            try
            {
                await opened.Work.Unpacked;
                if (_sealed == opened && !_exiting && opened.TellRecovered())
                    await SayRecovered(opened.Profile);
                return;
            }
            catch (OperationCanceledException) { return; } // из профиля уже ушли
            catch (Exception ex) { PrivateJournal.LogGeneral("Данные сайтов профиля с паролем не распаковались", ex); }
            OpenTrace.Step("движок не распаковался");
            while (_switching && !_exiting) await Task.Delay(100); // профиль ещё открывается или его как раз закрывают
            if (_exiting || _finishing || _sealed != opened) return;
            await Track(ReturnToMainAsync(opened.Profile));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Закрывает профиль, чей движок не распаковался (в его архив ничего не пишется), и открывает основной.</summary>
    private static async Task ReturnToMainAsync(ProfileInfo failed)
    {
        _switching = true;
        OpenTrace.Begin("возврат на основной: движок не распаковался");
        try
        {
            await CloseCurrentAsync();
            if (_exiting) return;
            var main = Session.Config.Profiles.First(p => p.IsDefault);
            await BackgroundProfiles.StopAsync(main.Id);
            if (_exiting) return;
            if (!await OpenAnyAsync(main, null)) { _switching = false; ExitApp(); return; }
            Session.SaveSoon();
            _ = Dialogs.Info("Профиль не открылся", NotOpenedText(failed));
        }
        finally { _switching = false; }
        RefreshBackgroundLater();
    }

    internal static Task SayRecovered(ProfileInfo p) =>
        Dialogs.Info("Профиль «" + p.Name + "»", "В прошлый раз браузер закрылся с ошибкой, когда был открыт этот профиль. Данные того сеанса восстановлены.");

    internal static Task SayNotOpened(ProfileInfo p) => Dialogs.Info("Профиль не открылся", NotOpenedText(p));

    private static string NotOpenedText(ProfileInfo p) => ProfileSealing.SealFailed(p.Id) || ProfileRecovery.HasLeftovers(p.Id)
        ? "Данные прошлого сеанса профиля «" + p.Name + "» ещё заняты браузерным движком и не зашифровались. " +
          "Они не потеряны: перезапустите программу — она зашифрует их сама, и профиль откроется."
        : "Не удалось открыть профиль «" + p.Name + "»." + (p.HasPassword ? " Его зашифрованные данные не изменились." : "") + "\n\nПодробности — в errors.log.";

    /// <summary>
    /// Закрывает открытый профиль: данные сохраняются, страницы закрываются. У профиля с паролем остальное идёт в фоне
    /// (<see cref="ProfileSealing.Start"/>): дождаться движка, дописать хранилище, запечатать рабочую папку.
    /// </summary>
    private static async Task CloseCurrentAsync(bool waitEngine = false)
    {
        await PrepareCloseAsync();
        if (CloseNow(waitEngine) is not { } engineGone) return;
        await engineGone;
        if (waitEngine) await Task.Run(() => SaveQueue.Flush());
        await Task.Yield(); // отложенные действия закрытых страниц выполнятся, пока профиль закрыт, а не в следующем
    }

    /// <summary>Всё, чего надо дождаться перед закрытием профиля; он ещё открыт и на экране.</summary>
    private static async Task PrepareCloseAsync()
    {
        await SyncHub.PauseAsync();
        if (_sealed != null) await Engine.SettleAsync();
        // Уже отложенные действия страниц — пока их профиль открыт. Те, что появятся при закрытии, проверяют, жива ли страница.
        var idle = new TaskCompletionSource();
        if (Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread()
            .TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, idle.SetResult)) await Task.WhenAny(idle.Task, Task.Delay(100));
        OpenTrace.Step("закрытие прежнего: синхронизация остановлена");
    }

    /// <summary>
    /// Закрывает профиль без ожиданий: его закрывает кто-то один (смена профиля или выход), второй увидит, что закрывать нечего, — null.
    /// Экран не перерисуется, пока вызвавший не отдаст поток, поэтому новый профиль, открытый сразу следом, сменяет прежний за один кадр.
    /// </summary>
    /// <returns>Завершение движка, если <paramref name="waitEngine"/>. У профиля с паролем его ждёт запечатывание (<see cref="ProfileSealing"/>).</returns>
    private static Task? CloseNow(bool waitEngine = false)
    {
        var (old, leaving) = (Session.Profile, _sealed);
        _sealed = null;
        if (old == null && leaving == null) return null;
        using var instantly = Motion.Instantly();
        SyncHub.ForgetKeys();
        if (leaving != null) PrivateJournal.Closing(leaving.Files);
        // Ошибка на одном шаге не отменяет остальных: папка движка должна быть запечатана в любом случае.
        void Do(Action step) { try { step(); } catch (Exception ex) { Journal.Log(ex); } }
        Do(Session.Close); // вкладки всех окон сохранены — дополнительные окна закрываются (как в WPF-версии)
        TabContext.CloseProfile(forEdit: waitEngine); // движок ждут только ради смены пароля
        Do(MainWindow.ProfileIsClosing);
        Do(() => MainWindow.CloseSecondaries(MainWindow.SwitchMonitor));
        Do(() => _edge?.SetSites([]));
        Do(() => _main!.CloseProfile());
        Do(MainWindow.ProfileChangedInIncognito); // окна инкогнито остаются, но закладки, приложения и табло закрытого профиля — нет
        if (old != null) Do(() => SyncHub.ProfileChanged(old.Id));
        OpenTrace.Step("закрытие прежнего: данные сохранены, страницы закрыты");
        if (leaving != null) ProfileSealing.Start(leaving, EngineGoneAsync(leaving));
        else if (waitEngine) return Engine.CloseAndWaitAsync();
        else Engine.Close();
        return Task.CompletedTask;
    }

    /// <summary>Движок открытого профиля с паролем завершается; окно могло и не успеть его принять — тогда это движок его вкладок.</summary>
    private static Task EngineGoneAsync(OpenedVault vault)
    {
        try { Engine.Close(); }
        catch (Exception ex) { Journal.Log(ex); } // запечатать папку надо в любом случае
        return EngineHosts.ExitedAsync(vault.Work.Path, 30);
    }

    /// <summary>Когда нажали «Открыть» с последним паролем и сколько он проверялся — отсюда считается время открытия (OpenTrace).</summary>
    private static (long From, TimeSpan Took) _passwordAccepted;

    /// <summary>Спрашивает пароль профиля; возвращает закрытый ключ (затереть после использования) или null.</summary>
    public static async Task<byte[]?> AskKeyAsync(ProfileInfo p, string heading, string hint)
    {
        if (_main == null) return null;
        byte[]? key = null;
        var password = await Dialogs.AskPassword(heading, hint,
            pw =>
            {
                var from = System.Diagnostics.Stopwatch.GetTimestamp();
                key = ProfileVault.Unlock(p.Crypto!, pw);
                _passwordAccepted = (from, System.Diagnostics.Stopwatch.GetElapsedTime(from));
                return key == null ? "Неверный пароль." : null;
            });
        return password == null ? null : key;
    }

    /// <summary>
    /// Переключение профиля (с паролем — после ввода пароля): данные открытого сохраняются, его страницы закрываются,
    /// открывается новый — со своим движком, приложениями и вкладками. Окно, панели и настройки интерфейса остаются.
    /// </summary>
    public static Task SwitchProfileAsync(ProfileInfo target) => target == Session.Profile ? Task.CompletedTask : OpenInsteadAsync(target);

    /// <summary>Когда движок падал (последние разы) — чтобы не открывать профиль без конца, если он падает сразу.</summary>
    private static readonly List<DateTime> EngineDeaths = new();

    /// <summary>
    /// Движок упал: страницы остались серыми и сами не оживут. Профиль открывается заново — вкладки и приложения возвращаются.
    /// </summary>
    private static async Task RecoverEngineAsync()
    {
        // Идёт короткая работа (расшифровка другого профиля) — после неё; профиль за это время сменили — восстанавливать нечего.
        var dead = TabContext.Open;
        while (_switching && !_exiting) await Task.Delay(200);
        if (TabContext.Open != dead || dead.IsClosed) return;
        if (_exiting || _finishing || _main == null || Session.Profile is not { } profile) return;
        EngineDeaths.RemoveAll(t => DateTime.UtcNow - t > TimeSpan.FromMinutes(5));
        EngineDeaths.Add(DateTime.UtcNow);
        if (EngineDeaths.Count > 3)
        {
            await Dialogs.Info("Браузерный движок не работает", "Он несколько раз подряд завершился с ошибкой. Выйдите из MyBrowser через трей и запустите снова.\n\nПодробности — в errors.log.");
            return;
        }
        await OpenInsteadAsync(profile);
    }

    /// <summary>Закрывает открытый профиль и открывает <paramref name="target"/> (тот же самый — после падения движка).</summary>
    private static async Task OpenInsteadAsync(ProfileInfo target)
    {
        if (_edge == null) await MainWindow.EdgeReadyAsync(); // первая секунда запуска: окно уже видно, а панель у края ещё строится
        if (_switching || _exiting || _main == null || _edge == null) return;
        var again = target == Session.Profile;
        if (!again && !await MainWindow.MayLeaveProfileAsync()) return;
        byte[]? key = null;
        if (target.HasPassword)
        {
            // Открыт вкладками — пароль уже вводили.
            key = OtherProfiles.CopyKey(target.Id);
            if (key != null) _passwordAccepted = (System.Diagnostics.Stopwatch.GetTimestamp(), TimeSpan.Zero);
            else key = await AskKeyAsync(target, "Профиль «" + target.Name + "»", again
                ? "Браузерный движок завершился с ошибкой. Введите пароль, чтобы открыть профиль снова." : "Введите пароль профиля.");
            if (key == null)
            {
                if (!again) return;
                target = Session.Config.Profiles.First(p => p.IsDefault); // страницы этого профиля уже мертвы — остаться в нём нельзя
            }
        }
        if (_switching || _exiting || !Session.Config.Profiles.Contains(target)) // пока вводили пароль (профиль могли и удалить)
        {
            if (key != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            return;
        }
        _switching = true;
        if (key != null)
        {
            OpenTrace.Begin("смена профиля: на профиль с паролем", _passwordAccepted.From);
            OpenTrace.Step($"окно пароля закрыто (сама проверка пароля — {_passwordAccepted.Took.TotalMilliseconds:0} мс)");
        }
        else OpenTrace.Begin(target.IsDefault ? "смена профиля: на основной" : "смена профиля: на другой без пароля");
        // Профиль откроется на том мониторе, где его выбрали. Движок упал — окна возвращаются на свои места.
        MainWindow.SwitchMonitor = again ? null : MainWindow.FocusedMonitor();
        await Track(SwitchAsync(target, key, again));
        RefreshBackgroundLater(); // прежний профиль (если у него включено) продолжает присылать уведомления в фоне
    }

    /// <summary>Идущая смена профиля: выход дожидается, пока она остановится (она сама видит <see cref="_exiting"/>).</summary>
    private static Task? _switch;

    private static async Task Track(Task work)
    {
        _switch = work;
        try { await work; }
        catch (Exception ex) { Journal.Log(ex); }
        finally { if (_switch == work) _switch = null; }
    }

    private static async Task SwitchAsync(ProfileInfo target, byte[]? key, bool again)
    {
        VaultFiles? files = null;
        Session.Prepared? ready = null;
        OpenedVault? live = null;
        TabContext? tabs = null;
        try
        {
            _main!.ShowProfileBadge(target); // отклик сразу
            var failed = false;
            if (!again)
            {
                // Всё, чего надо ждать, — пока прежний профиль ещё на экране: между ним и новым не остаётся пустого окна.
                // Профиль работал в фоне — его страницы закрываются, история уведомлений записана; движок открытия его дождётся.
                await BackgroundProfiles.StopAsync(target.Id);
                // Его вкладки в этих окнах ещё видны, но файлы уже не их; у профиля с паролем переходят и рабочая папка, и ключ.
                (live, tabs) = OtherProfiles.Take(target.Id);
                if (live != null) OpenTrace.Step("профиль с паролем уже расшифрован: был открыт вкладкой");
                else if (key != null && !_exiting)
                {
                    files = await ProfileSealing.OpenFilesAsync(target, key);
                    failed = files == null;
                    OpenTrace.Step(failed ? "data.vault не прочитан" : "data.vault прочитан");
                }
                if (_exiting) return;
                if (!failed)
                {
                    await SyncHub.PauseAsync(); // данные нового профиля читаются заранее — никто не должен менять их следом
                    ready = await Session.PrepareAsync(target, live?.Files ?? files);
                    OpenTrace.Step("данные нового профиля прочитаны заранее, прежний ещё на экране");
                }
                if (_exiting) return;
                if (Session.Profile != null)
                {
                    await PrepareCloseAsync();
                    if (_exiting) return;
                    CloseNow(); // отсюда и до готового нового интерфейса — без ожиданий: пустое окно на экран не попадает
                }
            }
            else if (Session.Profile != null) await CloseCurrentAsync();
            if (_exiting) return;
            if (again) await BackgroundProfiles.StopAsync(target.Id);
            OpenTrace.Step("прежний профиль закрыт");
            var (mine, given) = (files, live);
            (files, live) = (null, null); // дальше за них отвечает открытый профиль
            if (failed || !await OpenAnyAsync(target, key, mine, ready, given))
            {
                if (_exiting) return;
                OpenTrace.Step("профиль не открылся");
                var main = Session.Config.Profiles.First(p => p.IsDefault);
                if (target.IsDefault || !await OpenAnyAsync(main, null)) { _switching = false; ExitApp(); return; }
                _ = Dialogs.Info("Профиль не открылся", NotOpenedText(target));
            }
            Session.SaveSoon();
        }
        finally
        {
            // Открыть не успели (выход): в файлах может быть незаписанное с прошлого сеанса.
            if (files is { } unused) await Task.Run(unused.Close);
            if (live != null)
            {
                if (tabs != null) MainWindow.CloseTabsOf(tabs); // пока они живы, движок не завершится
                ProfileSealing.Start(live, EngineHosts.ExitedAsync(live.Work.Path, 30));
            }
            if (key != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            _switching = false;
            MainWindow.SwitchMonitor = null;
        }
    }

    /// <summary>Профиль меняется, или ему меняют пароль, или его удаляют: другой сейчас не открыть.</summary>
    public static bool IsSwitching => _switching;

    /// <summary>Идёт то, что нельзя бросить на середине: выход ждёт дольше, чем смену профиля.</summary>
    private static bool _mustFinish;

    /// <summary>
    /// Установка и снятие пароля, удаление профиля: пока идёт <paramref name="work"/>, никакой профиль не откроется, а выход дождётся конца
    /// (вопросов внутри не задавать). false — уже идёт что-то другое или программа закрывается, <paramref name="work"/> не начато.
    /// </summary>
    public static async Task<bool> RunAloneAsync(Func<Task> work)
    {
        if (_switching || _exiting || _finishing) return false;
        _switching = _mustFinish = true;
        try { await Track(work()); }
        finally { _switching = _mustFinish = false; }
        return true;
    }

    /// <summary>Открыть профиль после смены пароля (<paramref name="key"/> — у профиля с паролем).</summary>
    public static Task<bool> ReopenAsync(ProfileInfo p, byte[]? key) => OpenAnyAsync(p, key);

    public static Task CloseProfileForEditAsync() => CloseCurrentAsync(waitEngine: true);

    /// <summary>Штатный выход: сохранить вкладки и настройки, закрыть страницы (движок дописывает данные) и все окна.</summary>
    public static void ExitApp()
    {
        if (_exiting || _finishing) return;
        if (!_switching && SyncHub.CanFinish)
        {
            _finishing = true;
            _ = SyncAndExitAsync();
        }
        else Exit();
    }

    private static bool _finishing;

    /// <summary>Окна прячутся сразу, а программа ещё до 6 секунд отправляет в облако вкладки и всё, что не ушло.</summary>
    private static async Task SyncAndExitAsync()
    {
        try
        {
            Session.Save(); // места окон запоминаются, пока окна видны
            MainWindow.HideAll();
            MainWindow.MuteAll();
            await SyncHub.FinishAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        Exit();
    }

    private static void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        // Только что ушли из профиля с паролем — его папка ещё шифруется: выход ждёт этого (иначе «закрылся с ошибкой» и потеря недописанного).
        // Профиль как раз меняется — сначала смена остановится.
        if (OpenedVault.All.Count > 0 || ProfileSealing.Used || _switch != null || VaultFiles.HasPending)
            _ = ExitSealedAsync();
        else if (IncognitoSession.IsUsed) _ = ExitIncognitoAsync();
        else ExitNow();
    }

    /// <summary>Выход при открытом инкогнито: окна спрятаны, а его папка удаляется сейчас, а не при следующем запуске.</summary>
    private static async Task ExitIncognitoAsync()
    {
        try
        {
            Session.Save(); // места окон запоминаются, пока окна видны
            MainWindow.HideAll();
            await MainWindow.EndIncognitoAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        ExitNow();
    }

    /// <summary>Выход при открытом профиле с паролем: окно прячется, профиль закрывается и запечатывается, потом выход.</summary>
    private static async Task ExitSealedAsync()
    {
        try
        {
            try { SyncHub.Stop(); } catch (Exception ex) { Journal.Log(ex); }
            try { BackgroundProfiles.CloseAll(); } catch (Exception ex) { Journal.Log(ex); }
            MainWindow.HideAll();
            // Не дождались — тоже не страшно: прерванную смену пароля закончит следующий запуск (PasswordChange.SettleAll).
            if (_switch is { } changing) await Task.WhenAny(changing, Task.Delay(_mustFinish ? TimeSpan.FromMinutes(10) : TimeSpan.FromSeconds(45)));
            OtherProfiles.CloseAll(); // идущие загрузки профили с паролем открытыми больше не держат
            await CloseCurrentAsync();
            await MainWindow.EndIncognitoAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        // Что бы ни случилось выше, каждый расшифрованный профиль запечатывается: и тот, чьи вкладки почему-то не закрылись.
        try
        {
            foreach (var vault in OpenedVault.All) ProfileSealing.Start(vault, EngineHosts.ExitedAsync(vault.Work.Path, 30));
            foreach (var id in ProfileSealing.PendingIds) await ProfileSealing.WaitAsync(id);
        }
        catch (Exception ex) { Journal.Log(ex); }
        try
        {
            await Task.Run(() =>
            {
                VaultFiles.FlushPending();
                SaveQueue.Flush();
            });
            await AskUnsavedAsync();
        }
        catch (Exception ex) { Journal.Log(ex); }
        ExitNow();
    }

    /// <summary>
    /// Данные закрытого профиля с паролем так и не записались (нет места): они только в памяти и с выходом пропадут — решает пользователь.
    /// Запись тем временем повторяется сама (VaultFiles); получилось — окно закрывается. Не отвечают 3 минуты — выходим: выход не висит вечно.
    /// Завершение Windows окно не держит: программа на него не возражает.
    /// </summary>
    private static async Task AskUnsavedAsync()
    {
        while (VaultFiles.HasPending)
        {
            var opening = DialogWindow.OpenAsync();
            if (await Task.WhenAny(opening, Task.Delay(TimeSpan.FromSeconds(15))) != opening) break;
            var window = await opening;
            var exit = false;
            try
            {
                var question = window.Dialogs.Ask("Данные профиля не сохранились",
                    "Не удалось записать на диск вкладки, закладки и историю последнего сеанса профиля с паролем. Скорее всего, на диске нет места.\n\n" +
                    "Освободите место и нажмите «Повторить». Если выйти сейчас, эти изменения пропадут, останется то, что было записано раньше.", 460,
                    "Повторить", "Выйти всё равно");
                var until = DateTime.UtcNow + TimeSpan.FromMinutes(3);
                while (!question.IsCompleted && VaultFiles.HasPending && DateTime.UtcNow < until) await Task.WhenAny(question, Task.Delay(500));
                exit = question.IsCompleted ? await question == 1 : VaultFiles.HasPending;
            }
            finally { window.Close(); }
            if (exit) break;
            await Task.Run(VaultFiles.FlushPending);
        }
        if (VaultFiles.HasPending) Journal.LogGeneral("Выход: данные последнего сеанса профиля с паролем не записались на диск и потеряны");
    }

    private static void ExitNow()
    {
        try { SyncHub.Stop(); }
        catch (Exception ex) { Journal.Log(ex); }
        try { BackgroundProfiles.CloseAll(); }
        catch (Exception ex) { Journal.Log(ex); }
        Session.Close();
        TabContext.CloseProfile();
        OtherProfiles.CloseAll();
        Hint.Close();
        try { _edge?.Dispose(); }
        catch (Exception ex) { Journal.Log(ex); }
        try { MainWindow.ShutdownAll(); }
        catch (Exception ex) { Journal.Log(ex); }
        EngineHosts.CloseWindows();
        SaveQueue.Flush();
        OpenTrace.Flush();
        Current.Exit();
    }
}
