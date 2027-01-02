using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyBrowser;

// ═══════════════════════════════ GLOSSARY ═══════════════════════════════
// These words are used the same way in code, comments and settings. Do not confuse them!
//
//  • App (class PinnedSite): a site pinned to the panels (Telegram, Gmail…).
//    There are main and extra ones (IsExtra): extra ones are hidden behind the "⋯" button.
//  • Sidebar (Sidebar in MainWindow): the strip with apps on the left inside the browser window.
//  • Edge panel (class EdgePanelWindow, driven by EdgeController): a "notch" panel at the screen edge,
//    slides out on cursor hover, works even when the browser is minimized to the tray.
//  • App popup (class AppPopupWindow): the window an app opens in on a click on a panel.
//    Opens the same way from both panels, but size, position and layout are remembered separately for each
//    (PinnedSite.Popup: from the edge panel, PinnedSite.SidebarPopup: from the sidebar).
//  • Full-screen app window (class SiteWindow): the popup layout "Separate window": an ordinary
//    Windows window on the taskbar, it can be minimized, made windowed and moved to another monitor.
//  • Tab (class BrowserTab): an ordinary browser tab.
//  • Start tab: the page opened by "+" / Ctrl+T (the address is set in settings).
//    "Single" mode (StartTabMode.Single): one page, not drawn as a tab and never unloaded.
//    "Any number" mode (StartTabMode.Multiple): as in Chrome, each is a separate tab.
//  • Notification: a site message (Notification API); shown in its own window (ToastWindow) at a screen corner.
//  • Profile (class ProfileInfo, Profiles.cs): its own set of apps, tabs, bookmarks, history, notifications and account
//    logins (its own browser engine). Interface settings are shared. The main profile is IsDefault. A profile other than the main one
//    can be given a password: then all its data except name, color and avatar is stored only encrypted (ProfileVault).
//  • Incognito (IncognitoSession): a mode after which nothing remains: one session for all windows and tabs, close
//    the last one and the data is erased. The icon is a mask.
//  • Page owner (TabContext, PageStore): the open profile, another profile or incognito: the page writes everything there.
//  • Special tab (SpecialTab): a tab whose owner is not the window's owner: marked with an outline or a stripe.
//  • Other profile's window (MainWindow.ProfileWindow.cs): a separate window of a profile that is not open in the program now.
//  • History: visited pages of a profile (BrowsingHistory), the button with a clock on the sidebar.
//  • Extension: a Chrome extension (ExtensionLibrary, the Extensions folder). The files are common to all profiles
//    (library %APPDATA%\MyBrowser\extensions), while on/off, pinned and extension data are per profile.
//  • Extension manager: the built-in list of extensions (ExtensionsPanel) behind the button to the right of the address bar.
//    Not an extension itself. Two views: "Professional" and "Compact".
//  • Pinned extensions: extension icons to the left of the manager button (up to 10, order by dragging).
//  • Side panel (LensPanel, an extension's chrome.sidePanel): a panel on the right of the page, the page becomes narrower. Not the sidebar!
//  • Ask Google Lens: select an area of the page with the mouse, its shot opens in Google Lens in the side panel.
//  • Download audio and video: a page menu item with a list of whole media files (downloaded) and online radio (the link is copied) found on the page.
//  • Sync: the same profiles, apps, bookmarks, history and settings on all the user's devices through
//    their S3 storage (Core/Sync, SyncHub). Each device writes only its own folder; the data is encrypted with the sync password.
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

public sealed class SiteConfig
{
    public string Id { get; set; } = "";
    public string Url { get; set; } = "";
    public string Name { get; set; } = "";
    public string? IconUrl { get; set; }
    public bool Preload { get; set; }
    public bool KeepAlive { get; set; }
    /// <summary>An extra app (behind the "⋯" button).</summary>
    public bool Extra { get; set; }
    public PopupPlace? Popup { get; set; }
    public PopupPlace? SidebarPopup { get; set; }
    public WindowPlace? Window { get; set; }
}

/// <summary>
/// Position of a separate app window: the frame in windowed mode (screen pixels) and whether it is maximized.
/// If nothing is saved, the window opens maximized to full screen.
/// </summary>
public sealed class WindowPlace
{
    public int Left { get; set; }
    public int Top { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; } = true;
    /// <summary>A point on the monitor where the window was maximized (the windowed frame may be on another one).</summary>
    public int MonitorX { get; set; }
    public int MonitorY { get; set; }
}

/// <summary>Where and of what size the app popup was. Size in WPF units, position in screen pixels.</summary>
public sealed class PopupPlace
{
    /// <summary>Window layout; concrete size and position (if the window was moved) override it.</summary>
    public PopupLayout Layout { get; set; } = PopupLayout.CenterCompact;

    public double Width { get; set; }
    public double Height { get; set; }
    public int? X { get; set; }
    public int? Y { get; set; }

    /// <summary>
    /// The same position and size as fractions of the monitor work area (0…1) where the popup stood. A popup invoked on another monitor
    /// lands on the same place of that monitor and takes the same share of the screen, even if the monitor has a different resolution.
    /// </summary>
    public double? RelX { get; set; }
    public double? RelY { get; set; }
    public double? RelW { get; set; }
    public double? RelH { get; set; }
}

public sealed class AppConfig
{
    /// <summary>Apps from the version without profiles: at startup they move into the main profile (ProfileStore.Migrate).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<SiteConfig>? Sites { get; set; }

    /// <summary>Profiles: name, avatar (in the profile folder), keys of a password-protected profile. The profile data itself is in their folders.</summary>
    public List<ProfileInfo> Profiles { get; set; } = new();

    /// <summary>The last opened profile without a password: the program starts with it (password-protected ones are not remembered here).</summary>
    public string? LastPlainProfileId { get; set; }

    /// <summary>
    /// Settings were written by a version that knows profile colors. Without the mark, an earlier one worked after it and the colors disappeared from the file
    /// although nobody reset them (<see cref="ProfileColor.Restore"/>).
    /// </summary>
    public bool KnowsProfileColors { get; set; }

