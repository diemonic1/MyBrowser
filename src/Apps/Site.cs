using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// An app is a site pinned on the sidebar or edge panel (like PinnedSite in the WPF version). The page is created on first opening
/// (or right at startup if "load right away") and lives in the app popup.
/// </summary>
public sealed class Site
{
    private readonly SiteConfig _config;

    /// <summary>Whose app it is: all its pages belong to this owner.</summary>
    public TabContext Context { get; }

    public Site(SiteConfig config, TabContext context)
    {
        Context = context;
        _config = config;
        // Own icons for services whose site icon looks bad (like IconService.Builtin in the WPF version) take priority over everything.
        if (BuiltinIcon(StartUrl) is { } builtin)
        {
            Icon = new BitmapImage(new Uri(builtin)) { DecodePixelType = DecodePixelType.Logical };
            IconWidth = int.MaxValue; // the site favicon will not replace it
        }
        else if (context.Store.Files is FolderFiles folder && folder.PathOf(Store.IconFile(Id)) is var path && System.IO.File.Exists(path))
        {
            Icon = new BitmapImage(new Uri(path)) { DecodePixelType = DecodePixelType.Logical };
            IconWidth = PngWidth(path); // so that an icon from the page does not replace a saved logo with a smaller one
        }
    }

    /// <summary>PNG picture width from its header (0: not a PNG or unreadable): saved icons are PNG (IconFetch).</summary>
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

    /// <summary>Rename the app (label and letter on the icon).</summary>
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
    /// <summary>App icon (null: none, a letter is drawn). The width of the found icon lets a larger one replace a smaller.</summary>
    public BitmapImage? Icon { get; private set; }
    public int IconWidth { get; private set; }

    /// <summary>New icon (from the network or the catalog): the panels rebuild and draw it.</summary>
    public void SetIcon(BitmapImage icon, int width)
    {
        Icon = icon;
        IconWidth = width;
        Changed?.Invoke();
    }

    /// <summary>App icon as a PNG file (own from Assets or saved from the site); null: none, a letter is drawn.</summary>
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

    /// <summary>Where and how the app's separate window stands (the "Separate window" layout); null: never placed.</summary>
    public WindowPlace? Window
    {
        get => _config.Window;
        set { _config.Window = value; }
    }

    public string Letter => Name.Length > 0 ? Name[..1].ToUpperInvariant() : "?";

    /// <summary>Color of the letter square when there is no icon (like BrandBrush in the WPF version).</summary>
    public Windows.UI.Color LetterColor => ColorText.ForName(Name);

    /// <summary>App page (null: not loaded into memory).</summary>
    public PageView? View { get; private set; }

    public bool IsAlive => View != null;

    /// <summary>The app page attached to the engine: the browser window adds its items to the page menu.</summary>
    public static event Action<Site, CoreWebView2>? PageReady;
    /// <summary>The app asks to open a link in a new window (the browser window decides where to put it).</summary>
    public static event Action<Site, CoreWebView2NewWindowRequestedEventArgs>? NewWindowRequested;
    /// <summary>The app page is closing (unloaded from memory).</summary>
    public static event Action<Site, CoreWebView2>? PageClosing;
    /// <summary>"Picture-in-picture" promised by the page (a call in the app).</summary>
    internal PictureHint? Picture { get; private set; }

    /// <summary>The page is loading now.</summary>
    public bool IsLoading { get; private set; }
    /// <summary>The last load failed because of the network: reload the page when the network returns.</summary>
    public bool LoadFailed { get; private set; }

    private bool _isInPopup;
    /// <summary>The app is open in the popup now.</summary>
    public bool IsInPopup
    {
        get => _isInPopup;
        set
        {
            if (_isInPopup == value) return;
            _isInPopup = value;
            if (value) Wake(); else _hiddenSinceUtc = DateTime.UtcNow;
            Changed?.Invoke();
        }
    }

