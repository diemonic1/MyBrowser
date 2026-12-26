using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Окна, которые движок открывает сам, в обход программы: обычное окно Chromium на панели задач. Так бывает, когда окно
/// просит не страница программы, а сам движок или скрытая страница расширения (docs/ARCHITECTURE.md, «Окно about:blank»).
/// Пустое окно прячется, а не закрывается: после закрытия такого окна движок однажды упал вместе со всеми страницами.
/// Кто его открыл — пишется в журнал. Окно с настоящей страницей (вход в аккаунт расширения) остаётся на экране.
/// </summary>
internal sealed class EngineWindows
{
    /// <summary>Страница открывается не сразу: сначала окно пустое у всех.</summary>
    private static readonly TimeSpan Settle = TimeSpan.FromSeconds(3);

    private readonly uint _pid;
    private readonly Func<bool> _isPrivate;
    private CoreWebView2? _page;
    private Native.ProcessWindowWatcher? _watcher;
    /// <summary>Замеченные окна: спрятано ли.</summary>
    private readonly Dictionary<nint, bool> Seen = new();

    /// <summary>Следить за окнами этого движка. Вызывать в потоке интерфейса; <paramref name="page"/> — любая его страница (для журнала).</summary>
    /// <param name="isPrivate">Заголовки и адреса в журнал не писать.</param>
    public EngineWindows(uint pid, CoreWebView2 page, Func<bool> isPrivate)
    {
        _pid = pid;
        _isPrivate = isPrivate;
        _page = page;
        _watcher = new Native.ProcessWindowWatcher(pid, OnShown, OnRenamed);
    }

    /// <summary>Страницы профиля закрыты: оставшиеся окна движка закрыть, иначе он не завершится и будет держать папку профиля.</summary>
    public void Close()
    {
        foreach (var hwnd in Seen.Keys)
            if (Native.ProcessId(hwnd) == _pid) Native.RequestClose(hwnd); // номер окна мог достаться другой программе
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
                // Иначе на панели задач — значок Microsoft Edge WebView2.
                Native.SetProgramIcon(hwnd);
                AppIdentity.SetWindowAppId(hwnd);
            }
            if (Seen.ContainsKey(hwnd) || !Native.IsStandalonePageWindow(hwnd)) return;
            Seen[hwnd] = false;
            var watcher = _watcher;
            var opened = DateTime.Now;
            var targets = _isPrivate() ? "" : await DescribeAsync(); // сразу: скрытая страница, открывшая окно, может скоро закрыться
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
            Journal.Log(new Exception($"Движок сам открыл окно{(_isPrivate() ? "" : " «" + title + "»")} в {opened:HH:mm:ss}{(blank ? " — пустое, спрятано" : "")}.\n{targets}"));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>В спрятанном окне всё-таки открылась страница — вернуть его на экран.</summary>
    private void OnRenamed(nint hwnd)
    {
        if (!Seen.TryGetValue(hwnd, out var hidden) || !hidden || IsBlank(Native.WindowTitle(hwnd))) return;
        Seen[hwnd] = false;
        Native.ShowWithoutFocus(hwnd);
    }

    /// <summary>Пустые страницы и страницы, открытые другими (с адресом открывшей), и работающие фоновые страницы расширений.</summary>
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
                if (type == "page" && opener.Length == 0 && !IsBlank(url) && url.StartsWith("http")) continue; // обычные вкладки ни при чём
                var from = opener.Length == 0 ? "" : " ← " + (all.Where(x => Of(x, "targetId") == opener).Select(x => Of(x, "url")).FirstOrDefault() ?? "открывшая уже закрыта");
                lines.Add($"   {type} {url}{from}");
            }
            return string.Join("\n", lines);
        }
        catch (Exception ex) { return "   список страниц не получен: " + ex.Message; }
    }
}