    /// <summary>Until what moment (UTC) "do not disturb" is on.</summary>
    public DateTime? DndUntilUtc { get; set; }

    /// <summary>Send anonymous error reports (<see cref="ErrorReports"/>): null: not asked yet. Not synced: consent is per device.</summary>
    public bool? ErrorReports { get; set; }

    /// <summary>Look for a new version at every start (<see cref="AppUpdates"/>). Not synced: each device has its own version.</summary>
    public bool CheckUpdates { get; set; } = true;

    public UiSettings Ui { get; set; } = new();

    /// <summary>The latest emoji chosen for tabs, newest first (<see cref="EmojiList"/>). Not synced.</summary>
    public List<string> RecentEmoji { get; set; } = new();

    /// <summary>The period last chosen in the "Clear history" dialog. Not synced.</summary>
    public HistoryPeriod ClearHistoryPeriod { get; set; } = HistoryPeriod.Hour;

    /// <summary>Notifications from the version without profiles (move into the main profile).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public List<NotificationRecord>? Notifications { get; set; }

    /// <summary>Where the main browser window was at closing (for "open where it was closed").</summary>
    public WindowPlace? MainWindow { get; set; }
    /// <summary>There were several browser windows: the main one returns where it stood, not by the "Where to open the browser window" setting.</summary>
    public bool SeveralWindows { get; set; }
    /// <summary>The main window was closed with the close button while others remained: after a restart it is not shown either.</summary>
    public bool MainWindowAway { get; set; }
}

/// <summary>A notification in the history.</summary>
public sealed class NotificationRecord
{
    /// <summary>The app that sent the notification (null: an ordinary tab).</summary>
    public string? SiteId { get; set; }
    public string App { get; set; } = "";
    public string Title { get; set; } = "";
    public string Body { get; set; } = "";
    /// <summary>Avatar as a data: address (may be absent).</summary>
    public string? Avatar { get; set; }
    public DateTime TimeUtc { get; set; }

    /// <summary>What the notification updates (extensions change theirs, e.g. a progress): the previous one with the same key leaves the history.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? Key { get; set; }

    [System.Text.Json.Serialization.JsonIgnore]
    public string TimeText => TimeUtc.ToLocalTime().Date == DateTime.Today
        ? L.Date(TimeUtc.ToLocalTime(), "HH:mm")
        : L.Date(TimeUtc.ToLocalTime(), "dd.MM HH:mm");

    private object? _avatarImage;
    private bool _avatarDecoded;

    /// <summary>Avatar as a UI image (each version of the program has its own image type, <see cref="Images"/>).</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public object? AvatarImage
    {
        get
        {
            if (!_avatarDecoded) { _avatarDecoded = true; _avatarImage = Images.FromDataUrl?.Invoke(Avatar); }
            return _avatarImage;
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public object? AppIcon { get; set; }

    private bool _avatarShrunk;

    /// <summary>
    /// Shrinks the avatar to 64 px (PNG): sites send images of a hundred kilobytes, and profile.json, which is
    /// rewritten on every notification, grew. Done once per record.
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
            if (Images.ShrinkToPng?.Invoke(Convert.FromBase64String(url[(comma + 1)..]), max) is not { } png) return url;
            var result = "data:image/png;base64," + Convert.ToBase64String(png);
            return result.Length < url.Length ? result : url;
        }
        catch { return url; } // not an image (svg and the like), leave as is
    }
}

public enum EdgeSide { Left, Right, Top, Bottom }

/// <summary>How an open app is marked on both panels: a dash at the edge, a backing under the icon, or not at all.</summary>
public enum ActiveStyle { Bar, Backdrop, None }

/// <summary>When the bookmarks bar is visible: only on the start tab, on all pages, or never.</summary>
public enum BookmarksBarMode { StartPage, Always, Never }

/// <summary>Download manager button: always, only while something is downloading or there are new files, or not shown.</summary>
public enum DownloadButtonMode { Always, WhenActive, Never }

/// <summary>Address bar search engine: typed text is searched with it and suggestions come from it.</summary>
public enum SearchEngine { Google, Yandex }

/// <summary>
/// A search button on the right of the address bar (as on the start page): searches the typed text on its own site.
/// The built-in one (<see cref="Builtin"/>) is an ordinary search with the chosen search engine and cannot be deleted.
/// </summary>
public sealed class SearchButton
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public bool On { get; set; } = true;
    public bool Builtin { get; set; }
    public string Name { get; set; } = "";
    /// <summary>Hover tooltip.</summary>
    public string Hint { get; set; } = "";
    /// <summary>Search address; {q} is replaced with the query (without {q} the query is appended).</summary>
    public string Url { get; set; } = "";
    /// <summary>Icon: "res:name" from the program (Assets/search-name.png), "data:…;base64,…" a custom image, empty a letter.</summary>
    public string? Icon { get; set; }

    public SearchButton Copy() => (SearchButton)MemberwiseClone();

    public string UrlFor(string query)
    {
        var q = Uri.EscapeDataString(query);
        return Url.Contains("{q}") ? Url.Replace("{q}", q) : Url + q;
    }

    public static List<SearchButton> Defaults() =>
    [
        new() { Id = "search", Builtin = true, Name = L.T("search.builtin_name"), Hint = L.T("search.builtin_hint") },
        new() { Id = "claude", Name = "Claude", Hint = L.T("search.claude_hint"), Url = "https://claude.ai/new?q={q}", Icon = "res:claude" },
        new() { Id = "chatgpt", Name = "ChatGPT", Hint = L.T("search.chatgpt_hint"), Url = "https://chatgpt.com/?prompt={q}", Icon = "res:chatgpt" },
        new() { Id = "youtube", Name = "YouTube", Hint = L.T("search.youtube_hint"), Url = "https://www.youtube.com/results?search_query={q}", Icon = "res:youtube" },
    ];
}

/// <summary>How often bookmarks are pulled from the chosen browser by themselves.</summary>
public enum BookmarkSyncInterval { Off, Hours6, Hours12, Day, Week }