    // ── power saving mode (MainWindow.Sleep) ──
    private DateTime _hiddenSinceUtc;
    private bool _asleep, _notifies;

    /// <summary>
    /// Puts a hidden app to sleep. Those meant to work in the background stay awake: "stay in memory", "load right away", everyone who
    /// sends notifications (the page asked about them) or an unread count, and the exceptions.
    /// </summary>
    internal async Task RestAsync()
    {
        try
        {
            if (IsInPopup || KeepAlive || Preload || _notifies || Badge > 0 || IsLoading || View is not { CoreWebView2: { } cw } view || cw.IsSuspended) return;
            var busy = cw.IsDocumentPlayingAudio || PageWindow.HasOpenedBy(view) || WheelGlide.Excluded(Session.Ui.EcoExcept, cw.Source);
            if (TabSleep.Decide(DateTime.UtcNow - _hiddenSinceUtc, busy, asleep: false, losesWork: true, memoryLoad: 0) != TabRest.Sleep) return;
            _asleep = await MainWindow.SuspendAsync(cw);
            if (IsInPopup || !EcoMode.IsOn) Wake();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    internal void Wake()
    {
        if (!_asleep) return;
        _asleep = false;
        try { if (View?.CoreWebView2 is { } cw) MainWindow.Resume(cw); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>App notifications are not shown until this time (see Notifier.StartupQuiet).</summary>
    public DateTime NotifyQuietUntilUtc { get; private set; }

    /// <summary>The app sent a notification (JSON from NotifyScript): app, message text.</summary>
    public static event Action<Site, string>? NotificationPosted;
    /// <summary>Whether to mute page sound ("do not disturb" mode).</summary>
    public static Func<bool> MuteAudio { get; set; } = () => false;

    /// <summary>The notification was clicked: the page gets click on its Notification.</summary>
    public void PostNotificationClick(int id)
    {
        try { View?.CoreWebView2?.PostWebMessageAsString("notifyclick|" + id); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>App sound is muted while "do not disturb" is on.</summary>
    public void ApplyMute()
    {
        try { if (View?.CoreWebView2 is { } cw) cw.IsMuted = MuteAudio(); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private int _badge;
    /// <summary>
    /// Unread count: what the page script sent (navigator.setAppBadge, Telegram Web), otherwise from the title
    /// ("(3) Telegram", "Inbox (5) — Mail", "[2] Chat"; <see cref="BadgeParser"/>).
    /// </summary>
    public int Badge
    {
        get => _badge;
        private set { if (_badge != value) { _badge = value; _notifies |= value > 0; Changed?.Invoke(); } }
    }

    private int _titleBadge, _scriptBadge = -1;
    private void UpdateBadge() => Badge = _scriptBadge >= 0 ? _scriptBadge : _titleBadge;

    /// <summary>Attempts to refine the icon from the open page per session (like IconAttempts of the WPF version).</summary>
    public int IconAttempts { get; set; }

    public string BadgeText => _badge > 99 ? "99+" : _badge.ToString();

    /// <summary>Something visible on the sidebar changed: loaded or not, open, badge.</summary>
    public event Action? Changed;

    /// <summary>Creates the page (if not there yet) in the container <paramref name="host"/>.</summary>
    public WebView2 EnsureView(Panel host)
    {
        if (View != null) return View;
        var view = new PageView(Context) { Visibility = Visibility.Collapsed };
        View = view;
        (_hiddenSinceUtc, _asleep, _notifies) = (DateTime.UtcNow, false, false);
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
                if (appLink) return; // an app link (mailto:): the page stayed as before, it did not "fail to load"
                LoadFailed = !e.IsSuccess && Network.IsNetworkError(e.WebErrorStatus);
            };
            cw.IsMuted = MuteAudio();
            // Notifications: the page's Notification API is replaced with our own (NotifyScript), messages come here.
            await cw.AddScriptToExecuteOnDocumentCreatedAsync(NotifyScripts.Notify);
            await cw.AddScriptToExecuteOnDocumentCreatedAsync(NotifyScripts.Badge);
            cw.WebMessageReceived += (_, e) =>
            {
                string? m = null;
                try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
                if (m == null || View != view) return;
                if (m.StartsWith("notify|")) { _notifies = true; NotificationPosted?.Invoke(this, m[7..]); }
                else if (m == "notifies") _notifies = true;
                else if (m.StartsWith("badge|") && int.TryParse(m[6..], out var n)) { _notifies = true; _scriptBadge = Math.Max(-1, n); UpdateBadge(); }
            };
            // New page: the script's previous number no longer applies until the new one sends it.
            cw.NavigationStarting += (_, e) => { if (!e.IsRedirected) { _scriptBadge = -1; UpdateBadge(); } };
            // The app icon is refined from the open page: its favicon and the icons it declares.
            cw.NavigationCompleted += (s, e) => { if (e.IsSuccess && View == view) _ = Apps.RefreshIconFromPageAsync(this, cw); };
            cw.NavigationStarting += (_, _) => NotifyQuietUntilUtc = DateTime.MaxValue; // no notifications while loading
            cw.NavigationCompleted += (_, _) => NotifyQuietUntilUtc = DateTime.UtcNow + Notifier.StartupQuiet;
            cw.DocumentTitleChanged += (_, _) =>
            {
                _titleBadge = BadgeParser.Parse(cw.DocumentTitle);
                UpdateBadge();
                if (View == view) Context.Store.UpdateTitle(cw.Source ?? "", cw.DocumentTitle ?? "");
            };
            // A page opened in the app goes to the profile history (as in the WPF version: only successful loads).
            cw.NavigationCompleted += (_, e) =>
            {
                // The start page opened in an app does not go to history (as in tabs).
                if (e.IsSuccess && View == view && !UrlUtil.IsStartPage(cw.Source, Session.Ui.StartUrl))
                    Context.Store.RecordVisit(cw.Source ?? "", cw.DocumentTitle ?? "", Id);
            };
            LoadGuard.Watch(this, view);
            view.CoreWebView2.Navigate(StartUrl);
        }
        catch (OperationCanceledException) { /* the profile was closed before the engine got ready */ }
        catch (Exception ex)
        {
            Journal.Log(ex);
            // Wherever the page is by then (popup, window, hidden "in memory"), it opens there. An unloaded one is left alone.
            if (!attached && ex is TimeoutException) view.LoadWhenLate(() => View == view, () => _ = LoadAsync(view));
        }
    }

    /// <summary>
    /// Moves the app page to another container (popup ↔ separate window). If there is no page, creates it there.
    /// The page is not recreated: an open chat, call and sign-in stay as they were.
    /// </summary>
    public WebView2 MoveTo(Panel host)
    {
        var view = EnsureView(host);
        if (view.Parent != host)
        {
            var from = view.Parent as Panel;
            PageGlass.Leave(view);
            from?.Children.Remove(view);
            try { host.Children.Add(view); }
            catch
            {
                // Failed: the page stays where it was instead of hanging in no window.
                try { from?.Children.Add(view); } catch (Exception ex) { Journal.Log(ex); }
                throw;
            }
        }
        return view;
    }

    /// <summary>Unloads the page from memory.</summary>
    public void Unload()
    {
        if (View is not { } view) return;
        View = null;
        PageWindow.ClosePictureOf(view);
        if (view.Parent is Panel p) p.Children.Remove(view);
        try { if (view.CoreWebView2 is { } closing) PageClosing?.Invoke(this, closing); } catch { /* the page is already closed */ }
        IsLoading = LoadFailed = false;
        try { view.Close(); } catch (Exception ex) { Journal.Log(ex); }
        _titleBadge = 0;
        _scriptBadge = -1;
        Badge = 0;
        Changed?.Invoke();
    }
}
