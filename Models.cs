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

// ═══════════════════════════════ СЛОВАРЬ ПОНЯТИЙ ═══════════════════════════════
// Эти слова используются одинаково в коде, комментариях и настройках. Не путать!
//
//  • Приложение (класс PinnedSite) — сайт, закреплённый на панелях (Telegram, Gmail…).
//    Бывают основные и дополнительные (IsExtra): дополнительные спрятаны за кнопкой «⋯».
//  • Боковая панель (Sidebar в MainWindow) — полоса с приложениями слева внутри окна браузера.
//  • Всплывающая панель (класс EdgePanel, ею управляет EdgeController) — панель-«чёлка» у края экрана,
//    выезжает при наведении курсора, работает и когда браузер свёрнут в трей.
//  • Попап приложения (класс ServicePopup) — окно, в котором открывается приложение по щелчку на панели.
//    Открывается одинаково с обеих панелей, но размер, место и раскладка запоминаются отдельно для каждой
//    (PinnedSite.Popup — со всплывающей панели, PinnedSite.SidebarPopup — с боковой).
//  • Окно приложения на весь экран (класс AppWindow) — раскладка попапа «Отдельным окном»: обычное окно
//    Windows на панели задач, его можно свернуть, сделать оконным и перенести на другой монитор.
//  • Вкладка (класс BrowserTab) — обычная вкладка браузера.
//  • Стартовая вкладка — страница, которая открывается по «+» / Ctrl+T (адрес задаётся в настройках).
//    Режим «одна» (StartTabMode.Single): одна страница, не рисуется как вкладка и никогда не выгружается.
//    Режим «сколько угодно» (StartTabMode.Multiple): как в Chrome, каждая — отдельная вкладка.
//  • Уведомление — сообщение сайта (Notification API); показывается своим окном (ToastWindow) у угла экрана.
//  • Профиль (класс ProfileInfo, Profiles.cs) — свой набор приложений, вкладок, закладок, истории, уведомлений и входов
//    в аккаунты (свой браузерный движок). Настройки интерфейса общие. Основной профиль — IsDefault. Профилю, кроме основного,
//    можно задать пароль: тогда все его данные, кроме имени и аватарки, хранятся только зашифрованными (ProfileVault).
//  • История — посещённые страницы профиля (BrowsingHistory), кнопка с часами на боковой панели.
//  • Расширение — расширение Chrome (ExtensionLibrary, папка Extensions). Файлы общие для всех профилей
//    (библиотека %APPDATA%\MyBrowser\extensions), а вкл/выкл, закреплённые и данные расширений — свои у каждого профиля.
//  • Менеджер расширений — встроенный список расширений (ExtensionsManagerPopup) за кнопкой справа от строки адреса.
//    Сам не расширение. Два вида: «Профессиональный» и «Компактный».
//  • Закреплённые расширения — значки расширений слева от кнопки менеджера (до 10, порядок перетаскиванием).
//  • Синхронизация закладок — закладки профиля и другого браузера меняются вместе через его расширение
//    «D!EMONIC | MyBrowser Sync» (BookmarkSync, BookmarkSyncMerge); пока включена, импорт закладок недоступен.
// ═══════════════════════════════════════════════════════════════════════════════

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

/// <summary>Страница со своим WebView2: либо приложение (PinnedSite), либо вкладка (BrowserTab).</summary>
public abstract class PageHost : Notify
{
    public WebView2 View { get; private set; } = new PageView();

    /// <summary>Заменяет страницу новой, ещё не созданной: старую нужно освободить самому.</summary>
    public WebView2 ResetView()
    {
        var old = View;
        View = new PageView();
        return old;
    }

    /// <summary>
    /// Профиль WebView2 (куки и хранилище). Профиль один на весь браузер: вошли в аккаунт один раз —
    /// вход работает и во вкладках, и в приложениях.
    /// </summary>
    public string ProfileName { get; init; } = "main";

    /// <summary>
    /// До этого времени уведомления страницы не показываются: страница только загрузилась и досылает уведомления
    /// о том, что пришло, пока её не было. Такие сообщения видны только на счётчике непрочитанных.
    /// </summary>
    public DateTime NotifyQuietUntilUtc { get; set; }

    private bool _isLoading;
    /// <summary>Страница грузится: во вкладке вместо иконки крутится стрелка.</summary>
    public bool IsLoading
    {
        get => _isLoading;
        set => Set(ref _isLoading, value);
    }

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

    /// <summary>Окно движка этой страницы (для расширений: chrome.tabs видит страницу как вкладку), 0 — неизвестно.</summary>
    public int EngineWindow { get; set; }

    /// <summary>Ширина текущей иконки в пикселях: лучшую иконку не заменяем худшей.</summary>
    public int IconWidth { get; set; }

    private bool _isActive;
    public bool IsActive { get => _isActive; set => Set(ref _isActive, value); }

    /// <summary>Последняя загрузка страницы не удалась из-за сети: когда связь вернётся, страницу перезагрузим.</summary>
    public bool LoadFailed { get; set; }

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

/// <summary>Приложение — сайт, закреплённый на боковой и всплывающей панелях.</summary>
public sealed class PinnedSite : PageHost
{
    public required string Id { get; init; }
    private string _name = "";
    /// <summary>Название приложения; пользователь может переименовать его в настройках.</summary>
    public required string Name
    {
        get => _name;
        set
        {
            if (!Set(ref _name, value)) return;
            Raise(nameof(DisplayTitle));
            Raise(nameof(Letter));
            Raise(nameof(LetterBrush));
        }
    }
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

    /// <summary>Приложение сейчас открыто в попапе (или в окне на весь экран).</summary>
    private bool _isInPopup;
    public bool IsInPopup { get => _isInPopup; set => Set(ref _isInPopup, value); }

    /// <summary>Загружать страницу сразу при запуске приложения.</summary>
    private bool _preload;
    public bool Preload { get => _preload; set => Set(ref _preload, value); }

    /// <summary>Не выгружать страницу из памяти, когда закрывается попап приложения.</summary>
    private bool _keepAlive;
    public bool KeepAlive { get => _keepAlive; set => Set(ref _keepAlive, value); }

