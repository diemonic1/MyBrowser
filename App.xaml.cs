using System.IO;
using System.IO.Pipes;
using System.Windows;
using System.Windows.Shell;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Запуск программы. Работает только одна копия: повторный запуск показывает уже открытое окно,
/// а <c>MyBrowser.exe --exit</c> штатно закрывает запущенную копию (так её закрывают перед пересборкой —
/// принудительное закрытие теряет несохранённые данные сайтов, и из аккаунтов выкидывает).
/// Все аргументы запуска описаны в начале MainWindow.Windows.cs.
/// </summary>
public partial class App : Application
{
    private const string MutexName = @"Local\MyBrowser.SingleInstance";
    private const string ShowEventName = @"Local\MyBrowser.Show";
    private const string ExitEventName = @"Local\MyBrowser.Exit";

    private Mutex? _single;
    private EventWaitHandle? _showEvent;
    private EventWaitHandle? _exitEvent;

    public App()
    {
        // Ошибка в интерфейсе не должна ронять всё приложение: пишем её в журнал и продолжаем работу.
        DispatcherUnhandledException += (_, e) =>
        {
            Log(e.Exception);
            e.Handled = true;
            // Окно браузера не создалось — работать нечему: без этого остаётся значок в трее, который ни на что не отвечает.
            if (MainWindow == null || !MainWindow.IsLoaded && !MainWindow.IsInitialized) FailStart(e.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception);
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        // «--guard pid папка»: сторож профиля с паролем (см. ProfileRecovery) — без окон.
        if (e.Args.Length >= 3 && e.Args[0] == "--guard" && int.TryParse(e.Args[1], out var guardPid))
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            ProfileRecovery.RunGuard(guardPid, e.Args[2]);
            Shutdown();
            return;
        }

        var exit = e.Args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));

        // «--export путь» / «--import путь»: прежняя копия закрывается, эта ждёт её и переносит данные, потом работает как обычно.
        var transfer = e.Args.Length >= 2 && e.Args[0] is "--export" or "--import" ? (Command: e.Args[0], Path: e.Args[1]) : default;
        if (transfer.Command != null)
        {
            RunTransfer(transfer.Command, transfer.Path);
            return;
        }

        _single = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // Копия уже работает: просим её показаться (или закрыться, или открыть окно) и выходим, ничего не трогая.
            if (exit) Signal(ExitEventName);
            else if (!LaunchOptions.Current.HasWindowRequest || !SendToRunning(e.Args)) Signal(ShowEventName);
            if (exit) WaitForExit();
            _single.Dispose();
            _single = null;
            Shutdown();
            return;
        }
        if (exit)
        {
            Shutdown();
            return;
        }

        StartNormally();
    }

    /// <summary>Обычный запуск: окно браузера и приём сигналов от повторных запусков.</summary>
    private void StartNormally()
    {
        ShutdownMode = ShutdownMode.OnMainWindowClose;
        // Рабочие папки профилей с паролем, оставшиеся после падения, — запечатать до всего остального.
        ProfileRecovery.SealOrphans();
        Gpu.Init();
        MainWindow window;
        try { window = new MainWindow(); }
        catch (Exception ex)
        {
            Log(ex);
            FailStart(ex);
            return;
        }
        MainWindow = window;
        window.Show();
        SetupJumpList();
        ListenForLaunches();

        _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
        _exitEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ExitEventName);
        var listener = new Thread(() =>
        {
            var handles = new WaitHandle[] { _showEvent, _exitEvent };
            while (true)
            {
                int which;
                try { which = WaitHandle.WaitAny(handles); }
                catch { return; }
                Dispatcher.BeginInvoke(() =>
                {
                    if (Current?.MainWindow is not MyBrowser.MainWindow w) return;
                    if (which == 0) w.BringToFront();
                    else w.ExitApp();
                });
                if (which == 1) return;
            }
        }) { IsBackground = true, Name = "single-instance" };
        listener.Start();
    }

    /// <summary>Экспорт или импорт всех данных (см. DataTransfer): ждём, пока прежняя копия и её браузер закроются.</summary>
    private async void RunTransfer(string command, string path)
    {
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        var export = command == "--export";
        var title = export ? "Сохраняю все данные в архив…" : "Загружаю данные из архива…";
        var status = new System.Windows.Controls.TextBlock
        {
            Text = export ? title + "\nЖду, пока программа закроется" : title,
            Foreground = (System.Windows.Media.Brush)FindResource("TextBrush"), FontSize = 14,
            TextAlignment = TextAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        var progress = new Window
        {
            Title = "MyBrowser", Width = 400, Height = 130, WindowStyle = WindowStyle.ToolWindow, ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterScreen, Topmost = true,
            Background = (System.Windows.Media.Brush)FindResource("CardBrush"),
            Content = status,
        };
        progress.Show();
        Action<long, long> report = (done, total) => Dispatcher.BeginInvoke(() =>
        {
            var percent = total > 0 ? (int)(done * 100 / total) : 100;
            status.Text = $"{title}\n{done / (1024 * 1024):N0} из {total / (1024 * 1024):N0} МБ ({percent} %)";
        });

        string? error = null, backup = null;
        await Task.Run(() =>
        {
            try
            {
                _single = new Mutex(false, MutexName);
                try
                {
                    if (!_single.WaitOne(TimeSpan.FromSeconds(60)))
                    {
                        error = "Прежняя копия MyBrowser не закрылась. Закройте её через «Выход» в трее и повторите.";
                        return;
                    }
                }
                catch (AbandonedMutexException) { /* прежняя копия закрылась аварийно — мьютекс наш */ }
                if (!DataTransfer.WaitForBrowserExit(TimeSpan.FromSeconds(30)))
                {
                    error = "Браузерный движок ещё работает. Подождите немного и повторите.";
                    return;
                }
                if (export) DataTransfer.Export(path, report);
                else backup = DataTransfer.Import(path);
            }
            catch (Exception ex)
            {
                Log(ex);
                error = ex.Message;
            }
            finally
            {
                // Мьютекс взят в фоновом потоке — отпускаем его тут же; поток интерфейса возьмёт его заново.
                try { _single?.ReleaseMutex(); } catch { /* не взяли */ }
            }
        });
        _single?.Dispose();
        _single = new Mutex(true, MutexName, out var owned);
        progress.Close();

        if (error != null)
            Dialogs.Info(null, export ? "Не удалось сохранить данные" : "Не удалось загрузить данные", error);
        else
            Dialogs.Info(null, export ? "Данные сохранены" : "Данные загружены", export
                    ? "Все данные сохранены в архив:\n" + path
                    : "Прежние данные сохранены в папке:\n" + backup);

        if (!owned)
        {
            // Пока мы работали, кто-то уже запустил программу — она и будет основной.
            Shutdown();
            return;
        }
        StartNormally();
    }

    // ───────────────────────────── повторные запуски с аргументами ─────────────────────────────

    /// <summary>Имя канала, по которому повторный запуск передаёт свои аргументы (--monitor, --new-window …).</summary>
    private static string PipeName => $"MyBrowser.Launch.{Environment.UserName}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

    /// <summary>Передаёт аргументы запущенной копии. false — она не ответила (старая версия): тогда просто «покажись».</summary>
    private static bool SendToRunning(string[] args)
    {
        try
        {
            using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.Out, PipeOptions.CurrentUserOnly);
            pipe.Connect(3000);
            using var writer = new StreamWriter(pipe);
            writer.Write(string.Join('\n', args));
            writer.Flush();
            return true;
        }
        catch { return false; }
    }

    private void ListenForLaunches()
    {
        var thread = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    using var pipe = new NamedPipeServerStream(PipeName, PipeDirection.In, 1, PipeTransmissionMode.Byte,
                        PipeOptions.CurrentUserOnly);
                    pipe.WaitForConnection();
                    using var reader = new StreamReader(pipe);
                    var args = reader.ReadToEnd().Split('\n', StringSplitOptions.RemoveEmptyEntries);
                    var options = LaunchOptions.Parse(args);
                    Dispatcher.BeginInvoke(() => (Current?.MainWindow as MyBrowser.MainWindow)?.HandleLaunch(options));
                }
                catch (Exception ex)
                {
                    Log(ex);
                    Thread.Sleep(1000);
                }
            }
        }) { IsBackground = true, Name = "launch-args" };
        thread.Start();
    }

    /// <summary>Правый щелчок по значку программы на панели задач: пункт «Новое окно» (запуск с --new-window).</summary>
    private static void SetupJumpList()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            var list = new JumpList { ShowFrequentCategory = false, ShowRecentCategory = false };
            list.JumpItems.Add(new JumpTask
            {
                Title = "Новое окно",
                Description = "Открыть ещё одно окно браузера",
                ApplicationPath = exe,
                IconResourcePath = exe,
                Arguments = "--new-window",
            });
            JumpList.SetJumpList(Current, list);
            list.Apply();
        }
        catch (Exception ex) { Log(ex); }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _single?.ReleaseMutex(); } catch { /* мьютекс не наш */ }
        _single?.Dispose();
        base.OnExit(e);
    }

    private static void Signal(string name)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(name, out var handle))
                using (handle) handle.Set();
        }
        catch { /* копия как раз закрывается */ }
    }

    /// <summary>«--exit»: ждём, пока запущенная копия закроется сама (до 2 минут — профиль с паролем запечатывается), — чтобы после команды exe был свободен.</summary>
    private static void WaitForExit()
    {
        try
        {
            using var m = Mutex.OpenExisting(MutexName);
            if (m.WaitOne(TimeSpan.FromSeconds(120))) m.ReleaseMutex();
        }
        catch (AbandonedMutexException) { }
        catch { /* копии уже нет */ }
    }

    private void FailStart(Exception ex)
    {
        var text = ex.Message + "\n\nПодробности — в errors.log в папке данных.";
        try { Dialogs.Info(null, "MyBrowser не смог запуститься", text); }
        catch
        {
            // Своё окно не открылось (сломаны ресурсы оформления) — тогда хотя бы системное, чтобы ошибка не пропала молча.
            MessageBox.Show("MyBrowser не смог запуститься:\n\n" + text, "MyBrowser", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        Shutdown(1);
    }

    /// <summary>Пока открыт профиль с паролем, ошибки пишутся в его зашифрованные файлы, а не в общий errors.log.</summary>
    public static Action<string>? LogSink;

    private static readonly object LogLock = new();
    /// <summary>Журнал больше этого обрезается до последней половины — не растёт бесконечно.</summary>
    private const long LogMaxBytes = 1_000_000;

    /// <summary>Версия программы из трёх чисел (1.0.5): Version в MyBrowser.csproj, её поднимает release.ps1.</summary>
    public static string Version
    {
        get
        {
            var v = typeof(App).Assembly.GetName().Version;
            return v == null ? "" : $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }
    }

    public static void Log(Exception? ex)
    {
        try
        {
            var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {ex}\n\n";
            if (LogSink is { } sink) { sink(text); return; }
            // Пишут из разных потоков (фоновая запись, таймеры) — по очереди, иначе строки теряются.
            lock (LogLock)
            {
                Directory.CreateDirectory(Store.Dir);
                var file = Path.Combine(Store.Dir, "errors.log");
                if (File.Exists(file) && new FileInfo(file).Length > LogMaxBytes)
                {
                    var old = File.ReadAllText(file);
                    File.WriteAllText(file, old[^(int)(LogMaxBytes / 2)..]);
                }
                File.AppendAllText(file, text);
            }
        }
        catch { /* журнал не критичен */ }
    }
}