/// <summary>Which tab opens when the open one is closed: the previously open one, the rightmost, or a new (start) one.</summary>
public enum TabCloseTarget { Previous, Rightmost, NewTab }

/// <summary>On which monitor the browser window opens: the primary, where it was closed, or a chosen one.</summary>
public enum WindowMonitorMode { Primary, Remember, Specific }

public enum EdgeMonitors { All, PrimaryOnly, AllExceptPrimary }

public enum EdgeMode { OnlyInTray, Always, Off }

/// <summary>Where the app popup slides out from.</summary>
public enum PopupSlide { Auto, FromLeft, FromTop, FromRight, FromBottom }

/// <summary>Which edge of the sidebar the app icons are pressed to.</summary>
public enum SidebarAlign { Top, Center, Bottom }

/// <summary>In which corner of the icon the unread counter is shown.</summary>
public enum BadgeCorner { BottomRight, BottomLeft, TopRight, TopLeft }

/// <summary>
/// App popup layout: narrow like a phone at the panel, wide at the edge, a wide (horizontal) or
/// tall (vertical) rectangle in the center of the screen, or a separate window on the taskbar (AppWindow).
/// Fullscreen is "Separate window" (the name is kept for the sake of saved settings).
/// </summary>
public enum PopupLayout { CenterCompact, WideStart, WideCenter, Fullscreen, TallCenter }

public static class PopupLayouts
{
    /// <summary>Layout menu items, the same in the popup and in the separate window.</summary>
    public static readonly (PopupLayout Layout, string Text)[] Menu =
    [
        (PopupLayout.CenterCompact, L.T("app_popup.layout_narrow")),
        (PopupLayout.WideStart, L.T("app_popup.layout_wide_start")),
        (PopupLayout.WideCenter, L.T("app_popup.layout_wide_center")),
        (PopupLayout.TallCenter, L.T("app_popup.layout_tall_center")),
        (PopupLayout.Fullscreen, L.T("app_popup.layout_window")),
    ];
}

/// <summary>From which panel the app popup is opened: each has its own remembered size, position and layout.</summary>
public enum PopupSource { Edge, Sidebar }

/// <summary>How the panels show that an app is loaded in memory: a stripe beside it or dimming of unloaded ones.</summary>
public enum LoadedStyle { Bar, Dim }

/// <summary>Where to open links from an app: in a tab of this browser or in the external one (set in Windows).</summary>
public enum LinkTarget { Internal, External }

/// <summary>Start tab: one for the whole browser (not unloaded) or any number, as in Chrome.</summary>
public enum StartTabMode { Single, Multiple }

/// <summary>Site for searching by an image from the clipboard.</summary>
public enum ImageSearchEngine { Yandex, Google }

/// <summary>Look of the extension manager popup: a list as in D!EMONIC Extension Manager or a short one, as in Yandex Browser.</summary>
public enum ExtPopupMode { Professional, Compact }

/// <summary>A group of extensions in the manager: names containing one of the keywords go into their own section.</summary>
public sealed class ExtGroup
{
    public string Keywords { get; set; } = "";
}

/// <summary>Interface settings: browser, sidebar, edge panel, popups, notifications.</summary>
public sealed class UiSettings
{
    // ── general ──
    /// <summary>Minimize to the tray right at startup.</summary>
    public bool StartInTray { get; set; } = true;

    /// <summary>The browser window's close button: false closes the program, true minimizes it to the tray.</summary>
    public bool CloseToTray { get; set; }
    /// <summary>Built-in tablo: at this address the program itself serves the page (TabloPage), the site is not requested.</summary>
    public const string DefaultStartUrl = "https://bodaiot.github.io/TabloPage/TabloPage.html";
    /// <summary>Start tab address.</summary>
    public string StartUrl { get; set; } = DefaultStartUrl;
    public StartTabMode StartMode { get; set; } = StartTabMode.Single;
    /// <summary>Ctrl+V with an image on the start tab opens search by image (MainWindow.ImageSearch).</summary>
    public bool PasteImageSearch { get; set; } = true;
    /// <summary>Where to search by an image from the clipboard: Yandex Images or Google (Lens).</summary>
    public ImageSearchEngine ImageSearchEngine { get; set; } = ImageSearchEngine.Yandex;

    /// <summary>
    /// Hardware acceleration: the video card draws the interface and pages. Turn off only if something is wrong with the video
    /// driver (black or flickering pages). Takes effect after a program restart (see <see cref="Gpu"/>).
    /// </summary>
    public bool HardwareAcceleration { get; set; } = true;

    // ── power saving mode (see EcoMode) ──
    /// <summary>The power saving mode is on. Each device has its own.</summary>
    public bool EcoMode { get; set; }
    /// <summary>Sites whose pages never fall asleep in the power saving mode: comma-separated.</summary>
    public string EcoExcept { get; set; } = "";

    // ── wheel scrolling (see WheelGlide) ──
    // The names are new: the old script scrolling (SmoothScroll) has other numbers, and its "off" must not come from a file or another device.
    /// <summary>Smooth mouse wheel scrolling.</summary>
    public bool WheelGlide { get; set; } = true;
    /// <summary>Smoothness: how many milliseconds the page brakes after a wheel notch.</summary>
    public double WheelGlideMs { get; set; } = 100;
    /// <summary>Length of a wheel notch relative to the usual (1: as in Windows).</summary>
    public double WheelGlideStep { get; set; } = 1.3;
    /// <summary>Acceleration: how many times a notch gets longer when the wheel is turned fast (1: off).</summary>
    public double WheelGlideAccel { get; set; } = 1;
    /// <summary>Glide sideways too: Shift and the wheel.</summary>
    public bool WheelGlideHorizontal { get; set; } = true;
    /// <summary>Sites with ordinary scrolling: comma-separated.</summary>
    public string WheelGlideExcept { get; set; } = "";

