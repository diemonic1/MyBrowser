using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace MyBrowser.Next;

public partial class App : Application
{
    private static ProbeWindow? _main;
    private static EdgeController? _edge;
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
        var app = Config.LoadApp();
        Engine.HardwareAcceleration = app.Ui.HardwareAcceleration;
        _main = new ProbeWindow();
        _main.Activate();
        _ = StartEdgeAsync();
        Program.Listen(DispatcherQueue.GetForCurrentThread(), () => _main?.BringToFront(), ExitApp);
    }

    /// <summary>Всплывающая панель с приложениями профиля — после того, как данные скопированы из MyBrowser.</summary>
    private static async Task StartEdgeAsync()
    {
        try
        {
            await NextStore.EnsureSeededAsync();
            if (_exiting) return;
            var app = Config.LoadApp();
            var profile = Config.StartProfile(app);
            if (profile == null) return;
            var sites = Config.LoadData(profile.Id).Sites
                .Where(s => !string.IsNullOrWhiteSpace(s.Url))
                .Select(s => new Site(s, profile.Id)).ToList();
            _edge = new EdgeController(app.Ui, sites, url => _main?.OpenUrl(url), () => _main?.BringToFront());
        }
        catch (Exception ex) { NextStore.Log(ex); }
    }

    /// <summary>Штатный выход: закрыть страницы (движок дописывает данные) и все окна.</summary>
    public static void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        Hint.Close();
        try { _edge?.Dispose(); }
        catch (Exception ex) { NextStore.Log(ex); }
        try { _main?.Shutdown(); }
        catch (Exception ex) { NextStore.Log(ex); }
        Current.Exit();
    }
}
