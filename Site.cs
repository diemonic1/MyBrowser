using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Приложение — сайт, закреплённый на панелях (как PinnedSite в WPF-версии). Страница создаётся при первом открытии
/// (или сразу при запуске, если «загружать сразу») и живёт в попапе приложения.
/// </summary>
public sealed class Site
{
    private readonly SiteConfig _config;

    /// <summary>Чьё приложение: все его страницы — этого владельца.</summary>
    public TabContext Context { get; }

    public Site(SiteConfig config, TabContext context)
    {
        Context = context;
        _config = config;
        // Свои иконки для сервисов, чей значок с сайта плохо смотрится (как IconService.Builtin в WPF-версии) — главнее всего.
        if (BuiltinIcon(StartUrl) is { } builtin)
        {
            Icon = new BitmapImage(new Uri(builtin)) { DecodePixelType = DecodePixelType.Logical };
            IconWidth = int.MaxValue; // favicon сайта её не заменит
        }
        else if (context.Store.Files is FolderFiles folder && folder.PathOf(Store.IconFile(Id)) is var path && System.IO.File.Exists(path))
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
            return Icon != null ? Context.Store.Files?.Read(Store.IconFile(Id)) : null;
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
    public PageView? View { get; private set; }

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
        var view = new PageView(Context) { Visibility = Visibility.Collapsed };
        View = view;
        host.Children.Add(view);
        Changed?.Invoke();
        _ = LoadAsync(view);
        return view;
    }

    private async Task LoadAsync(PageView view)
    {
        var attached = false;
        try
        {
            await Context.Engine.AttachAsync(view);
            attached = true;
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
                if (View == view) Context.Store.UpdateTitle(cw.Source ?? "", cw.DocumentTitle ?? "");
            };
            // Открыли страницу в приложении — в историю профиля (как в WPF-версии: только успешные загрузки).
            cw.NavigationCompleted += (_, e) =>
            {
                // Стартовая страница, открытая в приложении, в историю не попадает (как во вкладках).
                if (e.IsSuccess && View == view && !UrlUtil.IsStartPage(cw.Source, Session.Ui.StartUrl))
                    Context.Store.RecordVisit(cw.Source ?? "", cw.DocumentTitle ?? "", Id);
            };
            LoadGuard.Watch(this, view);
            view.CoreWebView2.Navigate(StartUrl);
        }
        catch (OperationCanceledException) { /* профиль закрыли раньше, чем подготовился движок */ }
        catch (Exception ex)
        {
            Journal.Log(ex);
            // Где бы страница к тому времени ни была — в попапе, в окне, спрятанная «в памяти», — откроется в ней. Выгруженную не трогаем.
            if (!attached && ex is TimeoutException) view.LoadWhenLate(() => View == view, () => _ = LoadAsync(view));
        }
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