    /// <summary>Restores only the scrolling settings to default.</summary>
    public void ResetWheelGlide()
    {
        var d = new UiSettings();
        (WheelGlide, WheelGlideMs, WheelGlideStep, WheelGlideAccel, WheelGlideHorizontal, WheelGlideExcept) =
            (d.WheelGlide, d.WheelGlideMs, d.WheelGlideStep, d.WheelGlideAccel, d.WheelGlideHorizontal, d.WheelGlideExcept);
    }

    /// <summary>Do not show the tray icon: the program works in the background without an icon (to bring the window back, run it again).</summary>
    public bool HideTrayIcon { get; set; }

    /// <summary>The browser window has a sidebar. If not, the page starts at the very edge and the panel buttons are in the header on the right.</summary>
    public bool ShowSidebarPanel { get; set; } = true;
    /// <summary>Apps are visible on the sidebar (off: only the buttons remain).</summary>
    public bool ShowSidebar { get; set; } = true;
    /// <summary>
    /// The "Sync", "Settings", "Notifications" and "History" buttons are visible, on the sidebar or, if there is none, in the header on the right.
    /// Off: the profile icon remains: they are always in its menu.
    /// </summary>
    public bool ShowQuickButtons { get; set; } = true;

    /// <summary>Where links open from an app opened from the sidebar (or in the browser itself).</summary>
    public LinkTarget SidebarLinks { get; set; } = LinkTarget.Internal;
    /// <summary>Where links open from an app opened from the edge panel.</summary>
    public LinkTarget EdgeLinks { get; set; } = LinkTarget.External;

    // ── appearance ──
    /// <summary>Interface accent color.</summary>
    public string AccentColor { get; set; } = "#FFD6F0";
    /// <summary>How much the sidebar is tinted with the colors of the open page, 0–1.</summary>
    public double SidebarTint { get; set; } = 0.5;
    /// <summary>Window frame color (side and top panels) when a non-start tab is open.</summary>
    public string FrameColor { get; set; } = "#202024";
    /// <summary>Glass popups: what is under menus and cards over the interface shows through them blurred.</summary>
    public bool GlassPopups { get; set; }
    /// <summary>How strong the glass is, 0–100: both the transparency and the blur.</summary>
    public double GlassStrength { get; set; } = 25;
    /// <summary>How both panels show that an app is loaded in memory.</summary>
    public LoadedStyle LoadedStyle { get; set; } = LoadedStyle.Dim;

    /// <summary>Highlight of the open app, the same on the sidebar and the edge panel.</summary>
    public ActiveStyle ActiveStyle { get; set; } = ActiveStyle.Bar;
    public string ActiveBarColor { get; set; } = "#FFFFFF";
    /// <summary>Length of the open app's dash.</summary>
    public double ActiveBarLength { get; set; } = 15;
    public string ActiveBackdropColor { get; set; } = "#FFFFFF";
    public double ActiveBackdropOpacity { get; set; } = 0.16;
    /// <summary>Size of the backing relative to the hover highlight circle, in percent.</summary>
    public double ActiveBackdropSize { get; set; } = 100;

    // ── notifications ──
    /// <summary>Notification sound volume, 0–1 (0: no sound).</summary>
    public double NotifyVolume { get; set; } = 0.6;
    /// <summary>How many seconds a notification is visible on screen (1–10).</summary>
    public double NotifySeconds { get; set; } = 5;

    /// <summary>While the screen is being streamed or shared in a call, do not show or sound notifications.</summary>
    public bool QuietWhileSharing { get; set; } = true;
    /// <summary>Remember shown notifications (the list under the bell). Off: new ones are only shown, what is already saved stays until cleared.</summary>
    public bool NotifyHistory { get; set; } = true;

    /// <summary>Bookmarks in suggestions: both under the address bar and in the tablo search.</summary>
    public bool SuggestBookmarks { get; set; } = true;
    public BookmarksBarMode BookmarksBar { get; set; } = BookmarksBarMode.StartPage;
    public SearchEngine SearchEngine { get; set; } = SearchEngine.Google;
    /// <summary>How long the suggestion list takes to slide out from under the address bar (ms); 0: appears at once.</summary>
    public double SuggestAnimationMs { get; set; } = 180;
    /// <summary>The suggestion list also fades in while sliding out.</summary>
    public bool SuggestAnimationFade { get; set; } = true;
    /// <summary>Sites whose sound is off permanently (domain with subdomains: vk.com covers m.vk.com and vk.com/mail).</summary>
    public List<string> MutedSites { get; set; } = new();
    /// <summary>Which sites may open computer apps without asking: "youtube.com|videoplayer" (AppLinks); without a site: the address bar and bookmarks.</summary>
    public List<string> AppLinks { get; set; } = new();
    /// <summary>Search buttons in the address bar, left to right (null: the default set).</summary>
    public List<SearchButton>? SearchButtons { get; set; }
    /// <summary>The hint on an empty bookmarks bar ("add with the star or import") was closed with the close button.</summary>
    public bool BookmarksHintHidden { get; set; }
    // Bookmark sync is per profile: here are the values of the open profile (ProfileData writes and reads them),
    // they do not go into the common config.json (they were there only in the version without profiles).
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public BookmarkSyncInterval BookmarkSync { get; set; } = BookmarkSyncInterval.Off;
    /// <summary>Bookmarks file of the browser auto-import comes from (BookmarkTransfer.Source.File).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public string? BookmarkSyncFile { get; set; }
    /// <summary>When bookmarks were last imported from BookmarkSyncFile (only the program writes it).</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public DateTime? BookmarkLastImportUtc { get; set; }

    public const string DefaultProfileHotkey = "Alt+S";

    /// <summary>Key combination that instantly switches to the main profile (works in browser windows).</summary>
    public string ProfileHotkey { get; set; } = DefaultProfileHotkey;

    public TabCloseTarget TabCloseTarget { get; set; } = TabCloseTarget.Previous;