    /// <summary>Страница создана и живёт в памяти.</summary>
    private bool _isAlive;
    public bool IsAlive { get => _isAlive; set => Set(ref _isAlive, value); }

    /// <summary>Дополнительное приложение: на панелях оно спрятано за кнопкой «⋯».</summary>
    private bool _isExtra;
    public bool IsExtra { get => _isExtra; set => Set(ref _isExtra, value); }

    /// <summary>Приложение удерживают, чтобы перетащить на другое место в боковой панели.</summary>
    private bool _isDragging;
    public bool IsDragging { get => _isDragging; set => Set(ref _isDragging, value); }

    /// <summary>Размер, место и раскладка попапа, открытого со всплывающей панели.</summary>
    public PopupPlace? Popup { get; set; }

    /// <summary>Размер, место и раскладка попапа, открытого с боковой панели браузера.</summary>
    public PopupPlace? SidebarPopup { get; set; }

    /// <summary>Где и как пользователь поставил отдельное окно приложения (раскладка «Отдельным окном»).</summary>
    public WindowPlace? Window { get; set; }

    public PopupPlace? PlaceFor(PopupSource source) => source == PopupSource.Sidebar ? SidebarPopup : Popup;

    public void SetPlace(PopupSource source, PopupPlace? place)
    {
        if (source == PopupSource.Sidebar) SidebarPopup = place; else Popup = place;
    }

    public override string DisplayTitle => Name;
    public string Letter => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";
    public Brush LetterBrush => BrandBrush.For(Name);
}

/// <summary>Вкладка браузера. IsNewTab — это стартовая вкладка (пока с неё никуда не ушли).</summary>
public sealed class BrowserTab : PageHost
{
    private bool _isNewTab;
    public bool IsNewTab
    {
        get => _isNewTab;
        set { if (Set(ref _isNewTab, value)) Raise(nameof(DisplayTitle)); }
    }

    public override string DisplayTitle => IsNewTab ? "Новая вкладка" : base.DisplayTitle;

    /// <summary>Вкладка настроек (адрес mybrowser://settings): вместо страницы в ней показываются настройки.</summary>
    public bool IsSettings { get; init; }

    /// <summary>
    /// Вкладка открыта в фоне, а страницы движка у неё ещё нет — этот адрес загрузится, когда вкладка встанет в полосу
    /// (страница создаётся в скрытом окне, см. TabParking) или когда её откроют, если раньше.
    /// Создание новой страницы движка заставляет открытую страницу мигнуть (сбой самого WebView2, не зависит от видеокарты),
    /// поэтому страница создаётся, пока под открытой страницей лежит её снимок (InsertPendingTabAsync).
    /// </summary>
    public string? PendingUrl { get; set; }

    /// <summary>Страница фоновой вкладки грузится в скрытом окне (TabParking): вкладку ещё ни разу не открывали.</summary>
    public bool Parked { get; set; }

    /// <summary>
    /// Звук и автозапуск медиа придержаны, пока фоновую вкладку не открыли (звук страницы выключен в движке,
    /// play() видео и аудио ждёт первого показа вкладки — скрипт HoldMediaScript).
    /// </summary>
    public bool Held { get; set; }

    /// <summary>Пока звук придержан, на вкладке выключили звук вручную — после показа он останется выключенным.</summary>
    public bool MuteAfterHold { get; set; }

    /// <summary>Скрипт придержки медиа: снимается при первом показе вкладки.</summary>
    public string? HoldScriptId { get; set; }

    private bool _isDragged;
    /// <summary>Вкладку тащат мышью: её место в полосе полупрозрачное, за курсором едет её копия (TabGhost).</summary>
    public bool IsDragged { get => _isDragged; set => Set(ref _isDragged, value); }

    private bool _showDivider;
    /// <summary>Черта слева от вкладки: только между двумя фоновыми вкладками (не первая, не открытая и не рядом с открытой).</summary>
    public bool ShowDivider
    {
        get => _showDivider;
        set => Set(ref _showDivider, value);
    }

    private bool _showEndDivider;
    /// <summary>Черта справа от самой правой вкладки — как между вкладками (нет, если она открыта).</summary>
    public bool ShowEndDivider
    {
        get => _showEndDivider;
        set => Set(ref _showEndDivider, value);
    }

    // ── звук вкладки (MainWindow.Audio.cs) ──

    private bool _audioVisible;
    /// <summary>Значок динамика слева от крестика: пока со вкладки идёт звук, ещё 2 секунды после и всё время, пока звук выключен.</summary>
    public bool AudioVisible { get => _audioVisible; set => Set(ref _audioVisible, value); }

    private bool _isMuted;
    /// <summary>Звук вкладки выключен (значок — перечёркнутый динамик).</summary>
    public bool IsMuted { get => _isMuted; set => Set(ref _isMuted, value); }

    /// <summary>Звук выключен правилом «отключить звук насовсем» для сайта, а не вручную на этой вкладке.</summary>
    public bool MutedBySite { get; set; }

    /// <summary>Когда звук со вкладки перестал идти (значок держится ещё 2 секунды).</summary>
    public DateTime AudioStoppedUtc { get; set; }

    // ── автообновление (MainWindow.AutoReload.cs) ──

    /// <summary>Вкладка сама обновляется каждые столько секунд (0 — выключено). Не сохраняется между запусками.</summary>
    public int AutoReloadSeconds { get; set; }

    /// <summary>Когда вкладка обновится в следующий раз (таймер справа от кнопки «Обновить»).</summary>
    public DateTime AutoReloadAtUtc { get; set; }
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
    /// <summary>Дополнительное приложение (за кнопкой «⋯»).</summary>
    public bool Extra { get; set; }
    public PopupPlace? Popup { get; set; }
    public PopupPlace? SidebarPopup { get; set; }
    public WindowPlace? Window { get; set; }
}

/// <summary>
/// Положение отдельного окна приложения: рамка оконного режима (пиксели экрана) и развёрнуто ли оно.
/// Нет сохранённого — окно открывается развёрнутым на весь экран.
/// </summary>
public sealed class WindowPlace
{
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; } = true;
    /// <summary>Точка на мониторе, где окно было развёрнуто (оконная рамка может быть на другом).</summary>
    public int MonitorX { get; set; }
    public int MonitorY { get; set; }
}

