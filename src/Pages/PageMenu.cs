using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// Right-click menu on a page. The items are those the engine provides (with ours: search, picture, extensions), but
/// the program draws the menu: nothing can be added to an open engine menu, and QR codes are searched while the menu is already on screen.
/// If found, a "QR codes found" item appears at the very bottom, with an item per code inside: hover outlines the code on the page
/// (<see cref="QrHighlight"/>), a press opens a link and copies other data.
/// The same way "Download audio and video" appears (<see cref="PageMediaMenu"/>).
/// The chosen engine item is executed by the engine itself (SelectedCommandId), so everything works as in its own menu.
/// </summary>
public static class PageMenu
{
    /// <summary>The menu is open: a click on it is not a "miss" of the app popup.</summary>
    public static bool IsOpen { get; private set; }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, List<CoreWebView2ContextMenuItem>> Items = new();

    /// <summary>
    /// The page asks for a menu: previous own items are no longer needed. Subscribe before everyone who adds items (extensions too):
    /// otherwise the cleanup wipes the icons and releases items of the new menu.
    /// </summary>
    public static void Attach(CoreWebView2 cw) => cw.ContextMenuRequested += (_, _) => Begin(cw);

    private static void Begin(CoreWebView2 cw)
    {
        Items.GetOrCreateValue(cw).Clear();
        Badges.Clear(); // only one menu on screen
        Locked.Clear();
    }

    /// <summary>Icons of own items (profile avatars, extension icons) by command number: they cannot be given to the engine, it knows only pictures.</summary>
    private static readonly Dictionary<int, Func<FrameworkElement>> Badges = new();
    /// <summary>Items with a lock: they ask for a password before opening.</summary>
    private static readonly HashSet<int> Locked = new();

    /// <summary>
    /// Own menu item. Create only this way: an item nobody in the program references is collected by the garbage collector together with its
    /// CustomItemSelected although it stays in the menu, and pressing it sometimes did nothing (docs/ARCHITECTURE.md, item 52).
    /// </summary>
    /// <param name="badge">16×16 icon: a ready one (<see cref="IconElement"/>) or any element.</param>
    /// <param name="locked">A lock on the right.</param>
    public static CoreWebView2ContextMenuItem Item(CoreWebView2 cw, string label, CoreWebView2ContextMenuItemKind kind, Func<FrameworkElement>? badge = null, bool locked = false)
    {
        var item = cw.Environment.CreateContextMenuItem(label, null, kind);
        if (badge != null) Badges[item.CommandId] = badge;
        if (locked) Locked.Add(item.CommandId);
        Items.GetOrCreateValue(cw).Add(item);
        return item;
    }

