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
            await Task.Run(ProfileRecovery.SealOrphans);
            if (_exiting) return;
            OpenTrace.Step("прошлый сеанс проверен (резервная копия, незапечатанные папки)");
            Session.Load();
            OpenTrace.Step("настройки прочитаны");
            if (Session.Config.ErrorReports == true) ErrorReports.Allow(ErrorConsent.Version);
            Engine.HardwareAcceleration = Session.Ui.HardwareAcceleration;

            UiThread.Init();
            Engine.Died += () => _ = RecoverEngineAsync();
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
            _edge = new EdgeController(Session.Ui, url => (MainWindow.Focused ?? _main).OpenUrl(url), () => (MainWindow.Focused ?? _main).BringToFront());
            Downloads.OpenPopup = () => _edge?.OpenPopup ?? 0;
            Apps.Edge = _edge;
            MainWindow.SetEdge(_edge);
            if (Session.StartProfile() is { } profile) OpenProfile(profile);
            SyncHub.Start();
            _ = Task.Run(() => ImageDrag.CleanUp(TimeSpan.Zero)); // картинки, которые перетаскивали в прошлый раз
            // Первый запуск: у готовых приложений — логотипы с их сайтов (как при добавлении из каталога).
            if (Session.FirstRun) foreach (var site in Apps.All.ToList()) _ = Apps.FetchIconAsync(site);
            // Уведомления других профилей — чуть позже, чтобы не замедлять запуск открытого.
            BackgroundProfiles.ParentWindow = () => MainWindow.Primary?.WindowHandle ?? 0;
            _ = Task.Delay(TimeSpan.FromSeconds(5)).ContinueWith(_ => UiThread.Post(BackgroundProfiles.Refresh));
            MainWindow.ApplyLaunchArgsAfterStart(); // «--window …», адреса, «--window-per-monitor»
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
        }
    }

    /// <summary>Окна-вопросы — в окне браузера, с которым сейчас работают.</summary>
    private static DialogHost Dialogs => (MainWindow.Focused ?? _main!).Dialogs;

    /// <summary>Рабочая папка движка открытого профиля с паролем.</summary>
    private static string? _workFolder;

    /// <summary>Открывает профиль: его данные, свой движок, приложения на панелях и вкладки.</summary>
    private static void OpenProfile(ProfileInfo profile, ProfileFiles? files = null, string? webFolder = null)
    {
        OpenTrace.Step($"открываю профиль: основной — {(profile.IsDefault ? "да" : "нет")}, с паролем — {(profile.HasPassword ? "да" : "нет")}");
        ErrorReports.Paused = files is VaultFiles;
        Session.Open(profile, files);
        OpenTrace.Step($"данные профиля прочитаны: вкладок {Session.Data.Tabs.Count}, окон {Session.Data.Windows.Count}, приложений {Session.Data.Sites.Count}");
        // Ошибки, пока открыт профиль с паролем, пишутся в его зашифрованные файлы, а не в общий журнал.
        Journal.Sink = Session.Files is VaultFiles vault
            ? text => { try { vault.AppendLog("errors.log", text); } catch { /* журнал не критичен */ } }
            : null;
        Engine.Open(profile, webFolder);
        Apps.Load(Session.Files!, Session.Data.Sites);
        _main!.OpenProfile(profile, Apps.All);
        _edge!.SetSites(Apps.All);
        OpenTrace.Step("приложения, закладки и вкладки построены");
        MainWindow.TraceFrame("кадр с вкладками нарисован");
        MainWindow.RestoreWindows();
        SyncHub.ProfileChanged(profile.Id);
    }

    /// <summary>Открывает профиль: без пароля — из его папок, с паролем — распаковав запечатанное закрытым ключом.</summary>
    private static async Task<bool> OpenAnyAsync(ProfileInfo p, byte[]? key)
    {
        try
        {
            if (!p.HasPassword)
            {
                OpenProfile(p);
                return true;
            }
            if (key == null) return false;
            // Прошлый сеанс не запечатался — сначала он, иначе откроется старая копия.
            if (!await ProfileSealing.EnsureAsync(p)) return false;
            OpenTrace.Step("прошлый сеанс запечатан — можно распаковывать");
            if (await ProfileSealing.UnsealAsync(p, key) is not var (files, work, recovered)) return false;
            _workFolder = work;
            ProfileRecovery.StartGuard(work);
            SyncHub.SetKey(p.Id, key);
            try { OpenProfile(p, files, work); }
            catch
            {
                SyncHub.ForgetKeys();
                await Task.Run(files.Close);
                ProfileSealing.Start(p, work);
                _workFolder = null;
                throw;
            }
            if (recovered)
                _ = Dialogs.Info("Профиль «" + p.Name + "»", "В прошлый раз браузер закрылся с ошибкой, когда был открыт этот профиль. Данные того сеанса восстановлены.");
            return true;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return false;
        }
    }

    /// <summary>
    /// Закрывает открытый профиль: данные сохраняются, страницы закрываются. У профиля с паролем ждёт, пока движок
    /// отпустит файлы, дописывает зашифрованное хранилище и запечатывает рабочую папку (в фоне).
    /// </summary>
    private static async Task CloseCurrentAsync(bool waitEngine = false)
    {
        var old = Session.Profile;
        var files = Session.Files;
        await SyncHub.PauseAsync();
        OpenTrace.Step("закрытие прежнего: синхронизация остановлена");
        SyncHub.ForgetKeys();
        Session.Close(); // вкладки всех окон сохранены — дополнительные окна закрываются (как в WPF-версии)
        MainWindow.CloseSecondaries(MainWindow.SwitchMonitor);
        _edge!.SetSites([]);
        _main!.CloseProfile();
        if (old != null) SyncHub.ProfileChanged(old.Id);
        OpenTrace.Step("закрытие прежнего: данные сохранены, страницы закрыты");
        if (old is not { HasPassword: true } && !waitEngine)
        {
            Engine.Close();
            await Task.Yield();
            return;
        }
        await Engine.CloseAndWaitAsync();
        OpenTrace.Step("закрытие прежнего: движок завершился");
        Journal.Sink = null;
        // Шифрование и запись — в фоне. Не записалось — данные не теряются: VaultFiles держит их и повторяет запись.
        if (files is VaultFiles vault) await Task.Run(vault.Close);
        await Task.Run(() => SaveQueue.Flush());
        OpenTrace.Step("закрытие прежнего: хранилище записано");
        if (_workFolder != null) ProfileSealing.Start(old!, _workFolder);
        _workFolder = null;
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
        if (_switching || _exiting || _main == null || Session.Profile is not { } profile) return;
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
        if (_switching || _exiting || _main == null || _edge == null) return;
        var again = target == Session.Profile;
        byte[]? key = null;
        if (target.HasPassword)
        {
            key = await AskKeyAsync(target, "Профиль «" + target.Name + "»", again
                ? "Браузерный движок завершился с ошибкой. Введите пароль, чтобы открыть профиль снова." : "Введите пароль профиля.");
            if (key == null)
            {
                if (!again) return;
                target = Session.Config.Profiles.First(p => p.IsDefault); // страницы этого профиля уже мертвы — остаться в нём нельзя
            }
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
        try
        {
            _main.ShowProfileBadge(target); // отклик сразу, пока закрываются страницы
            if (Session.Profile != null) await CloseCurrentAsync();
            if (_exiting) return;
            // Профиль работал в фоне — его страницы закрываются, история уведомлений записана; движок открытия его дождётся.
            await BackgroundProfiles.StopAsync(target.Id);
            OpenTrace.Step("прежний профиль закрыт");
            if (!await OpenAnyAsync(target, key))
            {
                OpenTrace.Step("профиль не открылся");
                await Dialogs.Info("Профиль не открылся", ProfileSealing.SealFailed(target.Id)
                    ? "Данные прошлого сеанса профиля «" + target.Name + "» ещё заняты браузерным движком и не зашифровались. " +
                      "Они не потеряны: перезапустите программу — она зашифрует их сама, и профиль откроется. Пока открываю основной."
                    : "Не удалось открыть профиль «" + target.Name + "». Открываю основной.\n\nПодробности — в errors.log.");
                var main = Session.Config.Profiles.First(p => p.IsDefault);
                if (target.IsDefault || !await OpenAnyAsync(main, null)) { ExitApp(); return; }
            }
            Session.SaveSoon();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally
        {
            if (key != null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(key);
            _switching = false;
            MainWindow.SwitchMonitor = null;
        }
        BackgroundProfiles.Refresh(); // прежний профиль (если у него включено) продолжает присылать уведомления в фоне
    }

    /// <summary>
    /// Профилю меняют пароль (задают или снимают): он на время закрывается и открывается заново. Возвращает, был ли он открыт.
    /// </summary>
    public static bool IsSwitching => _switching;

    public static void SetSwitching(bool on) => _switching = on;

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
        if (Session.Profile is { HasPassword: true } || ProfileSealing.PendingIds.Any())
            _ = ExitSealedAsync();
        else ExitNow();
    }

    /// <summary>Выход при открытом профиле с паролем: окно прячется, профиль закрывается и запечатывается, потом выход.</summary>
    private static async Task ExitSealedAsync()
    {
        try
        {
            try { SyncHub.Stop(); } catch (Exception ex) { Journal.Log(ex); }
            try { BackgroundProfiles.CloseAll(); } catch (Exception ex) { Journal.Log(ex); }
            MainWindow.HideAll();
            await CloseCurrentAsync();
            foreach (var id in ProfileSealing.PendingIds) await ProfileSealing.WaitAsync(id);
            await Task.Run(() =>
            {
                VaultFiles.FlushPending();
                SaveQueue.Flush();
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
        ExitNow();
    }

    private static void ExitNow()
    {
        try { SyncHub.Stop(); }
        catch (Exception ex) { Journal.Log(ex); }
        try { BackgroundProfiles.CloseAll(); }
        catch (Exception ex) { Journal.Log(ex); }
        Session.Close();
        Hint.Close();
        try { _edge?.Dispose(); }
        catch (Exception ex) { Journal.Log(ex); }
        try { MainWindow.ShutdownAll(); }
        catch (Exception ex) { Journal.Log(ex); }
        EngineWindows.CloseAll();
        SaveQueue.Flush();
        OpenTrace.Flush();
        Current.Exit();
    }
}
