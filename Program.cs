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

    [STAThread]
    private static int Main(string[] args)
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        var exit = args.Any(a => a.Equals("--exit", StringComparison.OrdinalIgnoreCase));
        if (args.Length >= 3 && args[0] == "--guard")
        {
            // Сторож: после падения программы запечатывает рабочую папку профиля с паролем.
            if (int.TryParse(args[1], out var pid)) ProfileRecovery.RunGuard(pid, args[2]);
            return 0;
        }
        if (args.Length >= 2 && (args[0] is "--export" or "--import")) return RunTransfer(args[0], args[1]);

        using var single = new Mutex(true, MutexName, out var first);
        if (!first)
        {
            // Запущенной копии можно вывести окно на передний план (Windows разрешает это только тому, кого запустил пользователь).
            Native.AllowSetForegroundWindow(-1 /* ASFW_ANY */);
            // «--new-window» — пункт «Новое окно» у значка на панели задач: ещё одно окно браузера.
            var newWindow = args.Any(a => a.Equals("--new-window", StringComparison.OrdinalIgnoreCase));
            Signal(exit ? ExitEventName : newWindow ? NewWindowEventName : ShowEventName);
            if (exit) WaitForExit();
            return 0;
        }
        if (exit)
        {
            single.ReleaseMutex();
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

    /// <summary>Файл с итогом экспорта или импорта: новый запуск показывает его окном и удаляет.</summary>
    public static string TransferResultFile => Path.Combine(Store.Dir, "transfer-result.txt");

    /// <summary>
    /// «--export / --import архив»: ждём, пока прежняя копия закроется и её движок отпустит папки, сохраняем или
    /// загружаем данные (пока ничего не открыто) и запускаем программу заново; итог она покажет окном.
    /// </summary>
    private static int RunTransfer(string command, string path)
    {
        var export = command == "--export";
        string message;
        using var single = new Mutex(false, MutexName);
        var owned = false;
        try
        {
            try { owned = single.WaitOne(TimeSpan.FromSeconds(60)); }
            catch (AbandonedMutexException) { owned = true; }
            if (!owned) message = "Прежняя копия MyBrowser не закрылась. Закройте её через «Выход» в трее и повторите.";
            else if (!DataTransfer.WaitForBrowserExit(TimeSpan.FromSeconds(30))) message = "Браузерный движок ещё работает. Подождите немного и повторите.";
            else if (export)
            {
                DataTransfer.Export(path);
                message = "Данные сохранены.\nВсе данные сохранены в архив:\n" + path;
            }
            else
            {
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
        return 0;
    }

    /// <summary>Слушает повторные запуски: «показаться», «закрыться» и «новое окно».</summary>
    public static void Listen(DispatcherQueue ui, Action show, Action exit, Action newWindow)
    {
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
