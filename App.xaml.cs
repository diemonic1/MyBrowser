using System.IO;
using System.Windows.Threading;

namespace MyBrowser;

public partial class App : System.Windows.Application
{
    public App()
    {
        // Ошибка в интерфейсе не должна ронять всё приложение: пишем её в журнал и продолжаем работу.
        DispatcherUnhandledException += (_, e) =>
        {
            Log(e.Exception);
            e.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log(e.ExceptionObject as Exception);
    }

    public static void Log(Exception? ex)
    {
        try
        {
            Directory.CreateDirectory(Store.Dir);
            File.AppendAllText(Path.Combine(Store.Dir, "errors.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {ex}\n\n");
        }
        catch { /* журнал не критичен */ }
    }
}