/// <summary>Где и какого размера был попап приложения. Размер — в единицах WPF, место — в пикселях экрана.</summary>
public sealed class PopupPlace
{
    /// <summary>Раскладка окна; конкретные размер и место (если окно двигали) — поверх неё.</summary>
    public PopupLayout Layout { get; set; } = PopupLayout.CenterCompact;

    public double Width { get; set; }
    public double Height { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }

    /// <summary>
    /// То же место и размер долями рабочей области монитора (0…1), где попап стоял. Попап, вызванный на другом мониторе,
    /// встаёт на то же место того монитора и занимает ту же долю экрана, даже если у монитора другое разрешение.
    /// </summary>
    public double? RelX { get; set; }
    public double? RelY { get; set; }
    public double? RelW { get; set; }
    public double? RelH { get; set; }
}

public sealed class AppConfig
{
    /// <summary>Приложения из версии без профилей: при запуске переезжают в профиль «Основной» (ProfileStore.Migrate).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<SiteConfig>? Sites { get; set; }

    /// <summary>Профили: имя, аватарка (в папке профиля), ключи профиля с паролем. Сами данные профилей — в их папках.</summary>
    public List<ProfileInfo> Profiles { get; set; } = new();

    /// <summary>Последний открытый профиль без пароля — с него программа стартует (профили с паролем тут не запоминаются).</summary>
    public string? LastPlainProfileId { get; set; }

    /// <summary>До какого момента (UTC) включён режим «не беспокоить».</summary>
    public DateTime? DndUntilUtc { get; set; }

    public UiSettings Ui { get; set; } = new();

    /// <summary>Уведомления из версии без профилей (переезжают в профиль «Основной»).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<NotificationRecord>? Notifications { get; set; }

    /// <summary>Где было основное окно браузера при закрытии (для «открывать там, где закрыли»).</summary>
    public WindowPlace? MainWindow { get; set; }
}

