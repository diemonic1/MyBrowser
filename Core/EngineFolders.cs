using System.IO;

namespace MyBrowser;

/// <summary>
/// Папки движков, которые WebView2 открывает прямо сейчас. Страница подключается, а процесса движка и его <c>lockfile</c> ещё нет: по диску папка
/// выглядит свободной, и её запечатали бы или удалили за миг до того, как движок начнёт в неё писать. Поэтому «свободна ли папка» спрашивают
/// здесь, а не только у lockfile. Можно звать из любого потока.
/// </summary>
public static class EngineFolders
{
    private static readonly Dictionary<string, int> Opening = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>WebView2 начал открывать папку; закончил (чем бы это ни кончилось) — освободить полученное.</summary>
    public static IDisposable Open(string folder)
    {
        folder = Normal(folder);
        lock (Opening) Opening[folder] = Opening.GetValueOrDefault(folder) + 1;
        return new Use(folder);
    }

    public static bool IsOpening(string folder)
    {
        folder = Normal(folder);
        lock (Opening) return Opening.ContainsKey(folder);
    }

    /// <summary>
    /// Ждёт, пока папку перестанут открывать и движок её отпустит, не дольше <paramref name="timeout"/>. false — занята или неизвестно:
    /// запечатывать, шифровать и удалять её нельзя.
    /// </summary>
    public static bool WaitReleased(string folder, TimeSpan timeout)
    {
        var until = DateTime.UtcNow + timeout;
        while (IsOpening(folder))
        {
            if (DateTime.UtcNow > until) return false;
            Thread.Sleep(50);
        }
        return DataTransfer.WaitForBrowserExit(Path.Combine(folder, "EBWebView", "lockfile"), until - DateTime.UtcNow) && !IsOpening(folder);
    }

    /// <summary>Папку больше никто не открывает. Без предела: только для того, что доделывается в фоне.</summary>
    public static async Task OpenedAsync(string folder)
    {
        while (IsOpening(folder)) await Task.Delay(200).ConfigureAwait(false);
    }

    private static string Normal(string folder) => Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));

    private sealed class Use(string folder) : IDisposable
    {
        private int _done;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) != 0) return;
            lock (Opening)
                if (--Opening[folder] == 0) Opening.Remove(folder);
        }
    }
}

/// <summary>Уборка, которую нельзя бросить на середине.</summary>
public static class Steps
{
    /// <summary>Все шаги по порядку: ошибка одного — в журнал, остальные выполняются.</summary>
    public static void Each(params Action[] steps)
    {
        foreach (var step in steps)
            try { step(); }
            catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Ждёт не дольше <paramref name="limit"/>; false — не дождались. Ошибка самой работы сюда не выходит: её пишет в журнал тот, кто работу начал.</summary>
    public static async Task<bool> WithinAsync(Task work, TimeSpan limit) => await Task.WhenAny(work, Task.Delay(limit)) == work;
}
