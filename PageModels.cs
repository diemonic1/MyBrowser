using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

// Модели, связанные с интерфейсом WPF-версии: страница, приложение, вкладка. Всё, что без интерфейса (словарь понятий,
// настройки, хранилище), — в общем ядре Core/Models.cs.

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
