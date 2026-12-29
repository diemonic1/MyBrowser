using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace MyBrowser.Next;

/// <summary>
/// Default browser: http and https links from other programs and .html and .htm files. The program registers itself in the user
/// registry as a browser, and the user assigns it on the Windows settings page: the choice is protected by a signature,
/// and Windows does not let programs change it. Windows starts us with "--open address" (LaunchOptions.cs).
/// </summary>
public static class DefaultBrowser
{
    private const string Client = @"Software\Clients\StartMenuInternet\" + AppIdentity.Name;
    private const string Classes = @"Software\Classes\";
    private const string FileId = "MyBrowserHTML", UrlId = "MyBrowserURL";

    /// <summary>Everything the default browser opens.</summary>
    public static IReadOnlyList<string> All { get; } = ["http", "https", ".html", ".htm"];

    /// <summary>What another program currently opens (empty: MyBrowser is the default browser).</summary>
    public static IReadOnlyList<string> Missing() =>
        All.Where(what => CurrentId(what) != (what[0] == '.' ? FileId : UrlId)).ToList();

    /// <summary>Register the program in the browser list and open the Windows page where it is assigned.</summary>
    public static void Ask()
    {
        try
        {
            Register();
            // Windows 11 opens the MyBrowser page with the "Set default" button at once, Windows 10 the general list.
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps?registeredAppUser=" + AppIdentity.Name) { UseShellExecute = true });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>At startup: the program is already registered as a browser, so update the record (the program folder may have moved, the file icon or language changed).</summary>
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

    /// <summary>The icon of .html and .htm files in Explorer is their own, not the program icon.</summary>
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
            Set(Classes + what + @"\OpenWithProgids", FileId, ""); // "Open with" in Explorer
        }
        Set(@"Software\RegisteredApplications", AppIdentity.Name, capabilities);
        SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, 0, 0);
    }

    private static void Set(string path, string? name, string value)
    {
        using var key = Registry.CurrentUser.CreateSubKey(path);
        key.SetValue(name, value);
    }

    /// <summary>What Windows currently opens a link ("https") or file (".html") with.</summary>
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
