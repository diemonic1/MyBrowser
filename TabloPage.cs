using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Встроенная стартовая страница «Табло» (Assets/tablo): часы, поиск, плитки, обои. Живёт по прежнему адресу
/// <see cref="UiSettings.DefaultStartUrl"/>, но сайт не запрашивается: ответы отдаёт программа из памяти — страница
/// открывается сразу и без сети. Адрес оставлен прежним нарочно: у страницы там уже лежат плитки и обои пользователя
/// (localStorage), откуда они один раз переезжают в файлы профиля, и StartUrl у других устройств синхронизации значит то же самое.
///
/// Настройки табло — файлы профиля tablo/settings.json и tablo/wallpaper: так они сами попадают в общий экспорт и в синхронизацию.
/// В страницу они вписываются прямо в HTML (не отдельным скриптом: скрипт мог бы подключить и прочитать любой сайт).
///
/// Обмен со страницей — строки «mb:tablo|{json}» (Assets/tablo/tablo.js, раздел «Связь с браузером»).
/// </summary>
public static class TabloPage
{
    public const string SettingsFile = SyncState.TabloDir + "settings.json";
    public const string WallpaperFile = SyncState.TabloDir + "wallpaper";

    private const string Origin = "https://bodaiot.github.io";
    private const string Folder = "/TabloPage/";
    private const string Page = "TabloPage.html";
    private const string WallpaperPath = "mb-wallpaper";
    private const string DataMark = "<!--mb-data-->";
    private const string TextsMark = "<!--mb-texts-->";
    private const string Prefix = "mb:tablo|";

    // ───────────────────────────── файлы страницы ─────────────────────────────

