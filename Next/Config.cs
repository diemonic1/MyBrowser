using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace MyBrowser.Next;

// Настройки и данные профиля — те же файлы и те же имена, что у WPF-версии (Models.cs, Profiles.cs).
// Пока здесь копия нужной части; на этапе 3 плана модели переедут в общую библиотеку MyBrowser.Core.

public enum EdgeSide { Left, Right, Top, Bottom }
public enum EdgeMonitors { All, PrimaryOnly, AllExceptPrimary }
public enum EdgeMode { OnlyInTray, Always, Off }
public enum PopupSlide { Auto, FromLeft, FromTop, FromRight, FromBottom }
public enum BadgeCorner { BottomRight, BottomLeft, TopRight, TopLeft }
public enum ActiveStyle { Bar, Backdrop, None }
public enum LoadedStyle { Bar, Dim }
public enum PopupLayout { CenterCompact, WideStart, WideCenter, Fullscreen, TallCenter }
public enum PopupSource { Edge, Sidebar }
public enum SearchEngine { Google, Yandex }
public enum SidebarAlign { Top, Center, Bottom }

/// <summary>Где и какого размера был попап приложения. Размер — в единицах интерфейса, место — в пикселях экрана.</summary>
public sealed class PopupPlace
{
    public PopupLayout Layout { get; set; } = PopupLayout.CenterCompact;
    public double Width { get; set; }
    public double Height { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
    /// <summary>То же место и размер долями рабочей области монитора (0…1).</summary>
    public double? RelX { get; set; }
    public double? RelY { get; set; }
    public double? RelW { get; set; }
    public double? RelH { get; set; }
}

public sealed class SiteConfig
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Preload { get; set; }
    public bool KeepAlive { get; set; }
    public bool Extra { get; set; }
    public PopupPlace? Popup { get; set; }
    public PopupPlace? SidebarPopup { get; set; }
}

public sealed class ProfileInfo
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public bool IsDefault { get; set; }
    public JsonElement? Crypto { get; set; }
    [JsonIgnore] public bool HasPassword => Crypto is { ValueKind: not JsonValueKind.Null };
}

/// <summary>Настройки интерфейса — часть, нужная всплывающей панели и попапу (значения по умолчанию — как в WPF-версии).</summary>
public sealed class UiSettings
{
    public bool HardwareAcceleration { get; set; } = true;

    // основное окно
    public string StartUrl { get; set; } = "https://www.google.com/";
    public SearchEngine SearchEngine { get; set; } = SearchEngine.Google;
    public bool ShowSidebar { get; set; } = true;
    public double SidebarWidth { get; set; } = 44;
    public SidebarAlign SidebarAlign { get; set; } = SidebarAlign.Bottom;
    public double SidebarScale { get; set; } = 1;
    public double TabTextSize { get; set; } = 13;
    public string TabTextColor { get; set; } = "#DDDDDD";
    public double BookmarkIconPx { get; set; } = 16;
    public EdgeSide EdgeSide { get; set; } = EdgeSide.Left;
    public EdgeMonitors EdgeMonitors { get; set; } = EdgeMonitors.All;
    public EdgeMode EdgeMode { get; set; } = EdgeMode.Always;
    public double EdgeScale { get; set; } = 1;
    public double EdgeOffset { get; set; }
    public int TriggerDistance { get; set; } = 20;
    public bool ShowHandle { get; set; }
    public int HoverDelayMs { get; set; } = 10;

    public string PanelColor { get; set; } = "#1B1B1F";
    public double PanelOpacity { get; set; } = 1.0;
    public double PanelRadius { get; set; } = 16;
    public double PanelPadding { get; set; }
    public bool PanelNotch { get; set; } = true;
    public bool PanelGlass { get; set; } = true;
    public double GlowIntensity { get; set; } = 0.25;
    public double AnimationMs { get; set; } = 140;

