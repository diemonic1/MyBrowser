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
            e.Handled = true;
        };
    }

    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        Program.Listen(DispatcherQueue.GetForCurrentThread(), () => _main?.BringToFront(), ExitApp);
        try
        {
            // Самый первый запуск: настройки и входы копируются из MyBrowser — окно открывается уже с ними.
            await NextStore.EnsureSeededAsync();
            if (_exiting) return;
            Session.Load();
            Engine.HardwareAcceleration = Session.Ui.HardwareAcceleration;

            _main = new MainWindow(Session.Ui);
            _main.Activate();
            _edge = new EdgeController(Session.Ui, url => _main.OpenUrl(url), () => _main.BringToFront());
            _main.SetEdge(_edge);
            if (Session.StartProfile() is { } profile) OpenProfile(profile);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Открывает профиль: его данные, свой движок, приложения на панелях и вкладки.</summary>
    private static void OpenProfile(ProfileInfo profile)
    {
        Session.Open(profile);
        Engine.Open(profile);
        var files = Session.Files!;
        var sites = Session.Data.Sites.Where(s => !string.IsNullOrWhiteSpace(s.Url)).Select(s => new Site(s, files)).ToList();
        _main!.OpenProfile(profile, sites);
        _edge!.SetSites(sites);
    }

    /// <summary>
    /// Переключение профиля: данные открытого сохраняются, его страницы закрываются, открывается новый — со своим
    /// движком, приложениями и вкладками. Окно, панели и настройки интерфейса остаются.
    /// </summary>
    public static async Task SwitchProfileAsync(ProfileInfo target)
    {
        if (_switching || _exiting || _main == null || _edge == null || target == Session.Profile || target.HasPassword) return;
        _switching = true;
        var previous = Session.Profile;
        try
        {
            _main.ShowProfileBadge(target); // отклик сразу, пока закрываются страницы
            Session.Close();
            _edge.SetSites([]);
            _main.CloseProfile();
            Engine.Close();
            await Task.Yield();
            if (_exiting) return;
            try { OpenProfile(target); }
            catch (Exception ex) when (previous != null)
            {
                Journal.Log(ex);
                OpenProfile(previous);
            }
            Session.SaveSoon();
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _switching = false; }
    }

    /// <summary>Штатный выход: сохранить вкладки и настройки, закрыть страницы (движок дописывает данные) и все окна.</summary>
    public static void ExitApp()
    {
        if (_exiting) return;
        _exiting = true;
        try { BookmarkSync.Stop(); }
        catch (Exception ex) { Journal.Log(ex); }
        Session.Close();
        Hint.Close();
        try { _edge?.Dispose(); }
        catch (Exception ex) { Journal.Log(ex); }
        try { _main?.Shutdown(); }
        catch (Exception ex) { Journal.Log(ex); }
        SaveQueue.Flush();
        Current.Exit();
    }
}
