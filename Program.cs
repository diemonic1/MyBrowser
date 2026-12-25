using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

/// <summary>
/// Точка входа. Программа работает в одном экземпляре: повторный запуск показывает окно уже запущенной,
/// а <c>MyBrowser.exe --exit</c> штатно закрывает её и ждёт, пока она закроется (так её закрывает release.ps1).
/// Принудительно программу не закрывать: браузерный движок дописывает данные сайтов только при нормальном выходе.
/// </summary>
public static class Program
{
    private const string MutexName = @"Local\MyBrowser.SingleInstance";
    private const string ShowEventName = @"Local\MyBrowser.Show";
    private const string ExitEventName = @"Local\MyBrowser.Exit";
    private const string NewWindowEventName = @"Local\MyBrowser.NewWindow";

    private const string RelaunchName = @"Local\MyBrowser.Relaunch";

    [STAThread]
    private static int Main(string[] args)
    {
        AppIdentity.ApplyToProcess(); // до первого окна
        WinRT.ComWrappersSupport.InitializeComWrappers();
        args = LaunchOptions.Clean(args);
        var exit = args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));
        if (args.Length >= 3 && args[0] == "--guard")
        {
            // Сторож: после падения программы запечатывает рабочую папку профиля с паролем.
            if (int.TryParse(args[1], out var pid)) ProfileRecovery.RunGuard(pid, args[2]);
            return 0;
        }
        if (args.Length >= 2 && (args[0] is "--export" or "--import"))
        {
            // Перенос данных — своим запуском с окном хода работы (App.RunTransferAsync), без мьютекса программы: его держит прежняя копия, пока закрывается.
            Transfer = (args[0], args[1]);
            Application.Start(_p =>
            {
                SynchronizationContext.SetSynchronizationContext(
                    new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
                _ = new App();
            });
            return 0;
        }

        var relaunched = Mutex.TryOpenExisting(RelaunchName, out var mark);
        mark?.Dispose();
        using var single = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // Запущенной копии можно вывести окно на передний план (Windows разрешает это только тому, кого запустил пользователь).
            Native.AllowSetForegroundWindow(-1 /* ASFW_ANY */);
            // «--monitor N», «--window …», адреса, «--window-per-monitor», «--new-window» (пункт «Новое окно» у значка на панели задач) — запущенной
            // копии по каналу; без них ей хватает «покажись». Канал не ответил — хотя бы новое окно или «покажись».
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
        if (!relaunched && Native.InsidePackage())
        {
            // Ссылку открыли из программы в песочнице Windows (MSIX, например Claude): запущенный ею процесс видит не настоящий AppData,
            // а копию. Программу запускает Проводник, а ссылка передаётся ей по каналу.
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

        try { single.ReleaseMutex(); } catch (ApplicationException) { /* не наш */ }
        return 0;
    }

    private static void RelaunchOutside(string[] args)
    {
        if (Environment.ProcessPath is not { } exe) return;
        using var mark = new Mutex(false, RelaunchName); // новая копия по нему видит, что её уже перезапустили, — без круга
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

    /// <summary>Файл с итогом экспорта или импорта: новый запуск показывает его окном и удаляет.</summary>
    public static string TransferResultFile => Path.Combine(Store.Dir, "transfer-result.txt");

    /// <summary>Запуск «--export / --import архив»: что и куда (null — обычный запуск).</summary>
    public static (string Command, string Path)? Transfer { get; private set; }

    /// <summary>
    /// «--export / --import архив»: ждём, пока прежняя копия закроется и её движок отпустит папки, сохраняем или
    /// загружаем данные (пока ничего не открыто) и запускаем программу заново; итог она покажет окном.
    /// Вызывается не в потоке интерфейса (мьютекс берётся и отпускается в одном потоке); <paramref name="progress"/> — байты: сделано, всего.
    /// </summary>
    public static void RunTransfer(string command, string path, Action<string>? stage = null, Action<long, long>? progress = null)
    {
        var export = command == "--export";
        string message;
        using var single = new Mutex(false, MutexName);
        var owned = false;
        try
        {
            stage?.Invoke("Жду, пока программа закроется…");
            try { owned = single.WaitOne(TimeSpan.FromSeconds(60)); }
            catch (AbandonedMutexException) { owned = true; }
            if (owned) stage?.Invoke("Жду, пока браузерный движок допишет данные…");
            if (!owned) message = "Прежняя копия MyBrowser не закрылась. Закройте её через «Выход» в трее и повторите.";
            else if (!DataTransfer.WaitForBrowserExit(TimeSpan.FromSeconds(30))) message = "Браузерный движок ещё работает. Подождите немного и повторите.";
            else if (export)
            {
                stage?.Invoke("Сохраняю…");
                DataTransfer.Export(path, progress);
                message = "Данные сохранены.\nВсе данные сохранены в архив:\n" + path;
            }
            else
            {
                stage?.Invoke("Загружаю…");
                var backup = DataTransfer.Import(path);
                message = "Данные загружены.\nПрежние данные сохранены в папке:\n" + backup;
            }
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            message = (export ? "Не удалось сохранить данные.\n" : "Не удалось загрузить данные.\n") + ex.Message;
        }
        finally
        {
            if (owned) try { single.ReleaseMutex(); } catch { /* не наш */ }
        }
        try
        {
            Directory.CreateDirectory(Store.Dir);
            File.WriteAllText(TransferResultFile, message);
            if (Environment.ProcessPath is { } exe) System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe) { UseShellExecute = true });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Канал, по которому повторный запуск передаёт аргументы окна (свой у пользователя и сеанса Windows).</summary>
    private static string PipeName => $"MyBrowser.Launch.{Environment.UserName}.{System.Diagnostics.Process.GetCurrentProcess().SessionId}";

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
    /// Слушает повторные запуски: «показаться», «закрыться», «новое окно» и аргументы окна по каналу
    /// (<paramref name="launch"/>: --monitor, --window, --window-per-monitor, --new-window, адреса).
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
        catch (WaitHandleCannotBeOpenedException) { /* запущенная копия ещё не готова слушать */ }
    }

    /// <summary>«--exit»: ждём, пока запущенная копия закроется сама (до 2 минут).</summary>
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