    public double TileSize { get; set; } = 38;
    public double IconSize { get; set; } = 26;
    public double BadgeSize { get; set; } = 18;
    public double OpenButtonSize { get; set; } = 16;
    public double TileGap { get; set; } = 5;
    public double OpenButtonGap { get; set; } = 11;
    public string BadgeColor { get; set; } = "#E5484D";
    public BadgeCorner BadgeCorner { get; set; } = BadgeCorner.BottomRight;

    public LoadedStyle LoadedStyle { get; set; } = LoadedStyle.Dim;
    public ActiveStyle ActiveStyle { get; set; } = ActiveStyle.Bar;
    public string ActiveBarColor { get; set; } = "#FFFFFF";
    public double ActiveBarLength { get; set; } = 15;
    public string ActiveBackdropColor { get; set; } = "#FFFFFF";
    public double ActiveBackdropOpacity { get; set; } = 0.16;
    public double ActiveBackdropSize { get; set; } = 100;

    public PopupSlide PopupSlide { get; set; } = PopupSlide.Auto;
    public double PopupShadowOpacity { get; set; } = 0.6;
    public double PopupShadowSize { get; set; } = 40;
    public double PanelShadowOpacity { get; set; } = 0.45;
    public double PanelShadowSize { get; set; } = 18;
}

public sealed class AppConfig
{
    public List<ProfileInfo> Profiles { get; set; } = new();
    public string? LastPlainProfileId { get; set; }
    public UiSettings Ui { get; set; } = new();
}

public sealed class ProfileData
{
    public List<SiteConfig> Sites { get; set; } = new();
}

/// <summary>Адреса: что ввели в строку адреса, стартовая ли это страница (как UrlUtil в WPF-версии).</summary>
public static class Url
{
    public static string HostOf(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return "";
        var h = u.Host;
        return h.StartsWith("www.") ? h[4..] : h;
    }

    /// <summary>Приводит ввод к адресу сайта; null, если это не похоже на адрес.</summary>
    public static string? TryNormalizeSite(string text)
    {
        text = text.Trim();
        if (text.Length == 0) return null;
        if (!text.Contains("://"))
        {
            if (text.Contains(' ')) return null;
            var local = text.StartsWith("localhost", StringComparison.OrdinalIgnoreCase);
            if (!local && !text.Contains('.')) return null;
            text = (local ? "http://" : "https://") + text;
        }
        return Uri.TryCreate(text, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https") ? u.ToString() : null;
    }

    /// <summary>Адрес или поисковый запрос из строки адреса.</summary>
    public static string Normalize(string text, SearchEngine engine) => TryNormalizeSite(text) ?? Search(engine, text);

    public static string Search(SearchEngine engine, string text) =>
        (engine == SearchEngine.Yandex ? "https://yandex.ru/search/?text=" : "https://www.google.com/search?q=")
        + Uri.EscapeDataString(text.Trim());

    private static readonly System.Text.RegularExpressions.Regex GoogleHost =
        new(@"^(www\.)?google\.[a-z.]+$", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    private static bool IsGoogleHome(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && GoogleHost.IsMatch(u.Host) && u.AbsolutePath == "/";

    /// <summary>Адрес — это стартовая страница (тот же сайт и путь, без учёта www и параметров).</summary>
    public static bool IsStartPage(string? url, string startUrl)
    {
        if (string.IsNullOrEmpty(url) || url == "about:blank") return true;
        if (IsGoogleHome(startUrl) && IsGoogleHome(url)) return true;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var a) || !Uri.TryCreate(startUrl, UriKind.Absolute, out var b)) return false;
        return HostOf(url) == HostOf(startUrl) && a.AbsolutePath.TrimEnd('/') == b.AbsolutePath.TrimEnd('/');
    }
}

/// <summary>Чтение настроек и приложений открытого профиля (из копии данных новой версии) и запись мест попапов.</summary>
public static class Config
{
    public static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string ConfigPath => Path.Combine(NextStore.Dir, "config.json");

