using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace MyBrowser.Next;

/// <summary>
/// Браузер по умолчанию: ссылки http и https из других программ и файлы .html и .htm. Программа записывает себя в реестр
/// пользователя как браузер, а назначает её сам пользователь на странице параметров Windows: выбор защищён подписью,
/// и программам менять его Windows не даёт. Запускает нас Windows командой «--open адрес» (LaunchOptions.cs).
/// </summary>
public static class DefaultBrowser
{
    private const string Client = @"Software\Clients\StartMenuInternet\" + AppIdentity.Name;
    private const string Classes = @"Software\Classes\";
    private const string FileId = "MyBrowserHTML", UrlId = "MyBrowserURL";

    /// <summary>Всё, что открывает браузер по умолчанию.</summary>
    public static IReadOnlyList<string> All { get; } = ["http", "https", ".html", ".htm"];

    /// <summary>Что сейчас открывает другая программа (пусто — MyBrowser браузер по умолчанию).</summary>
    public static IReadOnlyList<string> Missing() =>
        All.Where(what => CurrentId(what) != (what[0] == '.' ? FileId : UrlId)).ToList();

    /// <summary>Записать программу в список браузеров и открыть страницу Windows, где её назначают.</summary>
    public static void Ask()
    {
        try
        {
            Register();
            // Windows 11 открывает сразу страницу MyBrowser с кнопкой «По умолчанию», Windows 10 — общий список.
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=" + AppIdentity.Name) { UseShellExecute = true });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>При запуске: программа уже записана как браузер — обновить запись (папку программы могли перенести, значок файлов или язык — смениться).</summary>
    public static void Refresh()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(Classes + UrlId + @"\shell\open\command"))
                if (key?.GetValue(null) is not string command) return;
                else if (command == OpenCommand && FileIconNow() == FileIcon && FileTypeNow() == L.T("default_browser.html_page_type")) return;
            Register();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static string Exe => Environment.ProcessPath ?? throw new InvalidOperationException(L.T("default_browser.path_unknown"));
    private static string OpenCommand => $"\"{Exe}\" --open \"%1\"";

    /// <summary>Значок файлов .html и .htm в Проводнике — свой, не значок программы.</summary>
    private static string FileIcon => Path.Combine(AppContext.BaseDirectory, "Assets", "html.ico");

    private static string? FileIconNow()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Classes + FileId + @"\DefaultIcon");
        return key?.GetValue(null) as string;
    }

    private static string? FileTypeNow()
    {
        using var key = Registry.CurrentUser.OpenSubKey(Classes + FileId);
        return key?.GetValue(null) as string;
    }

    private static void Register()
    {
        var icon = Exe + ",0";
        foreach (var (id, name) in new[] { (FileId, L.T("default_browser.html_page_type")), (UrlId, L.T("default_browser.address_type")) })
        {
            Set(Classes + id, null, name);
            Set(Classes + id, "FriendlyTypeName", name);
            if (id == UrlId) Set(Classes + id, "URL Protocol", "");
            Set(Classes + id + @"\DefaultIcon", null, id == FileId ? FileIcon : icon);
            Set(Classes + id + @"\Application", "ApplicationName", AppIdentity.Name);
            Set(Classes + id + @"\Application", "ApplicationIcon", icon);
            Set(Classes + id + @"\shell\open\command", null, OpenCommand);
        }

        const string capabilities = Client + @"\Capabilities";
        Set(Client, null, AppIdentity.Name);
        Set(Client + @"\DefaultIcon", null, icon);
        Set(Client + @"\shell\open\command", null, $"\"{Exe}\"");
        Set(capabilities, "ApplicationName", AppIdentity.Name);
        Set(capabilities, "ApplicationDescription", L.T("default_browser.app_description"));
        Set(capabilities, "ApplicationIcon", icon);
        Set(capabilities + @"\Startmenu", "StartMenuInternet", AppIdentity.Name);
        foreach (var what in All)
        {
            if (what[0] != '.') { Set(capabilities + @"\URLAssociations", what, UrlId); continue; }
            Set(capabilities + @"\FileAssociations", what, FileId);
            Set(Classes + what + @"\OpenWithProgids", FileId, ""); // «Открыть с помощью» в Проводнике
        }
        Set(@"Software\RegisteredApplications", AppIdentity.Name, capabilities);
        SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, 0, 0);
    }

    private static void Set(string path, string? name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path);
        key.SetValue(name, value);
    }

    /// <summary>Чем Windows сейчас открывает ссылку («https») или файл («.html»).</summary>
    private static string CurrentId(string what)
    {
        var length = 260u;
        var id = new StringBuilder((int)length);
        return AssocQueryStringW(what[0] == '.' ? 0u : 0x1000 /* ASSOCF_IS_PROTOCOL */, 20 /* ASSOCSTR_PROGID */, what, null, id, ref length) == 0 ? id.ToString() : "";
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)]
    private static extern int AssocQueryStringW(uint flags, int what, string assoc, string? extra, StringBuilder result, ref uint length);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, nint item1, nint item2);
}
