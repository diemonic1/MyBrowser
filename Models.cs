using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

public abstract class Notify : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        return true;
    }

    protected void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}

/// <summary>Страница со своим WebView2: либо сайт на боковой панели, либо обычная вкладка.</summary>
public abstract class PageHost : Notify
{
    public WebView2 View { get; private set; } = new();

    /// <summary>Заменяет страницу новой, ещё не созданной: старую нужно освободить самому.</summary>
    public WebView2 ResetView()
    {
        var old = View;
        View = new WebView2();
        return old;
    }

    /// <summary>Профиль WebView2: у каждого сайта панели свой, у вкладок общий. Профиль = отдельные куки и хранилище.</summary>
    public string ProfileName { get; init; } = "main";

    public bool IsLoading { get; set; }

    private string _title = "";
    public string Title
    {
        get => _title;
        set { if (Set(ref _title, value)) Raise(nameof(DisplayTitle)); }
    }

    private string _url = "";
    public string Url
    {
        get => _url;
        set { if (Set(ref _url, value)) Raise(nameof(DisplayTitle)); }
    }

    private ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set => Set(ref _icon, value); }

    /// <summary>Ширина текущей иконки в пикселях: лучшую иконку не заменяем худшей.</summary>
    public int IconWidth { get; set; }

    private bool _isActive;
    public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }

    public virtual string DisplayTitle
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(Title)) return Title;
            var host = UrlUtil.HostOf(Url);
            return host.Length > 0 ? host : "Загрузка…";
        }
    }
}

public sealed class PinnedSite : PageHost
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string StartUrl { get; init; }
    public string? IconOverride { get; init; }
    public int IconAttempts { get; set; }

    private int _badge;
    public int Badge
    {
        get => _badge;
        set
        {
            if (!Set(ref _badge, value)) return;
            Raise(nameof(BadgeText));
            Raise(nameof(HasBadge));
        }
    }

    /// <summary>Счётчик из заголовка страницы («(3) Discord»).</summary>
    public int TitleBadge { get; set; }

    /// <summary>Счётчик, который нашёл скрипт на странице; -1 — скрипт его не знает, берём из заголовка.</summary>
    public int ScriptBadge { get; set; } = -1;

    public void UpdateBadge() => Badge = ScriptBadge >= 0 ? ScriptBadge : TitleBadge;

    public string BadgeText => _badge > 99 ? "99+" : _badge.ToString();
    public bool HasBadge => _badge > 0;

    /// <summary>Сайт сейчас открыт во всплывающем окне у края экрана.</summary>
    private bool _isInPopup;
    public bool IsInPopup { get => _isInPopup; set => Set(ref _isInPopup, value); }

    /// <summary>Загружать страницу сразу при запуске приложения.</summary>
    private bool _preload;
    public bool Preload { get => _preload; set => Set(ref _preload, value); }

    /// <summary>Не выгружать страницу из памяти, когда закрывается всплывающее окно.</summary>
    private bool _keepAlive;
    public bool KeepAlive { get => _keepAlive; set => Set(ref _keepAlive, value); }

    /// <summary>Страница создана и живёт в памяти.</summary>
    private bool _isAlive;
    public bool IsAlive { get => _isAlive; set => Set(ref _isAlive, value); }

    /// <summary>Последний снимок окна сервиса: из него строится анимация открытия (в памяти, не сохраняется).</summary>
    public ImageSource? Snapshot { get; set; }

    /// <summary>Своё запомненное место и размер всплывающего окна этого сервиса.</summary>
    public PopupPlace? Popup { get; set; }

    public override string DisplayTitle => Name;
    public string Letter => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
    public Brush LetterBrush => BrandBrush.For(Name);
}

public sealed class BrowserTab : PageHost
{
    private bool _isNewTab;
    public bool IsNewTab
    {
        get => _isNewTab;
        set { if (Set(ref _isNewTab, value)) Raise(nameof(DisplayTitle)); }
    }

    public override string DisplayTitle => IsNewTab ? "Новая вкладка" : base.DisplayTitle;
}

public static class BrandBrush
{
    private static readonly Color[] Palette =
    {
        Color.FromRgb(0x5B, 0x8D, 0xEF), Color.FromRgb(0xE0, 0x6C, 0x75), Color.FromRgb(0x56, 0xB6, 0x8B),
        Color.FromRgb(0xD1, 0x9A, 0x66), Color.FromRgb(0xA0, 0x7A, 0xE0), Color.FromRgb(0x4F, 0xB3, 0xC9),
    };

    public static Brush For(string seed)
    {
        var h = 0;
        foreach (var c in seed) h = unchecked(h * 31 + c);
        var b = new SolidColorBrush(Palette[Math.Abs(h % Palette.Length)]);
        b.Freeze();
        return b;
    }
}

public sealed class SiteConfig
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public string? IconUrl { get; set; }
    public bool Preload { get; set; }
    public bool KeepAlive { get; set; }
    public PopupPlace? Popup { get; set; }
}

