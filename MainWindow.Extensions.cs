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

// Расширения. Движок расширений профиля (ExtensionRuntime и его скрытая страница-мост; у инкогнито свой — SessionExtensions), закреплённые расширения
// и кнопка менеджера справа от строки адреса, попапы и боковые панели расширений (слоями над страницей), страницы настроек —
// вкладками. Установка из Chrome Web Store — MainWindow.WebStore.cs. Сам список расширений — ExtensionsPanel.cs, окно моста — ExtensionBridge.
public sealed partial class MainWindow
{
    private readonly StackPanel _pinnedPanel = new() { Orientation = Orientation.Horizontal };
    private Grid _extManagerButton = null!;
    private Image _extManagerImage = null!;
    private ExtensionsPanel _extPanel = null!;
    private Grid _extPopupLayer = null!;
    private ExtensionPage? _extPopup;
    private ExtensionPage? _extSide;
    /// <summary>Окна расширений из chrome.windows.create(type: popup/panel) — и профиля, и инкогнито, — по своим номерам окна для расширений.</summary>
    private readonly Dictionary<int, ExtensionWindow> _extWindows = new();
    private static int _extWindowSeq = 2_000_000;
    private ExtensionBridge? _extBridge;
    private int _homeEngine;
    /// <summary>Страницы расширений (попап, боковая панель): окно движка и номер окна MyBrowser, откуда её открыли. Чья страница — у неё самой.</summary>
    private readonly Dictionary<ExtensionPage, (int Engine, int Vw)> _extPages = new();
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _extUpdateTimer;
    private bool _extActive;
    private string? _lastPopupClosedExt;
    private DateTime _lastPopupClosedUtc;
    private Dictionary<string, (Grid B, ExtensionEntry E, double Size, double Spacing)> _pinnedButtons = new();

    /// <summary>Номер окна браузера для расширений (chrome.windows).</summary>
    private const int ExtVw = 1000001;

    // ───────────────────────────── кнопки у строки адреса ─────────────────────────────

