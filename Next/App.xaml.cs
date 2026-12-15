using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

public partial class App : Application
{
    private static ProbeWindow? _main;
    private static bool _exiting;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) =>
        {
            NextStore.Log(e.Exception);
            e.Handled = true;
        };
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        _main = new ProbeWindow();
        _main.Activate();
        Program.Listen(DispatcherQueue.GetForCurrentThread(), () => _main?.BringToFront(), ExitApp);
    }

    /// <summary>Штатный выход: закрыть страницы (движок дописывает данные) и все окна.</summary>
    public static void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try { _main?.Shutdown(); }
        catch (Exception ex) { NextStore.Log(ex); }
        Current.Exit();
    }
}