    /// <summary>Файлы страницы: читаются один раз, в фоне — к первому запросу они уже в памяти.</summary>
    private static readonly Task<Dictionary<string, byte[]>> Assets = Task.Run(() =>
    {
        var root = Path.Combine(AppContext.BaseDirectory, "Assets", "tablo");
        return Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(root, f).Replace('\\', '/'), Read, StringComparer.OrdinalIgnoreCase);
    });

    /// <summary>Файл страницы с текстами на языке интерфейса: до перезапуска язык не меняется, поэтому подставляются они один раз.</summary>
    private static byte[] Read(string path)
    {
        var bytes = File.ReadAllBytes(path);
        return Path.GetFileName(path) switch
        {
            Page => Encoding.UTF8.GetBytes(L.InHtml(Encoding.UTF8.GetString(bytes)).Replace(TextsMark, TextsHtml())),
            "panel.js" => Encoding.UTF8.GetBytes(L.InScript(Encoding.UTF8.GetString(bytes))),
            _ => bytes,
        };
    }

    /// <summary>Тексты для tablo.js и вид часов. Знаки &lt; &gt; &amp; внутри экранированы.</summary>
    private static string TextsHtml() => "<script type=\"application/json\" id=\"mb-texts\" data-clock=\"" + (L.Is24Hour ? "h23" : "h12") + "\">" + L.Page("tablo.") + "</script>";

    /// <summary>Начать читать файлы страницы, пока подключается движок.</summary>
    public static void Warm() => _ = Assets;

    private static string Mime(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".html" => "text/html; charset=utf-8",
        ".css" => "text/css; charset=utf-8",
        ".js" => "text/javascript; charset=utf-8",
        ".png" => "image/png",
        ".jpg" => "image/jpeg",
        ".woff2" => "font/woff2",
        ".ttf" => "font/ttf",
        _ => "application/octet-stream",
    };

    /// <summary>Файл страницы по адресу запроса; null — адрес не наш.</summary>
    private static string? FileOf(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.GetLeftPart(UriPartial.Authority).Equals(Origin, StringComparison.OrdinalIgnoreCase)
        && u.AbsolutePath.StartsWith(Folder, StringComparison.OrdinalIgnoreCase) ? u.AbsolutePath[Folder.Length..] : null;

    /// <summary>Адрес — встроенная стартовая страница.</summary>
    internal static bool IsPage(string? url) => string.Equals(FileOf(url), Page, StringComparison.OrdinalIgnoreCase);

    // ───────────────────────────── подключение к странице ─────────────────────────────

    /// <summary>Страницы, в которых табло может быть открыто: им рассылаются изменения из другого окна и с других устройств.</summary>
    private static readonly List<WeakReference<CoreWebView2>> Pages = new();

    /// <summary>Подключает табло к вкладке или стартовой странице. <paramref name="open"/> — открыть адрес закладки или файл с диска (адрес, в новой вкладке).</summary>
    /// <param name="keeps">Правки на самой странице (плитки, обои) сохраняются в открытый профиль; у инкогнито и другого профиля живут до её закрытия.
    /// У другого профиля на той же странице лежат его прежние плитки (localStorage), и она перенесла бы их в чужой профиль.</param>
    /// <param name="bookmarks">Искать ли в закладках открытого профиля.</param>
    public static void Attach(CoreWebView2 cw, bool keeps, bool bookmarks, Action<string, bool> open)
    {
        Pages.RemoveAll(p => !p.TryGetTarget(out _));
        Pages.Add(new WeakReference<CoreWebView2>(cw));
        cw.AddWebResourceRequestedFilter(Origin + Folder + "*", CoreWebView2WebResourceContext.All);
        cw.WebResourceRequested += (_, e) =>
        {
            try
            {
                if (FileOf(e.Request.Uri) is not { } file) return;
                if (Content(file) is not var (bytes, mime)) return;
                e.Response = cw.Environment.CreateWebResourceResponse(new MemoryStream(bytes, writable: false).AsRandomAccessStream(), 200, "OK",
                    "Content-Type: " + mime + "\r\nCache-Control: no-cache\r\nX-Content-Type-Options: nosniff");
            }
            catch (Exception ex) { Journal.Log(ex); }
        };
        var asked = new Asked();
        cw.WebMessageReceived += (_, e) =>
        {
            string? message;
            try { message = e.TryGetWebMessageAsString(); } catch { return; /* не строка */ }
            if (message == null || !message.StartsWith(Prefix, StringComparison.Ordinal) || !IsPage(e.Source)) return;
            try { OnMessage(cw, message[Prefix.Length..], keeps, bookmarks, open, asked); }
            catch (Exception ex) { Journal.Log(ex); }
        };
    }

    /// <summary>Обои табло загрузились (или сменились) — рамке окна пора взять цвет с готовой страницы.</summary>
    public static void OnWallpaper(CoreWebView2 cw, Action shown) => cw.WebMessageReceived += (_, e) =>
    {
        try { if (IsPage(e.Source) && e.TryGetWebMessageAsString() == Prefix + "{\"op\":\"shown\"}") shown(); }
        catch { /* не строка */ }
    };

    private static (byte[] Bytes, string Mime)? Content(string file)
    {
        var assets = Assets.GetAwaiter().GetResult();
        if (file.Equals(WallpaperPath, StringComparison.OrdinalIgnoreCase))
            return Data()?.Wallpaper is { } image ? (image, ImageMime(image)) : null;
        if (!assets.TryGetValue(file, out var bytes)) return null;
        if (!file.Equals(Page, StringComparison.OrdinalIgnoreCase)) return (bytes, Mime(file));
        var html = Encoding.UTF8.GetString(bytes).Replace(DataMark, DataHtml());
        return (Encoding.UTF8.GetBytes(html), Mime(file));
    }

    private static string ImageMime(byte[] b) => b switch
    {
        [0x89, 0x50, ..] => "image/png",
        [0xFF, 0xD8, ..] => "image/jpeg",
        [0x47, 0x49, 0x46, ..] => "image/gif",
        [0x42, 0x4D, ..] => "image/bmp",
        [0x52, 0x49, 0x46, 0x46, _, _, _, _, 0x57, 0x45, 0x42, 0x50, ..] => "image/webp",
        [_, _, _, _, 0x66, 0x74, 0x79, 0x70, 0x61, 0x76, 0x69, 0x66, ..] => "image/avif",
        _ => "application/octet-stream",
    };

    // ───────────────────────────── настройки табло ─────────────────────────────

    private sealed class Stored
    {
        public required ProfileFiles Files;
        public JsonObject? Settings;
        /// <summary>Умолчания, пока настройки не меняли: id плиток должны оставаться теми же.</summary>
        public JsonObject? Defaults;
        public byte[]? Wallpaper;
        /// <summary>Меняется вместе с картинкой: по нему страница узнаёт, что обои новые.</summary>
        public string? Version;

        public void SetWallpaper(byte[]? image)
        {
            Wallpaper = image is { Length: > 0 } ? image : null;
            Version = Wallpaper == null ? null : Convert.ToHexString(SHA1.HashData(Wallpaper))[..12].ToLowerInvariant();
        }
    }

    private static Stored? _data;

    /// <summary>Настройки табло открытого профиля (null — профиль закрыт). Только в потоке интерфейса.</summary>
    private static Stored? Data()
    {
        if (Session.Files is not { } files) return _data = null;
        if (_data?.Files == files) return _data;
        var data = new Stored { Files = files, Settings = files.ReadJson<JsonObject>(SettingsFile, JsonSerializerOptions.Default) };
        data.SetWallpaper(files.Read(WallpaperFile));
        return _data = data;
    }

    private static JsonObject DataJson() => new()
    {
        ["settings"] = Data()?.Settings?.DeepClone(),
        ["wallpaper"] = Data()?.Version is { } v ? WallpaperPath + "?v=" + v : null,
        ["search"] = SearchJson(),
    };

    /// <summary>Поисковик и кнопки поиска — из настроек браузера, своих у табло нет: те же, что в строке адреса.</summary>
    private static JsonObject SearchJson() => new()
    {
        ["url"] = UrlUtil.SearchUrl(Session.Ui.SearchEngine, ""),
        ["buttons"] = new JsonArray((Session.Ui.SearchButtons ?? SearchButton.Defaults()).Where(b => b.On).Select(b => (JsonNode)new JsonObject
        {
            ["builtin"] = b.Builtin,
            ["name"] = b.Name,
            ["hint"] = b.Hint,
            ["url"] = b.Url,
            ["icon"] = b.Icon?.StartsWith("res:") == true ? $"icons/btn-{b.Icon[4..]}.png" : b.Icon is { Length: > 0 } own ? own : null,
        }).ToArray()),
    };

    /// <summary>В настройках браузера сменили поисковик или кнопки поиска.</summary>
    public static void SearchChanged() => Broadcast(null);

    /// <summary>
    /// Данные для страницы. Обои — сразу стилем: они рисуются первым же кадром, не дожидаясь скрипта.
    /// Знаки &lt; &gt; &amp; в JSON экранирует сам сериализатор — закрыть тег script текст из настроек не может.
    /// </summary>
    private static string DataHtml()
    {
        var data = DataJson();
        var custom = data["settings"]?["wallpaper"] is JsonObject w && w["custom"] is JsonValue c && c.TryGetValue<bool>(out var on) && on;
        if (_show != null) { data["show"] = _show; _show = null; }
        var image = custom && data["wallpaper"] is { } own ? own.ToString() : "back1.jpg";
        return "<style>#bg{background-image:url(\"" + image + "\")}</style>\n"
            + "<script type=\"application/json\" id=\"mb-data\">" + data.ToJsonString(Safe) + "</script>";
    }

    private static readonly JsonSerializerOptions Safe = new() { Encoder = JavaScriptEncoder.Default };

    private static void Save(ProfileFiles files, string path, byte[]? bytes) =>
        SaveQueue.Enqueue(SaveQueue.Take("tablo:" + Session.Profile?.Id + ":" + path, () =>
        {
            if (bytes == null) files.Delete(path);
            else files.Write(path, bytes);
            UiThread.Post(SyncHub.Touch);
        }));

    /// <summary>Файлы табло пришли с другого устройства — открытые страницы перерисовываются.</summary>
    public static void Synced()
    {
        _data = null;
        Broadcast(null);
        Changed?.Invoke();
    }

    // ───────────────────────────── настройки табло из настроек браузера ─────────────────────────────

    /// <summary>Настройки или обои сменились на самой странице или пришли с другого устройства.</summary>
    public static event Action? Changed;

    private static JsonObject? _panel;

    /// <summary>Описание настроек табло (Assets/tablo/panel.js): вкладки, строки, шрифты, умолчания — общее со страницей.</summary>
    public static JsonObject Panel
    {
        get
        {
            if (_panel != null) return _panel;
            var js = Encoding.UTF8.GetString(Assets.GetAwaiter().GetResult()["panel.js"]);
            var from = js.IndexOf('{', js.IndexOf("const PANEL", StringComparison.Ordinal));
            return _panel = (JsonObject)JsonNode.Parse(js[from..(js.LastIndexOf('}') + 1)])!;
        }
    }

    /// <summary>
    /// Настройки, какими их видит страница: сохранённые поверх умолчаний (null — профиль закрыт). Менять — только через <see cref="Edit"/>.
    /// Пока не меняли ни разу, в <see cref="Stored.Settings"/> остаётся null: по нему страница узнаёт, что пора перенести старые настройки.
    /// </summary>
    public static JsonObject? Settings()
    {
        if (Data() is not { } data) return null;
        if (data.Settings is { } saved) return Merge(saved);
        return data.Defaults ??= Merge(null);
    }

    private static JsonObject Merge(JsonObject? saved)
    {
        var all = (JsonObject)Panel["defaults"]!.DeepClone();
        if (saved != null) Over(all, saved);
        FixFonts(all);
        if (all["items"] is not JsonArray) all["items"] = TabloDefaults.Items(Panel, "ru"); // свои настройки есть у всех, кому положен другой набор
        return all;
    }

    /// <summary>Шрифты, которые можно выбрать для этой настройки: у некоторых есть только цифры — они лишь для часов.</summary>
    public static JsonArray FontsFor(string path) =>
        new(Panel["fonts"]!.AsArray().Where(f => f!.AsArray().Count < 3 || f[2]!.ToString() == path).Select(f => f!.DeepClone()).ToArray());

    /// <summary>Убранный шрифт Special Sans и шрифт не на своём месте — на стандартный. То же — в loadSettings в tablo.js.</summary>
    private static void FixFonts(JsonObject all)
    {
        foreach (var part in new[] { "clock", "date", "search" })
        {
            if (all[part] is not JsonObject o) continue;
            var font = o["font"]?.ToString();
            var only = Panel["fonts"]!.AsArray().FirstOrDefault(f => f![0]!.ToString() == font)?.AsArray() is { Count: > 2 } own ? own[2]!.ToString() : null;
            if (font == "Special Sans" || only != null && only != part + ".font") o["font"] = Panel["defaults"]![part]!["font"]!.DeepClone();
        }
    }

    /// <summary>Как deepMerge в tablo.js.</summary>
    private static void Over(JsonObject target, JsonObject saved)
    {
        foreach (var (key, value) in saved)
            if (target[key] is JsonObject into && value is JsonObject from) Over(into, from);
            else if (target[key] is not JsonObject) target[key] = value?.DeepClone();
    }

    public static string NewId() => TabloDefaults.NewId();

    /// <summary>
    /// Профиль только что создан: на языках со своим набором (<see cref="TabloDefaults"/>) записать его сразу. Не вышло — набор будет русским.
    /// </summary>
    public static void Start(ProfileInfo created)
    {
        try
        {
            if (TabloDefaults.Starter(Panel, L.Code) is { } starter)
                new FolderFiles(ProfileStore.ProfileDir(created.Id)).WriteChecked(SettingsFile, Encoding.UTF8.GetBytes(starter.ToJsonString()));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Меняет настройки; запись и открытые страницы — чуть позже, одним разом: бегунок отдаёт десятки изменений в секунду.</summary>
    public static void Edit(Action<JsonObject> change)
    {
        if (Settings() is not { } settings || Data() is not { } data) return;
        change(settings);
        data.Settings = settings;
        if (_flush == data) return;
        _flush = data;
        _ = FlushSoonAsync();
    }

    private static Stored? _flush;

    private static async Task FlushSoonAsync()
    {
        await Task.Delay(100);
        Flush();
    }

    private static void Flush()
    {
        var data = _flush;
        _flush = null;
        if (data?.Settings == null || data != _data || Session.Files != data.Files) return; // профиль сменили или пришли данные с другого устройства
        Save(data.Files, SettingsFile, Encoding.UTF8.GetBytes(data.Settings.ToJsonString()));
        Broadcast(null);
    }

    /// <summary>Все настройки и плитки — по умолчанию для нынешнего языка, обои — стандартные.</summary>
    public static void Reset()
    {
        Edit(s =>
        {
            var fresh = Merge(TabloDefaults.Starter(Panel, L.Code));
            s.Clear();
            foreach (var (key, value) in fresh) s[key] = value?.DeepClone();
        });
        SetWallpaper(null);
    }

    public static void ResetItems() => Edit(s => s["items"] = TabloDefaults.Items(Panel, L.Code));

    /// <summary>Свои обои; null — вернуть стандартные. false — файл не картинка.</summary>
    public static bool SetWallpaper(byte[]? image)
    {
        if (Data() is not { } data || image != null && ImageMime(image) == "application/octet-stream") return false;
        Edit(s => s["wallpaper"]!["custom"] = image != null);
        data.SetWallpaper(image);
        Save(data.Files, WallpaperFile, data.Wallpaper);
        Flush();
        return true;
    }

    /// <summary>Обои, которые сейчас на табло.</summary>
    public static byte[] Wallpaper() => Data() is { Wallpaper: { } own } && Settings()?["wallpaper"]?["custom"]?.ToJsonString() == "true"
        ? own : Assets.GetAwaiter().GetResult()["back1.jpg"];

    private static JsonObject? _show;

    /// <summary>Просит страницу показать что-то самой: { what: "tile", id } — окно правки плитки, { what: "folder" } — анимацию. null — та, что сейчас откроется.</summary>
    public static void Show(CoreWebView2? page, JsonObject show)
    {
        Edit(_ => { }); // id стандартных плиток должны быть у страницы те же
        Flush();
        if (page != null)
        {
            show["op"] = "show";
            Post(page, show);
        }
        else _show = show;
    }

    /// <summary>
    /// Открыт другой профиль (или никакой): табло в окнах инкогнито пережили смену и показывают ещё прежний. Остальные страницы закрыты вместе
    /// со своим профилем.
    /// </summary>
    public static void ProfileChanged() => Broadcast(null);

    private static void Broadcast(CoreWebView2? except)
    {
        var message = DataJson();
        message["op"] = "data";
        foreach (var page in Pages.ToList())
            if (page.TryGetTarget(out var cw) && cw != except) Post(cw, message);
    }

    private static void Post(CoreWebView2 cw, JsonObject message)
    {
        try { if (IsPage(cw.Source)) cw.PostWebMessageAsString(Prefix + message.ToJsonString()); }
        catch { /* страница закрылась */ }
    }

    // ───────────────────────────── сообщения страницы ─────────────────────────────

    private static void OnMessage(CoreWebView2 cw, string json, bool keeps, bool bookmarks, Action<string, bool> open, Asked asked)
    {
        if (JsonNode.Parse(json) is not JsonObject m) return;
        switch (m["op"]?.ToString())
        {
            case "save" or "wallpaper" when !keeps: break;
            case "save" when m["settings"] is JsonObject settings && Data() is { } data:
                if (JsonNode.DeepEquals(settings, data.Settings)) return;
                data.Settings = (JsonObject)settings.DeepClone();
                Save(data.Files, SettingsFile, Encoding.UTF8.GetBytes(data.Settings.ToJsonString()));
                Broadcast(cw);
                Changed?.Invoke();
                break;
            case "wallpaper" when Data() is { } data:
                data.SetWallpaper(m["image"]?.ToString() is { Length: > 0 } image ? Convert.FromBase64String(image) : null);
                Save(data.Files, WallpaperFile, data.Wallpaper);
                Broadcast(null); // и самой странице: ей нужен адрес новой картинки
                Changed?.Invoke();
                break;
            case "find":
                asked.Query = m["q"]?.ToString() ?? "";
                _ = FindAsync(cw, asked.Query, bookmarks);
                _ = FindServicesAsync(cw, asked.Query, asked);
                _ = FindWebAsync(cw, asked.Query, asked);
                break;
            case "weather" when m["lat"] is JsonValue lat && m["lon"] is JsonValue lon:
                _ = WeatherAsync(cw, m["key"]?.ToString(), lat.GetValue<double>(), lon.GetValue<double>());
                break;
            case "cities":
                _ = CitiesAsync(cw, m["q"]?.ToString() ?? "");
                break;
            case "open" when bookmarks && m["url"]?.ToString() is { } url:
                // Только адреса закладок: остальное страница открывает обычным переходом.
                if (Session.Bookmarks.AllLinks().Any(n => n.Url == url)) open(url, m["newTab"]?.GetValue<bool>() == true);
                break;
            case "file" when UrlUtil.DiskFileUrl(m["path"]?.ToString()) is { } file: // в поиске набран путь: сама страница https на file:// перейти не может
                open(file, m["newTab"]?.GetValue<bool>() == true);
                break;
        }
    }

    /// <summary>Погода в городе, выбранном в настройках табло; нет ответа — null, страница спросит позже.</summary>
    private static async Task WeatherAsync(CoreWebView2 cw, string? key, double latitude, double longitude)
    {
        try { Post(cw, new JsonObject { ["op"] = "weather", ["key"] = key, ["weather"] = await OpenMeteo.WeatherAsync(latitude, longitude) }); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static async Task CitiesAsync(CoreWebView2 cw, string q)
    {
        try { Post(cw, new JsonObject { ["op"] = "cities", ["q"] = q, ["list"] = await OpenMeteo.CitiesAsync(q) }); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Что в строке поиска страницы набрано последним.</summary>
    private sealed class Asked { public string Query = ""; }

    /// <summary>Популярные сервисы для строки поиска табло. Спрашиваем, когда набор на миг остановился, а не на каждую букву.</summary>
    private static async Task FindServicesAsync(CoreWebView2 cw, string q, Asked asked)
    {
        try
        {
            await Task.Delay(120);
            if (asked.Query != q) return;
            var found = await SiteSuggest.FindAsync(q.Trim());
            if (asked.Query != q) return;
            var icons = await Task.WhenAll(found.Select(SiteSuggest.IconAsync));
            Post(cw, new JsonObject
            {
                ["op"] = "services",
                ["q"] = q,
                ["list"] = new JsonArray(found.Select((s, i) => (JsonNode)Row(s.Title, s.Url, s.Host, icons[i])).ToArray()),
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Подсказки поисковика, выбранного в настройках браузера, — те же, что под строкой адреса.</summary>
    private static async Task FindWebAsync(CoreWebView2 cw, string q, Asked asked)
    {
        await Task.Delay(120);
        if (asked.Query != q) return;
        List<string> found = [];
        if (SiteSuggest.IsQuery(q.Trim()))
            try { found = await SearchSuggest.FetchAsync(Session.Ui.SearchEngine, q.Trim(), CancellationToken.None); }
            catch { /* нет сети — без подсказок поисковика */ }
        if (asked.Query != q) return;
        Post(cw, new JsonObject { ["op"] = "web", ["q"] = q, ["list"] = new JsonArray(found.Select(t => (JsonNode)t).ToArray()) });
    }

    private static JsonObject Row(string title, string url, string host, byte[]? icon) => new()
    {
        ["title"] = title,
        ["url"] = url,
        ["host"] = host,
        ["icon"] = icon != null ? "data:image/png;base64," + Convert.ToBase64String(icon) : null,
    };

    /// <summary>Закладки для строки поиска табло — те же, что под строкой адреса, вместе с иконками.</summary>
    private static async Task FindAsync(CoreWebView2 cw, string q, bool bookmarks)
    {
        try
        {
            var files = Session.Files;
            var found = !bookmarks || q.Trim().Length == 0 ? [] : MainWindow.MatchBookmarks(q.Trim()).Select(n => (n.Title, Url: n.Url!)).ToList();
            var icons = await Task.Run(() => found.Select(n => BookmarkIcons.CurrentBytes(files, n.Url, false)).ToList());
            if (Session.Files != files) return; // профиль сменили
            Post(cw, new JsonObject
            {
                ["op"] = "found",
                ["q"] = q,
                ["list"] = new JsonArray(found.Select((n, i) => (JsonNode)Row(n.Title.Length > 0 ? n.Title : n.Url, n.Url,
                    MainWindow.BookmarkHost(n.Url), icons[i])).ToArray()),
            });
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