/// <summary>Уведомление в истории.</summary>
public sealed class NotificationRecord
{
    /// <summary>Приложение, приславшее уведомление (null — обычная вкладка).</summary>
    public string? SiteId { get; set; }
    public string App { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    /// <summary>Аватарка в виде data:-адреса (может отсутствовать).</summary>
    public string? Avatar { get; set; }
    public DateTime TimeUtc { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string TimeText => TimeUtc.ToLocalTime().Date == DateTime.Today
        ? TimeUtc.ToLocalTime().ToString("HH:mm")
        : TimeUtc.ToLocalTime().ToString("dd.MM HH:mm");

    private ImageSource? _avatarImage;
    private bool _avatarDecoded;

    [System.Text.Json.Serialization.JsonIgnore]
    public ImageSource? AvatarImage
    {
        get
        {
            if (!_avatarDecoded) { _avatarDecoded = true; _avatarImage = IconService.FromDataUrl(Avatar); }
            return _avatarImage;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public ImageSource? AppIcon { get; set; }

    private bool _avatarShrunk;

    /// <summary>
    /// Уменьшает аватарку до 64 px (PNG) — сайты присылают картинки по сотне килобайт, и profile.json, который
    /// переписывается на каждое уведомление, разрастался. Делается один раз на запись.
    /// </summary>
    public void ShrinkAvatar()
    {
        if (_avatarShrunk) return;
        _avatarShrunk = true;
        Avatar = ShrinkDataUrl(Avatar, 64);
    }

    private static string? ShrinkDataUrl(string? url, int max)
    {
        if (url == null || url.Length < 8 * 1024 || !url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return url;
        var comma = url.IndexOf(',');
        if (comma < 0 || !url.AsSpan(0, comma).Contains(";base64", StringComparison.OrdinalIgnoreCase)) return url;
        try
        {
            using var input = new MemoryStream(Convert.FromBase64String(url[(comma + 1)..]));
            var frame = System.Windows.Media.Imaging.BitmapDecoder.Create(input,
                System.Windows.Media.Imaging.BitmapCreateOptions.None, System.Windows.Media.Imaging.BitmapCacheOption.OnLoad).Frames[0];
            System.Windows.Media.Imaging.BitmapSource image = frame;
            var side = Math.Max(frame.PixelWidth, frame.PixelHeight);
            if (side > max) image = new System.Windows.Media.Imaging.TransformedBitmap(frame, new ScaleTransform((double)max / side, (double)max / side));
            var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
            encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(image));
            using var output = new MemoryStream();
            encoder.Save(output);
            var result = "data:image/png;base64," + Convert.ToBase64String(output.ToArray());
            return result.Length < url.Length ? result : url;
        }
        catch { return url; } // не картинка (svg и т. п.) — оставляем как есть
    }
}

public enum EdgeSide { Left, Right, Top, Bottom }

/// <summary>Как на обеих панелях выделено открытое приложение: чёрточкой у края, подложкой под иконкой или никак.</summary>
public enum ActiveStyle { Bar, Backdrop, None }

/// <summary>Когда видна панель закладок: только на стартовой вкладке, на всех страницах или никогда.</summary>
public enum BookmarksBarMode { StartPage, Always, Never }

/// <summary>Кнопка менеджера загрузок: всегда, только пока что-то скачивается или есть новые файлы, или не показывать.</summary>
public enum DownloadButtonMode { Always, WhenActive, Never }

/// <summary>Поисковая система строки адреса: ею ищется набранный текст и из неё берутся подсказки.</summary>
public enum SearchEngine { Google, Yandex }

/// <summary>
/// Кнопка поиска справа в строке адреса (как на стартовой странице): ищет набранный текст на своём сайте.
/// Встроенная (<see cref="Builtin"/>) — обычный поиск выбранной поисковой системой, её нельзя удалить.
/// </summary>
public sealed class SearchButton
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool On { get; set; } = true;
    public bool Builtin { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Подсказка при наведении.</summary>
    public string Hint { get; set; } = "";
    /// <summary>Адрес поиска; {q} заменяется запросом (нет {q} — запрос дописывается в конец).</summary>
    public string Url { get; set; } = "";
    /// <summary>Иконка: "res:имя" — из программы (Assets/search-имя.png), "data:…;base64,…" — своя картинка, пусто — буква.</summary>
    public string? Icon { get; set; }

    public SearchButton Copy() => (SearchButton)MemberwiseClone();

    public string UrlFor(string query)
    {
        var q = Uri.EscapeDataString(query);
        return Url.Contains("{q}") ? Url.Replace("{q}", q) : Url + q;
    }

    public static List<SearchButton> Defaults() =>
    [
        new() { Id = "search", Builtin = true, Name = "Поиск", Hint = "Найти" },
        new() { Id = "claude", Name = "Claude", Hint = "Спросить у Claude", Url = "https://claude.ai/new?q={q}", Icon = "res:claude" },
        new() { Id = "chatgpt", Name = "ChatGPT", Hint = "Спросить ChatGPT", Url = "https://chatgpt.com/?prompt={q}", Icon = "res:chatgpt" },
        new() { Id = "youtube", Name = "YouTube", Hint = "Поиск на YouTube", Url = "https://www.youtube.com/results?search_query={q}", Icon = "res:youtube" },
    ];
}

/// <summary>Как часто закладки сами подтягиваются из выбранного браузера.</summary>
public enum BookmarkSyncInterval { Off, Hours6, Hours12, Day, Week }

/// <summary>Какая вкладка открывается, когда закрыли открытую: предыдущая открытая, самая правая или новая (стартовая).</summary>
public enum TabCloseTarget { Previous, Rightmost, NewTab }

/// <summary>На каком мониторе открывается окно браузера: на основном, там, где его закрыли, или на выбранном.</summary>
public enum WindowMonitorMode { Primary, Remember, Specific }

public enum EdgeMonitors { All, PrimaryOnly, AllExceptPrimary }

public enum EdgeMode { OnlyInTray, Always, Off }

/// <summary>Откуда выезжает попап приложения.</summary>
public enum PopupSlide { Auto, FromLeft, FromTop, FromRight, FromBottom }

/// <summary>К какому краю боковой панели прижаты иконки приложений.</summary>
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

/// <summary>
/// Раскладка попапа приложения: узкий как телефон у панели, широкий у края, широкий (горизонтальный) или
/// высокий (вертикальный) прямоугольник по центру экрана, или отдельное окно на панели задач (AppWindow).
/// Fullscreen — это «Отдельным окном» (имя оставлено ради сохранённых настроек).
/// </summary>
public enum PopupLayout { CenterCompact, WideStart, WideCenter, Fullscreen, TallCenter }

public static class PopupLayouts
{
    /// <summary>Пункты меню раскладки — одинаковые в попапе и в отдельном окне.</summary>
    public static readonly (PopupLayout Layout, string Text)[] Menu =
    [
        (PopupLayout.CenterCompact, "Узкое, у панели"),
        (PopupLayout.WideStart, "Широкое, от начала края"),
        (PopupLayout.WideCenter, "Широкое, по центру экрана"),
        (PopupLayout.TallCenter, "Высокое, по центру экрана"),
        (PopupLayout.Fullscreen, "Отдельным окном"),
    ];
}

/// <summary>С какой панели открыт попап приложения: у каждой свои запомненные размер, место и раскладка.</summary>
public enum PopupSource { Edge, Sidebar }

/// <summary>Как на панелях видно, что приложение загружено в память: полоской рядом или затемнением незагруженных.</summary>
public enum LoadedStyle { Bar, Dim }

/// <summary>Где открывать ссылки из приложения: во вкладке этого браузера или во внешнем браузере (заданном в Windows).</summary>
public enum LinkTarget { Internal, External }

/// <summary>Стартовая вкладка: одна на весь браузер (не выгружается) или сколько угодно, как в Chrome.</summary>
public enum StartTabMode { Single, Multiple }

/// <summary>Сайт для поиска по картинке из буфера обмена.</summary>
public enum ImageSearchEngine { Yandex, Google }

/// <summary>Вид попапа менеджера расширений: список как в D!EMONIC Extension Manager или короткий, как в Яндекс Браузере.</summary>
public enum ExtPopupMode { Professional, Compact }

/// <summary>Группа расширений в менеджере: имена, в которых есть одно из ключевых слов, идут своим разделом.</summary>
public sealed class ExtGroup
{
    public string Keywords { get; set; } = "";
}

/// <summary>Настройки интерфейса: браузер, боковая панель, всплывающая панель, попапы, уведомления.</summary>
public sealed class UiSettings
{
    // ── общее ──
    /// <summary>При запуске сразу свернуться в трей.</summary>
    public bool StartInTray { get; set; } = true;

    /// <summary>Крестик окна браузера: false — закрывает программу, true — сворачивает её в трей.</summary>
    public bool CloseToTray { get; set; }
    public const string DefaultStartUrl = "https://www.google.com/";
    /// <summary>Адрес стартовой вкладки.</summary>
    public string StartUrl { get; set; } = DefaultStartUrl;
    public StartTabMode StartMode { get; set; } = StartTabMode.Single;
    /// <summary>Ctrl+V с картинкой на стартовой вкладке открывает поиск по картинке (MainWindow.ImageSearch).</summary>
    public bool PasteImageSearch { get; set; } = true;
    /// <summary>Где искать по картинке из буфера: Яндекс Картинки или Google (Lens).</summary>
    public ImageSearchEngine ImageSearchEngine { get; set; } = ImageSearchEngine.Yandex;

    /// <summary>
    /// Аппаратное ускорение: интерфейс и страницы рисует видеокарта. Выключать, только если с драйвером видеокарты
    /// что-то не так (чёрные или мигающие страницы). Действует после перезапуска программы (см. <see cref="Gpu"/>).
    /// </summary>
    public bool HardwareAcceleration { get; set; } = true;

    // ── прокрутка колесом (см. SmoothScroll) ──
    /// <summary>
    /// Своя плавная прокрутка колесом скриптом в странице. По умолчанию выключена: колесо тогда ждёт скрипты страницы,
    /// и на тяжёлых страницах рывков больше. Ключ в config.json новый: в прежней версии она была включена у всех.
    /// </summary>
    [System.Text.Json.Serialization.JsonPropertyName("SmoothWheel")]
    public bool SmoothScroll { get; set; }
    /// <summary>За сколько миллисекунд прокрутка почти доходит до цели после шага колеса.</summary>
    public double SmoothScrollMs { get; set; } = 260;
    /// <summary>Длина шага колеса относительно обычной (1 — как в Windows).</summary>
    public double SmoothScrollStep { get; set; } = 1;
    /// <summary>Гасить рывки: после подвисания страницы прокрутка продолжается плавно, без скачка на пропущенное.</summary>
    public bool SmoothScrollDamp { get; set; } = true;

    /// <summary>Не показывать значок в трее: программа работает в фоне без значка (вернуть окно — запустить её снова).</summary>
    public bool HideTrayIcon { get; set; }

    /// <summary>Боковая панель с приложениями в окне браузера включена.</summary>
    public bool ShowSidebar { get; set; } = true;

    /// <summary>Где открываются ссылки из приложения, открытого с боковой панели (или в самом браузере).</summary>
    public LinkTarget SidebarLinks { get; set; } = LinkTarget.Internal;
    /// <summary>Где открываются ссылки из приложения, открытого со всплывающей панели.</summary>
    public LinkTarget EdgeLinks { get; set; } = LinkTarget.External;

    // ── оформление ──
    /// <summary>Акцентный цвет интерфейса.</summary>
    public string AccentColor { get; set; } = "#FFD6F0";
    /// <summary>Насколько боковая панель окрашивается в цвета открытой страницы, 0–1.</summary>
    public double SidebarTint { get; set; } = 0.5;
    /// <summary>Цвет рамки окна (боковая и верхняя панели), когда открыта не стартовая вкладка.</summary>
    public string FrameColor { get; set; } = "#242630";
    /// <summary>Как на обеих панелях показано, что приложение загружено в память.</summary>
    public LoadedStyle LoadedStyle { get; set; } = LoadedStyle.Dim;

    /// <summary>Выделение открытого приложения — одинаково на боковой и всплывающей панелях.</summary>
    public ActiveStyle ActiveStyle { get; set; } = ActiveStyle.Bar;
    public string ActiveBarColor { get; set; } = "#FFFFFF";
    /// <summary>Длина чёрточки открытого приложения.</summary>
    public double ActiveBarLength { get; set; } = 15;
    public string ActiveBackdropColor { get; set; } = "#FFFFFF";
    public double ActiveBackdropOpacity { get; set; } = 0.16;
    /// <summary>Размер подложки относительно круга подсветки под курсором, в процентах.</summary>
    public double ActiveBackdropSize { get; set; } = 100;

    // ── уведомления ──
    /// <summary>Громкость звука уведомления, 0–1 (0 — без звука).</summary>
    public double NotifyVolume { get; set; } = 0.6;
    /// <summary>Сколько секунд уведомление видно на экране (1–10).</summary>
    public double NotifySeconds { get; set; } = 5;

    /// <summary>Пока экран транслируют или показывают в звонке — уведомления не показывать и не звучать.</summary>
    public bool QuietWhileSharing { get; set; } = true;

    public BookmarksBarMode BookmarksBar { get; set; } = BookmarksBarMode.StartPage;
    public SearchEngine SearchEngine { get; set; } = SearchEngine.Google;
    /// <summary>Сколько длится выезд списка подсказок из-под строки адреса (мс); 0 — появляется сразу.</summary>
    public double SuggestAnimationMs { get; set; } = 180;
    /// <summary>Список подсказок при выезде ещё и плавно проявляется.</summary>
    public bool SuggestAnimationFade { get; set; } = true;
    /// <summary>Сайты, у которых звук отключён насовсем (домен вместе с поддоменами: vk.com — и m.vk.com, и vk.com/mail).</summary>
    public List<string> MutedSites { get; set; } = new();
    /// <summary>Кнопки поиска в строке адреса, по порядку слева направо (null — набор по умолчанию).</summary>
    public List<SearchButton>? SearchButtons { get; set; }
    /// <summary>Подсказку на пустой панели закладок («добавляйте звёздочкой или импортируйте») закрыли крестиком.</summary>
    public bool BookmarksHintHidden { get; set; }
    // Синхронизация закладок у каждого профиля своя: здесь — значения открытого профиля (их пишет и читает ProfileData),
    // в общий config.json они не попадают (там они бывали только в версии без профилей).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public BookmarkSyncInterval BookmarkSync { get; set; } = BookmarkSyncInterval.Off;
    /// <summary>Файл закладок браузера, из которого идёт автоимпорт (BookmarkTransfer.Source.File).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string? BookmarkSyncFile { get; set; }
    /// <summary>Когда закладки последний раз импортировались из BookmarkSyncFile (пишет только программа).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime? BookmarkLastImportUtc { get; set; }

    /// <summary>Сочетание клавиш, которое мгновенно переключает на основной профиль (работает в окнах браузера).</summary>
    public string ProfileHotkey { get; set; } = Hotkey.DefaultProfileSwitch;

    public TabCloseTarget TabCloseTarget { get; set; } = TabCloseTarget.Previous;

    public WindowMonitorMode WindowMonitor { get; set; } = WindowMonitorMode.Primary;
    /// <summary>Номер монитора для WindowMonitorMode.Specific: 1 — самый левый, дальше слева направо.</summary>
    public int WindowMonitorNumber { get; set; } = 1;
    /// <summary>Новые окна браузера (вынесенная вкладка, «Новое окно») открываются развёрнутыми на весь экран; иначе — оконными.</summary>
    public bool NewWindowsMaximized { get; set; } = true;

    public EdgeSide EdgeSide { get; set; } = EdgeSide.Left;
    public EdgeMonitors EdgeMonitors { get; set; } = EdgeMonitors.All;
    public EdgeMode EdgeMode { get; set; } = EdgeMode.Always;

    // ── боковая панель (в окне браузера) ──
    /// <summary>Масштаб боковой панели.</summary>
    public double SidebarScale { get; set; } = 1;

    /// <summary>Ширина боковой панели (до масштаба).</summary>
    public double SidebarWidth { get; set; } = 44;

    /// <summary>Иконки в боковой панели прижаты к низу, центру или верху.</summary>
    public SidebarAlign SidebarAlign { get; set; } = SidebarAlign.Bottom;

    // ── всплывающая панель (у края экрана) ──
    /// <summary>Масштаб всплывающей панели.</summary>
    public double EdgeScale { get; set; } = 1;

    /// <summary>Сдвиг панели вдоль края: 0 — по центру, -1 и 1 — до упора в угол.</summary>
    public double EdgeOffset { get; set; }

    /// <summary>За сколько пикселей до края экрана панель начинает открываться (0 — только вплотную).</summary>
    public int TriggerDistance { get; set; } = 20;

    /// <summary>Тонкий «язычок» на месте панели, пока она закрыта.</summary>
    public bool ShowHandle { get; set; }

    /// <summary>Сколько курсор должен постоять у края, прежде чем панель откроется (мс).</summary>
    public int HoverDelayMs { get; set; } = 10;

    // ── вид панели ──
    public string PanelColor { get; set; } = "#1B1B1F";
    public double PanelOpacity { get; set; } = 1.0;
    public double PanelRadius { get; set; } = 16;
    public double PanelPadding { get; set; } = 0;
    /// <summary>Вогнутые «плечи», которыми панель перетекает в край экрана, как чёлка.</summary>
    public bool PanelNotch { get; set; } = true;
    /// <summary>Стекло: мягкий свет под курсором и тонкая кромка.</summary>
    public bool PanelGlass { get; set; } = true;
    /// <summary>Яркость света под курсором, 0–1.</summary>
    public double GlowIntensity { get; set; } = 0.25;
    public double AnimationMs { get; set; } = 140;

    // ── иконки приложений (на обеих панелях) ──
    /// <summary>Размер ячейки под иконку на панели — от него зависит размер самой панели. В настройках не меняется.</summary>
    public double TileSize { get; set; } = 38;
    /// <summary>Размер самой иконки приложения (панель от него не меняется).</summary>
    public double IconSize { get; set; } = 26;
    /// <summary>Размер счётчика непрочитанных на панели.</summary>
    public double BadgeSize { get; set; } = 18;
    /// <summary>Размер значка кнопки «Открыть браузер» на панели.</summary>
    public double OpenButtonSize { get; set; } = 16;
    /// <summary>Расстояние между иконками приложений (на всплывающей и на боковой панели).</summary>
    public double TileGap { get; set; } = 5;
    /// <summary>Расстояние от последнего приложения до кнопки «Открыть браузер» на всплывающей панели.</summary>
    public double OpenButtonGap { get; set; } = 11;
    /// <summary>Цвет счётчика непрочитанных — на обеих панелях.</summary>
    public string BadgeColor { get; set; } = "#E5484D";
    public BadgeCorner BadgeCorner { get; set; } = BadgeCorner.BottomRight;

    // ── попап приложения ──
    /// <summary>Попап выезжает при открытии и уезжает при закрытии.</summary>
    public bool PopupAnimation { get; set; } = false;
    /// <summary>Откуда выезжает окно: «авто» — со стороны панели (широкое «от начала края» — слева).</summary>
    public PopupSlide PopupSlide { get; set; } = PopupSlide.Auto;

    // ── тени: насыщенность 0–1, размер — насколько далеко тень расходится ──
    public double PopupShadowOpacity { get; set; } = 0.6;
    public double PopupShadowSize { get; set; } = 40;
    public double PanelShadowOpacity { get; set; } = 0.45;
    public double PanelShadowSize { get; set; } = 18;

    // ── расширения (общие для всех профилей) ──
    /// <summary>Значок кнопки менеджера расширений: «outline» — контур пазла (по умолчанию) или вариант v1–v11 из Extension Manager.</summary>
    public string ExtButtonIcon { get; set; } = "outline";
    /// <summary>Своя картинка для кнопки менеджера расширений (PNG в data-адресе); выбрана, когда ExtButtonIcon = «custom».</summary>
    public string? ExtButtonCustomIcon { get; set; }
    /// <summary>Своя картинка для кнопки менеджера загрузок (PNG в data-адресе); null — стандартная стрелка.</summary>
    public string? DownloadButtonIcon { get; set; }
    public ExtPopupMode ExtPopupMode { get; set; } = ExtPopupMode.Compact;
    public double ExtProWidth { get; set; } = 800;
    public double ExtProHeight { get; set; } = 600;
    public double ExtCompactWidth { get; set; } = 340;
    public double ExtCompactHeight { get; set; } = 540;
    /// <summary>Группы в списке расширений: ключевые слова через запятую, по порядку.</summary>
    public List<ExtGroup> ExtGroups { get; set; } = new();
    /// <summary>Сами обновлять расширения из Chrome Web Store.</summary>
    public bool ExtAutoUpdate { get; set; } = true;
    /// <summary>Размер значков справа от строки адреса (закреплённые расширения, менеджеры расширений и загрузок).</summary>
    /// <remarks>Новое имя — чтобы у всех применилось новое значение по умолчанию (18).</remarks>
    public double AddressBarIconSize { get; set; } = 18;
    /// <summary>Промежуток между этими значками.</summary>
    public double AddressBarIconSpacing { get; set; } = 7;
    /// <summary>Шрифт и иконки сайтов на панели закладок.</summary>
    public double BookmarkTextSize { get; set; } = 13.5;
    /// <remarks>Тот же размер у иконки сайта на вкладке.</remarks>
    public double BookmarkIconPx { get; set; } = 16;
    /// <summary>Наибольшая ширина открытой папки закладок; длинные названия обрезаются многоточием.</summary>
    public double BookmarkFolderMaxWidth { get; set; } = 380;
    /// <summary>Вкладки: размер названия и его цвет у неоткрытой вкладки (у открытой — белый).</summary>
    public double TabTextSize { get; set; } = 13;
    public string TabTextColor { get; set; } = "#DDDDDD";
    /// <summary>Когда видна кнопка менеджера загрузок у строки адреса.</summary>
    public DownloadButtonMode DownloadButton { get; set; } = DownloadButtonMode.Always;
    /// <summary>Куда скачиваются файлы (null — папка «Загрузки» Windows).</summary>
    public string? DownloadFolder { get; set; }
    /// <summary>Спрашивать, куда сохранить каждый файл.</summary>
    public bool DownloadAsk { get; set; }
    /// <summary>Размер попапа менеджера загрузок (запоминает сам попап).</summary>
    public double DownloadsWidth { get; set; } = 440;
    public double DownloadsHeight { get; set; } = 520;

    public UiSettings Clone()
    {
        var c = (UiSettings)MemberwiseClone();
        c.SearchButtons = (SearchButtons ?? SearchButton.Defaults()).Select(b => b.Copy()).ToList();
        c.MutedSites = new List<string>(MutedSites ?? new());
        c.ExtGroups = (ExtGroups ?? new()).Select(g => new ExtGroup { Keywords = g.Keywords }).ToList();
        return c;
    }
}

/// <summary>Что нашлось при чтении настроек (Store.Load).</summary>
public enum StoreState
{
    /// <summary>Файла настроек нет — первый запуск.</summary>
    Missing,
    Ok,
    /// <summary>config.json испорчен, взята резервная копия (он сам отложен в config.json.broken-…).</summary>
    FromBackup,
    /// <summary>Испорчены и config.json, и копия: оба отложены в сторону, настройки — по умолчанию.</summary>
    Broken,
}

/// <summary>Файл настроек есть, но прочитать его не дали (занят, нет доступа): продолжать с пустыми настройками нельзя.</summary>
public sealed class StoreUnreadableException(string message, Exception inner) : IOException(message, inner);

public static class Store
{
    public static string Dir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MyBrowser");

    /// <summary>Данные браузера (профиль WebView2: входы, cookie, данные сайтов). Вместе с Dir — всё, что уходит в экспорт.</summary>
    public static string WebDataDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MyBrowser");

    private static string ConfigPath => Path.Combine(Dir, "config.json");

    public static bool Exists => File.Exists(ConfigPath) || File.Exists(ConfigPath + ".bak");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private static string BackupPath => ConfigPath + ".bak";

    /// <summary>
    /// Что пошло не так при последнем чтении настроек (для сообщения пользователю), null — всё в порядке.
    /// Испорченные файлы при этом не удаляются, а лежат рядом как config.json.broken-дата.
    /// </summary>
    public static string? LoadProblem { get; private set; }

    /// <summary>Читает настройки; если файл испорчен — берёт резервную копию (предыдущее сохранение).</summary>
    public static AppConfig Load() => Load(out _);

    /// <summary>
    /// Читает настройки. Испорченный config.json откладывается в сторону (иначе следующее сохранение вытеснило бы им
    /// хорошую резервную копию) и берётся config.json.bak. Файл есть, но его не дают прочитать (после нескольких попыток) —
    /// <see cref="StoreUnreadableException"/>: молча начинать с чистых настроек и затирать ими настоящие нельзя.
    /// </summary>
    public static AppConfig Load(out StoreState state)
    {
        var main = TryRead(ConfigPath, out var mainExists);
        if (main != null) { state = StoreState.Ok; return main; }
        var backup = TryRead(BackupPath, out var backupExists);
        if (mainExists) JsonFiles.KeepBroken(ConfigPath);
        if (backup != null)
        {
            state = mainExists ? StoreState.FromBackup : StoreState.Ok;
            if (mainExists)
            {
                LoadProblem = "Файл настроек был испорчен — настройки взяты из резервной копии (последнее сохранение перед этим).";
                App.Log(new InvalidDataException("config.json испорчен, настройки взяты из config.json.bak."));
            }
            return backup;
        }
        if (!mainExists && !backupExists) { state = StoreState.Missing; return new AppConfig(); }
        if (backupExists) JsonFiles.KeepBroken(BackupPath);
        state = StoreState.Broken;
        LoadProblem = "Файл настроек и его резервная копия испорчены — настройки сброшены. Испорченные файлы сохранены " +
                      "в папке данных как config.json.broken-….";
        App.Log(new InvalidDataException("config.json и config.json.bak испорчены — отложены в сторону, настройки по умолчанию."));
        return new AppConfig();
    }

    /// <summary>Настройки из файла; null — файла нет (<paramref name="exists"/> = false) или он не разбирается.</summary>
    private static AppConfig? TryRead(string path, out bool exists)
    {
        byte[]? bytes;
        try { bytes = JsonFiles.ReadWithRetry(path); }
        catch (Exception ex)
        {
            throw new StoreUnreadableException("Не удаётся прочитать файл настроек " + path + ": " + ex.Message, ex);
        }
        exists = bytes != null;
        if (bytes == null) return null;
        try { return JsonSerializer.Deserialize<AppConfig>(JsonFiles.StripBom(bytes).Span, Json); }
        catch (JsonException ex) { App.Log(ex); return null; }
    }

    /// <summary>Снимок настроек для записи: сериализуется сразу (в потоке интерфейса), пишется потом.</summary>
    private static SaveQueue.Snapshot Snapshot(AppConfig config)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config, Json);
        // config.json хранит ключи профилей с паролем — пишется с ожиданием диска (это фоновый поток, интерфейс не ждёт).
        return SaveQueue.Take(ConfigPath, () => JsonFiles.Write(ConfigPath, bytes, durable: true));
    }

    /// <summary>
    /// Сохраняет настройки сразу и надёжно: пишем во временный файл и подменяем им config.json, а прежний config.json
    /// становится резервной копией config.json.bak. Ошибка — в журнал.
    /// </summary>
    public static void Save(AppConfig config)
    {
        try { SaveQueue.WriteNow(Snapshot(config)); }
        catch { /* уже в журнале */ }
    }

    /// <summary>То же, но ошибка — исключение: для пароля профиля, где без записанных ключей нельзя идти дальше.</summary>
    public static void SaveChecked(AppConfig config) => SaveQueue.WriteNow(Snapshot(config));

    /// <summary>Сохраняет в фоне: снимок — сейчас, запись — в очереди фоновой записи (SaveQueue).</summary>
    public static void SaveLater(AppConfig config) => SaveQueue.Enqueue(Snapshot(config));

    /// <summary>Иконка приложения в файлах профиля.</summary>
    public static string IconFile(string id) => "icons/" + id + ".png";

    public static string CatalogIconPath(string key)
    {
        var dir = Path.Combine(Dir, "icons", "catalog");
        Directory.CreateDirectory(dir);
        var safe = Regex.Replace(key, @"[^a-zA-Z0-9._-]", "_");
        return Path.Combine(dir, safe + ".png");
    }
}

/// <summary>
/// Фоновая запись файлов настроек и профиля по очереди. Снимок данных готовится в потоке интерфейса (Take), а на диск
/// пишется в фоне (Enqueue) — интерфейс не ждёт диска. Записи одного файла не обгоняют друг друга: снимок, сделанный
/// раньше, никогда не перезапишет более новый, даже если новый записан сразу (WriteNow) в обход очереди.
/// </summary>
public static class SaveQueue
{
    /// <summary>Готовая к записи порция: файл (ключ), номер снимка и сама запись.</summary>
    public sealed record Snapshot(string Key, long Seq, Action Write);

    private static readonly object QueueLock = new();
    private static readonly object IoLock = new();
    private static readonly Dictionary<string, long> Written = new(StringComparer.OrdinalIgnoreCase);
    private static long _seq;
    private static Task _tail = Task.CompletedTask;

    static SaveQueue()
    {
        // Страховка: что бы ни случилось с выходом, очередь дописывается до конца процесса.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(TimeSpan.FromSeconds(10));
    }

    /// <summary>Снимок для записи: номер берётся сейчас, в момент снятия данных.</summary>
    public static Snapshot Take(string key, Action write) => new(key, Interlocked.Increment(ref _seq), write);

    /// <summary>Поставить в очередь фоновой записи; ошибка — в журнал.</summary>
    public static void Enqueue(Snapshot s)
    {
        lock (QueueLock)
            _tail = _tail.ContinueWith(_ => Run(s, rethrow: false), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Записать сразу, в этом потоке; ошибка — исключение.</summary>
    public static void WriteNow(Snapshot s) => Run(s, rethrow: true);

    private static void Run(Snapshot s, bool rethrow)
    {
        lock (IoLock)
        {
            if (Written.TryGetValue(s.Key, out var last) && last > s.Seq) return; // уже записан более свежий снимок
            try
            {
                s.Write();
                Written[s.Key] = s.Seq;
            }
            catch (Exception ex)
            {
                App.Log(ex);
                if (rethrow) throw;
            }
        }
    }

    /// <summary>Дождаться, пока всё из очереди запишется (выход, смена профиля, перезапуск).</summary>
    public static void Flush(TimeSpan? timeout = null)
    {
        Task tail;
        lock (QueueLock) tail = _tail;
        try { if (!tail.Wait(timeout ?? TimeSpan.FromSeconds(30))) App.Log(new TimeoutException("Фоновая запись настроек не закончилась вовремя.")); }
        catch (Exception ex) { App.Log(ex); }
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

    /// <summary>Адрес вкладки настроек: его можно открыть из строки адреса и добавить в закладки.</summary>
    public const string SettingsUrl = "mybrowser://settings";

    /// <summary>Страница «Данные сайтов» в настройках; открывается и по привычным адресам Chrome и Edge.</summary>
    public const string SiteDataUrl = "mybrowser://settings/siteData";

    private static readonly HashSet<string> SiteDataAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        "mybrowser://settings/siteData", "chrome://settings/siteData", "edge://settings/siteData", "browser://settings/siteData",
        "chrome://settings/content/all", "edge://settings/content/all", "chrome://settings/cookies", "edge://settings/content/cookies",
        "edge://settings/content/cookies/siteData", "chrome://settings/clearBrowserData", "edge://settings/clearBrowserData",
    };

    private static readonly HashSet<string> SettingsAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        SettingsUrl, "chrome://settings", "edge://settings", "browser://settings",
    };

    private static string Bare(string url)
    {
        var u = url.Trim();
        var q = u.IndexOfAny(['?', '#']);
        if (q >= 0) u = u[..q];
        return u.TrimEnd('/');
    }

    public static bool IsSiteData(string? url) => url != null && SiteDataAliases.Contains(Bare(url));

    /// <summary>Адрес настроек (в том числе chrome://settings и страница данных сайтов).</summary>
    public static bool IsSettings(string? url) => url != null && (SettingsAliases.Contains(Bare(url)) || IsSiteData(url));

    /// <summary>Адрес или поисковый запрос из адресной строки.</summary>
    public static string NormalizeAddress(string text, SearchEngine engine = SearchEngine.Google) =>
        IsSiteData(text) ? SiteDataUrl : IsSettings(text) ? SettingsUrl
        : text.Trim().StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ? text.Trim() // страницы расширений
        : TryNormalizeSite(text) ?? SearchUrl(engine, text);

    /// <summary>Адрес поиска текста выбранной поисковой системой.</summary>
    public static string SearchUrl(SearchEngine engine, string text) =>
        (engine == SearchEngine.Yandex ? "https://yandex.ru/search/?text=" : "https://www.google.com/search?q=")
        + Uri.EscapeDataString(text.Trim());

    private static readonly Regex GoogleHost = new(@"^(www\.)?google\.[a-z.]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsGoogleHome(string? url) =>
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
