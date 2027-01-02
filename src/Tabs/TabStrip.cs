using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Web.WebView2.Core;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>A browser tab: its page and its "pill" in the tab strip (like BrowserTab in the WPF version).</summary>
public sealed class BrowserTab
{
    public PageView View { get; private set; }
    /// <summary>Whose tab it is. Stays the same when moved to another window.</summary>
    public TabContext Context => View.Context;

    public BrowserTab(TabContext context) : this(new PageView(context) { Visibility = Visibility.Collapsed }) { }

    /// <summary>The page is already created and put into the window.</summary>
    public BrowserTab(PageView view)
    {
        View = view;
        NewCell();
    }

    /// <summary>Permanent while the tab is open and the same after restart: it is closed from another device by it.</summary>
    public string Id = Guid.NewGuid().ToString("N");
    public string Title = "";
    public string Url = "";
    public bool Loading;
    public bool IsActive;

    // Power saving mode (MainWindow.Sleep)
    /// <summary>Since when the tab is not the open one of its window.</summary>
    public DateTime HiddenSinceUtc = DateTime.UtcNow;
    /// <summary>The page sleeps or was unloaded: the icon is pale until the tab is opened.</summary>
    public bool Asleep;
    /// <summary>Unloading the page would lose something (learned when it fell asleep).</summary>
    public bool LosesWork;
    /// <summary>The site last checked for the permission to notify.</summary>
    internal (string Origin, bool Allowed) NotifyOrigin = ("", false);

    /// <summary>Number of the engine window of this page (for extensions' chrome.tabs); 0: not known yet.</summary>
    public int EngineWindow;
    /// <summary>Page notifications are not shown until this time (it has just loaded).</summary>
    public DateTime NotifyQuietUntilUtc;
    /// <summary>The tab is restored from last time, the page is not loaded yet; it loads when the tab is opened.</summary>
    public string? PendingUrl;
    /// <summary>A URL was typed while the page waited for the engine: it opens this instead of the previous one.</summary>
    public string? NextUrl;
    /// <summary>
    /// The tab was opened in the background and not shown yet: the page loads at once, but its video, audio and sound wait
    /// for the first show (<see cref="MainWindow.HoldMediaScript"/>, lifted in Activate).
    /// </summary>
    public bool Held;
    public string? HoldScriptId;
    /// <summary>The page is attaching to the engine (and navigating to the URL); once completed, CoreWebView2 can be used.</summary>
    public Task? Loaded;
    /// <summary>The page has something to show (or failed to open): the rest waiting for the first page may start.</summary>
    public bool Drawn;

    // The tab "pill" (tab template of the old MainWindow.xaml). When the tab moves to another window the pill is rebuilt there (NewCell).
    internal Grid Cell = null!;
    internal Border Hover = null!, Pill = null!;
    internal Grid Row = null!;
    internal Rectangle Divider = null!, EndDivider = null!;
    internal Image Icon = null!;
    internal Grid? IconBox;
    internal FontIcon Spinner = null!;
    /// <summary>Look of a special tab: owner icon and highlight in its color.</summary>
    internal TabOwnerFrame OwnerFrame = null!;
    internal TextBlock TitleText = null!;
    internal Grid Close = null!;
    internal bool Pointed;
    internal bool Removed;
    /// <summary>The "Settings" tab: instead of an engine page <see cref="Page"/> is shown, the icon is a gear.</summary>
    public bool IsSettings;
    public UIElement? Page;

    // Tab sound (MainWindow.Audio): speaker left of the cross
    /// <summary>Tab sound is off (by a click on the speaker or the "for good" rule for the site).</summary>
    public bool IsMuted;
    /// <summary>Sound is off by the "Always mute" rule for the site, not by a click on this tab.</summary>
    public bool MutedBySite;
    /// <summary>The speaker is visible: sound is playing, was recently, or is off.</summary>
    public bool AudioVisible;
    public DateTime AudioStoppedUtc;
    internal Grid Speaker = null!;
    internal FontIcon SpeakerGlyph = null!;

    /// <summary>Page translation of this tab (button by the address bar); null: the page is not attached to the engine yet.</summary>
    internal PageTranslation? Translation;

    // Tab auto-reload (MainWindow.AutoReload)
    public int AutoReloadSeconds;
    public DateTime AutoReloadAtUtc;
    internal FontIcon Gear = null!;

    /// <summary>Emoji reaction on the bottom edge of the tab; null: none. Kept until the tab is closed (also after restart).</summary>
    public string? Reaction;
    internal Grid ReactionBox = null!;
    internal TextBlock ReactionText = null!;

    /// <summary>The browser window whose strip the tab is in now (a tab can be moved to another window).</summary>
    internal MainWindow? Owner;