/// <summary>Где и какого размера было окно сервиса у края экрана. Размер — в единицах WPF, место — в пикселях экрана.</summary>
public sealed class PopupPlace
{
    /// <summary>Раскладка окна; конкретные размер и место (если окно двигали) — поверх неё.</summary>
    public PopupLayout Layout { get; set; } = PopupLayout.CenterCompact;

    public double Width { get; set; }
    public double Height { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }
}

public sealed class AppConfig
{
    public List<SiteConfig> Sites { get; set; } = new();

    /// <summary>До какого момента (UTC) включён режим «не беспокоить».</summary>
    public DateTime? DndUntilUtc { get; set; }

    public UiSettings Ui { get; set; } = new();
}

public enum EdgeSide { Left, Right, Top, Bottom }

public enum EdgeMonitors { All, PrimaryOnly, AllExceptPrimary }

public enum EdgeMode { OnlyInTray, Always, Off }

/// <summary>Откуда выезжает окно сервиса.</summary>
public enum PopupSlide { Auto, FromLeft, FromTop, FromRight, FromBottom }

/// <summary>К какому краю боковой панели браузера прижаты иконки сервисов.</summary>
public enum SidebarAlign { Top, Center, Bottom }

/// <summary>В каком углу иконки показывать счётчик непрочитанных.</summary>
public enum BadgeCorner { BottomRight, BottomLeft, TopRight, TopLeft }

public static class BadgeLayout
{
    /// <summary>Выравнивание и отступ счётчика: <paramref name="overhang"/> — насколько он выступает за иконку.</summary>
    public static (HorizontalAlignment H, VerticalAlignment V, Thickness Margin) For(BadgeCorner corner, double inset, double overhang)
    {
        var right = corner is BadgeCorner.BottomRight or BadgeCorner.TopRight;
        var bottom = corner is BadgeCorner.BottomRight or BadgeCorner.BottomLeft;
        var x = inset - overhang;
        return (right ? HorizontalAlignment.Right : HorizontalAlignment.Left,
                bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top,
                new Thickness(right ? 0 : x, bottom ? 0 : x, right ? x : 0, bottom ? x : 0));
    }
}

/// <summary>Как раскладывается окно сервиса: узкое как телефон, широкое у края, широкое по центру.</summary>
public enum PopupLayout { CenterCompact, WideStart, WideCenter }

/// <summary>Настройки интерфейса: боковая панель браузера и системная панель у края экрана.</summary>
public sealed class UiSettings
{
    public EdgeSide EdgeSide { get; set; } = EdgeSide.Top;
    public EdgeMonitors EdgeMonitors { get; set; } = EdgeMonitors.All;
    public EdgeMode EdgeMode { get; set; } = EdgeMode.Always;

    /// <summary>Масштаб боковой панели в окне браузера.</summary>
    public double SidebarScale { get; set; } = 0.8;

    /// <summary>Ширина боковой панели браузера (до масштаба).</summary>
    public double SidebarWidth { get; set; } = 64;

    /// <summary>Иконки в боковой панели браузера прижаты к низу, центру или верху.</summary>
    public SidebarAlign SidebarAlign { get; set; } = SidebarAlign.Bottom;

    /// <summary>Масштаб системной панели у края экрана.</summary>
    public double EdgeScale { get; set; } = 1.1;

    /// <summary>Сдвиг панели вдоль края: 0 — по центру, -1 и 1 — до упора в угол.</summary>
    public double EdgeOffset { get; set; }

    /// <summary>За сколько пикселей до края экрана панель начинает открываться (0 — только вплотную).</summary>
    public int TriggerDistance { get; set; } = 6;

    /// <summary>Тонкий «язычок» на месте панели, пока она закрыта.</summary>
    public bool ShowHandle { get; set; }

    /// <summary>Сколько курсор должен постоять у края, прежде чем панель откроется (мс).</summary>
    public int HoverDelayMs { get; set; } = 90;

    // ── вид панели ──
    public string PanelColor { get; set; } = "#1B1B1F";
    public double PanelOpacity { get; set; } = 1.0;
    public double PanelRadius { get; set; } = 16;
    public double PanelPadding { get; set; } = 1;
    /// <summary>Вогнутые «плечи», которыми панель перетекает в край экрана, как чёлка.</summary>
    public bool PanelNotch { get; set; } = true;
    /// <summary>Стекло: мягкий свет под курсором и тонкая кромка.</summary>
    public bool PanelGlass { get; set; } = true;
    /// <summary>Яркость света под курсором, 0–1.</summary>
    public double GlowIntensity { get; set; } = 0.25;
    public double AnimationMs { get; set; } = 240;