    public WindowMonitorMode WindowMonitor { get; set; } = WindowMonitorMode.Primary;
    /// <summary>Monitor number for WindowMonitorMode.Specific: 1 is the leftmost, then left to right.</summary>
    public int WindowMonitorNumber { get; set; } = 1;
    /// <summary>New browser windows (a detached tab, "New window") open maximized to full screen; otherwise windowed.</summary>
    public bool NewWindowsMaximized { get; set; } = true;

    public EdgeSide EdgeSide { get; set; } = EdgeSide.Left;
    public EdgeMonitors EdgeMonitors { get; set; } = EdgeMonitors.All;
    public EdgeMode EdgeMode { get; set; } = EdgeMode.Always;

    // ── sidebar (in the browser window) ──
    /// <summary>Sidebar scale.</summary>
    public double SidebarScale { get; set; } = 1;

    /// <summary>Sidebar width (before scale).</summary>
    public double SidebarWidth { get; set; } = 44;

    /// <summary>Icons in the sidebar are pressed to the bottom, center or top.</summary>
    public SidebarAlign SidebarAlign { get; set; } = SidebarAlign.Bottom;

    // ── edge panel (at the screen edge) ──
    /// <summary>Edge panel scale.</summary>
    public double EdgeScale { get; set; } = 1;

    /// <summary>Panel shift along the edge: 0 is centered, -1 and 1 all the way into a corner.</summary>
    public double EdgeOffset { get; set; }

    /// <summary>How many pixels before the screen edge the panel starts opening (0: only right at it).</summary>
    public int TriggerDistance { get; set; } = 20;

    /// <summary>A thin "tab" in place of the panel while it is closed.</summary>
    public bool ShowHandle { get; set; }

    /// <summary>How long the cursor must stay at the edge before the panel opens (ms).</summary>
    public int HoverDelayMs { get; set; } = 10;

    // ── panel look ──
    public string PanelColor { get; set; } = "#1B1B1F";
    public double PanelOpacity { get; set; } = 1.0;
    public double PanelRadius { get; set; } = 16;
    public double PanelPadding { get; set; } = 0;
    /// <summary>Concave "shoulders" by which the panel flows into the screen edge, like a notch.</summary>
    public bool PanelNotch { get; set; } = true;
    /// <summary>Glass: a soft light under the cursor and a thin rim.</summary>
    public bool PanelGlass { get; set; } = true;
    /// <summary>Brightness of the light under the cursor, 0–1.</summary>
    public double GlowIntensity { get; set; } = 0.25;
    public double AnimationMs { get; set; } = 140;

    // ── app icons (on both panels) ──
    /// <summary>Size of an icon cell on the panel: the panel size depends on it. Not changed in settings.</summary>
    public double TileSize { get; set; } = 38;
    /// <summary>Size of the app icon itself (the panel does not change with it).</summary>
    public double IconSize { get; set; } = 26;
    /// <summary>Size of the unread counter on the panel.</summary>
    public double BadgeSize { get; set; } = 18;
    /// <summary>Size of the icon of the "Open browser" button on the panel.</summary>
    public double OpenButtonSize { get; set; } = 16;
    /// <summary>Distance between app icons (on the edge panel and the sidebar).</summary>
    public double TileGap { get; set; } = 5;
    /// <summary>Distance from the last app to the "Open browser" button on the edge panel.</summary>
    public double OpenButtonGap { get; set; } = 11;
    /// <summary>Unread counter color, on both panels.</summary>
    public string BadgeColor { get; set; } = "#E5484D";
    public BadgeCorner BadgeCorner { get; set; } = BadgeCorner.BottomRight;

    // ── app popup ──
    /// <summary>The popup slides out on opening and away on closing.</summary>
    public bool PopupAnimation { get; set; } = false;
    /// <summary>Where the window slides out from: "auto": from the panel side (the wide "from the start of the edge": from the left).</summary>
    public PopupSlide PopupSlide { get; set; } = PopupSlide.Auto;

    // ── shadows: strength 0–1, size: how far the shadow spreads ──
    public double PopupShadowOpacity { get; set; } = 0.6;
    public double PopupShadowSize { get; set; } = 40;
    public double PanelShadowOpacity { get; set; } = 0.45;
    public double PanelShadowSize { get; set; } = 18;