    // Hover card (TabPreview): the last page snapshot and the URL it was taken at
    internal WriteableBitmap? Shot;
    internal string ShotUrl = "";
    internal bool Capturing;
    /// <summary>How much memory the page took at the last measurement, bytes; 0: not measured.</summary>
    internal long Memory;

    /// <summary>The tab is moving to another window: its page is hidden until the engine releases the old window (<see cref="MainWindow.SettleAsync"/>).</summary>
    internal bool Settling;
    internal int SettleVersion;

    /// <summary>The page is no longer in memory: a new empty one, the address loads when the tab is opened.</summary>
    internal void Unload(PageView next)
    {
        View = next;
        (PendingUrl, NextUrl, Loaded, Translation, HoldScriptId) = (Url, null, null, null, null);
        (EngineWindow, Held, Drawn, LosesWork, AudioVisible, Memory) = (0, false, false, false, false, 0);
    }

    /// <summary>A new "pill" (the old one has the previous window's strip handlers); the tab icon is kept.</summary>
    internal void NewCell()
    {
        var icon = Icon?.Source;
        Cell = new() { Background = new SolidColorBrush(Colors.Transparent) };
        Hover = new() { CornerRadius = new CornerRadius(8) };
        Pill = new() { CornerRadius = new CornerRadius(8) };
        Divider = new() { Width = 1, Height = 16, HorizontalAlignment = HorizontalAlignment.Left };
        EndDivider = new() { Width = 1, Height = 16, HorizontalAlignment = HorizontalAlignment.Right };
        Icon = new() { Width = 16, Height = 16, Source = icon };
        Spinner = new() { Glyph = TabStrip.SpinnerGlyph, FontSize = 13 };
        OwnerFrame = new() { Margin = new Thickness(3, TabStrip.TabTop, 0, 0) };
        TitleText = new()
        {
            FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        Gear = new() { Glyph = "\uE713", FontSize = 13, Visibility = Visibility.Collapsed };
        ReactionText = EmojiPicker.Glyph("", 16);
        ReactionText.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        ReactionText.RenderTransform = new RotateTransform { Angle = 12 };
        ReactionBox = new() { Width = 30, Height = 30, Visibility = Visibility.Collapsed };
        ReactionBox.Children.Add(ReactionText);
        Pointed = false;
    }
}

/// <summary>
/// Tab strip in the window header. Tabs sit on a canvas and move by composition animation (a new one fades in,
/// a closed one fades out, neighbors slide into its place, a dragged one follows the cursor), without relayout.
/// </summary>
public sealed class TabStrip : Grid
{
    /// <summary>Tab offset from the window top. No own offset below: its row gives the same distance to the address field (a 32 field in a 42 row).</summary>
    internal const double TabTop = 5;
    internal const string SpinnerGlyph = "\uE72C";
    private const double MinTabWidth = 44, Left = 2;
    private static readonly TimeSpan Slide = TimeSpan.FromMilliseconds(160);

    private readonly Window _owner;
    private readonly UiSettings _s;
    private readonly Canvas _canvas = new();
    private readonly Grid _newTab;
    private readonly List<BrowserTab> _tabs = new();
    private double _tabWidth = 220;

    public event Action<BrowserTab>? Activated;
    public event Action<BrowserTab>? CloseRequested;
    public event Action? NewTabClicked;
    /// <summary>Click on a tab's speaker: turn sound off/on.</summary>
    public event Action<BrowserTab>? AudioClicked;
    /// <summary>Right click on the speaker: the "Always mute" menu.</summary>
    public event Action<BrowserTab, FrameworkElement>? AudioMenuRequested;
    /// <summary>Right click on a tab: menu at this point of the tab.</summary>
    public event Action<BrowserTab, Windows.Foundation.Point>? MenuRequested;
    /// <summary>A tab is dragged outside the strip (down or aside of the window): the window shows its copy at the cursor.</summary>
    public event Action<BrowserTab>? DraggedOutside;
    /// <summary>The tab was returned to the strip: the copy at the cursor is not needed.</summary>
    public event Action? DraggedBack;
    /// <summary>A tab was released outside the strip: the window moves it to a new window or to the window over whose strip it was released.</summary>
    public event Action<BrowserTab>? DroppedOutside;
    /// <summary>Tabs took new places: the window must update where the header is "title" and where clickable.</summary>
    public event Action? LayoutChanged;

