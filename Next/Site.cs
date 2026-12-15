using System.Text.RegularExpressions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Браузерный движок профиля. Все страницы профиля — в одном профиле WebView2 «main» (как в WPF-версии):
/// вошли в аккаунт один раз — вход работает и в приложениях, и во вкладках.
/// </summary>
public static class Engine
{
    /// <summary>Те же аргументы движка, что у WPF-версии (MainWindow.BaseBrowserArgs + Gpu.BrowserArgs).</summary>
    private const string BaseArgs =
        "--disable-background-timer-throttling --disable-renderer-backgrounding --disable-backgrounding-occluded-windows " +
        "--disable-features=HardwareMediaKeyHandling";

    private static Task<CoreWebView2Environment>? _env;

    public static bool HardwareAcceleration { get; set; } = true;

    public static Task<CoreWebView2Environment> Environment => _env ??= Create();

    private static async Task<CoreWebView2Environment> Create()
    {
        await NextStore.EnsureSeededAsync();
        var args = BaseArgs + (HardwareAcceleration
            ? " --enable-prefer-compositing-to-lcd-text --enable-features=CompositeBackgroundAttachmentFixed"
            : " --disable-gpu --disable-gpu-compositing --disable-gpu-rasterization");
        return await CoreWebView2Environment.CreateWithOptionsAsync("", NextStore.WebViewDir,
            new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = args, AreBrowserExtensionsEnabled = true });
    }

    /// <summary>Подключает страницу к движку в профиле «main». Страница уже должна стоять в окне.</summary>
    public static async Task AttachAsync(WebView2 view)
    {
        var env = await Environment;
        var options = env.CreateCoreWebView2ControllerOptions();
        options.ProfileName = "main";
        await view.EnsureCoreWebView2Async(env, options);
        view.DefaultBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 0x16, 0x16, 0x16);
    }
}

/// <summary>
/// Приложение — сайт, закреплённый на панелях (как PinnedSite в WPF-версии). Страница создаётся при первом открытии
/// (или сразу при запуске, если «загружать сразу») и живёт в попапе приложения.
/// </summary>
public sealed class Site
{
    public Site(SiteConfig config, string profileId)
    {
        Id = config.Id;
        Name = config.Name;
        StartUrl = config.Url;
        Preload = config.Preload;
        KeepAlive = config.KeepAlive;
        IsExtra = config.Extra;
        Popup = config.Popup;
        SidebarPopup = config.SidebarPopup;
        ProfileId = profileId;
        // Свои иконки для сервисов, чей значок с сайта плохо смотрится (как IconService.Builtin в WPF-версии) — главнее всего.
        if (BuiltinIcon(StartUrl) is { } builtin)
            Icon = new BitmapImage(new Uri(builtin)) { DecodePixelType = DecodePixelType.Logical };
        else if (Config.IconPath(profileId, Id) is { } path)
            Icon = new BitmapImage(new Uri(path)) { DecodePixelType = DecodePixelType.Logical };
    }

    private static string? BuiltinIcon(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        var host = u.Host.StartsWith("www.") ? u.Host[4..] : u.Host;
        string? name = host switch
        {
            _ when host == "telegram.org" || host.EndsWith(".telegram.org") || host == "t.me" => "telegram",
            _ when host is "vk.com" or "vk.ru" || host.EndsWith(".vk.com") || host.EndsWith(".vk.ru") => "vk",
            _ when host == "feedly.com" || host.EndsWith(".feedly.com") => "feedly",
            _ when host is "mail.yandex.ru" or "mail.yandex.com" or "mail.ya.ru" => "yandexmail",
            _ => null,
        };
        if (name == null) return null;
        var path = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", name + ".png");
        return System.IO.File.Exists(path) ? path : null;
    }

    public string Id { get; }
    public string Name { get; }
    public string StartUrl { get; }
    public string ProfileId { get; }
    public bool Preload { get; }
    public bool KeepAlive { get; }
    public bool IsExtra { get; }
    public BitmapImage? Icon { get; }
    public PopupPlace? Popup { get; set; }
    public PopupPlace? SidebarPopup { get; set; }

    public PopupPlace? PlaceFor(PopupSource source) => source == PopupSource.Sidebar ? SidebarPopup : Popup;

    public void SetPlace(PopupSource source, PopupPlace? place)
    {
        if (source == PopupSource.Sidebar) SidebarPopup = place; else Popup = place;
        Config.SavePlace(ProfileId, Id, source, place);
    }

    public string Letter => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    /// <summary>Цвет квадратика с буквой, если иконки нет (как BrandBrush в WPF-версии).</summary>
    public Windows.UI.Color LetterColor
    {
        get
        {
            Windows.UI.Color[] palette =
            [
                Windows.UI.Color.FromArgb(255, 0x5B, 0x8D, 0xEF), Windows.UI.Color.FromArgb(255, 0xE0, 0x6C, 0x75),
                Windows.UI.Color.FromArgb(255, 0x56, 0xB6, 0x8B), Windows.UI.Color.FromArgb(255, 0xD1, 0x9A, 0x66),
                Windows.UI.Color.FromArgb(255, 0xA0, 0x7A, 0xE0), Windows.UI.Color.FromArgb(255, 0x4F, 0xB3, 0xC9),
            ];
            var h = 0;
            foreach (var c in Name) h = unchecked(h * 31 + c);
            return palette[Math.Abs(h % palette.Length)];
        }
    }

    /// <summary>Страница приложения (null — не загружена в память).</summary>
    public WebView2? View { get; private set; }

    public bool IsAlive => View != null;

    private bool _isInPopup;
    /// <summary>Приложение сейчас открыто в попапе.</summary>
    public bool IsInPopup
    {
        get => _isInPopup;
        set { if (_isInPopup != value) { _isInPopup = value; Changed?.Invoke(); } }
    }

    private int _badge;
    /// <summary>Счётчик непрочитанных — из заголовка страницы («(3) Telegram»).</summary>
    public int Badge
    {
        get => _badge;
        private set { if (_badge != value) { _badge = value; Changed?.Invoke(); } }
    }

    public string BadgeText => _badge > 99 ? "99+" : _badge.ToString();

    /// <summary>Что-то видимое на панели изменилось: загружено или нет, открыто, счётчик.</summary>
    public event Action? Changed;

    /// <summary>Создаёт страницу (если её ещё нет) в контейнере <paramref name="host"/>.</summary>
    public WebView2 EnsureView(Panel host)
    {
        if (View != null) return View;
        var view = new WebView2 { Visibility = Visibility.Collapsed };
        View = view;
        host.Children.Add(view);
        Changed?.Invoke();
        _ = LoadAsync(view);
        return view;
    }

    private static readonly Regex TitleCount = new(@"^\s*\((\d+)\+?\)", RegexOptions.Compiled);

    private async Task LoadAsync(WebView2 view)
    {
        try
        {
            await Engine.AttachAsync(view);
            if (View != view) return;
            view.CoreWebView2.DocumentTitleChanged += (_, _) =>
            {
                var m = TitleCount.Match(view.CoreWebView2.DocumentTitle ?? "");
                Badge = m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
            };
            view.CoreWebView2.Navigate(StartUrl);
        }
        catch (Exception ex) { NextStore.Log(ex); }
    }

    /// <summary>Выгружает страницу из памяти.</summary>
    public void Unload()
    {
        if (View is not { } view) return;
        View = null;
        if (view.Parent is Panel p) p.Children.Remove(view);
        try { view.Close(); } catch (Exception ex) { NextStore.Log(ex); }
        Badge = 0;
        Changed?.Invoke();
    }
}
