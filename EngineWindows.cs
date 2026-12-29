using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Windows the engine opens itself, bypassing the program: an ordinary Chromium window on the taskbar. This happens when a window
/// is requested not by a program page but by the engine itself or a hidden extension page (docs/ARCHITECTURE.md, "about:blank window").
/// An empty window is hidden, not closed: after closing such a window the engine once crashed with all pages.
/// Who opened it is written to the log. A window with a real page (extension account sign-in) stays on screen.
/// </summary>
internal sealed class EngineWindows
{
    /// <summary>The page does not open at once: at first the window is empty for everyone.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    private readonly uint _pid;
    private readonly Func<bool> _isPrivate;
    private CoreWebView2? _page;
    private Native.ProcessWindowWatcher? _watcher;
    /// <summary>Noticed windows: whether hidden.</summary>
    private readonly Dictionary<nint, bool> Seen = new();

    /// <summary>Watch this engine's windows. Call on the UI thread; <paramref name="page"/> is any of its pages (for the log).</summary>
    /// <param name="isPrivate">Do not write titles and addresses to the log.</param>
    public EngineWindows(uint pid, CoreWebView2 page, Func<bool> isPrivate)
    {
        _pid = pid;
        _isPrivate = isPrivate;
        _page = page;
        _watcher = new Native.ProcessWindowWatcher(pid, OnShown, OnRenamed);
    }

    /// <summary>Profile pages are closed: close the remaining engine windows, or it will not shut down and will hold the profile folder.</summary>
    public void Close()
    {
        foreach (var hwnd in Seen.Keys)
            if (Native.ProcessId(hwnd) == _pid) Native.RequestClose(hwnd); // the window number could go to another program
        _watcher?.Dispose();
        _watcher = null;
        _page = null;
        Seen.Clear();
    }

    private static bool IsBlank(string title) => title.Length == 0 || title.StartsWith("about:blank", StringComparison.OrdinalIgnoreCase);

    private async void OnShown(nint hwnd)
    {
        try
        {
            if (Native.IsEngineTaskbarWindow(hwnd))
            {
                // Otherwise the taskbar shows the Microsoft Edge WebView2 icon.
                Native.SetProgramIcon(hwnd);
                AppIdentity.SetWindowAppId(hwnd);
            }
            if (Seen.ContainsKey(hwnd) || !Native.IsStandalonePageWindow(hwnd)) return;
            Seen[hwnd] = false;
            var watcher = _watcher;
            var opened = DateTime.Now;
            var targets = _isPrivate() ? "" : await DescribeAsync(); // at once: the hidden page that opened the window may close soon
            await Task.Delay(Settle);
            if (_watcher != watcher || !Native.IsStandalonePageWindow(hwnd)) return;
            var title = Native.WindowTitle(hwnd);
            if (title.StartsWith("DevTools", StringComparison.OrdinalIgnoreCase)) return;
            var blank = IsBlank(title);
            if (blank)
            {
                Seen[hwnd] = true;
                Native.HideWindow(hwnd);
            }
            Journal.Log(new Exception($"The engine opened a window itself{(_isPrivate() ? "" : " \"" + title + "\"")} at {opened:HH:mm:ss}{(blank ? " — empty, hidden" : "")}.\n{targets}"));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>A page did open in a hidden window: bring it back on screen.</summary>
    private void OnRenamed(nint hwnd)
    {
        if (!Seen.TryGetValue(hwnd, out var hidden) || !hidden || IsBlank(Native.WindowTitle(hwnd))) return;
        Seen[hwnd] = false;
        Native.ShowWithoutFocus(hwnd);
    }

    /// <summary>Empty pages and pages opened by others (with the opener's address), and running extension background pages.</summary>
    private async Task<string> DescribeAsync()
    {
        try
        {
            if (_page is not { } page) return "";
            using var doc = JsonDocument.Parse(await page.CallDevToolsProtocolMethodAsync("Target.getTargets", "{}"));
            var all = doc.RootElement.GetProperty("targetInfos").EnumerateArray().ToList();
            string Of(JsonElement t, string name) => t.TryGetProperty(name, out var v) ? v.GetString() ?? "" : "";
            var lines = new List<string>();
            foreach (var t in all)
            {
                var (type, url, opener) = (Of(t, "type"), Of(t, "url"), Of(t, "openerId"));
                if (type == "page" && opener.Length == 0 && !IsBlank(url) && url.StartsWith("http")) continue; // ordinary tabs are not involved
                var from = opener.Length == 0 ? "" : " ← " + (all.Where(x => Of(x, "targetId") == opener).Select(x => Of(x, "url")).FirstOrDefault() ?? "the opener is already closed");
                lines.Add($"   {type} {url}{from}");
            }
            return string.Join("\n", lines);
        }
        catch (Exception ex) { return "   page list not received: " + ex.Message; }
    }
}