    /// <summary>The clickable parts of the strip (tabs and "+"): the rest of the strip is the window title, the window is dragged by it.</summary>
    /// <remarks>
    /// Computed from the tab places in the layout (Canvas.Left and width), not from where they are seen now: while neighbors
    /// slide into a closed one's place their animation offset is part of TransformToVisual, and the place the tab already took
    /// remained "title": presses there went to Windows (the tab did not close with the middle button).
    /// </remarks>
    public (double Left, double Right)? InteractiveSpan
    {
        get
        {
            if (_tabs.Count == 0 && !NewTabAllowed) return null;
            var width = WidthFor(_tabs.Count);
            var right = SlotX(_tabs.Count, width);
            if (NewTabAllowed) right += 2 + (double.IsNaN(_newTab.Width) ? 28 : _newTab.Width);
            return (Left, right);
        }
    }

    private bool _newTabAllowed;

    /// <summary>"+" is needed only when an ordinary tab is open: on the start page it would lead where we already are.</summary>
    public bool NewTabAllowed
    {
        get => _newTabAllowed;
        set
        {
            if (_newTabAllowed == value) return;
            _newTabAllowed = value;
            _newTab.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            LayoutChanged?.Invoke(); // "+" is clickable: the header must recompute where the window is dragged
        }
    }

    public IReadOnlyList<BrowserTab> Tabs => _tabs;

    /// <summary>Card with a page snapshot under a tab; set by the window.</summary>
    internal TabPreview? Preview;
    private bool _overButton; // the cursor is on the cross or speaker: they have their own tooltip in the same place

    private void HideHints()
    {
        Hint.HideNow();
        Preview?.HideNow();
    }

    public TabStrip(Window owner, UiSettings settings)
    {
        _owner = owner;
        _s = settings;
        Background = new SolidColorBrush(Colors.Transparent);
        Children.Add(_canvas);

        // "+" is a new tab; visible only while the cursor is over the tabs (as in the WPF version).
        _newTab = Look.IconButton("", 28, 26, 11, L.T("tabs.new_tab_tip"), () => NewTabClicked?.Invoke());
        Hint.Attach(_newTab, L.T("tabs.new_tab_tip"), owner, HintSide.Below);
        _canvas.Children.Add(_newTab);
        Motion.SetOpacity(_newTab, 0);
        _newTab.Visibility = Visibility.Collapsed; // while the start page is open

        PointerEntered += (_, _) =>
        {
            Motion.Fade(_newTab, 1, Motion.HoverIn);
            // The tab is likely to be switched now: capture the open one while it is still on screen.
            if (_tabs.FirstOrDefault(t => t.IsActive) is { } active) _ = TabPreview.CaptureAsync(active);
        };
        PointerExited += (_, _) => Motion.Fade(_newTab, 0, Motion.HoverOut);
        SizeChanged += (_, _) => Layout(animate: false);
    }

    // ───────────────────────────── tabs ─────────────────────────────

    /// <summary>Adds a tab (after the open one or at the end): it fades in, neighbors make room.</summary>
    public void Add(BrowserTab tab, int index)
    {
        Build(tab);
        index = Math.Clamp(index, 0, _tabs.Count);
        _tabs.Insert(index, tab);
        _canvas.Children.Add(tab.Cell);
        // Takes its place at once; neighbors slide with animation.
        Canvas.SetLeft(tab.Cell, SlotX(index, WidthFor(_tabs.Count)));
        Motion.SetOpacity(tab.Cell, 0);
        Motion.SetScale(tab.Cell, 0.92f);
        Layout(animate: true);
        Motion.Fade(tab.Cell, 1, Motion.Show);
        Motion.Scale(tab.Cell, 1, Motion.Show);
    }

    /// <summary>Removes a tab: it fades out, neighbors slide into its place.</summary>
    public void Remove(BrowserTab tab)
    {
        if (!_tabs.Remove(tab)) return;
        tab.Removed = true;
        _overButton = false; // closed with the cross: there will be no cursor leave from it
        tab.Shot = null;
        tab.Cell.IsHitTestVisible = false;
        HideHints();
        Motion.Scale(tab.Cell, 0.92f, Motion.Hide);
        Motion.Fade(tab.Cell, 0, Motion.Hide, () => _canvas.Children.Remove(tab.Cell));
        Layout(animate: true);
    }

    /// <summary>A tab goes to another window: remove at once, without fading (the page is not closed).</summary>
    public void Detach(BrowserTab tab)
    {
        if (!_tabs.Remove(tab)) return;
        if (_dragged == tab) { _dragged = null; _dragging = false; _outside = false; }
        HideHints();
        _canvas.Children.Remove(tab.Cell);
        Layout(animate: true);
    }

    /// <summary>Where a tab dropped at a screen point (pixels) over this strip will go.</summary>
    public int IndexAt(Native.POINT screen, nint hwnd)
    {
        var r = Native.ElementRect(this, hwnd);
        var k = XamlRoot?.RasterizationScale ?? 1;
        var x = (screen.X - r.Left) / k;
        return Math.Clamp((int)Math.Round((x - Left) / Math.Max(1, _tabWidth)), 0, _tabs.Count);
    }