    // ── extensions (common to all profiles) ──
    /// <summary>Icon of the extension manager button: "outline", the puzzle contour (default), or a variant v1–v11 from Extension Manager.</summary>
    public string ExtButtonIcon { get; set; } = "outline";
    /// <summary>Custom image for the extension manager button (PNG in a data address); chosen when ExtButtonIcon = "custom".</summary>
    public string? ExtButtonCustomIcon { get; set; }
    /// <summary>Custom image for the download manager button (PNG in a data address); null: the standard arrow.</summary>
    public string? DownloadButtonIcon { get; set; }
    public ExtPopupMode ExtPopupMode { get; set; } = ExtPopupMode.Compact;
    public double ExtProWidth { get; set; } = 800;
    public double ExtProHeight { get; set; } = 600;
    public double ExtCompactWidth { get; set; } = 340;
    public double ExtCompactHeight { get; set; } = 540;
    /// <summary>Width of the panel on the right (Google Lens, chrome.sidePanel of an extension), changed with the mouse by its left edge.</summary>
    public double ExtSidePanelWidth { get; set; } = 400;
    /// <summary>Groups in the extension list: comma-separated keywords, in order.</summary>
    public List<ExtGroup> ExtGroups { get; set; } = new();
    /// <summary>Update extensions from the Chrome Web Store by itself.</summary>
    public bool ExtAutoUpdate { get; set; } = true;
    /// <summary>Size of the icons to the right of the address bar (pinned extensions, extension and download managers).</summary>
    /// <remarks>A new name so that the new default value (18) applies to everyone.</remarks>
    public double AddressBarIconSize { get; set; } = 18;
    /// <summary>Gap between these icons.</summary>
    public double AddressBarIconSpacing { get; set; } = 7;
    /// <summary>Font and site icons on the bookmarks bar.</summary>
    public double BookmarkTextSize { get; set; } = 13.5;
    /// <remarks>The site icon on a tab has the same size.</remarks>
    public double BookmarkIconPx { get; set; } = 16;
    /// <summary>Maximum width of an open bookmark folder; long titles are cut with an ellipsis.</summary>
    public double BookmarkFolderMaxWidth { get; set; } = 380;
    /// <summary>Tabs: title size and its color on a tab that is not open (white on the open one).</summary>
    public double TabTextSize { get; set; } = 13;
    public string TabTextColor { get; set; } = "#DDDDDD";
    /// <summary>Background of the open tab (#RRGGBB or #AARRGGBB with transparency).</summary>
    public string TabActiveColor { get; set; } = "#26FFFFFF";
    /// <summary>Tab width while they fit in the strip (on overflow tabs shrink).</summary>
    public double TabWidth { get; set; } = 220;
    /// <summary>Tab height (26–41). The padding around it is constant, the header height adjusts (TabStrip.RowHeight).</summary>
    public double TabHeight { get; set; } = 28;
    /// <summary>Rounding of tab corners (of the open-tab and hover highlights).</summary>
    public double TabRadius { get; set; } = 9;
    /// <summary>Emoji reactions: the row in the tab menu and the emoji on the tab. Off: not visible but not forgotten.</summary>
    public bool TabReactions { get; set; } = true;
    /// <summary>
    /// How incognito and other-profile tabs are marked; null: not chosen, an outline. It is null on purpose and not a default value: an earlier version
    /// of the program on the same data loses the field, and by null sync sees that this is not a choice (<see cref="SyncState.LateSetting"/>).
    /// </summary>
    public SpecialTabStyle? SpecialTabs { get; set; }
    /// <summary>When the download manager button by the address bar is visible.</summary>
    public DownloadButtonMode DownloadButton { get; set; } = DownloadButtonMode.Always;
    /// <summary>Where files are downloaded (null: the Windows "Downloads" folder).</summary>
    public string? DownloadFolder { get; set; }
    /// <summary>Ask where to save every file.</summary>
    public bool DownloadAsk { get; set; }
    /// <summary>Size of the download manager popup (the popup remembers it itself).</summary>
    public double DownloadsWidth { get; set; } = 440;
    public double DownloadsHeight { get; set; } = 520;

    public UiSettings Clone()
    {
        var c = (UiSettings)MemberwiseClone();
        c.SearchButtons = (SearchButtons ?? SearchButton.Defaults()).Select(b => b.Copy()).ToList();
        c.MutedSites = new List<string>(MutedSites ?? new());
        c.AppLinks = new List<string>(AppLinks ?? new());
        c.ExtGroups = (ExtGroups ?? new()).Select(g => new ExtGroup { Keywords = g.Keywords }).ToList();
        return c;
    }
}

/// <summary>What was found when reading settings (Store.Load).</summary>
public enum StoreState
{
    /// <summary>No settings file: first start.</summary>
    Missing,
    Ok,
    /// <summary>config.json is corrupt, the backup was taken (it is set aside as config.json.broken-…).</summary>
    FromBackup,
    /// <summary>Both config.json and the backup are corrupt: both set aside, settings are default.</summary>
    Broken,
}

/// <summary>The settings file exists but was not allowed to be read (busy, no access): continuing with empty settings is not allowed.</summary>
public sealed class StoreUnreadableException(string message, Exception inner) : IOException(message, inner);

public static class Store
{
    /// <summary>
    /// Name of the data folders in %APPDATA% and %LOCALAPPDATA%. A new version, while working on a copy of the data, puts its own here
    /// ("MyBrowser.Next") before any access to data, at assembly load (NextStore.UseOwnFolder).
    /// </summary>
    public static string FolderName { get; set; } = "MyBrowser";

    /// <summary>For tests only (UnitTests): both data folders are inside this temporary one, the real ones are not touched.</summary>
    internal static string? TestRoot { get; set; }