    // ── квадратики сервисов ──
    /// <summary>Размер ячейки под иконку на панели — от него зависит размер самой панели. В настройках не меняется.</summary>
    public double TileSize { get; set; } = 38;
    /// <summary>Размер самой иконки сервиса (панель от него не меняется).</summary>
    public double IconSize { get; set; } = 24;
    /// <summary>Размер счётчика непрочитанных на панели.</summary>
    public double BadgeSize { get; set; } = 15;
    /// <summary>Размер значка кнопки «Открыть браузер» на панели.</summary>
    public double OpenButtonSize { get; set; } = 16;
    /// <summary>Расстояние между иконками сервисов (и на панели у края, и в боковой панели браузера).</summary>
    public double TileGap { get; set; } = 7;
    /// <summary>Расстояние от последнего сервиса до кнопки «Открыть браузер» на панели.</summary>
    public double OpenButtonGap { get; set; } = 7;
    /// <summary>Цвет счётчика непрочитанных — и у края экрана, и в боковой панели браузера.</summary>
    public string BadgeColor { get; set; } = "#30A46C";
    public BadgeCorner BadgeCorner { get; set; } = BadgeCorner.BottomRight;

    // ── окно сервиса ──
    /// <summary>Окно сервиса выезжает при открытии и уезжает при закрытии.</summary>
    public bool PopupAnimation { get; set; } = true;
    /// <summary>Откуда выезжает окно: «авто» — со стороны панели (широкое «от начала края» — слева).</summary>
    public PopupSlide PopupSlide { get; set; } = PopupSlide.Auto;

    // ── тени: насыщенность 0–1, размер — насколько далеко тень расходится ──
    public double PopupShadowOpacity { get; set; } = 0.6;
    public double PopupShadowSize { get; set; } = 40;
    public double PanelShadowOpacity { get; set; } = 0.45;
    public double PanelShadowSize { get; set; } = 18;

    public UiSettings Clone() => (UiSettings)MemberwiseClone();
}

public static class Store
{
    public static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyBrowser");

    private static string ConfigPath => Path.Combine(Dir, "config.json");

    public static bool Exists => File.Exists(ConfigPath);

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    public static AppConfig Load()
    {
        try { return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), Json) ?? new AppConfig(); }
        catch { return new AppConfig(); }
    }

    public static void Save(AppConfig config)
    {
        try
        {
            Directory.CreateDirectory(Dir);
            File.WriteAllText(ConfigPath, JsonSerializer.Serialize(config, Json));
        }
        catch { /* не критично */ }
    }

    public static string IconPath(string id)
    {
        var dir = Path.Combine(Dir, "icons");
        Directory.CreateDirectory(dir);
        return Path.Combine(dir, id + ".png");
    }

    public static string CatalogIconPath(string key)
    {
        var dir = Path.Combine(Dir, "icons", "catalog");
        Directory.CreateDirectory(dir);
        var safe = Regex.Replace(key, @"[^a-zA-Z0-9._-]", "_");
        return Path.Combine(dir, safe + ".png");
    }
}

public static class UrlUtil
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

        return Uri.TryCreate(text, UriKind.Absolute, out var u) && (u.Scheme == "http" || u.Scheme == "https")
            ? u.ToString()
            : null;
    }

    /// <summary>Адрес или поисковый запрос из адресной строки.</summary>
    public static string NormalizeAddress(string text) =>
        TryNormalizeSite(text) ?? "https://www.google.com/search?q=" + Uri.EscapeDataString(text.Trim());

    private static readonly Regex GoogleHost = new(@"^(www\.)?google\.[a-z.]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsGoogleHome(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && GoogleHost.IsMatch(u.Host) && u.AbsolutePath == "/";
}

public static class BadgeParser
{
    // «(3) Telegram», «[3] Chat» в начале заголовка
    private static readonly Regex Lead = new(@"^\s*[\(\[](\d{1,5})\+?[\)\]]", RegexOptions.Compiled);
    // «Входящие (5) - почта» где-то внутри заголовка
    private static readonly Regex Any = new(@"[\(\[](\d{1,3})\+?[\)\]]", RegexOptions.Compiled);

    public static int Parse(string? title)
    {
        if (string.IsNullOrEmpty(title)) return 0;
        var m = Lead.Match(title);
        if (!m.Success) m = Any.Match(title);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }
}

public static class Dwm
{
    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    /// <summary>Тёмная рамка окна (Windows 10/11) в цвет интерфейса.</summary>
    public static void Dark(Window w)
    {
        w.SourceInitialized += (_, _) =>
        {
            try
            {
                var h = new WindowInteropHelper(w).Handle;
                var dark = 1;
                DwmSetWindowAttribute(h, 20, ref dark, 4);
                var caption = 0x00201C1C; // #1C1C20 в формате BGR
                DwmSetWindowAttribute(h, 35, ref caption, 4);
                var text = 0x00F1ECEC;
                DwmSetWindowAttribute(h, 36, ref text, 4);
                var border = unchecked((int)0xFFFFFFFE); // без светлой рамки вокруг окна
                DwmSetWindowAttribute(h, 34, ref border, 4);
            }
            catch { /* старые версии Windows */ }
        };
    }
}