    /// <summary>Redraw the tab look: title, icon, loading, whether open.</summary>
    public void Refresh(BrowserTab tab)
    {
        tab.TitleText.Text = TitleOf(tab);
        // The title brightens under the cursor (as in the WPF version)
        var dark = tab.IsActive && ActiveIsLight;
        tab.TitleText.Foreground = new SolidColorBrush(dark ? DarkText : tab.IsActive ? Colors.White : tab.Pointed ? Look.Text : TabTextColor);
        if (tab.Pill.Background is SolidColorBrush pill && pill.Color != ActiveColor) pill.Color = ActiveColor;
        tab.Gear.Foreground = tab.Spinner.Foreground = new SolidColorBrush(dark ? DarkText : Look.Text);
        PaintButton(tab, tab.Close, Look.Muted, false);
        PaintButton(tab, tab.Speaker, Look.Text, false);
        tab.TitleText.FontSize = TextOf(_s);
        tab.Icon.Visibility = tab.Loading || tab.IsSettings ? Visibility.Collapsed : Visibility.Visible;
        tab.Icon.Opacity = tab.Asleep ? 0.45 : 1;
        tab.Gear.Visibility = tab.IsSettings && !tab.Loading ? Visibility.Visible : Visibility.Collapsed;
        tab.Spinner.Visibility = tab.Loading ? Visibility.Visible : Visibility.Collapsed;
        tab.Pill.CornerRadius = tab.Hover.CornerRadius = TabCorner;
        tab.SpeakerGlyph.Glyph = tab.IsMuted ? "\uE74F" : "\uE767";
        tab.Speaker.Visibility = tab.AudioVisible || tab.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        PlaceOwner(tab);
        ShowReaction(tab);
        if (tab.Loading) Spin(tab.Spinner); else Motion.VisualOf(tab.Spinner).StopAnimation("RotationAngleInDegrees");
        Motion.Fade(tab.Pill, tab.IsActive ? 1 : 0, Motion.HoverIn);
        Motion.Fade(tab.Close, tab.IsActive || tab.Pointed ? 1 : 0, Motion.HoverIn);
        Motion.Fade(tab.Speaker, tab.Pointed ? 1 : 0.5f, Motion.HoverIn); // the speaker is translucent until hovered
        UpdateDividers();
    }

    private void ShowReaction(BrowserTab tab)
    {
        var emoji = _s.TabReactions ? tab.Reaction : null;
        if (emoji == null) { tab.ReactionBox.Visibility = Visibility.Collapsed; return; }
        if (tab.ReactionBox.Visibility == Visibility.Visible && tab.ReactionText.Text == emoji) return;
        tab.ReactionText.Text = emoji;
        tab.ReactionBox.Visibility = Visibility.Visible;
        Motion.SetScale(tab.ReactionBox, 0.4f);
        Motion.Scale(tab.ReactionBox, 1, Motion.Show);
    }

    /// <summary>The emoji center is on the bottom edge of the tab, near the right edge (before the cross).</summary>
    private void PlaceReaction(BrowserTab tab)
    {
        Canvas.SetLeft(tab.ReactionBox, Math.Round(_tabWidth * 0.74 - tab.ReactionBox.Width / 2));
        Canvas.SetTop(tab.ReactionBox, RowHeight - tab.ReactionBox.Height / 2);
    }

    /// <summary>Tab title: page title, without it the site, while there is no URL "Loading…" (as in the WPF version).</summary>
    private static string TitleOf(BrowserTab tab)
    {
        if (!string.IsNullOrWhiteSpace(tab.Title)) return tab.Title;
        if (tab.Url.Length == 0) return tab.Loading ? L.T("tabs.loading") : L.T("tabs.new_tab");
        var host = UrlUtil.HostOf(tab.Url);
        return host.Length > 0 ? host : tab.Url;
    }

    /// <summary>Redraw all tabs (text size or color changed).</summary>
    public void RefreshAll()
    {
        foreach (var t in _tabs) { SizeIcon(t); SizeHeight(t); Refresh(t); }
        Layout(animate: false); // "Tab width" and "Tab height" may have changed
    }

    /// <summary>"Tab width" from the settings, while the tabs fit in the strip.</summary>
    private double MaxTabWidth => Math.Clamp(_s.TabWidth, 100, 400);

    /// <summary>"Tab height" from the settings.</summary>
    internal double TabHeight => HeightOf(_s);
    internal static double HeightOf(UiSettings s) => Math.Clamp(s.TabHeight, 26, 41);

