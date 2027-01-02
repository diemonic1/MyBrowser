using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Foundation;
using WinRT.Interop;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Extensions. The profile's extension engine (ExtensionRuntime and its hidden bridge page; incognito has its own — SessionExtensions, another profile's
// window too — ProfileExtensions), pinned extensions
// and the manager button right of the address bar, extension popups and side panels (layers above the page), options pages —
// as tabs. Installing from Chrome Web Store — MainWindow.WebStore.cs. The extension list itself — ExtensionsPanel.cs, the bridge window — ExtensionBridge.
public sealed partial class MainWindow
{
    private readonly StackPanel _pinnedPanel = new() { Orientation = Orientation.Horizontal };
    private Grid _extManagerButton = null!;
    private Image _extManagerImage = null!;
    private ExtensionsPanel _extPanel = null!;
    private Grid _extPopupLayer = null!;
    private ExtensionPage? _extPopup;
    private ExtensionPage? _extSide;
    /// <summary>Extension windows from chrome.windows.create(type: popup/panel) — profile and incognito — by their extension window ids.</summary>
    private readonly Dictionary<int, ExtensionWindow> _extWindows = new();
    private static int _extWindowSeq = 2_000_000;
    private ExtensionBridge? _extBridge;
    private int _homeEngine;
    /// <summary>Extension pages (popup, side panel): the engine window and the id of the MyBrowser window it was opened from. Whose page it is — it knows itself.</summary>
    private readonly Dictionary<ExtensionPage, (int Engine, int Vw)> _extPages = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _extUpdateTimer;
    private bool _extActive;
    private string? _lastPopupClosedExt;
    private DateTime _lastPopupClosedUtc;
    private Dictionary<string, (Grid B, ExtensionEntry E, double Size, double Spacing)> _pinnedButtons = new();

    /// <summary>Browser window id for extensions (chrome.windows).</summary>
    private const int ExtVw = 1000001;

    // ───────────────────────────── buttons by the address bar ─────────────────────────────

