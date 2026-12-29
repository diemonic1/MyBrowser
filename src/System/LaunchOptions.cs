namespace MyBrowser.Next;

// ───────────────────────────── MyBrowser.exe COMMAND LINE ARGUMENTS ─────────────────────────────
//
//   --monitor N            Open the browser window on monitor N. Monitors are numbered left to right: 1 is the leftmost
//                          (as in the "Where to open the browser window" setting). "--monitor primary" or "0" is the primary one.
//                          The window is shown right away, even if "Start minimized to system tray" is on.
//                          If the program is already running, its window moves to this monitor.
//   --window-per-monitor   One browser window on each monitor: the main one on the primary monitor, extra windows
//                          on the others. If the program is already running, windows are added only where there is none.
//   --new-window           One more browser window (the "New window" item of the taskbar icon). With
//                          --monitor N: a new window on monitor N.
//   --window [N] [url…]    A browser window on monitor N with these URLs in tabs; without URLs it is empty (start page).
//                          Can be repeated any number of times; this is how your own window layout is described:
//                          MyBrowser.exe --window 1 https://ya.ru --window 2
//   --on-monitor N url…    URLs as tabs in the browser window that is already on monitor N (a minimized one is restored);
//                          if there is no window there, a new one opens. The last URL is on screen. Repeatable, combines with --window.
//   url…                   Just URLs: open them in tabs (with --monitor N, in the window on monitor N;
//                          with --new-window, in a new window).
//   file.html              A page from disk (.html, .htm), same as a URL.
//   --open url|file        How Windows starts the program when MyBrowser is the default browser (DefaultBrowser.cs): only this
//                          URL is opened and nothing after it is read, so a foreign link cannot slip its own arguments to the program.
//   --exit                 Close the running program properly (pages get to save their data). See Program.cs.
//   --restart              Wait for the running copy to close, then start (how the program restarts itself). See Program.cs.
//   --apply-update exe     Replace the installed program with this newly downloaded one, then start it (Updater). See Program.cs.
//   --export path          Save all data to an archive. --import path loads it from an archive. See DataTransfer.cs.
//
// The user-facing description with examples is docs/LAUNCH.md: add new arguments there too.
//
// Only one copy of the program runs: a second launch with these arguments passes them to the running copy
// (over a named pipe, Program.SendToRunning) and exits at once. Handled by MainWindow.HandleLaunch.

/// <summary>One window of a "--window" or "--on-monitor" layout: monitor (null if not given) and its tab URLs (empty means the start page).</summary>
/// <param name="Existing">"--on-monitor": take the window already on this monitor, and a new one only if there is none.</param>
public sealed record LaunchWindow(int? Monitor, IReadOnlyList<string> Urls, bool Existing = false);

/// <summary>Parsed command line arguments (described at the top of LaunchOptions.cs; like LaunchOptions of the WPF version).</summary>
public sealed record LaunchOptions(int? Monitor, bool PerMonitor, bool NewWindow)
{
    /// <summary>URLs without "--window": tabs in an ordinary window.</summary>
    public IReadOnlyList<string> Urls { get; init; } = [];

    /// <summary>Window layout ("--window" and "--on-monitor"), in order; empty means no layout was requested.</summary>
    public IReadOnlyList<LaunchWindow> Windows { get; init; } = [];

    /// <summary>
    /// Which layout window the main browser window takes: the first one with URLs. If the program is running and entirely in the tray, the main window
    /// has its own tabs, and windows requested empty will stay empty. If all are empty, the very first.
    /// </summary>
    public LaunchWindow? MainWindow => Windows.FirstOrDefault(w => w.Urls.Count > 0) ?? Windows.FirstOrDefault();