    /// <summary>Height of the tab row (window header): the tab and the offset above it.</summary>
    internal double RowHeight => TabTop + TabHeight;

    /// <summary>Sizes the tab and everything on it to the height from the settings.</summary>
    private void SizeHeight(BrowserTab tab)
    {
        tab.Cell.Height = RowHeight;
        tab.Pill.Margin = tab.Hover.Margin = new Thickness(3, TabTop, 3, 0);
        tab.Divider.Margin = tab.EndDivider.Margin = new Thickness(0, TabTop, 0, 0);
        PlaceOwner(tab);
    }

    // ───────────────────────────── special tabs ─────────────────────────────

    /// <summary>Whose tab it is if special: incognito or another profile; null: ordinary for this window.</summary>
    internal TabOwner? SpecialOwner(BrowserTab tab)
    {
        var context = tab.Context;
        if (tab.IsSettings || context.IsNone) return null; // opened when there was no profile yet
        var window = (_owner as MainWindow)?.WindowContext.Kind ?? PageOwnerKind.OpenProfile;
        return SpecialTabLook.IsSpecial(context.Kind, window) ? context.Owner : null;
    }

    /// <summary>Puts the owner icon and color highlight on a special tab, removes them from an ordinary one. The site icon shifts to make room.</summary>
    private void PlaceOwner(BrowserTab tab)
    {
        if (tab.Row == null) return;
        if (SpecialOwner(tab) is not { } owner)
        {
            tab.OwnerFrame.Hide();
            tab.Row.Margin = new Thickness(13, TabTop, 7, 0);
            return;
        }
        var width = Math.Max(0, _tabWidth - 6);
        var look = tab.OwnerFrame.Show(owner, _s.SpecialTabs ?? SpecialTabStyle.Outline, width, TabHeight, RadiusOf(_s), IconOf(_s),
            covered: tab.Loading || tab.Icon.Source != null);
        tab.Row.Margin = new Thickness(3 + look.IconLeft, TabTop, width < SpecialTabLook.NarrowWidth ? 4 : 7, 0);
    }

    /// <summary>Some profile's color, name or avatar changed.</summary>
    public void RefreshOwners()
    {
        foreach (var t in _tabs)
        {
            t.OwnerFrame.Forget();
            PlaceOwner(t);
        }
    }

    /// <summary>Tab "Rounded corners", for the open and hovered highlight.</summary>
    internal CornerRadius TabCorner => new(RadiusOf(_s));
    internal static double RadiusOf(UiSettings s) => Math.Clamp(s.TabRadius, 0, 14);

    /// <summary>Site icon on the tab: "Site icon size" (shared with bookmarks, as in the WPF version), at most 22 and by tab height.</summary>
    private void SizeIcon(BrowserTab tab)
    {
        var size = IconOf(_s);
        if (tab.IconBox != null) tab.IconBox.Width = tab.IconBox.Height = size;
        tab.Icon.Width = tab.Icon.Height = size;
    }

    internal static double IconOf(UiSettings s) => Math.Clamp(s.BookmarkIconPx, 12, 22);

    public void SetIcon(BrowserTab tab, BitmapImage? icon)
    {
        tab.Icon.Source = icon;
        if (tab.OwnerFrame.IsShown) PlaceOwner(tab); // without the icon the owner icon is fully visible
    }

    internal static double TextOf(UiSettings s) => Math.Clamp(s.TabTextSize, 9, 18);
    private Color TabTextColor => TextColorOf(_s);
    internal static Color TextColorOf(UiSettings s) => ColorText.Parse(s.TabTextColor, Color.FromArgb(255, 0xDD, 0xDD, 0xDD));

    internal static readonly Color DarkText = Color.FromArgb(255, 0x1A, 0x1A, 0x1A);

    /// <summary>"Active tab background color" from the settings.</summary>
    private Color ActiveColor => ActiveColorOf(_s);
    internal static Color ActiveColorOf(UiSettings s) => ColorText.Parse(s.TabActiveColor, Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));

    /// <summary>The open tab is light (with transparency, over the header color): a white title is not visible on it, a dark one is needed.</summary>
    private bool ActiveIsLight => IsActiveLight(_s);

    internal static bool IsActiveLight(UiSettings s)
    {
        Color c = ActiveColorOf(s), back = ColorText.Parse(s.FrameColor, Look.Bar);
        var a = c.A / 255.0;
        double Mix(byte over, byte under) => over * a + under * (1 - a);
        return 0.299 * Mix(c.R, back.R) + 0.587 * Mix(c.G, back.G) + 0.114 * Mix(c.B, back.B) > 150;
    }

