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

    public static void Load(TabContext context, IEnumerable<SiteConfig> configs) =>
        All = configs.Where(s => !string.IsNullOrWhiteSpace(s.Url)).Select(s => new Site(s, context)).ToList();

    public static Site Add(string url, string name, string? iconUrl, bool extra, byte[]? png)
    {
        var sc = new SiteConfig { Id = Guid.NewGuid().ToString("N"), Url = url, Name = name, IconUrl = iconUrl, Extra = extra };
        if (png != null) Session.Files?.Write(Store.IconFile(sc.Id), png);
        Session.Data.Sites.Add(sc);
        var site = new Site(sc, TabContext.Open);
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

    /// <summary>
    /// Список приложений после синхронизации. Оставшиеся приложения — те же объекты (их страницы не перезагружаются),
    /// у кого сменились название или адрес — перерисуются; удалённые на другом устройстве закрываются.
    /// </summary>
    public static void ApplySynced(List<SiteConfig> configs)
    {
        var list = new List<Site>();
        foreach (var c in configs.Where(c => !string.IsNullOrWhiteSpace(c.Url)))
            list.Add(All.FirstOrDefault(s => s.Config == c) ?? new Site(c, TabContext.Open));
        var added = list.Except(All).ToList();
        foreach (var gone in All.Except(list).ToList())
        {
            Edge?.Release(gone);
            gone.Unload();
        }
        All = list;
        if (!ReferenceEquals(Session.Data.Sites, configs))
        {
            var copy = configs.ToList();
            Session.Data.Sites.Clear();
            Session.Data.Sites.AddRange(copy);
        }
        Session.SaveSoon();
        Changed?.Invoke();
        foreach (var site in added.Where(s => s.Preload)) Edge?.Preload(site);
    }

    /// <summary>Файл значка приложения заменён (синхронизация).</summary>
    public static async Task ReloadIconAsync(Site site)
    {
        try
        {
            if (Site.BuiltinIcon(site.StartUrl) != null || Session.Files is not { } files) return;
            if (await Task.Run(() => files.Read(Store.IconFile(site.Id))) is not { } png || !All.Contains(site)) return;
            var image = await TabIcons.DecodeAsync(png);
            site.SetIcon(image, image.PixelWidth);
            Changed?.Invoke();
        }
        catch (Exception ex) { Journal.Log(ex); }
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

    /// <summary>
    /// Уточняет значок приложения по его открытой странице (RefreshSiteIconAsync WPF-версии): значок, который показала страница, и иконки,
    /// которые она объявляет (&lt;link rel=icon&gt;, apple-touch-icon); берётся самая крупная, если она крупнее нынешней.
    /// Адрес самой страницы программа не запрашивает — только картинки, названные открытой страницей. До 3 попыток за сеанс, пока меньше 128 px.
    /// </summary>
    public static async Task RefreshIconFromPageAsync(Site site, Microsoft.Web.WebView2.Core.CoreWebView2 cw)
    {
        if (site.IconWidth >= 128 || site.IconAttempts >= 3) return;
        site.IconAttempts++;
        try
        {
            await Task.Delay(1500); // страница успевает подставить свои <link> (одностраничные сайты дописывают их скриптом)
            if (site.View?.CoreWebView2 != cw) return;
            IconFetch.Result? best = null;

            // Значок, который показала сама страница, — без сети.
            using (var stream = await cw.GetFaviconAsync(Microsoft.Web.WebView2.Core.CoreWebView2FaviconImageFormat.Png))
            {
                if (stream != null && stream.Size > 0)
                {
                    using var memory = new System.IO.MemoryStream();
                    await stream.AsStreamForRead().CopyToAsync(memory);
                    best = await IconFetch.FromBytesAsync(memory.ToArray());
                }
            }

            var raw = await cw.ExecuteScriptAsync(NotifyScripts.DeclaredIcons);
            var json = System.Text.Json.JsonSerializer.Deserialize<string>(raw);
            if (!string.IsNullOrEmpty(json))
            {
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var declared = doc.RootElement.EnumerateArray()
                    .Select(el => (Url: el.GetProperty("h").GetString() ?? "", Size: el.GetProperty("s").GetInt32()))
                    .Where(x => x.Url.Length > 0).OrderByDescending(x => x.Size).Select(x => x.Url).Distinct().Take(6);
                foreach (var url in declared)
                {
                    if (best is { Width: >= 128 }) break;
                    var r = await IconFetch.FetchOneAsync(url);
                    if (r != null && (best == null || r.Width > best.Width)) best = r;
                }
            }

            if (best == null || best.Width <= site.IconWidth || !All.Contains(site)) return;
            site.Context.Store.Files?.Write(MyBrowser.Store.IconFile(site.Id), best.Png);
            site.SetIcon(await TabIcons.DecodeAsync(best.Png), best.Width);
            Changed?.Invoke();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Ищет логотип приложения у самого сайта; нашёл крупнее текущего — сохраняет и обновляет панели.</summary>
    public static async Task FetchIconAsync(Site site)
    {
        try
        {
            var r = await IconFetch.FetchBestAsync(site.StartUrl, site.IconUrl);
            if (r == null || r.Width <= site.IconWidth || !All.Contains(site)) return;
            site.Context.Store.Files?.Write(MyBrowser.Store.IconFile(site.Id), r.Png);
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