    /// <summary>Pinned extensions and the manager button — in the navigation bar after the address bar (column 5; translate — 4, downloads — 6).</summary>
    /// <returns>Where they are: another profile's window puts its owner there too.</returns>
    private StackPanel BuildExtensionsBar(Grid bar)
    {
        _extManagerImage = new Image { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        _extManagerButton = Look.Button(_extManagerImage, 32, 30, "", ToggleExtensionsManager);
        _extManagerButton.VerticalAlignment = VerticalAlignment.Center;
        Hint.Attach(_extManagerButton, () => L.T("extensions.title"), this, () => HintSide.Below);
        var host = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
        host.Children.Add(_pinnedPanel);
        host.Children.Add(_extManagerButton);
        Grid.SetColumn(host, 5);
        bar.Children.Add(host);
        return host;
    }

    /// <summary>Layers above the page: the extension list and the extension popup backdrop (a click outside the popup closes it).</summary>
    private void BuildExtensionsOverlay()
    {
        _extPanel = new ExtensionsPanel(this);
        Grid.SetRow(_extPanel, 3);
        Grid.SetColumn(_extPanel, 1);
        Root.Children.Add(_extPanel);

        _extPopupLayer = new Grid { Background = new SolidColorBrush(Colors.Transparent), Visibility = Visibility.Collapsed };
        Grid.SetRow(_extPopupLayer, 3);
        Grid.SetColumn(_extPopupLayer, 1);
        _extPopupLayer.PointerPressed += (_, e) =>
        {
            if (_extPopup != null && e.OriginalSource is DependencyObject src && IsInside(src, _extPopup)) return;
            _extPopup?.Close();
        };
        var esc = new KeyboardAccelerator { Key = Windows.System.VirtualKey.Escape };
        esc.Invoked += (_, e) => { if (_extPopup != null) { _extPopup.Close(); e.Handled = true; } };
        _extPopupLayer.KeyboardAccelerators.Add(esc);
        Root.Children.Add(_extPopupLayer);

        if (_isPrimary)
        {
            // One extension list per program; dialogs, tabs and popups belong to the window in use now.
            ExtensionsHub.Dialogs = () => (FocusedAny ?? this)._dialogs;
            ExtensionsHub.Hwnd = () => (FocusedAny ?? this)._hwnd;
            ExtensionsHub.Save = Session.SaveSoon;
            ExtensionsHub.SaveUi = Session.SaveSoon;
            ExtensionsHub.OpenUrl = url => (Focused ?? this).OpenUrl(url);
            ExtensionsHub.OpenOptions = id => (Focused ?? this).OpenExtensionOptions(id, TabContext.Open);
        }
        Action<string> actionChanged = id => DispatcherQueue.TryEnqueue(() => UpdatePinnedButton(id));
        ExtensionsHub.Changed += RenderExtensionsBar;
        ExtensionsHub.ActionChanged += actionChanged;
        Closed += (_, _) =>
        {
            ExtensionsHub.Changed -= RenderExtensionsBar;
            ExtensionsHub.ActionChanged -= actionChanged;
        };
        Activated += (_, e) =>
        {
            _extActive = e.WindowActivationState != WindowActivationState.Deactivated;
            if (_extActive) foreach (var rt in Runtimes()) rt.WindowFocused(_vw);
            else
            {
                _extPopup?.Close();
                // Switched to another program (Alt+Tab) — the manager closes; a folder or file picker opened from it does not close it.
                if (!ExtensionsHub.Picking && !_dialogs.IsOpen) _extPanel.Hide();
            }
        };
        // While the window is dragged or resized, extensions get the new position once it stops, not on every pixel.
        var moved = DispatcherQueue.CreateTimer();
        moved.Interval = TimeSpan.FromMilliseconds(300);
        moved.IsRepeating = false;
        moved.Tick += (_, _) => ExtStateChanged();
        AppWindow.Changed += (_, e) =>
        {
            if (e.DidSizeChange || e.DidPositionChange) { moved.Stop(); moved.Start(); }
        };
        RenderExtensionsBar();
    }

    private void ToggleExtensionsManager()
    {
        if (_extPanel.IsOpen) { _extPanel.Hide(); return; }
        CloseOverlays();
        _extPanel.Show(_ui, _extManagerButton);
    }

    /// <summary>Extensions of the window: of another profile in its window, otherwise of the open one.</summary>
    internal ProfileExtensions ExtensionsHere => _owner?.Other?.Extensions ?? ExtensionsHub.Open;

    /// <summary>Extensions are installed from the store into the profile of its page: incognito has no profile, a regular window opens it.</summary>
    internal void OpenStorePage(string url)
    {
        if (IsOther) OpenUrl(url);
        else ExtensionsHub.OpenUrl(url);
    }

    /// <summary>Whose extensions are at the address bar now.</summary>
    private TabContext? _barOf;

    /// <summary>Extension buttons are for the open page: incognito gets only allowed ones, private mode and another profile's tab in a regular window get none.</summary>
    private void ShowExtensionButtons()
    {
        _extManagerButton.Visibility = _pinnedPanel.Visibility = ActiveOther != null && !IsOther || ActiveIncognito is { HasExtensions: false } ? Visibility.Collapsed : Visibility.Visible;
        if (_barOf != null && _barOf != ActiveContext) RenderExtensionsBar();
    }

    /// <summary>Pinned extensions (up to 10) and the manager button icon. Existing buttons are only updated: the bar does not flicker.</summary>
    private void RenderExtensionsBar()
    {
        var size = _ui.AddressBarIconSize;
        _extManagerImage.Source = ExtensionsHub.ManagerIcon(_ui.ExtButtonIcon, _ui.ExtButtonCustomIcon);
        _extManagerImage.Width = _extManagerImage.Height = size + 2;
        _extManagerButton.Width = Math.Max(32, size + 16);
        _extManagerButton.Height = Math.Max(30, size + 14);
        _barOf = ActiveContext;
        ShowExtensionButtons();
        if (Session.Profile == null && !IsOther)
        {
            _pinnedPanel.Children.Clear();
            _pinnedButtons.Clear();
            return;
        }
        var spacing = _ui.AddressBarIconSpacing;
        var keep = new Dictionary<string, (Grid B, ExtensionEntry E, double Size, double Spacing)>();
        var buttons = new List<Grid>();
        foreach (var id in ExtensionsHere.Pinned.ToList())
        {
            if (ExtensionLibrary.Find(id) is not { } e || ExtensionsHere.IsHidden(id) || !ExtensionsHub.WorksIn(id, ActiveContext) || keep.ContainsKey(id)) continue;
            if (_pinnedButtons.TryGetValue(id, out var c) && c.E == e && c.Size == size && c.Spacing == spacing) UpdatePinnedButton(c.B, e);
            else c = (PinnedButton(e), e, size, spacing);
            keep[id] = c;
            buttons.Add(c.B);
        }
        _pinnedButtons = keep;
        if (_pinnedPanel.Children.Count == buttons.Count && _pinnedPanel.Children.Cast<Grid>().SequenceEqual(buttons)) return;
        _pinnedPanel.Children.Clear();
        foreach (var b in buttons) _pinnedPanel.Children.Add(b);
    }

    private sealed class PinnedState
    {
        public Image Icon = null!;
        public Border Badge = null!;
        public TextBlock BadgeText = null!;
        /// <summary>Icon tooltip for the open tab (action.setTitle) or the extension name.</summary>
        public string Title = "";
    }

    private Grid PinnedButton(ExtensionEntry e)
    {
        var size = _ui.AddressBarIconSize;
        var state = new PinnedState { Icon = new Image { Width = size, Height = size } };
        state.BadgeText = new TextBlock
        {
            FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), FontFamily = new FontFamily("Segoe UI"),
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        state.Badge = new Border
        {
            CornerRadius = new CornerRadius(3), Padding = new Thickness(2, 0, 2, 0), MinWidth = 12, Height = 12,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -5, -4),
            Child = state.BadgeText, Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        };
        var content = new Grid { Width = size, Height = size, Tag = state };
        content.Children.Add(state.Icon);
        content.Children.Add(state.Badge);
        Grid? b = null;
        b = Look.Button(content, Math.Max(30, size + 14), Math.Max(30, size + 14), "", () =>
        {
            // Releasing over the button after a drag is not a click. The flag is reset by the release handler below
            // (it runs after this), otherwise after dragging beyond the button the next click was lost.
            if (_extDragged) return;
            ClickExtension(e.Id, b!);
        });
        b.Margin = new Thickness(0, 0, _ui.AddressBarIconSpacing, 0);
        b.Tag = e.Id;
        b.RightTapped += (_, ev) => { ev.Handled = true; PinnedMenu(e, b); };
        // Drag: pulled the button more than 6 px — it takes a new place among the pinned ones.
        b.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, ev) =>
        {
            if (!ev.GetCurrentPoint(b).Properties.IsLeftButtonPressed) return;
            _extDragStart = ev.GetCurrentPoint(_pinnedPanel).Position;
            _extDragId = e.Id;
            _extDragged = false;
        }), true);
        b.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, ev) =>
        {
            if (_extDragId != e.Id || !ev.GetCurrentPoint(b).Properties.IsLeftButtonPressed) return;
            var p = ev.GetCurrentPoint(_pinnedPanel).Position;
            if (!_extDragged && Math.Abs(p.X - _extDragStart.X) < 6) return;
            _extDragged = true;
            b.Opacity = 0.5;
        }), true);
        b.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, ev) =>
        {
            b.Opacity = 1;
            if (_extDragId != e.Id) return;
            _extDragId = null;
            if (!_extDragged) return;
            _extDragged = false;
            var x = ev.GetCurrentPoint(_pinnedPanel).Position.X;
            var index = _pinnedPanel.Children.Cast<Grid>().Where(g => (string?)g.Tag != e.Id)
                .Count(g => g.TransformToVisual(_pinnedPanel).TransformPoint(new Point(g.ActualWidth / 2, 0)).X < x);
            ExtensionsHere.MovePin(e.Id, index);
        }), true);
        // The tooltip is attached once: the text comes from the state that UpdatePinnedButton updates.
        Hint.Attach(b, () => state.Title, this, () => HintSide.Below);
        UpdatePinnedButton(b, e);
        return b;
    }

    private Point _extDragStart;
    private string? _extDragId;
    private bool _extDragged;

    private void UpdatePinnedButton(string id)
    {
        foreach (var b in _pinnedPanel.Children.OfType<Grid>())
            if ((string?)b.Tag == id && ExtensionLibrary.Find(id) is { } e) UpdatePinnedButton(b, e);
    }

    /// <summary>Icon, badge and tooltip of the button — for the open tab (action.* can be per tab).</summary>
    private void UpdatePinnedButton(Grid b, ExtensionEntry e)
    {
        if (b.Children.Count == 0 || b.Children[^1] is not Grid { Tag: PinnedState s }) return;
        var tw = ActiveEngineWindow();
        var rt = ActiveContext.Extensions;
        s.Icon.Source = ExtensionsHub.ActionIcon(e, rt, tw);
        var a = rt?.Action(e.Id);
        var text = a?.Get(tw, p => p.BadgeText);
        if (string.IsNullOrEmpty(text)) s.Badge.Visibility = Visibility.Collapsed;
        else
        {
            s.Badge.Visibility = Visibility.Visible;
            s.BadgeText.Text = text.Length > 4 ? text[..4] : text;
            s.Badge.Background = new SolidColorBrush(ColorText.Parse(a!.Get(tw, p => p.BadgeColor), Color.FromArgb(255, 0xD9, 0x30, 0x25)));
            s.BadgeText.Foreground = new SolidColorBrush(ColorText.Parse(a.Get(tw, p => p.BadgeTextColor), Colors.White));
        }
        var title = a?.Get(tw, p => p.Title);
        b.Tag = e.Id;
        s.Title = string.IsNullOrEmpty(title) ? ExtensionsHub.DisplayName(e) : title;
        b.Opacity = a == null || a.IsEnabled(tw) ? 1 : 0.45;
    }

    private int? ActiveEngineWindow() =>
        _active is { EngineWindow: > 0 } t ? t.EngineWindow : _active == null && _homeEngine > 0 ? _homeEngine : null;

    /// <summary>Open tab for extension menu items: the runtime that sees it, the engine window and the page address.</summary>
    internal (ExtensionRuntime? Runtime, int? Window, string? Url) ActiveTabForExtensions()
    {
        string? url = null;
        try { url = CurrentView?.CoreWebView2?.Source; } catch { /* the page is closing */ }
        return (ActiveContext.Extensions, ActiveEngineWindow(), url);
    }

    private void PinnedMenu(ExtensionEntry e, FrameworkElement button)
    {
        Hint.HideNow();
        var items = new List<Look.MenuItem> { new(ExtensionsHub.DisplayName(e), false, () => { }) { Enabled = false }, Look.MenuItem.Separator };
        var (rt, tw, url) = ActiveTabForExtensions();
        var own = ExtensionMenus.ActionItems(rt, e.Id, tw, url);
        if (own.Count > 0) { items.AddRange(own); items.Add(Look.MenuItem.Separator); }
        items.Add(new(L.T("extensions.options"), false, () => OpenExtensionOptions(e.Id)) { Enabled = ExtensionsHub.HasOptions(e) });
        items.Add(new(L.T("common.unpin"), false, () => ExtensionsHere.TogglePin(e.Id)));
        items.Add(new(L.T("common.turn_off"), false, () => _ = ExtensionsHere.SetEnabledAsync(e.Id, false)));
        if (!IsOther) items.Add(IncognitoItem(e));
        items.Add(new(L.T("extensions.about_menu"), false, () => _ = ShowInfoAsync(e)));
        items.Add(new(L.T("common.delete_ellipsis"), false, () => _ = ExtensionsHere.AskRemoveAsync(e)));
        var menu = Look.Menu(items);
        menu.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;
        menu.ShowAt(button);
    }

    /// <summary>The "Allow in Incognito mode" check item in the extension menu; once checked, explain what it means and when it takes effect.</summary>
    internal Look.MenuItem IncognitoItem(ExtensionEntry e)
    {
        var on = ExtensionsHub.IsIncognitoAllowed(e.Id);
        return new(L.T("extensions.incognito.allow"), on, () => _ = AllowIncognitoAsync(e, !on)) { Enabled = IncognitoSession.Forbids(e.Id) == false };
    }

    private async Task AllowIncognitoAsync(ExtensionEntry e, bool on)
    {
        try
        {
            await ExtensionsHub.SetIncognitoAsync(e.Id, on);
            if (!on || _closed || !ExtensionsHub.IsIncognitoAllowed(e.Id)) return;
            var note = ExtensionsHub.IncognitoNote(e.Id);
            await _dialogs.Info(L.T("extensions.incognito.allowed_title", ("name", ExtensionsHub.DisplayName(e))), (note != null ? note + "\n\n" : "") + ExtensionsHub.IncognitoAbout);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async Task ShowInfoAsync(ExtensionEntry e)
    {
        var action = await _dialogs.ExtensionInfo(e, ExtensionsHere);
        if (action == "store") OpenUrl(ExtensionLibrary.StoreUrl(e.Id));
        else if (action == "options") OpenExtensionOptions(e.Id);
    }

    // ───────────────────────────── popups, options, side panels ─────────────────────────────

    /// <summary>Click on an extension icon: popup, side panel or action.onClicked.</summary>
    private void ClickExtension(string id, FrameworkElement anchor)
    {
        if (ActiveContext.Extensions is not { } rt)
        {
            _clickWhenReady = (id, this); // extensions are still starting — fires when they are ready
            return;
        }
        var tw = ActiveEngineWindow();
        if (rt.PopupUrl(id, tw) is { } url) ShowExtensionPopup(id, url, anchor);
        else rt.ClickAction(id, tw, null);
    }

    /// <summary>The icon clicked before extensions started.</summary>
    private static (string Id, MainWindow Window)? _clickWhenReady;

    internal static void RunWaitingClick()
    {
        if (_clickWhenReady is not { } click) return;
        _clickWhenReady = null;
        var w = click.Window;
        if (w.Shown && w._pinnedPanel.Children.OfType<Grid>().FirstOrDefault(b => (string?)b.Tag == click.Id) is { } button) w.ClickExtension(click.Id, button);
    }

    /// <summary>Extension popup at its button (or at the manager button if the extension is not pinned).</summary>
    /// <param name="owner">Whose extension asks; null — a person, in the manager: for the open page.</param>
    internal void OpenExtensionPopup(string id, TabContext? owner = null)
    {
        if (ActiveContext.Extensions is not { } rt) return;
        if (owner != null && owner != ActiveContext) return; // the extension asks for its popup, but the screen shows a page it does not know
        if (ActiveOther != null && !IsOther) return; // there are no extension buttons to show it at
        if (owner == null && !rt.IsEnabled(id))
        {
            _ = _dialogs.Info(L.T("extensions.incognito.not_working_title"), (IncognitoSession.Forbids(id) == true ? ExtensionsHub.IncognitoNote(id) : null) ?? L.T("extensions.incognito.allow_in_menu"));
            return;
        }
        BringToFront();
        var anchor = _pinnedPanel.Children.OfType<Grid>().FirstOrDefault(b => (string?)b.Tag == id) as FrameworkElement ?? _extManagerButton;
        var tw = ActiveEngineWindow();
        if (rt.PopupUrl(id, tw) is { } url) ShowExtensionPopup(id, url, anchor);
        else rt.ClickAction(id, tw, null);
    }

    private void ShowExtensionPopup(string id, string url, FrameworkElement anchor)
    {
        // This extension's popup is already open (or has just closed from this same click) — the click closes it.
        if (_extPopup is { } open && open.ExtensionId == id) { open.Close(); return; }
        if (_lastPopupClosedExt == id && DateTime.UtcNow - _lastPopupClosedUtc < TimeSpan.FromMilliseconds(350)) return;
        _extPopup?.Close();
        _extPanel.Hide();
        var page = new ExtensionPage(ExtensionPageKind.Popup, id, ActiveContext) { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        _extPopup = page;
        TrackPage(page);
        void Place()
        {
            var layerW = _extPopupLayer.ActualWidth;
            var layerH = _extPopupLayer.ActualHeight;
            var toLayer = anchor.TransformToVisual(_extPopupLayer);
            var corner = toLayer.TransformPoint(new Point(anchor.ActualWidth, anchor.ActualHeight));
            var anchorTop = toLayer.TransformPoint(new Point(0, 0)).Y;
            var left = Math.Max(8, Math.Min(corner.X - page.Width, layerW - page.Width - 8));
            // Below the icon; if it does not fit, above it (if there is room); otherwise pressed to the bottom of the page.
            var top = corner.Y + 4;
            if (top + page.Height > layerH - 8 && anchorTop - 4 - page.Height >= 4) top = anchorTop - 4 - page.Height;
            top = Math.Max(4, Math.Min(top, layerH - page.Height - 8));
            page.Margin = new Thickness(left, top, 0, 0);
        }
        page.Resized += Place;
        page.Closed += () =>
        {
            _lastPopupClosedExt = id;
            _lastPopupClosedUtc = DateTime.UtcNow;
            _extPopupLayer.Children.Remove(page);
            if (_extPopup == page) { _extPopup = null; _extPopupLayer.Visibility = Visibility.Collapsed; }
        };
        _extPopupLayer.Children.Add(page);
        _extPopupLayer.Visibility = Visibility.Visible;
        Place();
        _ = page.StartAsync(url);
    }

    /// <summary>Extension page for chrome.tabs: its engine window belongs to window <paramref name="owner"/> (this one by default).</summary>
    private void TrackPage(ExtensionPage page, int? owner = null)
    {
        page.EngineWindow += w => { _extPages[page] = (w, owner ?? _vw); page.Context.Extensions?.StateChanged(); };
        page.OpenInTab += url =>
        {
            if (page.Context.IsClosed) return;
            var host = owner == null || page.Context.IsOpenProfile ? this : HostFor(page.Context) ?? this; // separate extension windows are held by the primary window
            host.OpenTab(url, page.Context, activate: true, after: host._active);
        };
        page.OpenApp += (url, byUser) => OpenAppLink(url, "chrome-extension://" + page.ExtensionId, byUser, page.Context);
        page.Closed += () =>
        {
            _extPages.Remove(page);
            page.Context.Extensions?.StateChanged();
        };
    }

    /// <summary>Extension options page — as a browser tab, with the chrome-extension://… address in the address bar.</summary>
    /// <param name="owner">In whose tab: incognito gets the options of the copy running in that session; null — for the open page.</param>
    internal void OpenExtensionOptions(string id, TabContext? owner = null)
    {
        owner ??= ActiveContext;
        if (owner.IsIncognito && !ExtensionsHub.WorksIn(id, owner))
        {
            // Incognito does not have it — options live in the profile, and its pages live in regular windows.
            Focused?.OpenExtensionOptions(id, TabContext.Open);
            return;
        }
        if (ExtensionLibrary.Find(id) is not { } e) return;
        var info = ExtensionLibrary.Info(e);
        if (info.OptionsPage is not { Length: > 0 } page || !ExtensionsHub.Of(owner).IsEnabled(id)) return;
        var url = $"chrome-extension://{id}/{page.TrimStart('/')}";
        BringToFront();
        // Extension options are always a separate tab with their address (already open — switch to it).
        if (_strip.Tabs.FirstOrDefault(t => t.Context == owner && string.Equals(t.Url, url, StringComparison.OrdinalIgnoreCase)) is { } opened) { Activate(opened); return; }
        OpenTab(url, owner, activate: true);
    }

    private void OpenExtensionSidePanel(string id, string url, TabContext owner)
    {
        if (_extSide is { } open && open.ExtensionId == id && open.Context == owner) return;
        var page = new ExtensionPage(ExtensionPageKind.SidePanel, id, owner);
        TrackPage(page);
        page.Closed += () => { if (_extSide == page) _extSide = null; };
        ShowSide(page);
        _extSide = page;
        _ = page.StartAsync(url);
    }

    // ───────────────────────────── tabs for chrome.tabs ─────────────────────────────

    /// <summary>Extension runtimes that see this window: the profile one — a regular window, of incognito and other profiles — the one with their pages.</summary>
    private IEnumerable<ExtensionRuntime> Runtimes()
    {
        if (IsRegular && ExtensionsHub.Runtime is { } own) yield return own;
        if (IncognitoSession.Current is { Extensions: { } rt } session && Sees(session)) yield return rt;
        foreach (var other in OtherProfiles.All)
            if (other.Extensions.Runtime is { } its && Sees(other.Context)) yield return its;
    }

    /// <summary>The window has pages of this owner: for its extensions it is a browser window.</summary>
    private bool Sees(TabContext owner) =>
        !_closed && (owner.IsIncognito || owner.Other != null ? _owner == owner || _strip.Tabs.Any(t => t.Context == owner) : IsRegular);

    /// <summary>Windows or tabs changed, and whose cannot be told right away.</summary>
    private static void ExtStateChanged()
    {
        ExtensionsHub.Runtime?.StateChanged();
        IncognitoSession.Current?.Extensions?.StateChanged();
        foreach (var other in OtherProfiles.All) other.Extensions.Runtime?.StateChanged();
    }

    /// <summary>The incognito session ended or another profile is closing: its extension pages and Lens are closed.</summary>
    internal static void CloseExtensionPages(TabContext context)
    {
        foreach (var w in All.ToList())
        {
            if (w._extPopup?.Context == context) w._extPopup.Close();
            if (w._extSide?.Context == context) w._extSide.Close();
            if (w._lens?.Context == context) w._lens.Close();
            foreach (var win in w._extWindows.Values.Where(x => x.Page.Context == context).ToList()) win.Close();
        }
    }

    internal static DialogHost? DialogsFor(TabContext context) => HostFor(context)?._dialogs;
    internal static void RevealFor(TabContext context) => HostFor(context)?.RevealForDialog();

    /// <summary>Registers a page as a "tab" for chrome.tabs (by engine window); tab == null — start page.</summary>
    private async Task RegisterExtHostAsync(CoreWebView2 cw, BrowserTab? tab)
    {
        // Only the owner's extensions see a page: engine window ids can coincide.
        var owner = tab?.Context ?? WindowContext;
        if (!owner.HasExtensions) return;
        try
        {
            if (await ExtensionRuntime.WindowIdAsync(cw) is not { } w) return;
            if (tab != null) tab.EngineWindow = w;
            else _homeEngine = w;
            // The open tab got its engine window id only now: when it opened (ExtActivated) there was nothing to tell extensions.
            if (tab == null ? _active == null : Host(tab)._active == tab) owner.Extensions?.TabActivated(w);
            else owner.Extensions?.StateChanged();
        }
        catch { /* the page is already closed */ }
    }

    /// <summary>
    /// App pages (popup, separate window) are "tabs" for extensions too (WPF: RegisterExtHostAsync of PinnedSite):
    /// extension items in the app menu ("Translate", "Save") come with a tab, and the extension can work with it.
    /// Their browser window for chrome.windows is the primary one, they are not considered open. App → engine window of its page.
    /// </summary>
    private static readonly Dictionary<Site, int> ExtApps = new();

    private static int ExtAppWindow(Site site) => ExtApps.TryGetValue(site, out var w) ? w : 0;

    private async Task RegisterExtAppAsync(Site site, CoreWebView2 cw)
    {
        if (!site.Context.IsOpenProfile) return; // engine window ids coincide (RegisterExtHostAsync)
        try
        {
            if (await ExtensionRuntime.WindowIdAsync(cw) is not { } w || site.View?.CoreWebView2 != cw) return;
            ExtApps[site] = w;
            ExtensionsHub.Runtime?.StateChanged();
        }
        catch { /* the page is already closed */ }
    }

    private static void UnregisterExtApp(Site site)
    {
        if (!ExtApps.Remove(site, out var w)) return;
        ExtensionsHub.TabClosed(ExtensionsHub.Runtime, w);
        ExtensionsHub.Runtime?.StateChanged();
    }

    private void UnregisterExtTab(BrowserTab tab)
    {
        if (tab.EngineWindow == 0) return;
        ExtensionsHub.TabClosed(tab.Context.Extensions, tab.EngineWindow); // icons and badges set for this tab are no longer needed
        tab.Context.Extensions?.StateChanged();
    }

    /// <summary>The open tab is being closed: tabs.onActivated is sent after it closes (as in Chrome), see CloseTab.</summary>
    private bool _closingTab;

    /// <summary>The open page of the window changed: extensions get tabs.onActivated, buttons get this tab's icons.</summary>
    private void ExtActivated()
    {
        if (!_closingTab)
        {
            var own = ActiveContext.Extensions;
            foreach (var rt in Runtimes())
                if (rt == own && ActiveEngineWindow() is { } w) rt.TabActivated(w);
                else rt.StateChanged();
        }
        _extPopup?.Close();
        foreach (var b in _pinnedPanel.Children.OfType<Grid>())
            if (b.Tag is string id && ExtensionLibrary.Find(id) is { } e) UpdatePinnedButton(b, e);
    }

    /// <summary>Hooking a page (tab or start page) to extensions: Chrome Web Store, extension menus, engine window id.</summary>
    private void AttachExtensions(PageView view, BrowserTab? tab)
    {
        if (!view.Context.HasExtensions) return;
        var cw = view.CoreWebView2;
        if (!view.Context.IsIncognito) // installing from the store — into the page's profile
        {
            AttachStore(cw);
            cw.WebMessageReceived += (_, e) =>
            {
                string? m = null;
                try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
                if (m != null) HandleStoreMessage(cw, ExtensionsHub.Of(view.Context), e.Source, m);
            };
        }
        AttachExtensionMenu(cw, view.Context, () => tab != null ? tab.EngineWindow : _homeEngine);
        _ = RegisterExtHostAsync(cw, tab);
    }

    /// <summary>Extension items in the page context menu (app pages included).</summary>
    private static void AttachExtensionMenu(CoreWebView2 cw, TabContext context, Func<int> window)
    {
        cw.ContextMenuRequested += (_, e) =>
        {
            try
            {
                var w = window();
                ExtensionMenus.AddPageItems(context.Extensions, cw, e, w > 0 ? w : null);
            }
            catch (Exception ex) { Journal.Log(ex); }
        };
    }

    // ───────────────────────────── the profile's extension engine ─────────────────────────────

    /// <summary>Start of the profile's extension engine: hidden bridge page and matching with the library.</summary>
    private async Task StartExtensionsAsync()
    {
        var context = WindowContext;
        if (!context.IsOpenProfile || context.Profile is not { } profile) return;
        var data = Session.Data;
        try
        {
            var env = await context.Engine.Env;
            try
            {
                var version = env.BrowserVersionString.Split(' ')[0];
                if (version.Count(c => c == '.') == 3) ExtensionLibrary.ProdVersion = version;
            }
            catch { /* default version */ }
            await ExtensionsHub.RefreshDevAsync(); // edits in dev extension folders made while the program was closed (disk work in background)
            // The program was updated — a fresh bridge in the extension copies (incognito and other profiles could open earlier and take the old ones).
            if (await Task.Run(ExtensionLibrary.UpgradeShims)) _ = Task.WhenAll(OtherProfiles.SyncExtensionsAsync(), IncognitoSession.RefreshExtensionsAsync());
            if (context.IsClosed || Session.Data != data) return;
            var bridge = new ExtensionBridge();
            _extBridge = bridge;
            var cw = await context.Engine.TrackAsync(() => bridge.StartAsync(env));
            OpenTrace.Step("extensions: bridge connected");
            if (context.IsClosed || _extBridge != bridge) { bridge.Shutdown(); return; } // the profile is already closed
            var rt = new ExtensionRuntime(cw, new ExtUi(this, context), data.Extensions, Session.SaveSoon) { Paused = data.ExtensionsPaused };
            ExtensionsHub.ProfileId = profile.Id;
            ExtensionsHub.Runtime = rt;
            await rt.StartAsync();
            OpenTrace.Step("extensions: ready");
            if (context.IsClosed) return;
            RunWaitingClick();
            ExtensionsHub.WatchUnpacked();
            ExtensionsHub.RaiseChanged();
            StartExtensionUpdates();
        }
        catch (OperationCanceledException) { /* the profile was closed before the engine was ready */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void StopExtensions()
    {
        static bool OfMain(TabContext context) => !context.IsIncognito && context.Other == null; // theirs live on
        _extPanel?.Hide();
        _extPopup?.Close();
        _extSide?.Close();
        foreach (var win in _extWindows.Values.Where(x => OfMain(x.Page.Context)).ToList()) win.Close();
        ExtensionsHub.Runtime?.Dispose();
        ExtensionsHub.Runtime = null;
        _clickWhenReady = null;
        _extBridge?.Shutdown();
        _extBridge = null;
        foreach (var page in _extPages.Keys.Where(x => OfMain(x.Context)).ToList()) _extPages.Remove(page);
        if (_isPrimary) ExtApps.Clear();
        _homeEngine = 0;
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Auto-update from Chrome Web Store: 2 minutes after start, then every 6 hours.</summary>
    private void StartExtensionUpdates()
    {
        if (_extUpdateTimer != null) return;
        _extUpdateTimer = DispatcherQueue.CreateTimer();
        _extUpdateTimer.Interval = TimeSpan.FromMinutes(2);
        _extUpdateTimer.Tick += async (_, _) =>
        {
            _extUpdateTimer!.Interval = TimeSpan.FromHours(6);
            if (!_ui.ExtAutoUpdate || ExtensionsHub.Runtime == null) return;
            if (!ExtensionLibrary.Entries.Any(e => e.FromStore)) return;
            await ExtensionsHub.CheckUpdatesAsync();
        };
        _extUpdateTimer.Start();
    }

    // ───────────────────────────── for the extension engine (IExtensionUi) ─────────────────────────────

    /// <summary>Browser windows for extensions of an incognito session or another profile.</summary>
    internal static IExtensionUi ExtensionUiFor(TabContext owner) => new ExtUi(Primary!, owner);

    /// <summary>Browser windows as seen by one owner's extensions: only its pages in them. Others are not in lists, ids or actions.</summary>
    /// <param name="w">The primary window: it lives as long as the program and holds separate extension windows.</param>
    private sealed class ExtUi(MainWindow w, TabContext owner) : IExtensionUi
    {
        private static IEnumerable<BrowserTab> TabsOf(MainWindow win, TabContext owner) => win._strip.Tabs.Where(t => t.Context == owner && !t.IsSettings);

        /// <summary>Window in use: for incognito and another profile — the one with its pages.</summary>
        private MainWindow Current => owner.IsClosed ? throw new InvalidOperationException("No window.") : HostFor(owner) ?? w;

        /// <summary>Browser window the extension addresses: by window id, otherwise the one in use.</summary>
        private MainWindow Target(int? vw) => WindowByVw(vw) ?? Current;

        private MainWindow? WindowByVw(int? vw) => vw == null ? null : All.FirstOrDefault(x => x._vw == vw && x.Sees(owner));

        /// <summary>Window holding the tab with this engine window.</summary>
        private (MainWindow Window, BrowserTab Tab)? FindTab(int engineWindow)
        {
            foreach (var win in All)
                if (TabsOf(win, owner).FirstOrDefault(t => t.EngineWindow == engineWindow && !t.Removed) is { } tab) return (win, tab);
            return null;
        }

        private IEnumerable<PageWindow> Pages => PageWindow.All.Where(x => x.View.Context == owner && !x.IsPicture && x.EngineWindow != 0);

        /// <summary>Separate extension windows.</summary>
        private IEnumerable<KeyValuePair<int, ExtensionWindow>> OwnWindows => w._extWindows.Where(x => x.Value.Page.Context == owner);

        private ExtensionWindow? OwnWindow(int vw) => OwnWindows.FirstOrDefault(x => x.Key == vw).Value;

        /// <summary>Separate extension window whose page has this engine window.</summary>
        private ExtensionWindow? ExtWindowOf(int engineWindow) =>
            w._extPages.FirstOrDefault(x => x.Key.Context == owner && x.Value.Engine == engineWindow) is { Key: not null } page ? OwnWindow(page.Value.Vw) : null;

        public ExtensionTabsState BuildState(int bridgeWindow)
        {
            var st = new ExtensionTabsState { Incognito = owner.IsIncognito };
            // All browser windows: each has its own id for chrome.windows, tabs are numbered within a window.
            foreach (var win in All)
            {
                // The primary window is already closed on exit but stays in the list: it has no AppWindow any more.
                if (!win.Sees(owner) || win.AppWindow == null) continue;
                // Settings, other owners' pages and not yet opened ones are invisible to the extension: gaps in numbering would reveal them.
                var n = 0;
                foreach (var t in TabsOf(win, owner))
                    if (t.EngineWindow > 0 && t.EngineWindow != bridgeWindow) st.Tabs[t.EngineWindow] = (win._vw, t == win._active, n++);
                if (win.WindowContext == owner && win._homeEngine > 0 && win._homeEngine != bridgeWindow) st.Tabs[win._homeEngine] = (win._vw, win._active == null, n++);
                // App pages come after the primary window's tabs.
                if (win._isPrimary && owner.IsOpenProfile)
                    foreach (var aw in ExtApps.Values)
                        if (aw > 0 && aw != bridgeWindow) st.Tabs.TryAdd(aw, (win._vw, false, n++));
                var pos = win.AppWindow.Position;
                var size = win.AppWindow.Size;
                st.Windows.Add((win._vw, win._extActive, "normal", pos.X, pos.Y, size.Width, size.Height));
            }
            foreach (var win in All)
                foreach (var (page, (engine, vw)) in win._extPages)
                {
                    if (page.Context != owner) continue;
                    st.Popups[engine] = vw;
                    // A page in a separate extension window is a tab of that window, as in Chrome: the extension finds it via
                    // tabs.query and closes it (Bitwarden — the unlock window after entering a PIN).
                    if (OwnWindow(vw) != null) st.Tabs[engine] = (vw, true, 0);
                }
            foreach (var win in Pages)
            {
                st.Tabs[win.EngineWindow] = (win.Vw, true, 0);
                var p = win.AppWindow.Position;
                var s = win.AppWindow.Size;
                st.Windows.Add((win.Vw, win.IsActive, "popup", p.X, p.Y, s.Width, s.Height));
            }
            foreach (var (vw, win) in OwnWindows)
            {
                var p = win.AppWindow.Position;
                var s = win.AppWindow.Size;
                st.Windows.Add((vw, win.IsActive, "popup", p.X, p.Y, s.Width, s.Height));
            }
            st.Focused = OwnWindows.FirstOrDefault(x => x.Value.IsActive).Key is var active and > 0 ? active
                : Pages.FirstOrDefault(x => x.IsActive) is { } focused ? focused.Vw
                : All.FirstOrDefault(x => x._extActive && x.Sees(owner))?._vw ?? HostFor(owner)?._vw ?? ExtVw;
            return st;
        }

        public async Task<int> CreateTabAsync(string url, bool active, int? vw)
        {
            var win = Target(vw);
            if (IsSettingsLink(url)) { win.OpenSettingsLink(url); return 0; } // settings address — our settings, not an engine page
            if (AppLinks.Is(url)) { win.OpenAppLink(url, "chrome-extension://", byUser: false, owner); return 0; } // which extension is not known here
            var tab = win.OpenTab(url, owner, active, after: win._active);
            if (tab.Loaded != null) await tab.Loaded;
            if (tab.EngineWindow == 0 && tab.View.CoreWebView2 is { } cw) await win.RegisterExtHostAsync(cw, tab);
            return tab.EngineWindow;
        }

        public void CloseTabs(IReadOnlyList<int> windows)
        {
            foreach (var id in windows)
                if (FindTab(id) is { } found) found.Window.CloseTab(found.Tab);
                else if (ExtWindowOf(id) is { } own) own.Close();
                else Pages.FirstOrDefault(x => x.EngineWindow == id)?.Close();
            owner.Extensions?.StateChanged();
        }

        public void ActivateTab(int window)
        {
            if (FindTab(window) is { } found) { if (found.Window._active != found.Tab) found.Window.Activate(found.Tab); }
            else if (Pages.FirstOrDefault(x => x.EngineWindow == window) is { } page) page.Activate();
            else ExtWindowOf(window)?.Activate();
        }

        /// <summary>
        /// chrome.windows.create: "popup"/"panel" — a separate small extension window of the given size without an address bar;
        /// a normal one — a new browser window with these tabs.
        /// </summary>
        public async Task<int> CreateWindowAsync(IReadOnlyList<string> urls, string type, int? width, int? height, int? left, int? top, bool focused)
        {
            var target = Current;
            if (type is "popup" or "panel")
            {
                var url = urls.FirstOrDefault() ?? "about:blank";
                var ext = url.StartsWith("chrome-extension://", StringComparison.OrdinalIgnoreCase) ? url[19..].Split('/')[0] : "";
                var vw = ++_extWindowSeq;
                var win = new ExtensionWindow(ext, owner, width, height, left, top, target._hwnd);
                w._extWindows[vw] = win;
                w.TrackPage(win.Page, vw);
                win.ActiveChanged += () => owner.Extensions?.StateChanged();
                win.Closed += (_, _) =>
                {
                    w._extWindows.Remove(vw);
                    // The browser window could become active before this one closed: extensions would learn about the old state.
                    if (All.FirstOrDefault(x => x._extActive && x.Sees(owner)) is { } now) owner.Extensions?.WindowFocused(now._vw);
                    else owner.Extensions?.StateChanged();
                };
                win.Start(url, focused);
                return vw;
            }
            if (OpenWindow(target, urls, focused, incognito: owner.IsIncognito, profile: owner.Other?.Profile) is { } opened)
            {
                if (opened._strip.Tabs.FirstOrDefault()?.Loaded is { } loading) await loading;
                return opened._vw;
            }
            // A new window cannot be opened (profile is changing) — tabs go to the window in use.
            target = Current;
            var tab = target.OpenTab(urls.FirstOrDefault() ?? target._ui.StartUrl, owner, activate: focused);
            foreach (var u in urls.Skip(1)) target.OpenTab(u, owner, activate: false, after: tab);
            if (tab.Loaded != null) await tab.Loaded;
            return target._vw;
        }

        public void CloseWindow(int vw)
        {
            if (OwnWindow(vw) is { } win) win.Close();
            else if (Pages.FirstOrDefault(x => x.Vw == vw) is { } page) page.Close();
            else if (WindowByVw(vw) is { _isPrimary: false } browser) // an extension does not close the primary window
            {
                // The extension does not see others' tabs and cannot close them with the window: only its own go.
                if (browser.WindowContext == owner && browser._strip.Tabs.All(t => t.IsSettings || t.Context == owner))
                {
                    if (!browser.AsksBeforeClose()) browser.Close();
                }
                else foreach (var t in TabsOf(browser, owner).ToList()) browser.CloseTab(t);
            }
        }

        public void FocusWindow(int? vw)
        {
            if (vw is { } v && OwnWindow(v) is { } win) win.BringToFront();
            else if (vw != null && Pages.FirstOrDefault(x => x.Vw == vw) is { } page) page.Activate();
            else Target(vw).BringToFront();
        }

        public void OpenPopup(string extId, int? callerWindow) => Target(callerWindow).OpenExtensionPopup(extId, owner);

        public void OpenOptions(string extId) => Current.OpenExtensionOptions(extId, owner);

        public void OpenSidePanel(string extId, string url) => Current.OpenExtensionSidePanel(extId, url, owner);

        public async Task<string> CaptureAsync(string format, int? quality)
        {
            // Capture only its own page: the extension does not see other owners' pages.
            var cw = (Current.CurrentView as PageView is { } page && page.Context == owner ? page.CoreWebView2 : null) ?? throw new InvalidOperationException("No open page.");
            using var ms = new Windows.Storage.Streams.InMemoryRandomAccessStream();
            var png = format == "png";
            await cw.CapturePreviewAsync(png ? CoreWebView2CapturePreviewImageFormat.Png : CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
            var bytes = new byte[ms.Size];
            ms.Seek(0);
            using var reader = new Windows.Storage.Streams.DataReader(ms);
            await reader.LoadAsync((uint)ms.Size);
            reader.ReadBytes(bytes);
            return "data:image/" + (png ? "png" : "jpeg") + ";base64," + Convert.ToBase64String(bytes);
        }

        // "Save as…": a location picker, like page downloads (WPF: SaveFileDialog). The dialog is on the UI thread.
        public Task<string?> ChooseSavePathAsync(string suggestedName)
        {
            var name = string.Concat((suggestedName.Length > 0 ? suggestedName : "download").Split(System.IO.Path.GetInvalidFileNameChars()));
            var done = new TaskCompletionSource<string?>();
            if (!w.DispatcherQueue.TryEnqueue(async () =>
                {
                    try { done.TrySetResult(await Downloads.PickPathAsync(name, owner.IsOpenProfile ? 0 : Current._hwnd)); }
                    catch (Exception ex) { Journal.Log(ex); done.TrySetResult(null); }
                }))
                done.TrySetResult(null);
            return done.Task;
        }

        public bool DownloadStarted(DownloadRecord record)
        {
            if (owner.IsClosed) return false;
            Downloads.Begin(owner.Downloads, record);
            return true;
        }

        /// <summary>A file downloaded by an extension goes to the download manager (like any other).</summary>
        public void DownloadFinished(string extId, string path)
        {
            if (!owner.IsClosed) Downloads.AddFinished(owner.Downloads, "", path);
        }

        public void ShowNotification(string extId, string id, string title, string message, string? iconDataUrl, IReadOnlyList<string> buttons,
            Action click, Action<int> button, Action closed)
        {
            var e = ExtensionLibrary.Find(extId);
            var record = new NotificationRecord
            {
                SiteId = "ext:" + extId, App = e != null ? ExtensionsHub.DisplayName(e) : L.T("extensions.extension"),
                Title = title, Body = message, Avatar = iconDataUrl is { Length: < 300_000 } ? iconDataUrl : null, TimeUtc = DateTime.UtcNow,
                Key = extId + "\n" + id,
            };
            if (!owner.IsClosed) PostNotification(owner, record, e != null ? ExtensionsHub.Icon(e) : null, click);
        }

        public void CloseNotification(string extId, string id) { /* the notification window goes away by itself */ }

        public void ActionChanged(string extId) => ExtensionsHub.RaiseAction(extId);

        public BookmarkStore Bookmarks => owner.Other is { } other ? other.LiveBookmarks ?? throw new InvalidOperationException("The profile is closed.") : Session.Profile != null ? Session.Bookmarks : throw new InvalidOperationException("No profile.");

        public void BookmarkCreated(string url) { /* the bookmarks bar picks up the new bookmark icon when shown */ }
    }
}

/// <summary>
/// Hidden window with the extension bridge page (https://mybrowser-bridge.internal). Lives while the profile is open:
/// hidden by DWM (works but is not visible and does not catch the mouse), takes no focus and does not show in Alt+Tab.
/// </summary>
public sealed class ExtensionBridge : Window
{
    private readonly WebView2 _view = new();

    public ExtensionBridge()
    {
        Title = L.T("extensions.bridge_window_title");
        Content = _view;
        var hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.SetBorderAndTitleBar(false, false);
            op.IsResizable = false;
            op.IsMaximizable = false;
            op.IsMinimizable = false;
        }
        Native.MakeOverlay(hwnd, noActivate: true);
        Native.SetClickThrough(hwnd, true);
        AppWindow.Resize(new Windows.Graphics.SizeInt32(400, 300));
        AppWindow.Show(false);
        Native.Cloak(hwnd, true);
    }

    public async Task<CoreWebView2> StartAsync(CoreWebView2Environment env)
    {
        var options = env.CreateCoreWebView2ControllerOptions();
        options.ProfileName = "main";
        await _view.EnsureCoreWebView2Async(env, options);
        return _view.CoreWebView2;
    }

    public void Shutdown()
    {
        try { _view.Close(); } catch { /* already closed */ }
        try { Close(); } catch { /* already closed */ }
    }
}
