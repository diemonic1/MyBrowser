using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// Меню правой кнопки на странице. Пункты — те же, что даёт движок (вместе с нашими: поиск, картинка, расширения), но
/// рисует меню программа: в открытое меню движка ничего не добавить, а QR-коды ищутся, пока меню уже на экране.
/// Нашлись — в самом низу появляется пункт «Найдены QR-коды», внутри по пункту на код: наведение обводит код на странице
/// (<see cref="QrHighlight"/>), нажатие открывает ссылку, а остальные данные копирует.
/// Выбранный пункт движка выполняет сам движок (SelectedCommandId), поэтому всё работает как в его собственном меню.
/// </summary>
public static class PageMenu
{
    /// <summary>Меню открыто: щелчок по нему не «мимо» попапа приложения.</summary>
    public static bool IsOpen { get; private set; }

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, List<CoreWebView2ContextMenuItem>> Items = new();

    /// <summary>
    /// Страница просит меню: прежние свои пункты больше не нужны. Подключать раньше всех, кто пункты добавляет (в том числе расширений):
    /// иначе очистка сотрёт значки и отпустит пункты уже нового меню.
    /// </summary>
    public static void Attach(CoreWebView2 cw) => cw.ContextMenuRequested += (_, _) => Begin(cw);

    private static void Begin(CoreWebView2 cw)
    {
        Items.GetOrCreateValue(cw).Clear();
        Badges.Clear(); // меню на экране одно
        Locked.Clear();
    }

    /// <summary>Значки своих пунктов (аватарки профилей, значки расширений) по номеру команды: движку их отдать нельзя, он знает только картинки.</summary>
    private static readonly Dictionary<int, Func<FrameworkElement>> Badges = new();
    /// <summary>Пункты с замком: перед открытием спросят пароль.</summary>
    private static readonly HashSet<int> Locked = new();

    /// <summary>
    /// Свой пункт меню. Создавать только так: пункт, на который в программе никто не ссылается, сборщик мусора убирает вместе с его
    /// CustomItemSelected, хотя в меню он остаётся, — и нажатие на него иногда ничего не делало (docs/ARCHITECTURE.md, п. 52).
    /// </summary>
    /// <param name="badge">Значок 16×16: готовый значок (<see cref="IconElement"/>) или любой элемент.</param>
    /// <param name="locked">Справа — замок.</param>
    public static CoreWebView2ContextMenuItem Item(CoreWebView2 cw, string label, CoreWebView2ContextMenuItemKind kind, Func<FrameworkElement>? badge = null, bool locked = false)
    {
        var item = cw.Environment.CreateContextMenuItem(label, null, kind);
        if (badge != null) Badges[item.CommandId] = badge;
        if (locked) Locked.Add(item.CommandId);
        Items.GetOrCreateValue(cw).Add(item);
        return item;
    }