    public static AppConfig LoadApp()
    {
        foreach (var path in new[] { ConfigPath, ConfigPath + ".bak" })
        {
            try
            {
                if (File.Exists(path) && JsonSerializer.Deserialize<AppConfig>(File.ReadAllBytes(path), Json) is { } c) return c;
            }
            catch (Exception ex) { NextStore.Log(ex); }
        }
        return new AppConfig();
    }

    /// <summary>Профиль, с которого стартуем: последний открытый без пароля, иначе основной.</summary>
    public static ProfileInfo? StartProfile(AppConfig app) =>
        app.Profiles.FirstOrDefault(p => p.Id == app.LastPlainProfileId && !p.HasPassword)
        ?? app.Profiles.FirstOrDefault(p => p.IsDefault)
        ?? app.Profiles.FirstOrDefault(p => !p.HasPassword);

    public static string ProfileDir(string id) => Path.Combine(NextStore.Dir, "profiles", id);

    private static string DataPath(string profileId) => Path.Combine(ProfileDir(profileId), "profile.json");

    public static ProfileData LoadData(string profileId)
    {
        foreach (var path in new[] { DataPath(profileId), DataPath(profileId) + ".bak" })
        {
            try
            {
                if (File.Exists(path) && JsonSerializer.Deserialize<ProfileData>(File.ReadAllBytes(path), Json) is { } d) return d;
            }
            catch (Exception ex) { NextStore.Log(ex); }
        }
        return new ProfileData();
    }

    /// <summary>Иконка приложения: файл icons/&lt;id&gt;.png в папке профиля (null — иконки нет).</summary>
    public static string? IconPath(string profileId, string siteId)
    {
        var p = Path.Combine(ProfileDir(profileId), "icons", siteId + ".png");
        return File.Exists(p) ? p : null;
    }

    private static readonly object WriteLock = new();

    /// <summary>
    /// Запоминает место попапа приложения в profile.json. Меняется только это поле: всё остальное в файле
    /// (вкладки, уведомления, расширения…) остаётся как было, даже то, чего новая версия ещё не знает.
    /// </summary>
    public static void SavePlace(string profileId, string siteId, PopupSource source, PopupPlace? place)
    {
        var path = DataPath(profileId);
        var key = source == PopupSource.Sidebar ? "SidebarPopup" : "Popup";
        var value = place == null ? null : JsonSerializer.SerializeToNode(place, Json);
        Task.Run(() =>
        {
            lock (WriteLock)
            {
                try
                {
                    if (!File.Exists(path)) return;
                    var root = JsonNode.Parse(File.ReadAllBytes(path));
                    if (root?["Sites"] is not JsonArray sites) return;
                    var site = sites.OfType<JsonObject>().FirstOrDefault(s => (string?)s["Id"] == siteId);
                    if (site == null) return;
                    site[key] = value;
                    var tmp = path + ".tmp";
                    File.WriteAllText(tmp, root.ToJsonString(Json));
                    if (File.Exists(path)) File.Copy(path, path + ".bak", true);
                    File.Move(tmp, path, true);
                }
                catch (Exception ex) { NextStore.Log(ex); }
            }
        });
    }

    /// <summary>Цвет из строки «#RRGGBB» / «#AARRGGBB».</summary>
    public static Windows.UI.Color ParseColor(string? text, Windows.UI.Color fallback)
    {
        var s = (text ?? "").Trim().TrimStart('#');
        try
        {
            if (s.Length == 6) return Windows.UI.Color.FromArgb(255, Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16), Convert.ToByte(s[4..6], 16));
            if (s.Length == 8) return Windows.UI.Color.FromArgb(Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16), Convert.ToByte(s[4..6], 16), Convert.ToByte(s[6..8], 16));
        }
        catch { /* не цвет */ }
        return fallback;
    }

    public static Windows.UI.Color Lighten(Windows.UI.Color c, int d) => Windows.UI.Color.FromArgb(255,
        (byte)Math.Min(255, c.R + d), (byte)Math.Min(255, c.G + d), (byte)Math.Min(255, c.B + d));
}