    public static string Dir => Path.Combine(
        TestRoot is { } t ? Path.Combine(t, "Roaming") : Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), FolderName);

    /// <summary>Browser data (WebView2 profile: logins, cookies, site data). Together with Dir it is everything that goes into export.</summary>
    public static string WebDataDir => Path.Combine(
        TestRoot is { } t ? Path.Combine(t, "Local") : Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), FolderName);

    private static string ConfigPath => Path.Combine(Dir, "config.json");

    public static bool Exists => File.Exists(ConfigPath) || File.Exists(ConfigPath + ".bak");

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter() },
    };

    private static string BackupPath => ConfigPath + ".bak";

    /// <summary>
    /// What went wrong at the last settings read (for a message to the user), null: all is well.
    /// Corrupt files are not deleted but lie nearby as config.json.broken-date.
    /// </summary>
    public static string? LoadProblem { get; internal set; }

    /// <summary>Reads settings; if the file is corrupt, takes the backup copy (the previous save).</summary>
    public static AppConfig Load() => Load(out _);

    /// <summary>
    /// Reads settings. A corrupt config.json is set aside (otherwise the next save would push the good backup copy out with it)
    /// and config.json.bak is taken. The file exists but cannot be read (after several attempts):
    /// <see cref="StoreUnreadableException"/>: silently starting with blank settings and overwriting the real ones with them is not allowed.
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
                LoadProblem = L.T("app.settings_from_backup_text");
                Journal.Log(new InvalidDataException("config.json is corrupt, settings were taken from config.json.bak."));
            }
            return backup;
        }
        if (!mainExists && !backupExists) { state = StoreState.Missing; return new AppConfig(); }
        if (backupExists) JsonFiles.KeepBroken(BackupPath);
        state = StoreState.Broken;
        LoadProblem = L.T("app.settings_reset_text");
        Journal.Log(new InvalidDataException("config.json and config.json.bak are corrupt: set aside, default settings."));
        return new AppConfig();
    }

    /// <summary>Settings from a file; null: no file (<paramref name="exists"/> = false) or it does not parse.</summary>
    private static AppConfig? TryRead(string path, out bool exists)
    {
        byte[]? bytes;
        try { bytes = JsonFiles.ReadWithRetry(path); }
        catch (Exception ex)
        {
            throw new StoreUnreadableException(L.T("app.settings_file_unreadable", ("path", path), ("error", ex.Message)), ex);
        }
        exists = bytes != null;
        if (bytes == null) return null;
        try { return JsonSerializer.Deserialize<AppConfig>(JsonFiles.StripBom(bytes).Span, Json); }
        catch (JsonException ex) { Journal.Log(ex); return null; }
    }

    /// <summary>Settings snapshot for writing: serialized at once (on the UI thread), written later.</summary>
    private static SaveQueue.Snapshot Snapshot(AppConfig config)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(config, Json);
        // config.json holds the keys of password-protected profiles: written waiting for the disk (this is a background thread, the UI does not wait).
        return SaveQueue.Take(ConfigPath, () => JsonFiles.Write(ConfigPath, bytes, durable: true));
    }

    /// <summary>
    /// Saves settings at once and reliably: write to a temporary file and swap config.json with it, and the old config.json
    /// becomes the backup config.json.bak. An error goes to the log.
    /// </summary>
    public static void Save(AppConfig config)
    {
        try { SaveQueue.WriteNow(Snapshot(config)); }
        catch { /* already in the log */ }
    }

    /// <summary>The same, but an error is an exception: for a profile password, where one cannot go on without the keys written.</summary>
    public static void SaveChecked(AppConfig config) => SaveQueue.WriteNow(Snapshot(config));

    /// <summary>Saves in the background: the snapshot now, the write in the background write queue (SaveQueue).</summary>
    public static void SaveLater(AppConfig config) => SaveQueue.Enqueue(Snapshot(config));

    /// <summary>App icon in the profile files.</summary>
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
/// Background writing of settings and profile files in turn. The data snapshot is prepared on the UI thread (Take), and written to disk
/// in the background (Enqueue), so the UI does not wait for the disk. Writes of one file do not overtake each other: a snapshot taken
/// earlier never overwrites a newer one, even if the newer one is written at once (WriteNow) bypassing the queue.
/// </summary>
public static class SaveQueue
{
    /// <summary>A portion ready for writing: file (key), snapshot number and the write itself.</summary>
    public sealed record Snapshot(string Key, long Seq, Action Write);

    private static readonly object QueueLock = new();
    private static readonly object IoLock = new();
    private static readonly Dictionary<string, long> Written = new(StringComparer.OrdinalIgnoreCase);
    private static long _seq;
    private static Task _tail = Task.CompletedTask;

    static SaveQueue()
    {
        // A safeguard: whatever happens with exit, the queue is written out before the process ends.
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Flush(TimeSpan.FromSeconds(10));
    }

    /// <summary>A snapshot for writing: the number is taken now, at the moment the data is taken.</summary>
    public static Snapshot Take(string key, Action write) => new(key, Interlocked.Increment(ref _seq), write);

    /// <summary>Put into the background write queue; an error goes to the log.</summary>
    public static void Enqueue(Snapshot s)
    {
        lock (QueueLock)
            _tail = _tail.ContinueWith(_ => Run(s, rethrow: false), CancellationToken.None,
                TaskContinuationOptions.None, TaskScheduler.Default);
    }

    /// <summary>Write at once, on this thread; an error is an exception.</summary>
    public static void WriteNow(Snapshot s) => Run(s, rethrow: true);

    private static void Run(Snapshot s, bool rethrow)
    {
        lock (IoLock)
        {
            if (Written.TryGetValue(s.Key, out var last) && last > s.Seq) return; // a newer snapshot is already written
            try
            {
                s.Write();
                Written[s.Key] = s.Seq;
            }
            catch (Exception ex)
            {
                Journal.Log(ex);
                if (rethrow) throw;
            }
        }
    }

    /// <summary>Wait until everything in the queue is written (exit, profile switch, restart).</summary>
    public static void Flush(TimeSpan? timeout = null)
    {
        Task tail;
        lock (QueueLock) tail = _tail;
        try { if (!tail.Wait(timeout ?? TimeSpan.FromSeconds(30))) Journal.Log(new TimeoutException("Background writing of settings did not finish in time.")); }
        catch (Exception ex) { Journal.Log(ex); }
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

    /// <summary>
    /// A site as named in our questions and settings: host, the port if it is not the usual one, and "http://" if the connection is not protected.
    /// Unlike <see cref="HostOf"/> nothing is dropped: permissions and passwords belong to exactly this address.
    /// </summary>
    public static string SiteName(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Host.Length == 0) return url ?? "";
        return (u.Scheme == "http" ? "http://" : "") + u.Host + (u.IsDefaultPort ? "" : ":" + u.Port);
    }

    private static readonly string[] LocalSuffixes = [".local", ".localhost", ".lan", ".home", ".internal", ".intranet", ".corp", ".arpa", ".test"];

