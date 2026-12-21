using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Storage.Streams;
using System.Runtime.InteropServices.WindowsRuntime;

namespace MyBrowser.Next;

/// <summary>
/// Приложения открытого профиля: список (основные и дополнительные «⋯»), добавить, удалить, перенести за «⋯», значок.
/// Список — один на обе панели; их перестраивает <see cref="Changed"/>. Порядок — как в <c>profile.json</c> (Sites).
/// </summary>
public static class Apps
{
    /// <summary>Приложения открытого профиля (при смене профиля подставляется новый список).</summary>
    public static List<Site> All { get; private set; } = new();

    /// <summary>Приложения добавили, убрали, перенесли за «⋯» или у них появился значок — панели перерисовываются.</summary>
    public static event Action? Changed;

    public static EdgeController? Edge { get; set; }

    public static void Load(ProfileFiles files, IEnumerable<SiteConfig> configs) =>
        All = configs.Where(s => !string.IsNullOrWhiteSpace(s.Url)).Select(s => new Site(s, files)).ToList();

    public static Site Add(string url, string name, string? iconUrl, bool extra, byte[]? png)
    {
        var sc = new SiteConfig { Id = Guid.NewGuid().ToString("N"), Url = url, Name = name, IconUrl = iconUrl, Extra = extra };
        if (png != null) Session.Files?.Write(Store.IconFile(sc.Id), png);
        Session.Data.Sites.Add(sc);
        var site = new Site(sc, Session.Files!);
        All.Add(site);
        Session.SaveSoon();
        Changed?.Invoke();
        if (site.Preload) Edge?.Preload(site);
        _ = FetchIconAsync(site);
        return site;
    }

    public static void Remove(Site site)
    {
        Edge?.Release(site);
        site.Unload();
        All.Remove(site);
        Session.Data.Sites.Remove(site.Config);
        Session.Files?.Delete(Store.IconFile(site.Id));
        Session.SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>Переносит приложение за «⋯» (или обратно): оно встаёт в конец своего списка.</summary>
    public static void SetExtra(Site site, bool extra)
    {
        if (site.IsExtra == extra) return;
        site.IsExtra = extra;
        All.Remove(site);
        All.Add(site);
        Session.Data.Sites.Remove(site.Config);
        Session.Data.Sites.Add(site.Config);
        Session.SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>Сдвигает приложение на одно место вверх или вниз среди приложений своего списка (основных или «⋯»).</summary>
    public static void Move(Site site, int delta)
    {
        var group = All.Where(s => s.IsExtra == site.IsExtra).ToList();
        var from = group.IndexOf(site);
        var to = from + delta;
        if (from < 0 || to < 0 || to >= group.Count) return;
        var other = group[to];
        var (a, b) = (All.IndexOf(site), All.IndexOf(other));
        All[a] = other;
        All[b] = site;
        var (ca, cb) = (Session.Data.Sites.IndexOf(site.Config), Session.Data.Sites.IndexOf(other.Config));
        if (ca >= 0 && cb >= 0) (Session.Data.Sites[ca], Session.Data.Sites[cb]) = (Session.Data.Sites[cb], Session.Data.Sites[ca]);
        Session.SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>
    /// Новый порядок основных приложений (перетащили на боковой панели). Дополнительные («⋯») остаются в своём порядке после них.
    /// </summary>
    public static void Reorder(IReadOnlyList<Site> main)
    {
        var rest = All.Where(s => !main.Contains(s)).ToList();
        var order = main.Where(All.Contains).Concat(rest).ToList();
        if (order.SequenceEqual(All)) return;
        All = order;
        var configs = order.Select(s => s.Config).ToList();
        var others = Session.Data.Sites.Where(c => !configs.Contains(c)).ToList(); // без адреса (не загружены) — в конце, как были
        Session.Data.Sites.Clear();
        Session.Data.Sites.AddRange(configs.Concat(others));
        Session.SaveSoon();
        Changed?.Invoke();
    }

    /// <summary>Ищет логотип приложения у самого сайта; нашёл крупнее текущего — сохраняет и обновляет панели.</summary>
    public static async Task FetchIconAsync(Site site)
    {
        try
        {
            var r = await IconFetch.FetchBestAsync(site.StartUrl, site.IconUrl);
            if (r == null || r.Width <= site.IconWidth || !All.Contains(site)) return;
            Session.Files?.Write(Store.IconFile(site.Id), r.Png);
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(r.Png.AsBuffer());
            stream.Seek(0);
            var image = new BitmapImage { DecodePixelType = DecodePixelType.Logical };
            await image.SetSourceAsync(stream);
            site.SetIcon(image, r.Width);
            Changed?.Invoke();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