    /// <param name="ready">Пункты, которые дописываются не сразу (адрес картинки): меню ждёт их.</param>
    public static async Task ShowAsync(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, FrameworkElement? view,
        Task ready, Action<string> openUrl, Action<string> copy)
    {
        var deferral = e.GetDeferral();
        var shown = false;
        try
        {
            // Снимок — сразу: на играющем видео код может исчезнуть через мгновение.
            var scan = ScanAsync(cw);
            var spelling = SpellingAsync(e);
            await ready;
            var fixes = await spelling;
            await Task.Yield(); // остальные обработчики события (расширения) дописывают свои пункты
            // Страницу негде показать — пусть меню рисует движок (Handled не ставим).
            if (view?.XamlRoot == null || e.MenuItems.Count == 0) return;

            var flyout = new MenuFlyout { AreOpenCloseAnimationsEnabled = false, ShouldConstrainToRootBounds = false, MenuFlyoutPresenterStyle = PresenterStyle() };
            var command = -1;
            Action? action = null;
            if (fixes != null) AddFixes(flyout.Items, fixes, text => action = () => _ = ReplaceSelectionAsync(cw, text));
            Fill(flyout.Items, fixes == null ? e.MenuItems : e.MenuItems.Where(x => !IsSpelling(x)), id => command = id);
            TuckRare(flyout.Items);
            var highlight = new QrHighlight(view);
            var open = true;
            flyout.Closed += (_, _) =>
            {
                open = false;
                IsOpen = false;
                highlight.Clear();
                // Щелчок по пункту и закрытие приходят в одном действии — выполняем после обоих.
                if (!view.DispatcherQueue.TryEnqueue(Finish)) Finish();
            };

            void Finish()
            {
                try
                {
                    if (view.XamlRoot != null) view.Focus(FocusState.Programmatic); // «Вставить», эмодзи — туда, где был курсор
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

            var codes = await scan;
            if (open && codes.Count > 0) AddCodes(flyout, codes, highlight, code => action = code.Url is { } url ? () => openUrl(url) : () => copy(code.Text));
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { if (!shown) Complete(deferral); }
    }

    private static void Complete(Windows.Foundation.Deferral deferral)
    {
        try { deferral.Complete(); }
        catch (Exception ex) { Journal.Log(ex); } // страницу закрыли, пока меню было открыто
    }

    // ───────────────────────────── исправление ошибок ─────────────────────────────

    /// <summary>Пункт движка с вариантом исправления: подписи у него нет, варианты движок находит уже после события.</summary>
    private static bool IsSpelling(CoreWebView2ContextMenuItem x) =>
        x.Name.Equals("spellcheck", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(x.Label);

    /// <summary>Варианты исправления слова под курсором (движок его выделяет); null — слово без ошибки.</summary>
    private static async Task<List<string>?> SpellingAsync(CoreWebView2ContextMenuRequestedEventArgs e)
    {
        try
        {
            if (!e.MenuItems.Any(IsSpelling)) return null;
            var word = ExtensionMenus.Safe(() => e.ContextMenuTarget.SelectionText)?.Trim();
            if (word == null) return [];
            // Обычно это десятки миллисекунд; дольше меню не ждёт.
            return await SpellSuggestions.ForAsync(word, Windows.System.UserProfile.GlobalizationPreferences.Languages.ToList())
                .WaitAsync(TimeSpan.FromSeconds(1));
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return [];
        }
    }

    /// <summary>Варианты — в самом верху меню, полужирным.</summary>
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

    /// <summary>Вставляет текст вместо выделенного слова, как при наборе: сайт видит обычный ввод.</summary>
    private static async Task ReplaceSelectionAsync(CoreWebView2 cw, string text)
    {
        try { await cw.CallDevToolsProtocolMethodAsync("Input.insertText", new System.Text.Json.Nodes.JsonObject { ["text"] = text }.ToJsonString()); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── QR-коды ─────────────────────────────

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
            item.GotFocus += (_, _) => highlight.Show(code); // стрелками с клавиатуры
            item.LostFocus += (_, _) => highlight.Clear(code);
            sub.Items.Add(item);
        }
        flyout.Items.Add(new MenuFlyoutSeparator());
        flyout.Items.Add(sub);
    }

    // ───────────────────────────── пункты движка ─────────────────────────────

    private static void Fill(IList<MenuFlyoutItemBase> to, IEnumerable<CoreWebView2ContextMenuItem> from, Action<int> choose)
    {
        foreach (var x in from)
        {
            if (x.Kind == CoreWebView2ContextMenuItemKind.Separator)
            {
                if (to.Count > 0 && to[^1] is not MenuFlyoutSeparator) to.Add(new MenuFlyoutSeparator());
                continue;
            }
            var text = Label(x.Label);
            if (x.Kind == CoreWebView2ContextMenuItemKind.Submenu)
            {
                var sub = new MenuFlyoutSubItem { Text = text, IsEnabled = x.IsEnabled, Icon = IconOf(x.Name), Tag = x.Name };
                if (Badges.TryGetValue(x.CommandId, out var subBadge)) SetBadge(sub, subBadge);
                Fill(sub.Items, x.Children, choose);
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
            item.Click += (_, _) => choose(id);
            to.Add(item);
        }
        if (to.Count > 0 && to[^1] is MenuFlyoutSeparator) to.RemoveAt(to.Count - 1);
    }

    /// <summary>
    /// Редкое — подальше: «Другие инструменты» движка встают прямо над «Проверить» (его нет — в конец), а «Сохранить как» и «Печать»
    /// убираются внутрь. Переставляется уже готовое меню программы: список пунктов движка не трогаем. Нет «Других инструментов»
    /// (меню ссылки, картинки, текста) — всё остаётся на местах.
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

        // На месте убранных пунктов остались лишние разделители: первый и подряд.
        for (var i = items.Count - 1; i >= 0; i--)
            if (items[i] is MenuFlyoutSeparator && (i == 0 || items[i - 1] is MenuFlyoutSeparator)) items.RemoveAt(i);
    }

    /// <summary>
    /// Ставит на место значка пункта готовый элемент. Свойство Icon принимает только значки (глиф, картинку), а аватарка — круг с картинкой или
    /// буквой: пустой глиф держит место, а содержимое его поля меняется, когда пункт построен. Обычный значок ставится сразу.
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

    /// <summary>Замок справа, на месте сочетания клавиш: у этого поля своего шрифта значков нет, он ставится, когда пункт построен.</summary>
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

    /// <summary>Подпись движка: «&amp;» перед буквой — её быстрая клавиша, «&amp;&amp;» — сам знак.</summary>
    private static string Label(string label) => label.Replace("&&", "\u0001").Replace("&", "").Replace('\u0001', '&');

    /// <summary>Значок расширения для его пункта; картинки нет — «кусочек пазла».</summary>
    internal static IconElement ExtensionIcon(ExtensionEntry e) =>
        ExtensionsHub.Icon(e) is { } image ? new ImageIcon { Source = image, Width = 16, Height = 16 } : Glyph("\uEA86");

    private static readonly Dictionary<string, ImageSource> Pictures = new();

    /// <summary>Своя белая картинка пункта — Assets\menu-имя.png; ставится так же, как значки расширений. Файла нет — пункт без значка.</summary>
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
        style.Setters.Add(new Setter(Control.BackgroundProperty, Look.Brush(Look.MenuBg)));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Look.Brush(Look.MenuBorder)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(10)));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 620d)); // ссылка из QR-кода видна целиком или почти
        return style;
    }

    /// <summary>
    /// Точка меню на странице. Движок отдаёт её в пикселях экрана от угла страницы; если меню вызвали мышью, точнее сам
    /// курсор (меню с клавиатуры открывается у выделения — там курсор далеко).
    /// </summary>
    internal static Windows.Foundation.Point Place(CoreWebView2ContextMenuRequestedEventArgs e, FrameworkElement view)
    {
        var k = view.XamlRoot.RasterizationScale;
        var at = new Windows.Foundation.Point(e.Location.X / k, e.Location.Y / k);
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(view.XamlRoot.ContentIslandEnvironment.AppWindowId);
        var r = Native.ElementRect(view, hwnd);
        var c = Native.Cursor();
        double x = c.X - r.Left, y = c.Y - r.Top;
        bool Near(double px, double py) => Math.Abs(px - x) < 40 * k && Math.Abs(py - y) < 40 * k;
        return Near(e.Location.X, e.Location.Y) || Near(e.Location.X * k, e.Location.Y * k)
            ? new Windows.Foundation.Point(x / k, y / k) : at;
    }
}