    /// <param name="ready">Items completed later (the picture URL): the menu waits for them.</param>
    public static async Task ShowAsync(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, FrameworkElement? view,
        Task ready, Action<string> openUrl, Action<string> copy, TabContext context)
    {
        var deferral = e.GetDeferral();
        var shown = false;
        try
        {
            // Snapshot at once: on a playing video the code may vanish in a moment.
            var scan = ScanAsync(cw);
            var media = PageMedia.FindAsync(cw, context);
            var spelling = SpellingAsync(e);
            await ready;
            var fixes = await spelling;
            await Task.Yield(); // other event handlers (extensions) add their items
            // Nowhere to show the page: let the engine draw the menu (Handled is not set).
            if (view?.XamlRoot == null || e.MenuItems.Count == 0) return;

            var flyout = new MenuFlyout { AreOpenCloseAnimationsEnabled = false, ShouldConstrainToRootBounds = false, MenuFlyoutPresenterStyle = PresenterStyle() };
            if (Glass.On) flyout.SystemBackdrop = new GlassBackdrop(); // submenus take it from the menu
            var command = -1;
            Action? action = null;
            if (fixes != null) AddFixes(flyout.Items, fixes, text => action = () => _ = ReplaceSelectionAsync(cw, text));
            Fill(flyout.Items, fixes == null ? e.MenuItems : e.MenuItems.Where(x => !IsSpelling(x)), id => command = id,
                () => action = () => PageShare.Show(WindowOf(view), cw.Source, cw.DocumentTitle));
            TuckRare(flyout.Items);
            var highlight = new QrHighlight(view);
            var open = true;
            flyout.Closed += (_, _) =>
            {
                open = false;
                IsOpen = false;
                highlight.Clear();
                // The click on an item and the closing come in one action; execute after both.
                if (!view.DispatcherQueue.TryEnqueue(Finish)) Finish();
            };

            void Finish()
            {
                try
                {
                    if (view.XamlRoot != null) view.Focus(FocusState.Programmatic); // "Paste", emoji go where the cursor was
                    if (command >= 0) e.SelectedCommandId = command;
                }
                catch (Exception ex) { Journal.Log(ex); }
                Complete(deferral);
                try { action?.Invoke(); }
                catch (Exception ex) { Journal.Log(ex); }
            }

            Hint.HideNow();
            flyout.ShowAt(view, new FlyoutShowOptions { Position = Place(e, view), Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
            e.Handled = true;
            shown = true;
            IsOpen = true;

            AddMedia();
            async void AddMedia()
            {
                try
                {
                    var items = await media;
                    if (!open || items.Count == 0) return;
                    var height = flyout.Items.OfType<MenuFlyoutItem>().Select(x => x.ActualHeight).FirstOrDefault(x => x > 0);
                    AddFound(flyout, new PageMediaMenu(cw, context, WindowOf(view), copy).Create(items, height > 0 ? height : 32));
                }
                catch (Exception ex) { Journal.Log(ex); }
            }

            var codes = await scan;
            if (open && codes.Count > 0) AddCodes(flyout, codes, highlight, code => action = code.Url is { } url ? () => openUrl(url) : () => copy(code.Text));
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { if (!shown) Complete(deferral); }
    }

    private static void Complete(Windows.Foundation.Deferral deferral)
    {
        try { deferral.Complete(); }
        catch (Exception ex) { Journal.Log(ex); } // the page was closed while the menu was open
    }

    // ───────────────────────────── spelling correction ─────────────────────────────

    /// <summary>Engine item with a correction: it has no label, the engine finds the suggestions after the event.</summary>
    private static bool IsSpelling(CoreWebView2ContextMenuItem x) =>
        x.Name.Equals("spellcheck", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(x.Label);

    /// <summary>Correction suggestions for the word under the cursor (the engine selects it); null: the word has no error.</summary>
    private static async Task<List<string>?> SpellingAsync(CoreWebView2ContextMenuRequestedEventArgs e)
    {
        try
        {
            if (!e.MenuItems.Any(IsSpelling)) return null;
            var word = ExtensionMenus.Safe(() => e.ContextMenuTarget.SelectionText)?.Trim();
            if (word == null) return [];
            // Usually tens of milliseconds; the menu waits no longer.
            return await SpellSuggestions.ForAsync(word, Windows.System.UserProfile.GlobalizationPreferences.Languages.ToList())
                .WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return [];
        }
    }

    /// <summary>Suggestions at the very top of the menu, in semibold.</summary>
    private static void AddFixes(IList<MenuFlyoutItemBase> to, List<string> fixes, Action<string> choose)
    {
        if (fixes.Count == 0) to.Add(new MenuFlyoutItem { Text = L.T("page_menu.no_spelling"), IsEnabled = false });
        foreach (var fix in fixes)
        {
            var item = new MenuFlyoutItem { Text = fix, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold };
            item.Click += (_, _) => choose(fix);
            to.Add(item);
        }
        to.Add(new MenuFlyoutSeparator());
    }

    /// <summary>Inserts text instead of the selected word, as when typing: the site sees ordinary input.</summary>
    private static async Task ReplaceSelectionAsync(CoreWebView2 cw, string text)
    {
        try { await cw.CallDevToolsProtocolMethodAsync("Input.insertText", new System.Text.Json.Nodes.JsonObject { ["text"] = text }.ToJsonString()); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── QR codes ─────────────────────────────

    private static async Task<List<QrCode>> ScanAsync(CoreWebView2 cw)
    {
        try
        {
            using var shot = new InMemoryRandomAccessStream();
            await cw.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Png, shot);
            if (shot.Size == 0) return [];
            shot.Seek(0);
            return await QrReader.ReadAsync(shot);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return [];
        }
    }

    private static void AddCodes(MenuFlyout flyout, List<QrCode> codes, QrHighlight highlight, Action<QrCode> choose)
    {
        var sub = new MenuFlyoutSubItem
        {
            Text = codes.Count == 1 ? L.T("page_menu.qr_found") : L.T("page_menu.qr_found_many", ("count", codes.Count)),
            Icon = Glyph("\uED14"),
        };
        foreach (var code in codes)
        {
            var item = new MenuFlyoutItem { Text = code.Label, Icon = Glyph(code.Url != null ? "\uE774" : "\uE8C8") };
            item.Click += (_, _) => choose(code);
            item.PointerEntered += (_, _) => highlight.Show(code);
            item.PointerExited += (_, _) => highlight.Clear(code);
            item.GotFocus += (_, _) => highlight.Show(code); // keyboard arrows
            item.LostFocus += (_, _) => highlight.Clear(code);
            sub.Items.Add(item);
        }
        AddFound(flyout, sub);
    }

    private const string FoundMark = "found";

    /// <summary>What was found on the page goes to the very bottom, under one separator.</summary>
    private static void AddFound(MenuFlyout flyout, MenuFlyoutSubItem item)
    {
        if (!flyout.Items.Any(x => x.Tag as string == FoundMark)) flyout.Items.Add(new MenuFlyoutSeparator { Tag = FoundMark });
        flyout.Items.Add(item);
    }

    // ───────────────────────────── engine items ─────────────────────────────

    /// <param name="share">Instead of the engine's "Share": its command does nothing in the program (<see cref="PageShare"/>).</param>
    private static void Fill(IList<MenuFlyoutItemBase> to, IEnumerable<CoreWebView2ContextMenuItem> from, Action<int> choose, Action share)
    {
        foreach (var x in from)
        {
            if (x.Kind == CoreWebView2ContextMenuItemKind.Separator)
            {
                if (to.Count > 0 && to[^1] is not MenuFlyoutSeparator) to.Add(new MenuFlyoutSeparator());
                continue;
            }
            var text = x.Name switch
            {
                "inspectElement" => L.T("page_menu.dev_tools"), // the engine calls it "Inspect"
                "openLinkInNewWindow" => L.T("page_menu.open_link_new_tab"), // the engine says "in new window", the program opens a tab
                _ => Label(x.Label),
            };
            if (x.Kind == CoreWebView2ContextMenuItemKind.Submenu)
            {
                var sub = new MenuFlyoutSubItem { Text = text, IsEnabled = x.IsEnabled, Icon = IconOf(x.Name), Tag = x.Name };
                if (Badges.TryGetValue(x.CommandId, out var subBadge)) SetBadge(sub, subBadge);
                Fill(sub.Items, x.Children, choose, share);
                to.Add(sub);
                continue;
            }
            var item = x.Kind is CoreWebView2ContextMenuItemKind.CheckBox or CoreWebView2ContextMenuItemKind.Radio
                ? new ToggleMenuFlyoutItem { IsChecked = x.IsChecked }
                : new MenuFlyoutItem();
            item.Text = text;
            item.Tag = x.Name;
            item.IsEnabled = x.IsEnabled;
            item.Icon = IconOf(x.Name);
            if (!string.IsNullOrEmpty(x.ShortcutKeyDescription)) item.KeyboardAcceleratorTextOverride = x.ShortcutKeyDescription;
            var id = x.CommandId;
            if (Badges.TryGetValue(id, out var badge)) SetBadge(item, badge);
            if (Locked.Contains(id)) SetLock(item);
            if (x.Name == "share") item.Click += (_, _) => share();
            else item.Click += (_, _) => choose(id);
            to.Add(item);
        }
        if (to.Count > 0 && to[^1] is MenuFlyoutSeparator) to.RemoveAt(to.Count - 1);
    }

    /// <summary>
    /// Rare ones go further away: the engine's "More tools" goes right above "Inspect" (without it, to the end), and "Save as" and "Print"
    /// move inside it. The ready program menu is rearranged: the engine's item list is not touched. Without "More tools"
    /// (link, picture or text menus) everything stays in place.
    /// </summary>
    private static void TuckRare(IList<MenuFlyoutItemBase> items)
    {
        MenuFlyoutItemBase? Named(string name) => items.FirstOrDefault(x => x.Tag as string == name);
        if (Named("moreTools") is not MenuFlyoutSubItem tools) return;

        var rare = new[] { "saveAs", "print" }.Select(Named).OfType<MenuFlyoutItemBase>().ToList();
        items.Remove(tools);
        foreach (var x in rare) items.Remove(x);
        if (rare.Count > 0)
        {
            if (tools.Items.Count > 0) tools.Items.Insert(0, new MenuFlyoutSeparator());
            for (var i = 0; i < rare.Count; i++) tools.Items.Insert(i, rare[i]);
            tools.IsEnabled = true;
        }

        var inspect = Named("inspectElement");
        if (inspect == null) items.Add(new MenuFlyoutSeparator());
        items.Insert(inspect == null ? items.Count : items.IndexOf(inspect), tools);

        // Extra separators remain where items were removed: leading and consecutive ones.
        for (var i = items.Count - 1; i >= 0; i--)
            if (items[i] is MenuFlyoutSeparator && (i == 0 || items[i - 1] is MenuFlyoutSeparator)) items.RemoveAt(i);
    }

    /// <summary>
    /// Puts a ready element in place of the item's icon. The Icon property takes only icons (glyph, picture), while an avatar is a circle with a picture or
    /// letter: an empty glyph holds the place and its field content is changed once the item is built. An ordinary icon is set at once.
    /// </summary>
    private static void SetBadge(MenuFlyoutItemBase item, Func<FrameworkElement> badge)
    {
        void SetIcon(IconElement icon)
        {
            if (item is MenuFlyoutSubItem sub) sub.Icon = icon;
            else if (item is MenuFlyoutItem plain) plain.Icon = icon;
        }
        if (badge() is IconElement ready)
        {
            SetIcon(ready);
            return;
        }
        SetIcon(Glyph(" "));
        item.Loaded += (_, _) =>
        {
            try { if (Find<ContentPresenter>(item, "IconContent") is { Content: IconElement } place) place.Content = badge(); }
            catch (Exception ex) { Journal.Log(ex); }
        };
    }

    /// <summary>A lock on the right, in place of the shortcut: that field has no icon font of its own, it is set once the item is built.</summary>
    private static void SetLock(MenuFlyoutItem item)
    {
        item.KeyboardAcceleratorTextOverride = "\uE72E";
        item.Loaded += (_, _) =>
        {
            try { if (Find<TextBlock>(item, "KeyboardAcceleratorTextBlock") is { } text) text.FontFamily = Look.IconFont; }
            catch (Exception ex) { Journal.Log(ex); }
        };
    }

    private static T? Find<T>(DependencyObject root, string name) where T : FrameworkElement
    {
        for (var i = 0; i < Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = Microsoft.UI.Xaml.Media.VisualTreeHelper.GetChild(root, i);
            if (child is T found && found.Name == name) return found;
            if (Find<T>(child, name) is { } inside) return inside;
        }
        return null;
    }

    /// <summary>Engine label: "&amp;" before a letter marks its hotkey, "&amp;&amp;" is the sign itself.</summary>
    private static string Label(string label) => label.Replace("&&", "\u0001").Replace("&", "").Replace('\u0001', '&');

    /// <summary>Extension icon for its item; without a picture, a "puzzle piece".</summary>
    internal static IconElement ExtensionIcon(ExtensionEntry e) =>
        ExtensionsHub.Icon(e) is { } image ? new ImageIcon { Source = image, Width = 16, Height = 16 } : Glyph("\uEA86");

    private static readonly Dictionary<string, ImageSource> Pictures = new();

    /// <summary>Own white item picture, Assets\menu-name.png; set the same way as extension icons. Without a file the item has no icon.</summary>
    internal static Func<FrameworkElement>? Picture(string name)
    {
        if (!Pictures.TryGetValue(name, out var image))
        {
            var file = Path.Combine(AppContext.BaseDirectory, "Assets", $"menu-{name}.png");
            if (!File.Exists(file)) return null;
            Pictures[name] = image = new BitmapImage(new Uri(file));
        }
        return () => new ImageIcon { Source = image, Width = 16, Height = 16 };
    }

    private static FontIcon Glyph(string glyph) => new() { Glyph = glyph, FontFamily = Look.IconFont };

    private static FontIcon? IconOf(string name) => name switch
    {
        "back" => Glyph("\uE72B"),
        "forward" => Glyph("\uE72A"),
        "reload" => Glyph("\uE72C"),
        "saveAs" or "saveImageAs" or "saveLinkAs" or "saveMediaAs" => Glyph("\uE74E"),
        "print" => Glyph("\uE749"),
        "share" => Glyph("\uE72D"),
        "cut" => Glyph("\uE8C6"),
        "copy" or "copyImage" => Glyph("\uE8C8"),
        "paste" => Glyph("\uE77F"),
        "undo" => Glyph("\uE7A7"),
        "redo" => Glyph("\uE7A6"),
        "emoji" => Glyph("\uE76E"),
        "copyLinkLocation" or "copyImageLocation" or "copyVideoLocation" => Glyph("\uE71B"),
        "openLinkInNewWindow" => Glyph("\uE8A7"),
        "inspectElement" => Glyph("\uE943"),
        _ => null,
    };

    private static Style PresenterStyle()
    {
        var style = new Style(typeof(MenuFlyoutPresenter));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Look.Brush(Glass.Fill(Look.MenuBg))));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Look.Brush(Look.MenuBorder)));
        if (Glass.On) style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(0)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 620d)); // a link from a QR code is visible whole or nearly so
        return style;
    }

    /// <summary>The program window the page is in.</summary>
    private static nint WindowOf(FrameworkElement view) =>
        Microsoft.UI.Win32Interop.GetWindowFromWindowId(view.XamlRoot.ContentIslandEnvironment.AppWindowId);

    /// <summary>
    /// Menu point on the page. The engine gives it in screen pixels from the page corner; if the menu was called with the mouse, the cursor
    /// itself is more precise (a keyboard menu opens at the selection, where the cursor is far).
    /// </summary>
    internal static Windows.Foundation.Point Place(CoreWebView2ContextMenuRequestedEventArgs e, FrameworkElement view)
    {
        var k = view.XamlRoot.RasterizationScale;
        var at = new Windows.Foundation.Point(e.Location.X / k, e.Location.Y / k);
        var hwnd = WindowOf(view);
        var r = Native.ElementRect(view, hwnd);
        var c = Native.Cursor();
        double x = c.X - r.Left, y = c.Y - r.Top;
        bool Near(double px, double py) => Math.Abs(px - x) < 40 * k && Math.Abs(py - y) < 40 * k;
        return Near(e.Location.X, e.Location.Y) || Near(e.Location.X * k, e.Location.Y * k)
            ? new Windows.Foundation.Point(x / k, y / k) : at;
    }
}