    /// <summary>Cross and speaker: dark on a light open tab, under the cursor too.</summary>
    private void PaintButton(BrowserTab tab, Grid button, Color normal, bool hover)
    {
        if (button?.Children[^1] is FontIcon icon)
            icon.Foreground = new SolidColorBrush(tab.IsActive && ActiveIsLight ? DarkText : hover ? Look.Text : normal);
    }

    private void WirePaint(BrowserTab tab, Grid button, Color normal)
    {
        // After the button's own handlers: they set a light icon.
        button.AddHandler(PointerEnteredEvent, new PointerEventHandler((_, _) => PaintButton(tab, button, normal, true)), true);
        button.AddHandler(PointerExitedEvent, new PointerEventHandler((_, _) => PaintButton(tab, button, normal, false)), true);
    }

    private void Build(BrowserTab tab)
    {
        var cell = tab.Cell;
        var line = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF));
        tab.Divider.Fill = line;
        tab.EndDivider.Fill = line;
        tab.Divider.Visibility = tab.EndDivider.Visibility = Visibility.Collapsed;
        tab.Hover.Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        tab.Pill.Background = new SolidColorBrush(ActiveColor);
        Motion.SetOpacity(tab.Pill, 0);
        cell.Children.Add(tab.Divider);
        cell.Children.Add(tab.EndDivider);
        cell.Children.Add(tab.Hover);
        cell.Children.Add(tab.Pill);
        cell.Children.Add(tab.OwnerFrame);

        var row = tab.Row = new Grid();
        SizeHeight(tab);
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Grid { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        tab.IconBox = iconBox;
        SizeIcon(tab);
        tab.Spinner.FontFamily = Look.IconFont;
        tab.Spinner.Foreground = new SolidColorBrush(Look.Text);
        tab.Spinner.HorizontalAlignment = HorizontalAlignment.Center;
        tab.Spinner.VerticalAlignment = VerticalAlignment.Center;
        tab.Spinner.Visibility = Visibility.Collapsed;
        iconBox.Children.Add(tab.Icon);
        tab.Gear.FontFamily = Look.IconFont;
        tab.Gear.Foreground = new SolidColorBrush(Look.Text);
        tab.Gear.HorizontalAlignment = HorizontalAlignment.Center;
        tab.Gear.VerticalAlignment = VerticalAlignment.Center;
        iconBox.Children.Add(tab.Gear);
        iconBox.Children.Add(tab.Spinner);
        row.Children.Add(iconBox);

        tab.TitleText.FontSize = Math.Clamp(_s.TabTextSize, 9, 18);
        SetColumn(tab.TitleText, 1);
        row.Children.Add(tab.TitleText);

        // Speaker: while the tab plays sound (and 2 more seconds after) or sound is off.
        tab.Speaker = Look.IconButton("\uE767", 22, 22, 11, "", () => AudioClicked?.Invoke(tab),
            foreground: Look.Text, hoverBackground: Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), hoverForeground: Look.Text);
        tab.SpeakerGlyph = (FontIcon)tab.Speaker.Children[^1];
        tab.Speaker.VerticalAlignment = VerticalAlignment.Center;
        tab.Speaker.Visibility = Visibility.Collapsed;
        tab.Speaker.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(tab.Speaker).Properties.PointerUpdateKind != Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased) return;
            e.Handled = true;
            HideHints();
            if (!tab.Removed) AudioMenuRequested?.Invoke(tab, tab.Speaker);
        }), true);
        Hint.Attach(tab.Speaker, () => tab.IsMuted ? L.T("tabs.unmute_tip") : L.T("tabs.mute_tip"),
            _owner, () => HintSide.Below);
        WirePaint(tab, tab.Speaker, Look.Text);
        SetColumn(tab.Speaker, 2);
        row.Children.Add(tab.Speaker);

        tab.Close = Look.IconButton("", 22, 22, 8.5, L.T("tabs.close_tip"), () => CloseRequested?.Invoke(tab),
            foreground: Look.Muted, hoverBackground: Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), hoverForeground: Look.Text);
        tab.Close.VerticalAlignment = VerticalAlignment.Center;
        Hint.Attach(tab.Close, L.T("tabs.close_tip"), _owner, HintSide.Below);
        Motion.SetOpacity(tab.Close, 0);
        WirePaint(tab, tab.Close, Look.Muted);
        SetColumn(tab.Close, 3);
        row.Children.Add(tab.Close);
        cell.Children.Add(row);
        // The canvas does not clip content: the lower half of the emoji hangs over the address bar.
        var over = new Canvas { IsHitTestVisible = false };
        over.Children.Add(tab.ReactionBox);
        cell.Children.Add(over);

        Motion.AttachHover(cell, tab.Hover);
        cell.PointerEntered += (_, _) => { tab.Pointed = true; Refresh(tab); if (!_overButton && !_dragging) Preview?.Enter(tab); };
        cell.PointerExited += (_, _) => { tab.Pointed = false; _overButton = false; Refresh(tab); Preview?.Leave(tab); };
        cell.PointerCanceled += (_, _) => Preview?.HideNow();
        foreach (var button in new[] { tab.Speaker, tab.Close })
        {
            button.AddHandler(PointerEnteredEvent, new PointerEventHandler((_, _) => { _overButton = true; Preview?.HideNow(); }), true);
            button.AddHandler(PointerExitedEvent, new PointerEventHandler((_, _) =>
            {
                _overButton = false;
                if (tab.Pointed && !tab.Removed && !_dragging) Preview?.Enter(tab); // from the cross back to the tab itself
            }), true);
        }
        cell.PointerPressed += (_, e) => OnTabPressed(tab, e);
        cell.PointerMoved += (_, e) => OnTabMoved(tab, e);
        cell.PointerReleased += (_, e) => OnTabReleased(tab, e);
        cell.PointerCaptureLost += (_, _) => EndDrag(tab);
        Refresh(tab);
    }

    internal static void Spin(UIElement e)
    {
        var v = Motion.VisualOf(e);
        if (e is FrameworkElement fe) v.CenterPoint = new Vector3((float)fe.ActualWidth / 2, (float)fe.ActualHeight / 2, 0);
        // The icon is not measured yet: center by font size.
        if (v.CenterPoint == Vector3.Zero) v.CenterPoint = new Vector3(6.5f, 6.5f, 0);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0f, 0f);
        a.InsertKeyFrame(1f, 360f, v.Compositor.CreateLinearEasingFunction());
        a.Duration = TimeSpan.FromMilliseconds(900);
        a.IterationBehavior = AnimationIterationBehavior.Forever;
        v.StartAnimation("RotationAngleInDegrees", a);
    }

    // ───────────────────────────── layout ─────────────────────────────

    /// <summary>Tabs shrink so as not to cover the window buttons and to leave room to drag the window by.</summary>
    private double WidthFor(int count)
    {
        var room = ActualWidth - 2 - 28 - 4 - 56;
        if (room <= 0) return _tabWidth;
        return Math.Clamp(Math.Floor(room / Math.Max(1, count)) - 2, MinTabWidth, MaxTabWidth);
    }

    private static double SlotX(int index, double width) => Left + index * width;

    private BrowserTab? _dragged;

    /// <summary>The strip was hidden while tabs changed.</summary>
    internal void Relayout() => Layout(animate: false);

    private void Layout(bool animate)
    {
        _tabWidth = WidthFor(_tabs.Count);
        for (var i = 0; i < _tabs.Count; i++)
        {
            var t = _tabs[i];
            t.Cell.Width = _tabWidth;
            PlaceReaction(t);
            if (t.OwnerFrame.IsShown) PlaceOwner(t); // the width may have changed
            if (t == _dragged) continue;
            MoveTo(t.Cell, SlotX(i, _tabWidth), animate);
        }
        Canvas.SetTop(_newTab, TabTop + (TabHeight - 26) / 2); // in the middle of the tab
        MoveTo(_newTab, SlotX(_tabs.Count, _tabWidth) + 2, animate);
        UpdateDividers();
        LayoutChanged?.Invoke();
    }

    /// <summary>Puts an element in its new place: at once or sliding from the old one (the offset fades to zero).</summary>
    private static void MoveTo(UIElement e, double x, bool animate)
    {
        var old = Canvas.GetLeft(e);
        Canvas.SetLeft(e, x);
        if (!animate || Math.Abs(old - x) < 0.5) return;
        Motion.SetTranslation(e, new Vector3((float)(old - x), 0, 0));
        Motion.Translate(e, Vector3.Zero, Slide);
    }

    /// <summary>Separator between background tabs and after the last (none for the open, the outlined and their neighbors).</summary>
    private void UpdateDividers()
    {
        var outline = (_s.SpecialTabs ?? SpecialTabStyle.Outline) == SpecialTabStyle.Outline;
        bool Framed(BrowserTab t) => t.IsActive || outline && t.OwnerFrame.IsShown;
        for (var i = 0; i < _tabs.Count; i++)
        {
            var t = _tabs[i];
            t.Divider.Visibility = i > 0 && !Framed(t) && !Framed(_tabs[i - 1]) ? Visibility.Visible : Visibility.Collapsed;
            t.EndDivider.Visibility = i == _tabs.Count - 1 && !Framed(t) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ───────────────────────────── press and drag ─────────────────────────────

    private double _dragStartX, _dragGrab, _dragLeft;
    private bool _dragging, _outside;
    private BrowserTab? _middle; // the tab the middle button was pressed on

    /// <summary>Where the tab was grabbed (from its left edge, in layout pixels): the copy at the cursor is held the same way.</summary>
    public double DragGrab => _dragGrab;
    public double TabWidth => _tabWidth;

    private void OnTabPressed(BrowserTab tab, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(tab.Cell).Properties;
        e.Handled = true;
        HideHints();
        if (props.IsMiddleButtonPressed)
        {
            // Closes on release over the same tab: moving the cursor away cancels
            _middle = tab;
            tab.Cell.CapturePointer(e.Pointer);
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        Activated?.Invoke(tab);
        _dragged = null;
        _dragging = false;
        _dragStartX = e.GetCurrentPoint(_canvas).Position.X;
        _dragGrab = _dragStartX - Canvas.GetLeft(tab.Cell);
        tab.Cell.CapturePointer(e.Pointer);
    }

    private void OnTabMoved(BrowserTab tab, PointerRoutedEventArgs e)
    {
        if (tab.Cell.PointerCaptures is not { Count: > 0 } || tab.Removed) return;
        var at = e.GetCurrentPoint(_canvas).Position;
        var x = at.X;
        if (!_dragging)
        {
            if (Math.Abs(x - _dragStartX) < 5 && Math.Abs(at.Y - ActualHeight / 2) < 20) return;
            _dragging = true;
            _dragged = tab;
            Canvas.SetZIndex(tab.Cell, 10);
            Motion.Fade(tab.Cell, 0.6f, Motion.HoverIn); // the dragged one is translucent, as in the WPF version
            HideHints();
        }

        // Pulled down from the strip (or aside past the window): the tab is taken out of the window; its place in the strip pales, a copy follows the cursor.
        var outside = at.Y > ActualHeight + 30 || at.Y < -30 || x < -30 || x > ActualWidth + 30;
        if (outside != _outside)
        {
            _outside = outside;
            Motion.Fade(tab.Cell, outside ? 0.35f : 0.6f, Motion.HoverIn);
            if (!outside) DraggedBack?.Invoke();
        }
        if (outside)
        {
            DraggedOutside?.Invoke(tab);
            return;
        }

        // The tab follows the cursor without leaving the strip.
        var maxX = SlotX(_tabs.Count - 1, _tabWidth);
        var left = Math.Clamp(x - _dragGrab, Left, Math.Max(Left, maxX));
        var index = Math.Clamp((int)Math.Round((left - Left) / _tabWidth), 0, _tabs.Count - 1);
        var current = _tabs.IndexOf(tab);
        if (index != current)
        {
            _tabs.RemoveAt(current);
            _tabs.Insert(index, tab);
            Layout(animate: true);
        }
        _dragLeft = left;
        Motion.SetTranslation(tab.Cell, new Vector3((float)(left - Canvas.GetLeft(tab.Cell)), 0, 0));
    }

    private void OnTabReleased(BrowserTab tab, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(tab.Cell);
        if (point.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased)
        {
            e.Handled = true;
            HideHints();
            if (!tab.Removed) MenuRequested?.Invoke(tab, point.Position);
            return;
        }
        if (point.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased)
        {
            e.Handled = true;
            var p = point.Position;
            var inside = p.X >= 0 && p.Y >= 0 && p.X < tab.Cell.ActualWidth && p.Y < tab.Cell.ActualHeight;
            var pressed = _middle == tab;
            _middle = null;
            tab.Cell.ReleasePointerCaptures();
            if (pressed && inside && !tab.Removed) CloseRequested?.Invoke(tab);
            return;
        }
        tab.Cell.ReleasePointerCaptures();
        EndDrag(tab);
    }

    /// <summary>Released: the tab moves to its place.</summary>
    private void EndDrag(BrowserTab tab)
    {
        if (_dragged != tab) return;
        _dragged = null;
        _dragging = false;
        Motion.Fade(tab.Cell, 1, Motion.HoverIn);
        if (_outside)
        {
            _outside = false;
            DraggedBack?.Invoke();
            DroppedOutside?.Invoke(tab); // the window decides: new window, another window or nothing (then the tab moves back to its place)
            if (!_tabs.Contains(tab)) return;
        }
        var slot = SlotX(Math.Max(0, _tabs.IndexOf(tab)), _tabWidth);
        Canvas.SetLeft(tab.Cell, slot);
        Motion.SetTranslation(tab.Cell, new Vector3((float)(_dragLeft - slot), 0, 0));
        Motion.Translate(tab.Cell, Vector3.Zero, Slide, () => Canvas.SetZIndex(tab.Cell, 0));
        UpdateDividers();
        LayoutChanged?.Invoke();
    }
}