    public static LaunchOptions Parse(IReadOnlyList<string> args)
    {
        int? monitor = null;
        bool perMonitor = false, newWindow = false;
        var urls = new List<string>();
        var windows = new List<LaunchWindow>();
        var target = urls; // where URLs go: shared until the first "--window", then into the last window
        void AddWindow(int? on, bool existing) => windows.Add(new LaunchWindow(on, target = new List<string>(), existing));
        for (var i = 0; i < args.Count; i++)
        {
            var a = args[i].Trim();
            var lower = a.ToLowerInvariant();
            if (lower == "--window-per-monitor") perMonitor = true;
            else if (lower == "--new-window") newWindow = true;
            else if (lower == "--monitor" && i + 1 < args.Count) monitor = ParseMonitor(args[++i]);
            else if (lower.StartsWith("--monitor=")) monitor = ParseMonitor(a["--monitor=".Length..]);
            else if (lower is "--window" or "--on-monitor")
            {
                // The monitor number may be omitted: then a URL or the next argument follows right away.
                var on = i + 1 < args.Count ? ParseMonitor(args[i + 1]) : null;
                if (on != null) i++;
                AddWindow(on, existing: lower == "--on-monitor");
            }
            else if (lower.StartsWith("--window=")) AddWindow(ParseMonitor(a["--window=".Length..]), existing: false);
            else if (lower.StartsWith("--on-monitor=")) AddWindow(ParseMonitor(a["--on-monitor=".Length..]), existing: true);
            else if (!a.StartsWith('-') && AddressOf(a) is { } url) target.Add(url);
        }
        // "--monitor 1 url --window 2": what comes before the first "--window" is a layout window too.
        if (windows.Count > 0 && (monitor != null || urls.Count > 0))
        {
            windows.Insert(0, new LaunchWindow(monitor, urls));
            (monitor, urls) = (null, []);
        }
        return new LaunchOptions(monitor, perMonitor, newWindow) { Urls = urls, Windows = windows };
    }

    /// <summary>
    /// Arguments before parsing: "--open" takes one URL only, page files get a full path (the running copy works in another folder).
    /// </summary>
    public static string[] Clean(IReadOnlyList<string> args)
    {
        if (args.Count > 0 && args[0].Equals("--open", StringComparison.OrdinalIgnoreCase))
            args = args.Skip(1).Take(1).Where(a => !a.TrimStart().StartsWith('-')).ToList();
        return args.Select(a => PagePath(a) ?? a).ToArray();
    }

    /// <summary>Full path of a page file on disk; null if it is not one.</summary>
    private static string? PagePath(string arg)
    {
        try
        {
            if (UrlUtil.IsFile(arg) && Uri.TryCreate(arg.Trim(), UriKind.Absolute, out var u)) arg = u.LocalPath;
            return Path.GetExtension(arg).ToLowerInvariant() is ".html" or ".htm" && File.Exists(arg) ? Path.GetFullPath(arg) : null;
        }
        catch { return null; } // not a path
    }

    private static string? AddressOf(string arg)
    {
        if (PagePath(arg) is { } path) return new Uri(path).AbsoluteUri;
        // A ready URL is kept as is: parsing it through ToString would decode some of its characters.
        if (Uri.TryCreate(arg, UriKind.Absolute, out var u) && u.Scheme is ("http" or "https")) return u.AbsoluteUri;
        return UrlUtil.TryNormalizeSite(arg);
    }

    private static int? ParseMonitor(string value)
    {
        value = value.Trim().ToLowerInvariant();
        if (value is "primary" or "main" or "основной") return 0;
        return int.TryParse(value, out var n) && n >= 0 ? n : null;
    }

    /// <summary>There is something to pass to the running copy (otherwise the "show yourself" signal is enough).</summary>
    public bool HasWindowRequest => Monitor != null || PerMonitor || NewWindow || Urls.Count > 0 || Windows.Count > 0;

    /// <summary>The window must be shown right away, even with "Start minimized to system tray".</summary>
    public bool ForcesShow => Monitor != null || PerMonitor || Urls.Count > 0 || Windows.Count > 0;

    /// <summary>Arguments of this launch.</summary>
    public static LaunchOptions Current { get; } = Parse(Clean(Environment.GetCommandLineArgs().Skip(1).ToList()));

    /// <summary>
    /// This launch restores the previous windows and tabs. Not with its own arguments: only what was asked for is opened.
    /// A link from Windows ("--open") and "New window" on the taskbar are ordinary launches, the user typed no arguments.
    /// </summary>
    public static bool RestoresSession { get; } = !Current.ForcesShow
        || Environment.GetCommandLineArgs().ElementAtOrDefault(1)?.Equals("--open", StringComparison.OrdinalIgnoreCase) == true;
}