    /// <summary>Закреплённые расширения и кнопка менеджера — в панели навигации после строки адреса (колонка 5; перевод — 4, загрузки — 6).</summary>
    private void BuildExtensionsBar(Grid bar)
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
    }

    /// <summary>Слои над страницей: список расширений и подложка попапа расширения (щелчок мимо попапа закрывает его).</summary>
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
            // Список расширений один на программу; окна вопросов, вкладки и попапы — у того окна, с которым сейчас работают.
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
                // Ушли в другую программу (Alt+Tab) — менеджер закрывается; окно выбора папки или файла из него — нет.
                if (!ExtensionsHub.Picking && !_dialogs.IsOpen) _extPanel.Hide();
            }
        };
        // Окно тащат или растягивают — расширениям новое место уходит, когда оно остановилось, а не на каждый пиксель.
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

    /// <summary>Чьи расширения сейчас у строки адреса.</summary>
    private TabContext? _barOf;

    /// <summary>Кнопки расширений — для открытой страницы: у инкогнито — только разрешённых, а в приватном режиме и у другого профиля — никаких.</summary>
    private void ShowExtensionButtons()
    {
        _extManagerButton.Visibility = _pinnedPanel.Visibility = ActiveOther != null || ActiveIncognito is { HasExtensions: false } ? Visibility.Collapsed : Visibility.Visible;
        if (_barOf != null && _barOf != ActiveContext) RenderExtensionsBar();
    }

    /// <summary>Закреплённые расширения (до 10) и значок кнопки менеджера. Кнопки, что уже есть, только обновляются: панель не мигает.</summary>
    private void RenderExtensionsBar()
    {
        var size = _ui.AddressBarIconSize;
        _extManagerImage.Source = ExtensionsHub.ManagerIcon(_ui.ExtButtonIcon, _ui.ExtButtonCustomIcon);
        _extManagerImage.Width = _extManagerImage.Height = size + 2;
        _extManagerButton.Width = Math.Max(32, size + 16);
        _extManagerButton.Height = Math.Max(30, size + 14);
        _barOf = ActiveContext;
        ShowExtensionButtons();
        if (Session.Profile == null)
        {
            _pinnedPanel.Children.Clear();
            _pinnedButtons.Clear();
            return;
        }
        var spacing = _ui.AddressBarIconSpacing;
        var keep = new Dictionary<string, (Grid B, ExtensionEntry E, double Size, double Spacing)>();
        var buttons = new List<Grid>();
        foreach (var id in ExtensionsHub.Pinned.ToList())
        {
            if (ExtensionLibrary.Find(id) is not { } e || ExtensionsHub.IsHidden(id) || !ExtensionsHub.WorksIn(id, ActiveContext) || keep.ContainsKey(id)) continue;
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
        /// <summary>Подпись значка для открытой вкладки (action.setTitle) или имя расширения.</summary>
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
            // Отпустили после перетаскивания над самой кнопкой — это не щелчок. Флаг сбрасывает обработчик отпускания ниже
            // (он срабатывает после этого), иначе после перетаскивания за пределы кнопки следующий щелчок пропадал.
            if (_extDragged) return;
            ClickExtension(e.Id, b!);
        });
        b.Margin = new Thickness(0, 0, _ui.AddressBarIconSpacing, 0);
        b.Tag = e.Id;
        b.RightTapped += (_, ev) => { ev.Handled = true; PinnedMenu(e, b); };
        // Перетаскивание: потянули кнопку дальше 6 px — она встаёт на новое место среди закреплённых.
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
            ExtensionsHub.MovePin(e.Id, index);
        }), true);
        // Подсказка вешается один раз: текст берётся из состояния, которое обновляет UpdatePinnedButton.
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

    /// <summary>Значок, бейдж и подпись кнопки — для открытой вкладки (action.* бывают свои у вкладки).</summary>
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

    /// <summary>Открытая вкладка для пунктов меню расширений: среда, которой она видна, окно движка и адрес страницы.</summary>
    internal (ExtensionRuntime? Runtime, int? Window, string? Url) ActiveTabForExtensions()
    {
        string? url = null;
        try { url = CurrentView?.CoreWebView2?.Source; } catch { /* страница закрывается */ }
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
        items.Add(new(L.T("common.unpin"), false, () => ExtensionsHub.TogglePin(e.Id)));
        items.Add(new(L.T("common.turn_off"), false, () => _ = ExtensionsHub.SetEnabledAsync(e.Id, false)));
        items.Add(IncognitoItem(e));
        items.Add(new(L.T("extensions.about_menu"), false, () => _ = ShowInfoAsync(e)));
        items.Add(new(L.T("common.delete_ellipsis"), false, () => _ = ExtensionsHub.AskRemoveAsync(e)));
        var menu = Look.Menu(items);
        menu.Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft;
        menu.ShowAt(button);
    }

    /// <summary>Галочка «Разрешить в режиме инкогнито» в меню расширения; поставили — рассказать, что это значит и когда заработает.</summary>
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
        var action = await _dialogs.ExtensionInfo(e);
        if (action == "store") OpenUrl(ExtensionLibrary.StoreUrl(e.Id));
        else if (action == "options") OpenExtensionOptions(e.Id);
    }

    // ───────────────────────────── попапы, настройки, боковые панели ─────────────────────────────

    /// <summary>Щелчок по значку расширения: попап, боковая панель или action.onClicked.</summary>
    private void ClickExtension(string id, FrameworkElement anchor)
    {
        if (ActiveContext.Extensions is not { } rt)
        {
            _clickWhenReady = (id, this); // расширения ещё запускаются — сработает, когда будут готовы
            return;
        }
        var tw = ActiveEngineWindow();
        if (rt.PopupUrl(id, tw) is { } url) ShowExtensionPopup(id, url, anchor);
        else rt.ClickAction(id, tw, null);
    }

    /// <summary>Значок, по которому щёлкнули раньше, чем запустились расширения.</summary>
    private static (string Id, MainWindow Window)? _clickWhenReady;

    internal static void RunWaitingClick()
    {
        if (_clickWhenReady is not { } click) return;
        _clickWhenReady = null;
        var w = click.Window;
        if (w.Shown && w._pinnedPanel.Children.OfType<Grid>().FirstOrDefault(b => (string?)b.Tag == click.Id) is { } button) w.ClickExtension(click.Id, button);
    }

    /// <summary>Попап расширения у его кнопки (или у кнопки менеджера, если расширение не закреплено).</summary>
    /// <param name="owner">Чьё расширение просит; null — человек, в менеджере: для открытой страницы.</param>
    internal void OpenExtensionPopup(string id, TabContext? owner = null)
    {
        if (ActiveContext.Extensions is not { } rt) return;
        if (owner != null && owner != ActiveContext) return; // расширение просит свой попап, а на экране — страница, о которой оно не знает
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
        // Попап этого расширения уже открыт (или только что закрылся от этого же щелчка) — щелчок его закрывает.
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
            // Под значком; не помещается — над ним (если там есть место); иначе прижат к низу страницы.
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

    /// <summary>Страница расширения для chrome.tabs: её окно движка принадлежит окну <paramref name="owner"/> (по умолчанию — этому).</summary>
    private void TrackPage(ExtensionPage page, int? owner = null)
    {
        page.EngineWindow += w => { _extPages[page] = (w, owner ?? _vw); page.Context.Extensions?.StateChanged(); };
        page.OpenInTab += url =>
        {
            if (page.Context.IsClosed) return;
            var host = owner == null || !page.Context.IsIncognito ? this : HostFor(page.Context) ?? this; // отдельные окна расширений держит основное окно
            host.OpenTab(url, page.Context, activate: true, after: host._active);
        };
        page.OpenApp += (url, byUser) => OpenAppLink(url, "chrome-extension://" + page.ExtensionId, byUser, page.Context);
        page.Closed += () =>
        {
            _extPages.Remove(page);
            page.Context.Extensions?.StateChanged();
        };
    }

    /// <summary>Страница настроек расширения — вкладкой браузера, с адресом chrome-extension://… в строке адреса.</summary>
    /// <param name="owner">В чьей вкладке: у инкогнито — настройки копии, работающей в этой сессии; null — для открытой страницы.</param>
    internal void OpenExtensionOptions(string id, TabContext? owner = null)
    {
        owner ??= ActiveContext;
        if (owner.Other != null || owner.IsIncognito && !ExtensionsHub.WorksIn(id, owner))
        {
            // В инкогнито и у страницы другого профиля его нет — настройки в профиле, а его страницы живут в обычных окнах.
            Focused?.OpenExtensionOptions(id, TabContext.Open);
            return;
        }
        if (ExtensionLibrary.Find(id) is not { } e) return;
        var info = ExtensionLibrary.Info(e);
        if (info.OptionsPage is not { Length: > 0 } page || !ExtensionsHub.IsEnabled(id)) return;
        var url = $"chrome-extension://{id}/{page.TrimStart('/')}";
        BringToFront();
        // Настройки расширения — всегда отдельной вкладкой с её адресом (уже открыты — переходим на неё).
        if (_strip.Tabs.FirstOrDefault(t => t.Context == owner && string.Equals(t.Url, url, StringComparison.OrdinalIgnoreCase)) is { } opened) { Activate(opened); return; }
        OpenTab(url, owner, activate: true);
    }

    private void OpenExtensionSidePanel(string id, string url, TabContext owner)
    {
        if (_extSide is { } open && open.ExtensionId == id && open.Context == owner) return;
        _extSide?.Close();
        var page = new ExtensionPage(ExtensionPageKind.SidePanel, id, owner)
        {
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Stretch, Margin = new Thickness(0, 4, 12, 12),
        };
        page.Width = Math.Clamp(_ui.ExtSidePanelWidth, ExtensionPage.SideMinWidth, Math.Max(ExtensionPage.SideMinWidth, Root.ActualWidth - 120));
        page.WidthChosen += w => { _ui.ExtSidePanelWidth = w; Session.SaveSoon(); };
        Grid.SetRow(page, 3);
        Grid.SetColumn(page, 1);
        _extSide = page;
        TrackPage(page);
        page.Closed += () =>
        {
            Root.Children.Remove(page);
            if (_extSide == page) _extSide = null;
        };
        Root.Children.Add(page);
        _ = page.StartAsync(url);
    }

    // ───────────────────────────── вкладки для chrome.tabs ─────────────────────────────

    /// <summary>Среды расширений, которым видно это окно: профиля — обычное, инкогнито — то, где есть страницы сессии.</summary>
    private IEnumerable<ExtensionRuntime> Runtimes()
    {
        if (!IsIncognito && ExtensionsHub.Runtime is { } own) yield return own;
        if (IncognitoSession.Current is { Extensions: { } rt } session && Sees(session)) yield return rt;
    }

    /// <summary>В окне бывают страницы этого владельца: для его расширений оно — окно браузера.</summary>
    private bool Sees(TabContext owner) =>
        !_closed && (owner.IsIncognito ? _incognito == owner || _strip.Tabs.Any(t => t.Context == owner) : !IsIncognito);

    /// <summary>Окна или вкладки изменились, а чьи — сразу не сказать.</summary>
    private static void ExtStateChanged()
    {
        ExtensionsHub.Runtime?.StateChanged();
        IncognitoSession.Current?.Extensions?.StateChanged();
    }

    /// <summary>Сессия инкогнито кончилась: её страницы расширений закрываются.</summary>
    internal static void CloseExtensionPages(TabContext context)
    {
        foreach (var w in All.ToList())
        {
            if (w._extPopup?.Context == context) w._extPopup.Close();
            if (w._extSide?.Context == context) w._extSide.Close();
            foreach (var win in w._extWindows.Values.Where(x => x.Page.Context == context).ToList()) win.Close();
        }
    }

    internal static DialogHost? DialogsFor(TabContext context) => HostFor(context)?._dialogs;
    internal static void RevealFor(TabContext context) => HostFor(context)?.RevealForDialog();

    /// <summary>Регистрирует страницу как «вкладку» для chrome.tabs (по окну движка); tab == null — стартовая страница.</summary>
    private async Task RegisterExtHostAsync(CoreWebView2 cw, BrowserTab? tab)
    {
        // Страницу видят расширения только её владельца: номера окон у движков могут совпасть.
        var owner = tab?.Context ?? WindowContext;
        if (!owner.HasExtensions) return;
        try
        {
            if (await ExtensionRuntime.WindowIdAsync(cw) is not { } w) return;
            if (tab != null) tab.EngineWindow = w;
            else _homeEngine = w;
            // Открытая вкладка получила номер окна движка только сейчас: при её открытии (ExtActivated) сообщить расширениям было нечего.
            if (tab == null ? _active == null : Host(tab)._active == tab) owner.Extensions?.TabActivated(w);
            else owner.Extensions?.StateChanged();
        }
        catch { /* страницу уже закрыли */ }
    }

    /// <summary>
    /// Страницы приложений (попап, отдельное окно) — тоже «вкладки» для расширений (WPF: RegisterExtHostAsync у PinnedSite):
    /// пункты расширений в меню приложения («Перевести», «Сохранить») приходят с вкладкой, и расширение может с ней работать.
    /// Окно браузера для chrome.windows у них — основное, открытыми они не считаются. Приложение → окно движка его страницы.
    /// </summary>
    private static readonly Dictionary<Site, int> ExtApps = new();

    private static int ExtAppWindow(Site site) => ExtApps.TryGetValue(site, out var w) ? w : 0;

    private async Task RegisterExtAppAsync(Site site, CoreWebView2 cw)
    {
        if (!site.Context.IsOpenProfile) return; // номера окон у движков совпадают (RegisterExtHostAsync)
        try
        {
            if (await ExtensionRuntime.WindowIdAsync(cw) is not { } w || site.View?.CoreWebView2 != cw) return;
            ExtApps[site] = w;
            ExtensionsHub.Runtime?.StateChanged();
        }
        catch { /* страницу уже закрыли */ }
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
        ExtensionsHub.TabClosed(tab.Context.Extensions, tab.EngineWindow); // значки и бейджи, выставленные для этой вкладки, больше не нужны
        tab.Context.Extensions?.StateChanged();
    }

    /// <summary>Открытую вкладку закрывают: tabs.onActivated уйдёт после её закрытия (как в Chrome), см. CloseTab.</summary>
    private bool _closingTab;

    /// <summary>Сменилась открытая страница окна: расширениям — tabs.onActivated, кнопкам — значки этой вкладки.</summary>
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

    /// <summary>Подключение страницы (вкладки или стартовой) к расширениям: Chrome Web Store, меню расширений, номер окна движка.</summary>
    private void AttachExtensions(PageView view, BrowserTab? tab)
    {
        if (!view.Context.HasExtensions) return;
        var cw = view.CoreWebView2;
        if (view.Context.IsOpenProfile) // установка из магазина — только в открытом профиле
        {
            AttachStore(cw);
            cw.WebMessageReceived += (_, e) =>
            {
                string? m = null;
                try { m = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
                if (m != null) HandleStoreMessage(cw, e.Source, m);
            };
        }
        AttachExtensionMenu(cw, view.Context, () => tab != null ? tab.EngineWindow : _homeEngine);
        _ = RegisterExtHostAsync(cw, tab);
    }

    /// <summary>Пункты расширений в контекстном меню страницы (в том числе страницы приложения).</summary>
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

    // ───────────────────────────── движок расширений профиля ─────────────────────────────

    /// <summary>Запуск движка расширений профиля: скрытая страница-мост и сверка с библиотекой.</summary>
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
            catch { /* версия по умолчанию */ }
            await ExtensionsHub.RefreshDevAsync(); // правки в папках dev-расширений, пока программа была закрыта (диск — в фоне)
            // Программа обновилась — свежий мост в копиях расширений (инкогнито могло открыться раньше и взять прежние).
            if (await Task.Run(ExtensionLibrary.UpgradeShims)) _ = IncognitoSession.RefreshExtensionsAsync();
            if (context.IsClosed || Session.Data != data) return;
            var bridge = new ExtensionBridge();
            _extBridge = bridge;
            var cw = await context.Engine.TrackAsync(() => bridge.StartAsync(env));
            OpenTrace.Step("расширения: мост подключён");
            if (context.IsClosed || _extBridge != bridge) { bridge.Shutdown(); return; } // профиль уже закрыли
            var rt = new ExtensionRuntime(cw, new ExtUi(this, context), data.Extensions, Session.SaveSoon) { Paused = data.ExtensionsPaused };
            ExtensionsHub.ProfileId = profile.Id;
            ExtensionsHub.Pinned = data.PinnedExtensions;
            ExtensionsHub.Runtime = rt;
            await rt.StartAsync();
            OpenTrace.Step("расширения: готовы");
            if (context.IsClosed) return;
            RunWaitingClick();
            ExtensionsHub.WatchUnpacked();
            ExtensionsHub.RaiseChanged();
            StartExtensionUpdates();
        }
        catch (OperationCanceledException) { /* профиль закрыли раньше, чем подготовился движок */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void StopExtensions()
    {
        _extPanel?.Hide();
        _extPopup?.Close();
        _extSide?.Close();
        foreach (var win in _extWindows.Values.Where(x => !x.Page.Context.IsIncognito).ToList()) win.Close();
        ExtensionsHub.Runtime?.Dispose();
        ExtensionsHub.Runtime = null;
        _clickWhenReady = null;
        _extBridge?.Shutdown();
        _extBridge = null;
        foreach (var page in _extPages.Keys.Where(x => !x.Context.IsIncognito).ToList()) _extPages.Remove(page);
        if (_isPrimary) ExtApps.Clear();
        _homeEngine = 0;
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Автообновление из Chrome Web Store: через 2 минуты после запуска, затем раз в 6 часов.</summary>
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

    // ───────────────────────────── для движка расширений (IExtensionUi) ─────────────────────────────

    /// <summary>Окна браузера для расширений сессии инкогнито.</summary>
    internal static IExtensionUi ExtensionUiFor(TabContext owner) => new ExtUi(Primary!, owner);

    /// <summary>Окна браузера глазами расширений одного владельца: в них только его страницы. Чужих — ни в списках, ни в номерах, ни в действиях.</summary>
    /// <param name="w">Основное окно: оно живёт всю программу и держит отдельные окна расширений.</param>
    private sealed class ExtUi(MainWindow w, TabContext owner) : IExtensionUi
    {
        private static IEnumerable<BrowserTab> TabsOf(MainWindow win, TabContext owner) => win._strip.Tabs.Where(t => t.Context == owner && !t.IsSettings);

        /// <summary>Окно, с которым работают: у инкогнито — то, где есть его страницы.</summary>
        private MainWindow Current => owner.IsClosed ? throw new InvalidOperationException("No window.") : HostFor(owner) ?? w;

        /// <summary>Окно браузера, к которому обращается расширение: по номеру окна, иначе то, с которым работают.</summary>
        private MainWindow Target(int? vw) => WindowByVw(vw) ?? Current;

        private MainWindow? WindowByVw(int? vw) => vw == null ? null : All.FirstOrDefault(x => x._vw == vw && x.Sees(owner));

        /// <summary>Окно, в котором вкладка с этим окном движка.</summary>
        private (MainWindow Window, BrowserTab Tab)? FindTab(int engineWindow)
        {
            foreach (var win in All)
                if (TabsOf(win, owner).FirstOrDefault(t => t.EngineWindow == engineWindow && !t.Removed) is { } tab) return (win, tab);
            return null;
        }

        private IEnumerable<PageWindow> Pages => PageWindow.All.Where(x => x.View.Context == owner && !x.IsPicture && x.EngineWindow != 0);

        /// <summary>Отдельные окна расширений.</summary>
        private IEnumerable<KeyValuePair<int, ExtensionWindow>> OwnWindows => w._extWindows.Where(x => x.Value.Page.Context == owner);

        private ExtensionWindow? OwnWindow(int vw) => OwnWindows.FirstOrDefault(x => x.Key == vw).Value;

        /// <summary>Отдельное окно расширения, страница которого — с этим окном движка.</summary>
        private ExtensionWindow? ExtWindowOf(int engineWindow) =>
            w._extPages.FirstOrDefault(x => x.Key.Context == owner && x.Value.Engine == engineWindow) is { Key: not null } page ? OwnWindow(page.Value.Vw) : null;

        public ExtensionTabsState BuildState(int bridgeWindow)
        {
            var st = new ExtensionTabsState { Incognito = owner.IsIncognito };
            // Все окна браузера: у каждого свой номер для chrome.windows, вкладки нумеруются внутри окна.
            foreach (var win in All)
            {
                // Основное окно при выходе уже закрыто, но из списка не уходит: AppWindow у него больше нет.
                if (!win.Sees(owner) || win.AppWindow == null) continue;
                // Настройки, страницы других владельцев и ещё не открытые расширению не видны: пропуск в номерах выдал бы, что они есть.
                var n = 0;
                foreach (var t in TabsOf(win, owner))
                    if (t.EngineWindow > 0 && t.EngineWindow != bridgeWindow) st.Tabs[t.EngineWindow] = (win._vw, t == win._active, n++);
                if (win.WindowContext == owner && win._homeEngine > 0 && win._homeEngine != bridgeWindow) st.Tabs[win._homeEngine] = (win._vw, win._active == null, n++);
                // Страницы приложений — за вкладками основного окна.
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
                    // Страница в отдельном окне расширения — вкладка этого окна, как в Chrome: расширение находит её через
                    // tabs.query и закрывает (Bitwarden — окно разблокировки после ввода ПИН-кода).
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
            if (IsSettingsLink(url)) { win.OpenSettingsLink(url); return 0; } // адрес настроек — наши настройки, а не страница движка
            if (AppLinks.Is(url)) { win.OpenAppLink(url, "chrome-extension://", byUser: false, owner); return 0; } // какое расширение — здесь не известно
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
        /// chrome.windows.create: «popup»/«panel» — отдельное маленькое окно расширения заданного размера без строки адреса;
        /// обычное — новое окно браузера с этими вкладками.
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
                    // Окно браузера могло стать активным раньше, чем это закрылось: расширения узнали бы о прежнем состоянии.
                    if (All.FirstOrDefault(x => x._extActive && x.Sees(owner)) is { } now) owner.Extensions?.WindowFocused(now._vw);
                    else owner.Extensions?.StateChanged();
                };
                win.Start(url, focused);
                return vw;
            }
            if (OpenWindow(target, urls, focused, incognito: owner.IsIncognito) is { } opened)
            {
                if (opened._strip.Tabs.FirstOrDefault()?.Loaded is { } loading) await loading;
                return opened._vw;
            }
            // Новое окно открыть нельзя (профиль меняется) — вкладки в окне, с которым работают.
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
            else if (WindowByVw(vw) is { _isPrimary: false } browser) // основное окно расширение не закрывает
            {
                // Чужих вкладок расширение не видит, и закрыть их вместе с окном не может: уходят только свои.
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
            // Снимок — только своей страницы: страниц других владельцев расширение не видит.
            var cw = (Current.CurrentView as PageView is { } page && page.Context == owner ? page.CoreWebView2 : null) ?? throw new InvalidOperationException("Нет открытой страницы.");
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

        // «Сохранить как…»: окно выбора места, как у загрузок страниц (WPF: SaveFileDialog). Окно — в потоке интерфейса.
        public Task<string?> ChooseSavePathAsync(string suggestedName)
        {
            var name = string.Concat((suggestedName.Length > 0 ? suggestedName : "download").Split(System.IO.Path.GetInvalidFileNameChars()));
            var done = new TaskCompletionSource<string?>();
            if (!w.DispatcherQueue.TryEnqueue(async () =>
                {
                    try { done.TrySetResult(await Downloads.PickPathAsync(name, owner.IsIncognito ? Current._hwnd : 0)); }
                    catch (Exception ex) { Journal.Log(ex); done.TrySetResult(null); }
                }))
                done.TrySetResult(null);
            return done.Task;
        }

        /// <summary>Файл, скачанный расширением, — в менеджер загрузок (как любой другой).</summary>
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
            };
            w._notifier.ShowToast(record, e != null ? ExtensionsHub.Icon(e) : null, click);
        }

        public void CloseNotification(string extId, string id) { /* окно уведомления уходит само */ }

        public void ActionChanged(string extId) => ExtensionsHub.RaiseAction(extId);

        public BookmarkStore Bookmarks => Session.Profile != null ? Session.Bookmarks : throw new InvalidOperationException("No profile.");

        public void BookmarkCreated(string url) { /* значок новой закладки подбирает панель закладок при показе */ }
    }
}

/// <summary>
/// Скрытое окно со страницей-мостом расширений (https://mybrowser-bridge.internal). Живёт, пока открыт профиль:
/// спрятано средствами DWM (работает, но не видно и не ловит мышь), не берёт фокус и не появляется в Alt+Tab.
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
        try { _view.Close(); } catch { /* уже */ }
        try { Close(); } catch { /* уже */ }
    }
}