    /// <summary>
    /// An address from the local network: this computer, a private IP (192.168.…, 10.…), a name without a dot or with a "home" ending.
    /// An ordinary name leading to a private IP is not visible from here; for it <see cref="IsLocalAddress"/> after a DNS lookup.
    /// </summary>
    public static bool IsLocalNetwork(Uri u)
    {
        if (u.IsLoopback) return true;
        var host = u.DnsSafeHost.TrimEnd('.');
        if (System.Net.IPAddress.TryParse(host, out var ip)) return IsLocalAddress(ip);
        return !host.Contains('.') || LocalSuffixes.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// An IP from the local network. The ranges 198.18.0.0/15 and fc00::/18 are deliberately not included: proxy programs
    /// (sing-box, Clash) hand them out instead of real addresses, and any site would seem local.
    /// </summary>
    public static bool IsLocalAddress(System.Net.IPAddress ip)
    {
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (System.Net.IPAddress.IsLoopback(ip)) return true;
        var b = ip.GetAddressBytes();
        if (b.Length == 16) return ip.IsIPv6LinkLocal || b[0] == 0xFD || ip.Equals(System.Net.IPAddress.IPv6Any);
        return b[0] is 0 or 10 || (b[0] == 172 && b[1] is >= 16 and <= 31) || (b[0] == 192 && b[1] == 168)
            || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] is >= 64 and <= 127);
    }

    /// <summary>
    /// Notion page number (32 characters at the end of the path) or null. The same page opens at different addresses:
    /// a site redirects www.notion.so/team/Name-number to app.notion.com/p/team/Name-number?…, and the name in the address changes too.
    /// </summary>
    public static string? NotionPageId(string? url)
    {
        if (string.IsNullOrEmpty(url) || !Uri.TryCreate(url, UriKind.Absolute, out var u)) return null;
        if (!new[] { "notion.so", "notion.com", "notion.site" }.Any(d =>
                u.Host.Equals(d, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase))) return null;
        // ?p=…: another page is open on top of this one.
        if (u.Query.Contains("?p=") || u.Query.Contains("&p=")) return null;
        var last = u.AbsolutePath.TrimEnd('/').Split('/')[^1].Replace("-", "");
        if (last.Length < 32) return null;
        var id = last[^32..].ToLowerInvariant();
        return id.All(char.IsAsciiHexDigit) ? id : null;
    }

    /// <summary>Turns input into a site address; null if it does not look like an address.</summary>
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

    /// <summary>Address of a file on disk (file:///C:/…).</summary>
    public static bool IsFile(string? url) => url != null && url.TrimStart().StartsWith("file:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// A full Windows path (C:\…, C:/…, \\server\folder), also in quotes as Explorer copies it, as a file:// address; null: not a path.
    /// Whether such a file exists is not checked: the page itself will report a typo, and a path must not go to the search engine.
    /// </summary>
    public static string? FilePathUrl(string text)
    {
        // U+202A is an invisible character that gets into a path copied from a file properties window.
        text = text.Trim().Trim('\u202A').Trim('"').Trim();
        var disk = text.Length >= 3 && char.IsAsciiLetter(text[0]) && text[1] == ':' && (text[2] is '\\' or '/');
        var share = text.Length > 2 && text.StartsWith(@"\\", StringComparison.Ordinal) && char.IsLetterOrDigit(text[2]);
        return (disk || share) && Uri.TryCreate(text, UriKind.Absolute, out var u) && u.IsFile ? u.AbsoluteUri : null;
    }

    /// <summary>
    /// A path or file:// address, but only on this computer's disk; null: not one. For page requests: a network address (file://server/…)
    /// would give a foreign server the Windows logon data.
    /// </summary>
    public static string? DiskFileUrl(string? text) =>
        text != null && Uri.TryCreate(IsFile(text) ? text.Trim() : FilePathUrl(text), UriKind.Absolute, out var u) && u.IsFile && !u.IsUnc ? u.AbsoluteUri : null;

    /// <summary>Address of the settings tab: it can be opened from the address bar and added to bookmarks.</summary>
    public const string SettingsUrl = "mybrowser://settings";

    /// <summary>The "Site data" page in settings; also opens by the usual Chrome and Edge addresses.</summary>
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

    /// <summary>The engine's own page with its experimental settings; saved by the engine in its folder, so each profile has its own flags.</summary>
    public const string FlagsUrl = "edge://flags";

    private static readonly HashSet<string> FlagsAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        FlagsUrl, "browser://flags", "chrome://flags", "mybrowser://flags",
    };

    /// <summary>The flags page, also with a flag after "#".</summary>
    public static bool IsFlags(string? url) => url != null && FlagsAliases.Contains(Bare(url));

    private static string Flags(string url) => url.IndexOf('#') is >= 0 and var hash ? FlagsUrl + "/" + url[hash..].Trim() : FlagsUrl;

    private static string Bare(string url)
    {
        var u = url.Trim();
        var q = u.IndexOfAny(['?', '#']);
        if (q >= 0) u = u[..q];
        return u.TrimEnd('/');
    }

    public static bool IsSiteData(string? url) => url != null && SiteDataAliases.Contains(Bare(url));

    /// <summary>Settings address (including chrome://settings and the site data page).</summary>
    public static bool IsSettings(string? url) => url != null && (SettingsAliases.Contains(Bare(url)) || IsSiteData(url));

    /// <summary>An address or search query from the address bar.</summary>
    public static string NormalizeAddress(string text, SearchEngine engine = SearchEngine.Google) =>
        IsSiteData(text) ? SiteDataUrl : IsSettings(text) ? SettingsUrl : IsFlags(text) ? Flags(text)
        : text.Trim().StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ? text.Trim() // extension pages
        : IsFile(text) ? text.Trim() // a page from disk
        : FilePathUrl(text) ?? TryNormalizeSite(text) ?? SearchUrl(engine, text);

    /// <summary>Address for searching text with the chosen search engine.</summary>
    public static string SearchUrl(SearchEngine engine, string text) =>
        (engine == SearchEngine.Yandex ? "https://yandex.ru/search/?text=" : "https://www.google.com/search?q=")
        + Uri.EscapeDataString(text.Trim());

    private static readonly Regex GoogleHost = new(@"^(www\.)?google\.[a-z.]+$", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    public static bool IsGoogleHome(string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && GoogleHost.IsMatch(u.Host) && u.AbsolutePath == "/";

    /// <summary>The address is the start page (same site and path, ignoring www and parameters).</summary>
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
    // "(3) Telegram", "[3] Chat" at the start of a title
    private static readonly Regex Lead = new(@"^\s*[\(\[](\d{1,5})\+?[\)\]]", RegexOptions.Compiled);
    // "Inbox (5) - mail" somewhere inside a title
    private static readonly Regex Any = new(@"[\(\[](\d{1,3})\+?[\)\]]", RegexOptions.Compiled);

    public static int Parse(string? title)
    {
        if (string.IsNullOrEmpty(title)) return 0;
        var m = Lead.Match(title);
        if (!m.Success) m = Any.Match(title);
        return m.Success && int.TryParse(m.Groups[1].Value, out var n) ? n : 0;
    }
}
