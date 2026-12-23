using System.Net;
using System.Text.Json;

namespace MyBrowser.Next;

/// <summary>
/// Фоновая загрузка иконок закладок, у которых их нет. Запрашивается только корень сайта (/apple-touch-icon.png, /favicon.ico,
/// иконки главной страницы), а не сам адрес закладки: за адресом может быть действие (вебхук, кнопка), и запрос его запускал.
/// Адреса локальной сети не запрашиваются совсем. Сайт, у которого иконки не нашлось, проверяется снова через несколько дней.
/// </summary>
public static class BookmarkIconFetch
{
    private const string MissesFile = "bookmark-icon-misses.json";
    private const int EnoughPx = 32;
    private static readonly TimeSpan RetryAfter = TimeSpan.FromDays(3);

    private static bool _started, _running, _again;
    private static int _wanted;

    /// <summary>Начать следить за закладками (открытие профиля — тоже их изменение). Вызывать в потоке интерфейса.</summary>
    public static void Start()
    {
        if (_started) return;
        _started = true;
        Session.Bookmarks.Changed += () => Schedule(TimeSpan.FromSeconds(5));
        Schedule(TimeSpan.FromSeconds(15)); // запуск программы не нагружаем
    }

    private static async void Schedule(TimeSpan delay)
    {
        try
        {
            var mine = ++_wanted;
            await Task.Delay(delay);
            if (mine != _wanted) return; // закладки снова поменялись — ждём, пока правки закончатся
            if (_running) { _again = true; return; }
            _running = true;
            try
            {
                do
                {
                    _again = false;
                    await RunAsync();
                } while (_again);
            }
            finally { _running = false; }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static async Task RunAsync()
    {
        if (Session.Files is not { } files) return;
        var urls = Session.Bookmarks.AllLinks().Select(n => n.Url!).ToList();
        var misses = ReadMisses(files);
        var known = misses.Count;
        foreach (var old in misses.Where(m => DateTime.UtcNow - m.Value > RetryAfter).Select(m => m.Key).ToList()) misses.Remove(old);

        var sites = await Task.Run(() => FindMissing(files, urls, misses));
        var failed = new System.Collections.Concurrent.ConcurrentBag<string>();
        await Task.Run(() => Parallel.ForEachAsync(sites, new ParallelOptions { MaxDegreeOfParallelism = 4 }, async (site, _) =>
        {
            if (Session.Files != files) return; // профиль закрыли
            if (!await IsPublicAsync(site.Root)) return;
            var icon = await IconFetch.FetchBestAsync(site.Root.ToString(), goodEnough: EnoughPx);
            if (icon == null) { failed.Add(site.Host); return; }
            UiThread.Post(() =>
            {
                // Пока искали, сайт могли открыть — его собственный значок главнее.
                if (Session.Files == files && TabIcons.ReadBytes(files, site.Root.ToString()) == null)
                    TabIcons.Save(files, site.Root.ToString(), icon.Png);
            });
        }));

        if (Session.Files != files || (failed.IsEmpty && misses.Count == known)) return;
        foreach (var host in failed) misses[host] = DateTime.UtcNow;
        files.WriteText(MissesFile, JsonSerializer.Serialize(misses));
    }

    /// <summary>Сайты закладок, у которых нет ни значка сайта, ни значка самой страницы.</summary>
    private static List<(string Host, Uri Root)> FindMissing(ProfileFiles files, List<string> urls, Dictionary<string, DateTime> misses)
    {
        var result = new Dictionary<string, Uri>(StringComparer.OrdinalIgnoreCase);
        foreach (var url in urls)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || UrlUtil.IsLocalNetwork(u)) continue;
            var host = UrlUtil.HostOf(url);
            if (host.Length == 0 || result.ContainsKey(host) || misses.ContainsKey(host)) continue;
            if (BookmarkIcons.CurrentBytes(files, url, false) != null) continue;
            result[host] = new Uri($"{u.Scheme}://{u.Authority}/"); // без имени и пароля, если они были в адресе
        }
        return result.Select(r => (r.Key, r.Value)).ToList();
    }

    /// <summary>Имя сайта ведёт в интернет, а не в локальную сеть (рабочие сайты за VPN). Не нашлось в DNS — не трогаем.</summary>
    private static async Task<bool> IsPublicAsync(Uri root)
    {
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(root.DnsSafeHost);
            return addresses.Length > 0 && !addresses.Any(UrlUtil.IsLocalAddress);
        }
        catch { return false; }
    }

    private static Dictionary<string, DateTime> ReadMisses(ProfileFiles files)
    {
        try
        {
            if (files.ReadText(MissesFile) is { Length: > 0 } text)
                return new(JsonSerializer.Deserialize<Dictionary<string, DateTime>>(text) ?? [], StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) { Journal.Log(ex); }
        return new(StringComparer.OrdinalIgnoreCase);
    }
}
