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

    /// <summary>Одно открытие движка: страницы, которые его ждали, узнают по нему, что профиль за это время закрыли.</summary>
    private sealed class Opening
    {
        public string Folder = "";
        public Task<CoreWebView2Environment> Env = null!;
        public int BrowserPid;
        /// <summary>Сколько страниц подключается прямо сейчас: движок уже запускается, а номера его процесса ещё нет.</summary>
        public int Attaching;
        /// <summary>Сколько уже распаковано; null — распаковывать нечего.</summary>
        public UnpackProgress? Progress;
        /// <summary>Из профиля уходят — новые страницы не подключаются.</summary>
        public bool Leaving;
        public bool Watched;
    }

    private static Opening? _open;

    /// <summary>Окружение движка открытого профиля (нужно, чтобы собрать запрос с телом, например отправку картинки в поиск).</summary>
    public static Task<CoreWebView2Environment>? EnvironmentTask => _open?.Env;

    /// <summary>Движок открытого профиля завершился сам (упал): все его страницы мертвы, профиль надо открыть заново.</summary>
    public static event Action? Died;

    /// <summary>Папка движка ещё распаковывается: страницы ждут, пока не подключится первая.</summary>
    public static bool Preparing { get; private set; }
    public static event Action? PreparingChanged;

    /// <summary>Ход распаковки у открытого сейчас профиля; у каждого открытия свой объект.</summary>
    public static UnpackProgress? Unpacking => Preparing ? _open?.Progress : null;

    private static void SetPreparing(bool on)
    {
        if (Preparing == on) return;
        Preparing = on;
        PreparingChanged?.Invoke();
    }

    /// <summary>Движки закрытых профилей, которые ещё завершаются (папка → номер процесса).</summary>
    private static readonly Dictionary<string, int> Closing = new(StringComparer.OrdinalIgnoreCase);

    public static bool HardwareAcceleration { get; set; } = true;

    /// <summary>Движок этого профиля: у каждого профиля своя папка — входы одного профиля не видны другим.</summary>
    /// <param name="ready">Папка ещё готовится (профиль с паролем распаковывается): движок запускается после неё, страницы ждут.</param>
    public static void Open(ProfileInfo profile, string? folder = null, Task? ready = null, UnpackProgress? progress = null)
    {
        var opening = _open = new Opening { Folder = folder ?? ProfileStore.PlainWebDir(profile), Progress = progress };
        opening.Env = CreateAsync(profile, opening, ready);
        SetPreparing(ready is { IsCompleted: false });
        StopWaitingOnError(opening);
    }

    /// <summary>Окружение не создалось — ждать больше нечего: снять «готовится». Отмену (не распаковалось, профиль закрыт) обрабатывает App.</summary>
    private static async void StopWaitingOnError(Opening opening)
    {
        try { await opening.Env; }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (_open == opening) SetPreparing(false);
        }
    }

    /// <summary>
    /// Закрывает движок и ждёт, пока он завершится и отпустит файлы (профилю с паролем после этого запечатывают рабочую папку).
    /// </summary>
    public static async Task CloseAndWaitAsync()
    {
        if (_open is not { } opening) return;
        Close();
        // Страница как раз подключалась — номер процесса станет известен, когда закончит.
        for (var i = 0; i < 100 && opening.Attaching > 0; i++) await Task.Delay(100);
        if (opening.BrowserPid == 0) opening.BrowserPid = await FindBrowserAsync(opening);
        if (opening.BrowserPid == 0) return; // движок так и не запускался
        await WaitForExitAsync(opening.BrowserPid, 30);
        Closing.Remove(opening.Folder);
    }

    /// <summary>
    /// Дождаться страниц, которые подключаются прямо сейчас (недолго), и больше не подключать новых: закрытая посреди подключения страница
    /// могла бы запустить движок уже после того, как папку начали запечатывать. Папка ещё не готова — ждать нечего.
    /// </summary>
    public static async Task SettleAsync()
    {
        if (_open is not { } opening) return;
        opening.Leaving = true;
        for (var i = 0; i < 100 && opening.Attaching > 0; i++) await Task.Delay(30);
    }

    /// <summary>Номер процесса движка этого открытия, если он запущен, а ни одна страница его не сообщила; 0 — не запущен.</summary>
    private static async Task<int> FindBrowserAsync(Opening opening)
    {
        try
        {
            if (!opening.Env.IsCompletedSuccessfully) return 0;
            var env = await opening.Env;
            return env.GetProcessInfos().FirstOrDefault(p => p.Kind == CoreWebView2ProcessKind.Browser)?.ProcessId ?? 0;
        }
        catch (Exception ex) { Journal.Log(ex); return 0; }
    }

    /// <summary>Все страницы профиля закрыты: движок завершится сам. Ждать его не надо — следующий профиль в другой папке.</summary>
    public static void Close()
    {
        if (_open is { BrowserPid: not 0 } opening) Closing[opening.Folder] = opening.BrowserPid;
        EngineWindows.CloseAll();
        _open = null;
        SetPreparing(false);
    }

    private static async Task<CoreWebView2Environment> CreateAsync(ProfileInfo profile, Opening opening, Task? ready)
    {
        var folder = opening.Folder;
        if (ready != null)
        {
            // Не распаковалась или из профиля ушли — для ждущих страниц это одно и то же: открывать их негде (об ошибке скажет App).
            try { await ready; } catch { throw new OperationCanceledException("Папка движка не готова."); }
            ThrowIfClosed(opening);
        }
        // Вернулись в профиль, чей движок ещё завершается: новый в той же папке запускаем после него.
        if (Closing.Remove(folder, out var pid)) await WaitForExitAsync(pid, 15);
        OpenTrace.Step("движок: папка свободна, создаю окружение");
        // Настройки расширений, перенесённые из другого браузера, — пока движок этого профиля не запущен.
        try { ExtensionImport.ApplyPendingData(profile.Id, System.IO.Path.Combine(folder, "EBWebView", "WV2Profile_main")); }
        catch (Exception ex) { Journal.Log(ex); }
        CoreWebView2Environment env;
        opening.Attaching++; // закрытие профиля дождётся: папку нельзя запечатывать, пока её открывает WebView2
        try
        {
            env = await CoreWebView2Environment.CreateWithOptionsAsync("", folder,
                new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = Args, AreBrowserExtensionsEnabled = true });
        }
        finally { opening.Attaching--; }
        OpenTrace.Step("движок: окружение создано");
        ControllerCatch.Watch(env);
        return env;
    }

    /// <summary>Пока ждали движок, профиль закрыли: запускать его в этой папке уже нельзя.</summary>
    private static void ThrowIfClosed(Opening opening)
    {
        if (_open != opening || opening.Leaving) throw new OperationCanceledException("Профиль уже закрыт.");
    }

    /// <summary>Аргументы движка (общие для открытого профиля и фоновых — <see cref="BackgroundProfiles"/>).</summary>
    internal static string Args => BaseArgs + (HardwareAcceleration
        ? " --enable-prefer-compositing-to-lcd-text --enable-features=CompositeBackgroundAttachmentFixed"
        : " --disable-gpu --disable-gpu-compositing --disable-gpu-rasterization");

    /// <summary>Движок этой папки ещё завершается — дождаться (фоновый профиль отпускает папку перед открытием).</summary>
    internal static void MarkClosing(string folder, int pid) { if (pid != 0) Closing[folder] = pid; }

    private static async Task WaitForExitAsync(int pid, int seconds)
    {
        try
        {
            using var p = System.Diagnostics.Process.GetProcessById(pid);
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
            await p.WaitForExitAsync(cts.Token);
        }
        catch (ArgumentException) { /* уже завершился */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>
    /// Браузер представляется сайтам без «Edg/» (WPF: WireAsync): иначе Google на главной предлагает «Выбирайте Chrome»,
    /// а часть сайтов ведёт себя как в Edge. Для вкладок, приложений и фоновых профилей.
    /// </summary>
    internal static void FixUserAgent(CoreWebView2 cw)
    {
        try { cw.Settings.UserAgent = EdgeToken.Replace(cw.Settings.UserAgent ?? "", ""); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static readonly Regex EdgeToken = new(@"\s+Edg/[\d.]+", RegexOptions.Compiled);

    /// <summary>Подключает к движку страницу, у которой свой порядок подключения (мост расширений), — с тем же учётом, что <see cref="AttachAsync"/>.</summary>
    internal static async Task<T> TrackAsync<T>(Task<CoreWebView2Environment> env, Func<Task<T>> attach)
    {
        if (_open is not { } opening || opening.Env != env || opening.Leaving) throw new OperationCanceledException("Профиль уже закрыт.");
        opening.Attaching++;
        try { return await attach(); }
        finally { opening.Attaching--; }
    }

    /// <summary>
    /// Подключает страницу к движку в профиле «main». Страница уже должна стоять в окне. Профиль или страницу закрыли, пока движок готовился, —
    /// <see cref="OperationCanceledException"/>: это не ошибка.
    /// </summary>
    public static async Task AttachAsync(WebView2 view)
    {
        if (_open is not { } opening) throw new OperationCanceledException("Профиль закрыт — страницу открывать негде.");
        // Уже подключена (OpenBlankAsync отдаёт готовую страницу вкладке или окну): повторное подключение WebView2 считает ошибкой —
        // параметры каждый раз новый объект, и он говорит «already initialized with different options».
        if (view.CoreWebView2 != null) return;
        var waited = !opening.Env.IsCompleted;
        var env = await opening.Env;
        ThrowIfClosed(opening);
        if (waited && view.Parent == null) throw new OperationCanceledException("Страницу закрыли раньше, чем она подключилась.");
        var options = env.CreateCoreWebView2ControllerOptions();
        options.ProfileName = "main";
        // Чьё окно движка какое — сразу, пока страница ни с кем не делила фокус (PageHost).
        var window = PageHost.WindowOf(view);
        var hosts = PageHost.HostsIn(window);
        opening.Attaching++;
        try
        {
            await view.EnsureCoreWebView2Async(env, options);
            if (view.CoreWebView2 is { } created) opening.BrowserPid = (int)created.BrowserProcessId;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (_open == opening) SetPreparing(false); // движок не запустился: папка уже готова, ждать нечего
            throw;
        }
        finally { opening.Attaching--; }
        if (view.CoreWebView2 == null) throw new OperationCanceledException("Страницу закрыли, пока она подключалась.");
        OpenTrace.Once("движок: первая страница подключена");
        if (window != 0)
        {
            PageHost.Claim(view, window, hosts);
            if (PageHost.WindowOf(view) is not 0 and var now && now != window) PageHost.MoveTo(view, now); // перенесли, пока подключалась
        }
        if (view is PageView page) page.TraceAfterAttach();
        if (_open == opening)
        {
            SetPreparing(false);
            if (!opening.Watched)
            {
                opening.Watched = true;
                env.BrowserProcessExited += (_, e) =>
                {
                    var kind = e.BrowserProcessExitKind;
                    UiThread.Post(() =>
                    {
                        if (_open != opening) return; // профиль закрыли — так и должно быть
                        var died = new Exception("Браузерный движок завершился при открытом профиле: " + kind);
                        Journal.Log(died);
                        if (kind == CoreWebView2BrowserProcessExitKind.Failed) ErrorReports.Report(died, kind: "EngineDied");
                        Died?.Invoke();
                    });
                };
                EngineWindows.Watch((uint)opening.BrowserPid, view.CoreWebView2);
            }
        }
        FixUserAgent(view.CoreWebView2);
        ErrorPage.Attach(view.CoreWebView2);
        view.DefaultBackgroundColor = Microsoft.UI.ColorHelper.FromArgb(255, 0x16, 0x16, 0x16);
    }
}

/// <summary>
/// Приложение — сайт, закреплённый на панелях (как PinnedSite в WPF-версии). Страница создаётся при первом открытии
/// (или сразу при запуске, если «загружать сразу») и живёт в попапе приложения.
/// </summary>
public sealed class Site
{
    private readonly SiteConfig _config;

    public Site(SiteConfig config, ProfileFiles files)
    {
        _config = config;
        // Свои иконки для сервисов, чей значок с сайта плохо смотрится (как IconService.Builtin в WPF-версии) — главнее всего.
        if (BuiltinIcon(StartUrl) is { } builtin)
        {
            Icon = new BitmapImage(new Uri(builtin)) { DecodePixelType = DecodePixelType.Logical };
            IconWidth = int.MaxValue; // favicon сайта её не заменит
        }
        else if (files is FolderFiles folder && folder.PathOf(Store.IconFile(Id)) is var path && System.IO.File.Exists(path))
        {
            Icon = new BitmapImage(new Uri(path)) { DecodePixelType = DecodePixelType.Logical };
            IconWidth = PngWidth(path); // чтобы значок со страницы не заменил сохранённый логотип мельче его
        }
    }

    /// <summary>Ширина картинки PNG по заголовку (0 — не PNG или не прочитался): сохранённые значки — PNG (IconFetch).</summary>
    private static int PngWidth(string path)
    {
        try
        {
            using var f = System.IO.File.OpenRead(path);
            Span<byte> h = stackalloc byte[24];
            if (f.Read(h) < 24 || h[0] != 0x89 || h[1] != (byte)'P' || h[2] != (byte)'N' || h[3] != (byte)'G') return 0;
            return System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(h[16..20]);
        }
        catch { return 0; }
    }

    internal static string? BuiltinIcon(string url)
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

    public string Id => _config.Id;
    public string Name => _config.Name;

    /// <summary>Переименовать приложение (подпись и буква на иконке).</summary>
    public void Rename(string name)
    {
        _config.Name = name;
        Session.SaveSoon();
        Changed?.Invoke();
    }
    public string StartUrl => _config.Url;
    public bool Preload { get => _config.Preload; set { _config.Preload = value; Session.SaveSoon(); } }
    public bool KeepAlive { get => _config.KeepAlive; set { _config.KeepAlive = value; Session.SaveSoon(); } }
    public bool IsExtra { get => _config.Extra; set { _config.Extra = value; Session.SaveSoon(); } }
    public string? IconUrl => _config.IconUrl;
    public SiteConfig Config => _config;
    /// <summary>Значок приложения (null — нет, рисуется буква). Ширина найденного значка — чтобы более крупный заменял мелкий.</summary>
    public BitmapImage? Icon { get; private set; }
    public int IconWidth { get; private set; }

    /// <summary>Новый значок (из сети или каталога): панели перестраиваются и рисуют его.</summary>
    public void SetIcon(BitmapImage icon, int width)
    {
        Icon = icon;
        IconWidth = width;
        Changed?.Invoke();
    }

    /// <summary>Значок приложения файлом PNG (свой из Assets или сохранённый с сайта); null — нет, рисуется буква.</summary>
    public byte[]? IconPng()
    {
        try
        {
            if (BuiltinIcon(StartUrl) is { } builtin) return System.IO.File.ReadAllBytes(builtin);
            return Icon != null ? Session.Files?.Read(Store.IconFile(Id)) : null;
        }
        catch (Exception ex) { Journal.Log(ex); return null; }
    }

    public PopupPlace? PlaceFor(PopupSource source) => source == PopupSource.Sidebar ? _config.SidebarPopup : _config.Popup;

    public void SetPlace(PopupSource source, PopupPlace? place)
    {
        if (source == PopupSource.Sidebar) _config.SidebarPopup = place; else _config.Popup = place;
        Session.SaveSoon();
    }

    /// <summary>Где и как стоит отдельное окно приложения (раскладка «Отдельным окном»); null — не ставили.</summary>
    public WindowPlace? Window
    {
        get => _config.Window;
        set { _config.Window = value; }
    }

    public string Letter => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    /// <summary>Цвет квадратика с буквой, если иконки нет (как BrandBrush в WPF-версии).</summary>
    public Windows.UI.Color LetterColor => ColorText.ForName(Name);

    /// <summary>Страница приложения (null — не загружена в память).</summary>
    public WebView2? View { get; private set; }

    public bool IsAlive => View != null;

    /// <summary>Страница приложения подключилась к движку — окно браузера добавляет свои пункты в меню страницы.</summary>
    public static event Action<Site, CoreWebView2>? PageReady;
    /// <summary>Приложение просит открыть ссылку в новом окне (окно браузера решает, куда её деть).</summary>
    public static event Action<Site, CoreWebView2NewWindowRequestedEventArgs>? NewWindowRequested;
    /// <summary>Страница приложения закрывается (выгрузили из памяти).</summary>
    public static event Action<Site, CoreWebView2>? PageClosing;
    /// <summary>Обещанная страницей «картинка в картинке» (звонок в приложении).</summary>
    internal PictureHint? Picture { get; private set; }

    /// <summary>Страница сейчас загружается.</summary>
    public bool IsLoading { get; private set; }
    /// <summary>Последняя загрузка не удалась из-за сети — страницу надо перезагрузить, когда сеть вернётся.</summary>
    public bool LoadFailed { get; private set; }

    private bool _isInPopup;
    /// <summary>Приложение сейчас открыто в попапе.</summary>
    public bool IsInPopup
    {
        get => _isInPopup;
        set { if (_isInPopup != value) { _isInPopup = value; Changed?.Invoke(); } }
    }

    /// <summary>До этого времени уведомления приложения не показываются (см. Notifier.StartupQuiet).</summary>
    public DateTime NotifyQuietUntilUtc { get; private set; }

    /// <summary>Приложение прислало уведомление (JSON из NotifyScript): приложение, текст сообщения.</summary>
    public static event Action<Site, string>? NotificationPosted;
    /// <summary>Глушить ли звук страниц (режим «не беспокоить»).</summary>
    public static Func<bool> MuteAudio { get; set; } = () => false;

    /// <summary>Нажали на уведомление: страница получает click у своего Notification.</summary>
    public void PostNotificationClick(int id)
    {
        try { View?.CoreWebView2?.PostWebMessageAsString("notifyclick|" + id); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Звук приложения глушится на время «не беспокоить».</summary>
    public void ApplyMute()
    {
        try { if (View?.CoreWebView2 is { } cw) cw.IsMuted = MuteAudio(); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private int _badge;
    /// <summary>
    /// Счётчик непрочитанных: что прислал скрипт страницы (navigator.setAppBadge, Telegram Web), иначе из заголовка
    /// («(3) Telegram», «Входящие (5) — Почта», «[2] Чат» — <see cref="BadgeParser"/>).
    /// </summary>
    public int Badge
    {
        get => _badge;
        private set { if (_badge != value) { _badge = value; Changed?.Invoke(); } }
    }

    private int _titleBadge, _scriptBadge = -1;
    private void UpdateBadge() => Badge = _scriptBadge >= 0 ? _scriptBadge : _titleBadge;

    /// <summary>Попытки уточнить значок по открытой странице за сеанс (как IconAttempts WPF-версии).</summary>
    public int IconAttempts { get; set; }

    public string BadgeText => _badge > 99 ? "99+" : _badge.ToString();

    /// <summary>Что-то видимое на панели изменилось: загружено или нет, открыто, счётчик.</summary>
    public event Action? Changed;

    /// <summary>Создаёт страницу (если её ещё нет) в контейнере <paramref name="host"/>.</summary>
    public WebView2 EnsureView(Panel host)
    {
        if (View != null) return View;
        var view = new PageView { Visibility = Visibility.Collapsed };
        View = view;
        host.Children.Add(view);
        Changed?.Invoke();
        _ = LoadAsync(view);
        return view;
    }

    private async Task LoadAsync(WebView2 view)
    {
        try
        {
            await Engine.AttachAsync(view);
            if (View != view) return;
            var cw = view.CoreWebView2;
            PageReady?.Invoke(this, cw);
            Picture = new PictureHint(cw);
            cw.ContentLoading += (_, _) => PageWindow.ClosePictureOf(view);
            cw.NewWindowRequested += (_, e) => NewWindowRequested?.Invoke(this, e);
            var appLink = false;
            cw.NavigationStarting += (_, e) => { IsLoading = true; appLink = AppLinks.Is(e.Uri); };
            cw.NavigationCompleted += (_, e) =>
            {
                IsLoading = false;
                if (appLink) return; // ссылка на приложение (mailto:) — страница осталась прежней, а не «не загрузилась»
                LoadFailed = !e.IsSuccess && Network.IsNetworkError(e.WebErrorStatus);
            };
            cw.IsMuted = MuteAudio();
            // Уведомления: Notification API страницы подменён своим (NotifyScript), сообщения идут сюда.
            await cw.AddScriptToExecuteOnDocumentCreatedAsync(NotifyScripts.Notify);
            await cw.AddScriptToExecuteOnDocumentCreatedAsync(NotifyScripts.Badge);
            cw.WebMessageReceived += (_, e) =>
            {
                string? m = null;
                try { m = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
                if (m == null || View != view) return;
                if (m.StartsWith("notify|")) NotificationPosted?.Invoke(this, m[7..]);
                else if (m.StartsWith("badge|") && int.TryParse(m[6..], out var n)) { _scriptBadge = Math.Max(-1, n); UpdateBadge(); }
            };
            // Новая страница — прежнее число скрипта уже не действует, пока новая его не пришлёт.
            cw.NavigationStarting += (_, e) => { if (!e.IsRedirected) { _scriptBadge = -1; UpdateBadge(); } };
            // Значок приложения уточняется по открытой странице: её значок и объявленные ею иконки.
            cw.NavigationCompleted += (s, e) => { if (e.IsSuccess && View == view) _ = Apps.RefreshIconFromPageAsync(this, cw); };
            cw.NavigationStarting += (_, _) => NotifyQuietUntilUtc = DateTime.MaxValue; // пока грузится — без уведомлений
            cw.NavigationCompleted += (_, _) => NotifyQuietUntilUtc = DateTime.UtcNow + Notifier.StartupQuiet;
            cw.DocumentTitleChanged += (_, _) =>
            {
                _titleBadge = BadgeParser.Parse(cw.DocumentTitle);
                UpdateBadge();
                if (View == view) Session.History.UpdateTitle(cw.Source ?? "", cw.DocumentTitle ?? "");
            };
            // Открыли страницу в приложении — в историю профиля (как в WPF-версии: только успешные загрузки).
            cw.NavigationCompleted += (_, e) =>
            {
                // Стартовая страница, открытая в приложении, в историю не попадает (как во вкладках).
                if (e.IsSuccess && View == view && !UrlUtil.IsStartPage(cw.Source, Session.Ui.StartUrl))
                    Session.History.Record(cw.Source ?? "", cw.DocumentTitle ?? "", Id);
            };
            LoadGuard.Watch(this, view);
            view.CoreWebView2.Navigate(StartUrl);
        }
        catch (OperationCanceledException) { /* профиль закрыли раньше, чем подготовился движок */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>
    /// Переносит страницу приложения в другой контейнер (попап ↔ отдельное окно). Страницы нет — создаёт её там.
    /// Страница не пересоздаётся: открытая переписка, звонок и вход остаются как были.
    /// </summary>
    public WebView2 MoveTo(Panel host)
    {
        var view = EnsureView(host);
        if (view.Parent != host)
        {
            var from = view.Parent as Panel;
            from?.Children.Remove(view);
            try { host.Children.Add(view); }
            catch
            {
                // Не вышло — страница остаётся, где была, а не повисает ни в одном окне.
                try { from?.Children.Add(view); } catch (Exception ex) { Journal.Log(ex); }
                throw;
            }
        }
        return view;
    }

    /// <summary>Выгружает страницу из памяти.</summary>
    public void Unload()
    {
        if (View is not { } view) return;
        View = null;
        PageWindow.ClosePictureOf(view);
        if (view.Parent is Panel p) p.Children.Remove(view);
        try { if (view.CoreWebView2 is { } closing) PageClosing?.Invoke(this, closing); } catch { /* страница уже закрыта */ }
        IsLoading = LoadFailed = false;
        try { view.Close(); } catch (Exception ex) { Journal.Log(ex); }
        _titleBadge = 0;
        _scriptBadge = -1;
        Badge = 0;
        Changed?.Invoke();
    }
}
