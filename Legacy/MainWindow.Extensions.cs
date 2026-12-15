using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Расширения в окнах браузера: движок расширений профиля (ExtensionRuntime и его скрытая страница-мост),
/// закреплённые расширения и кнопка менеджера справа от строки адреса, попапы, страницы настроек и боковые
/// панели расширений, установка из Chrome Web Store. Сами расширения — в папке Extensions.
/// </summary>
public partial class MainWindow
{
    /// <summary>Расширения в открытом профиле: включено ли, какая копия загружена (из данных профиля).</summary>
    private static Dictionary<string, ExtensionProfileState> _extStates = new();
    /// <summary>Закреплённые расширения открытого профиля, по порядку.</summary>
    private static List<string> _pinnedExt = new();
    private static Window? _extBridgeWindow;
    /// <summary>Окно движка → страница (вкладка, стартовая, приложение): так chrome.tabs видит вкладки MyBrowser.</summary>
    private static readonly Dictionary<int, PageHost> _extHosts = new();
    /// <summary>Окно движка страницы расширения (попап, настройки) → окно браузера, из которого её открыли.</summary>
    private static readonly Dictionary<int, int> _extPopups = new();
    /// <summary>Окна-«попапы» chrome.windows.create(type: popup): номер окна для расширения → окно.</summary>
    private static readonly Dictionary<int, ExtensionPageWindow> _extPopupWindows = new();
    private static readonly List<ExtensionPageWindow> _extPages = new();
    private static int _extVwSeq = 1000000;
    private static int _extFakeSeq = 2000000;
    private static MainWindow? _lastActiveWindow;
    private static ExtUi? _extUi;
    private static DispatcherTimer? _extUpdateTimer;

    /// <summary>Номер этого окна для расширений (chrome.windows).</summary>
    private readonly int _extVw = Interlocked.Increment(ref _extVwSeq);

    private static MainWindow FocusedWindow() =>
        AllWindows.FirstOrDefault(w => w.IsActive)
        ?? (_lastActiveWindow is { } l && AllWindows.Contains(l) && l.IsVisible ? l : null)
        ?? AllWindows.FirstOrDefault(w => w.IsVisible)
        ?? _primaryWindow!;

    private static MainWindow? WindowByVw(int? vw) => vw == null ? null : AllWindows.FirstOrDefault(w => w._extVw == vw);

    // ───────────────────────────── окно: кнопки у строки адреса ─────────────────────────────

    private void InitExtensions()
    {
        Action changed = () => Dispatcher.BeginInvoke(RenderExtensionsBar);
        Action<string> action = id => Dispatcher.BeginInvoke(() => UpdatePinnedButton(id));
        ExtensionsHub.Changed += changed;
        ExtensionsHub.ActionChanged += action;
        Closed += (_, _) =>
        {
            ExtensionsHub.Changed -= changed;
            ExtensionsHub.ActionChanged -= action;
            ExtensionsHub.Runtime?.StateChanged();
        };
        Activated += (_, _) =>
        {
            _lastActiveWindow = this;
            ExtensionsHub.Runtime?.WindowFocused(_extVw);
        };
        // Окно тащат — расширениям новое место уходит, когда оно остановилось (300 мс), а не на каждый пиксель.
        var moved = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        moved.Tick += (_, _) => { moved.Stop(); ExtensionsHub.Runtime?.StateChanged(); };
        LocationChanged += (_, _) => { moved.Stop(); moved.Start(); };
        Closed += (_, _) => moved.Stop();
        PinnedExtPanel.AllowDrop = true;
        PinnedExtPanel.DragOver += PinnedExt_DragOver;
        PinnedExtPanel.Drop += PinnedExt_Drop;

        if (_isPrimary)
        {
            ExtensionsHub.Ui = () => _ui;
            ExtensionsHub.SaveUi = RequestSave;
            ExtensionsHub.Save = RequestSave;
            ExtensionsHub.OpenUrl = url =>
            {
                var w = FocusedWindow();
                if (!w.IsVisible) w.ShowThisWindow();
                w.OpenUrlInNewTab(url);
            };
            ExtensionsHub.OpenExtensionPopup = (id, _) => FocusedWindow().OpenExtensionPopup(id);
            ExtensionsHub.OpenOptions = OpenExtensionOptions;
            ExtensionsHub.ActiveWindow = () => FocusedWindow();
        }
        RenderExtensionsBar();
    }

    private void ExtManager_Click(object sender, RoutedEventArgs e) => ExtensionsManagerPopup.Toggle(ExtManagerButton, this);

    /// <summary>Закреплённые расширения (до 10) и значок кнопки менеджера.</summary>
    private void RenderExtensionsBar()
    {
        ExtManagerIcon.Source = ExtensionsHub.ManagerIcon(_ui.ExtButtonIcon, _ui.ExtButtonCustomIcon);
        var size = _ui.AddressBarIconSize;
        ExtManagerIcon.Width = ExtManagerIcon.Height = size + 2;
        ExtManagerButton.Width = Math.Max(32, size + 16);
        ExtManagerButton.Height = Math.Max(30, size + 14);
        ExtManagerButton.Margin = new Thickness(0);
        ApplyDownloadButtonSize();
        if (ExtensionsHub.Runtime == null)
        {
            PinnedExtPanel.Children.Clear();
            _pinnedButtons.Clear();
            return;
        }
        // Кнопки, которые уже есть (то же расширение, тот же размер), остаются — только обновляются: панель не мигает.
        var spacing = _ui.AddressBarIconSpacing;
        var keep = new Dictionary<string, (Button B, ExtensionEntry E, double Size, double Spacing)>();
        var buttons = new List<Button>();
        foreach (var id in _pinnedExt.ToList())
        {
            if (ExtensionLibrary.Find(id) is not { } e || ExtensionsHub.Runtime.IsHidden(id) || !ExtensionsHub.IsEnabled(id) || keep.ContainsKey(id)) continue;
            if (_pinnedButtons.TryGetValue(id, out var c) && c.E == e && c.Size == size && c.Spacing == spacing)
                UpdatePinnedButton(c.B, e);
            else c = (PinnedButton(e), e, size, spacing);
            keep[id] = c;
            buttons.Add(c.B);
        }
        _pinnedButtons = keep;
        if (PinnedExtPanel.Children.OfType<Button>().SequenceEqual(buttons) && PinnedExtPanel.Children.Count == buttons.Count) return;
        PinnedExtPanel.Children.Clear();
        foreach (var b in buttons) PinnedExtPanel.Children.Add(b);
    }

    /// <summary>Кнопки закреплённых расширений этого окна: id → кнопка и с чем она построена.</summary>
    private Dictionary<string, (Button B, ExtensionEntry E, double Size, double Spacing)> _pinnedButtons = new();

    private Button PinnedButton(ExtensionEntry e)
    {
        var size = _ui.AddressBarIconSize;
        var img = new Image { Width = size, Height = size };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        var badgeText = new TextBlock { FontSize = 9, FontWeight = FontWeights.SemiBold, Foreground = Brushes.White, FontFamily = new FontFamily("Segoe UI") };
        var badge = new Border
        {
            CornerRadius = new CornerRadius(3), Padding = new Thickness(2, 0, 2, 0), MinWidth = 12, Height = 12,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(0, 0, -5, -4),
            Child = badgeText, Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        };
        badgeText.HorizontalAlignment = HorizontalAlignment.Center;
        var grid = new Grid { Width = size, Height = size };
        grid.Children.Add(img);
        grid.Children.Add(badge);
        var b = new Button { Style = (Style)FindResource("IconButton"), Width = Math.Max(30, size + 14), Height = Math.Max(30, size + 14), Content = grid, Tag = e.Id, Margin = new Thickness(0, 0, _ui.AddressBarIconSpacing, 0) };
        b.Click += (_, _) =>
        {
            if (_extDragged) { _extDragged = false; return; }
            ClickExtension(e.Id, b);
        };
        b.MouseRightButtonUp += (_, ev) => { ev.Handled = true; PinnedMenu(e, b); };
        b.PreviewMouseLeftButtonDown += (_, ev) => { _extDragStart = ev.GetPosition(PinnedExtPanel); _extDragId = e.Id; _extDragged = false; };
        b.PreviewMouseMove += (_, ev) =>
        {
            if (ev.LeftButton != MouseButtonState.Pressed || _extDragId != e.Id) return;
            var p = ev.GetPosition(PinnedExtPanel);
            if (Math.Abs(p.X - _extDragStart.X) < 6 && Math.Abs(p.Y - _extDragStart.Y) < 6) return;
            _extDragged = true;
            _extDragId = null;
            b.Opacity = 0.4;
            try { DragDrop.DoDragDrop(b, new DataObject("mybrowser-ext", e.Id), DragDropEffects.Move); }
            finally { b.Opacity = 1; }
        };
        UpdatePinnedButton(b, e);
        return b;
    }

    private Point _extDragStart;
    private string? _extDragId;
    private bool _extDragged;

    private void PinnedExt_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent("mybrowser-ext") ? DragDropEffects.Move : DragDropEffects.None;
        e.Handled = true;
    }

    private void PinnedExt_Drop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData("mybrowser-ext") is not string id) return;
        var x = e.GetPosition(PinnedExtPanel).X;
        var buttons = PinnedExtPanel.Children.OfType<Button>().ToList();
        var order = new List<string>();
        foreach (var b in buttons)
        {
            var other = (string)b.Tag;
            if (other == id) continue;
            if (b.TranslatePoint(new Point(b.ActualWidth / 2, 0), PinnedExtPanel).X < x) order.Add(other);
        }
        var index = order.Count;
        order.AddRange(buttons.Select(b => (string)b.Tag).Where(t => t != id && !order.Contains(t)));
        order.Insert(index, id);
        // Закреплённые, но сейчас не видные (выключенные), остаются в конце.
        var rest = _pinnedExt.Where(p => !order.Contains(p)).ToList();
        _pinnedExt.Clear();
        _pinnedExt.AddRange(order.Concat(rest));
        SaveProfile();
        ExtensionsHub.RaiseChanged();
        e.Handled = true;
    }

    private void UpdatePinnedButton(string id)
    {
        foreach (var b in PinnedExtPanel.Children.OfType<Button>())
            if ((string)b.Tag == id && ExtensionLibrary.Find(id) is { } e) UpdatePinnedButton(b, e);
    }

    /// <summary>Значок, бейдж и подпись кнопки — для открытой вкладки этого окна (action.* бывают свои у вкладки).</summary>
    private void UpdatePinnedButton(Button b, ExtensionEntry e)
    {
        if (b.Content is not Grid { Children: [Image img, Border badge] } || badge.Child is not TextBlock badgeText) return;
        var tw = ActiveEngineWindow();
        img.Source = ExtensionsHub.ActionIcon(e, tw);
        var a = ExtensionsHub.Runtime?.Action(e.Id);
        var text = a?.Get(tw, p => p.BadgeText);
        if (string.IsNullOrEmpty(text)) badge.Visibility = Visibility.Collapsed;
        else
        {
            badge.Visibility = Visibility.Visible;
            badgeText.Text = text.Length > 4 ? text[..4] : text;
            badge.Background = BrushOf(a!.Get(tw, p => p.BadgeColor), Color.FromRgb(0xD9, 0x30, 0x25));
            badgeText.Foreground = BrushOf(a.Get(tw, p => p.BadgeTextColor), Colors.White);
        }
        var title = a?.Get(tw, p => p.Title);
        b.ToolTip = string.IsNullOrEmpty(title) ? ExtensionsHub.DisplayName(e) : title;
        b.Opacity = a == null || a.IsEnabled(tw) ? 1 : 0.45;
    }

    private static Brush BrushOf(string? color, Color fallback)
    {
        if (color != null)
            try { return new SolidColorBrush((Color)ColorConverter.ConvertFromString(color)); }
            catch { /* имя цвета, которого WPF не знает */ }
        return new SolidColorBrush(fallback);
    }

    private int? ActiveEngineWindow() => _active is { EngineWindow: > 0 } h ? h.EngineWindow : null;

    /// <summary>Открытая вкладка для пунктов меню расширений: окно движка и адрес страницы.</summary>
    internal (int? Window, string? Url) ActiveTabForExtensions()
    {
        string? url = null;
        try { url = _active?.View?.CoreWebView2?.Source; } catch { /* страница закрывается */ }
        return (ActiveEngineWindow(), url);
    }

    private void PinnedMenu(ExtensionEntry e, Button b)
    {
        var menu = new ContextMenu { PlacementTarget = b, Placement = PlacementMode.Bottom };
        MenuItem Item(string header, Action click, bool enabled = true)
        {
            var m = new MenuItem { Header = header, IsEnabled = enabled };
            m.Click += (_, _) => click();
            menu.Items.Add(m);
            return m;
        }
        Item(ExtensionsHub.DisplayName(e), () => { }, false);
        menu.Items.Add(new Separator());
        // Пункты, которые расширение добавило в меню своего значка (chrome.contextMenus, contexts «action»).
        var (tw, url) = ActiveTabForExtensions();
        if (ExtensionMenus.AddActionItems(menu, e.Id, tw, url)) menu.Items.Add(new Separator());
        Item("Параметры", () => OpenExtensionOptions(e.Id), ExtensionsHub.HasOptions(e));
        Item("Открепить", () => ExtensionsHub.TogglePin(e.Id));
        Item("Выключить", () => _ = ExtensionsHub.SetEnabledAsync(e.Id, false));
        Item("О расширении", () => ExtensionInfoCard.Show(e, this));
        Item("Удалить…", () => _ = ExtensionsHub.AskRemoveAsync(e, this));
        menu.IsOpen = true;
    }

    // ───────────────────────────── попапы, настройки, боковые панели ─────────────────────────────

    private static string? _lastPopupClosedExt;
    private static DateTime _lastPopupClosedUtc;

    /// <summary>Щелчок по значку расширения: попап, боковая панель или action.onClicked.</summary>
    private void ClickExtension(string id, FrameworkElement anchor)
    {
        if (ExtensionsHub.Runtime is not { } rt) return;
        var tw = ActiveEngineWindow();
        if (rt.PopupUrl(id, tw) is { } url) ShowExtensionPopup(id, url, anchor);
        else rt.ClickAction(id, tw, null);
    }

    /// <summary>Попап расширения у его кнопки (или у кнопки менеджера, если расширение не закреплено).</summary>
    private void OpenExtensionPopup(string id)
    {
        if (ExtensionsHub.Runtime is not { } rt) return;
        if (!IsVisible) ShowThisWindow();
        var anchor = PinnedExtPanel.Children.OfType<Button>().FirstOrDefault(b => (string)b.Tag == id) as FrameworkElement ?? ExtManagerButton;
        var tw = ActiveEngineWindow();
        if (rt.PopupUrl(id, tw) is { } url) ShowExtensionPopup(id, url, anchor);
        else rt.ClickAction(id, tw, null);
    }

    private void ShowExtensionPopup(string id, string url, FrameworkElement anchor)
    {
        if (_env == null) return;
        // Попап этого расширения уже открыт (или только что закрылся от этого же щелчка) — щелчок его закрывает.
        if (_extPages.FirstOrDefault(p => p.Kind == ExtensionPageKind.Popup && p.ExtensionId == id) is { } open) { open.Close(); return; }
        if (_lastPopupClosedExt == id && DateTime.UtcNow - _lastPopupClosedUtc < TimeSpan.FromMilliseconds(350)) return;
        foreach (var p in _extPages.Where(p => p.Kind == ExtensionPageKind.Popup).ToList()) p.Close();
        var page = new ExtensionPageWindow(ExtensionPageKind.Popup, id, url, this, anchor, _env);
        TrackPage(page, _extVw);
        page.Closed += (_, _) => { _lastPopupClosedExt = id; _lastPopupClosedUtc = DateTime.UtcNow; };
        page.Show();
    }

    private void TrackPage(ExtensionPageWindow page, int ownerVw)
    {
        _extPages.Add(page);
        var engine = 0;
        page.EngineWindow += w => { engine = w; _extPopups[w] = ownerVw; ExtensionsHub.Runtime?.StateChanged(); };
        page.OpenInTab += url => { var w = WindowByVw(ownerVw) ?? FocusedWindow(); w.OpenUrlInNewTab(url); };
        page.Closed += (_, _) =>
        {
            _extPages.Remove(page);
            if (engine != 0) _extPopups.Remove(engine);
            ExtensionsHub.Runtime?.StateChanged();
        };
    }

    /// <summary>Страница настроек расширения — вкладкой браузера, с адресом chrome-extension://… в строке адреса.</summary>
    private static void OpenExtensionOptions(string id)
    {
        if (ExtensionLibrary.Find(id) is not { } e || _env == null) return;
        var info = ExtensionLibrary.Info(e);
        if (info.OptionsPage is not { Length: > 0 } page) return;
        if (!ExtensionsHub.IsEnabled(id)) return;
        var url = $"chrome-extension://{id}/{page.TrimStart('/')}";
        var w = FocusedWindow();
        if (!w.IsVisible) w.ShowThisWindow();
        // Настройки расширения — всегда отдельной вкладкой с её адресом (уже открыты — переходим на неё).
        if (w._tabs.FirstOrDefault(t => string.Equals(t.Url, url, StringComparison.OrdinalIgnoreCase)) is { } opened) { w.Activate(opened); return; }
        w.OpenUrlInNewTab(url);
    }

    private static void OpenExtensionSidePanel(string id, string url)
    {
        if (_env == null) return;
        var w = FocusedWindow();
        if (_extPages.FirstOrDefault(p => p.Kind == ExtensionPageKind.SidePanel && p.ExtensionId == id) is { } open) { open.Activate(); return; }
        var win = new ExtensionPageWindow(ExtensionPageKind.SidePanel, id, url, w, null, _env);
        w.TrackPage(win, w._extVw);
        win.Show();
    }

    // ───────────────────────────── движок расширений профиля ─────────────────────────────

    /// <summary>Регистрирует страницу как «вкладку» для chrome.tabs (по окну движка).</summary>
    private static async Task RegisterExtHostAsync(PageHost host)
    {
        try
        {
            var cw = host.View.CoreWebView2;
            if (cw == null || await ExtensionRuntime.WindowIdAsync(cw) is not { } w) return;
            host.EngineWindow = w;
            _extHosts[w] = host;
            ExtensionsHub.Runtime?.StateChanged();
        }
        catch { /* страницу уже закрыли */ }
    }

    private static void UnregisterExtHost(PageHost host)
    {
        if (host.EngineWindow != 0 && _extHosts.TryGetValue(host.EngineWindow, out var h) && h == host)
        {
            _extHosts.Remove(host.EngineWindow);
            ExtensionsHub.TabClosed(host.EngineWindow); // значки и бейджи, выставленные для этой вкладки, больше не нужны
        }
        ExtensionsHub.Runtime?.StateChanged();
    }

    /// <summary>Сменилась открытая страница окна: расширениям — tabs.onActivated, кнопкам — значки этой вкладки.</summary>
    private void ExtActivated()
    {
        if (ExtensionsHub.Runtime is { } rt)
        {
            if (_active is { EngineWindow: > 0 } h) rt.TabActivated(h.EngineWindow);
            else rt.StateChanged();
        }
        foreach (var b in PinnedExtPanel.Children.OfType<Button>())
            if (ExtensionLibrary.Find((string)b.Tag) is { } e) UpdatePinnedButton(b, e);
    }

    /// <summary>Запуск движка расширений профиля: скрытая страница-мост и сверка с библиотекой.</summary>
    private async Task StartExtensionsAsync()
    {
        if (_env is not { } env) return;
        try
        {
            var version = _env.BrowserVersionString.Split(' ')[0];
            if (version.Count(c => c == '.') == 3) ExtensionLibrary.ProdVersion = version;
        }
        catch { /* версия по умолчанию */ }
        try
        {
            await ExtensionsHub.RefreshDevAsync(); // правки в папках dev-расширений, пока программа была закрыта (диск — в фоне)
            await Task.Run(ExtensionLibrary.UpgradeShims); // программа обновилась — свежий мост в копиях расширений
            if (_env != env) return;
            var view = new WebView2();
            _extBridgeWindow = new Window
            {
                Title = "MyBrowser — расширения", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, ShowActivated = false, Focusable = false,
                Left = -32000, Top = -32000, Width = 400, Height = 300, Content = view,
            };
            // Одного места за экраном мало: после сна или смены мониторов Windows переносит такие окна на экран.
            // Поэтому окно ещё и спрятано средствами DWM (живёт и работает, но не видно и не ловит мышь),
            // не берёт фокус и не появляется в Alt+Tab.
            Native.Cloak(_extBridgeWindow, true);
            Native.MakeNoActivate(_extBridgeWindow);
            _extBridgeWindow.Show();
            var options = env.CreateCoreWebView2ControllerOptions();
            options.ProfileName = MainProfile;
            await view.EnsureCoreWebView2Async(env, options);
            if (_env != env || _extBridgeWindow == null) { view.Dispose(); return; } // профиль уже закрыли
            var rt = new ExtensionRuntime(view.CoreWebView2, _extUi ??= new ExtUi(), _extStates, RequestSave);
            ExtensionsHub.Runtime = rt;
            ExtensionsHub.Pinned = _pinnedExt;
            await rt.StartAsync();
            if (_env != env) return;
            ExtensionsHub.WatchUnpacked();
            ExtensionsHub.RaiseChanged();
            StartExtensionUpdates();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    private static void StopExtensions()
    {
        ExtensionsManagerPopup.CloseOpen();
        foreach (var p in _extPages.ToList()) p.Close();
        _extPages.Clear();
        ExtensionsHub.Runtime?.Dispose();
        ExtensionsHub.Runtime = null;
        if (_extBridgeWindow != null)
        {
            try { (_extBridgeWindow.Content as WebView2)?.Dispose(); } catch { /* уже */ }
            _extBridgeWindow.Close();
            _extBridgeWindow = null;
        }
        _extHosts.Clear();
        _extPopups.Clear();
        _extPopupWindows.Clear();
        ExtensionsHub.RaiseChanged();
    }

    /// <summary>Автообновление из Chrome Web Store: через 2 минуты после запуска, затем раз в 6 часов.</summary>
    private static void StartExtensionUpdates()
    {
        if (_extUpdateTimer != null) return;
        _extUpdateTimer = new DispatcherTimer { Interval = TimeSpan.FromMinutes(2) };
        _extUpdateTimer.Tick += async (_, _) =>
        {
            _extUpdateTimer.Interval = TimeSpan.FromHours(6);
            if (!_ui.ExtAutoUpdate || ExtensionsHub.Runtime == null) return;
            if (!ExtensionLibrary.Entries.Any(e => e.FromStore)) return;
            await ExtensionsHub.CheckUpdatesAsync();
        };
        _extUpdateTimer.Start();
    }

    // ───────────────────────────── Chrome Web Store ─────────────────────────────

    /// <summary>На странице расширения в Chrome Web Store — кнопка «Установить в MyBrowser».</summary>
    private const string StoreScript = """
        (() => {
          if (location.hostname !== 'chromewebstore.google.com' || window.top !== window || !window.chrome || !chrome.webview) return;
          let id = null, btn = null, state = '';
          function ensure() {
            if (btn || !document.body) return;
            btn = document.createElement('button');
            btn.style.cssText = 'position:fixed;right:24px;bottom:24px;z-index:2147483647;padding:12px 20px;border:0;border-radius:22px;' +
              'font:600 14px/1 "Segoe UI",Roboto,Arial,sans-serif;cursor:pointer;box-shadow:0 4px 16px rgba(0,0,0,.35);display:none;';
            btn.addEventListener('click', () => { if (id && state !== 'busy') { setState('busy'); chrome.webview.postMessage('extinstall|' + id); } });
            document.body.appendChild(btn);
          }
          function setState(s) {
            state = s; ensure(); if (!btn) return;
            btn.style.display = id ? 'block' : 'none';
            const t = { installed: ['Установлено в MyBrowser', '#2a2a2a', '#9ad29a'], busy: ['Устанавливается…', '#2a2a2a', '#e8e8e8'],
                        off: ['Включить в MyBrowser', '#1a73e8', '#fff'], '': ['Установить в MyBrowser', '#1a73e8', '#fff'] }[s] || ['Установить в MyBrowser', '#1a73e8', '#fff'];
            btn.textContent = t[0]; btn.style.background = t[1]; btn.style.color = t[2];
          }
          function check() {
            const m = location.pathname.match(/\/detail\/(?:[^/]+\/)?([a-p]{32})/);
            const now = m ? m[1] : null;
            if (now !== id) { id = now; setState(''); if (id) chrome.webview.postMessage('extstate|' + id); }
          }
          chrome.webview.addEventListener('message', (e) => {
            const s = String(e.data || '');
            if (!s.startsWith('extstate|')) return;
            const p = s.split('|');
            if (p[1] === id) setState(p[2]);
          });
          setInterval(check, 700);
          document.addEventListener('DOMContentLoaded', check);
        })();
        """;

    /// <summary>Сообщения скрипта Web Store. true — сообщение обработано.</summary>
    private bool HandleExtensionMessage(PageHost host, string message)
    {
        if (message.StartsWith("extstate|"))
        {
            var id = message[9..];
            if (ExtensionPackage.IsValidId(id)) ReplyStoreState(host, id);
            return true;
        }
        if (message.StartsWith("extinstall|"))
        {
            var id = message[11..];
            if (!ExtensionPackage.IsValidId(id) || !(host.View.CoreWebView2?.Source ?? "").StartsWith("https://chromewebstore.google.com/")) return true;
            _ = InstallFromStoreAsync(host, id);
            return true;
        }
        return false;
    }

    private async Task InstallFromStoreAsync(PageHost host, string id)
    {
        if (ExtensionLibrary.Find(id) is { } existing)
        {
            if (ExtensionsHub.Runtime is { } rt && (!rt.IsEnabled(id) || rt.IsHidden(id))) await ExtensionsHub.InstalledAsync(existing);
        }
        else await ExtensionsHub.InstallFromStoreAsync(id, this);
        ReplyStoreState(host, id);
    }

    private static void ReplyStoreState(PageHost host, string id)
    {
        var state = ExtensionLibrary.Find(id) == null || ExtensionsHub.Runtime?.IsHidden(id) == true ? ""
            : ExtensionsHub.IsEnabled(id) ? "installed" : "off";
        try { host.View.CoreWebView2?.PostWebMessageAsString("extstate|" + id + "|" + state); } catch { /* страница закрылась */ }
    }

    // ───────────────────────────── для движка расширений (IExtensionUi) ─────────────────────────────

    private sealed class ExtUi : IExtensionUi
    {
        public ExtensionTabsState BuildState(int bridgeWindow)
        {
            var st = new ExtensionTabsState();
            var focused = FocusedWindow();
            foreach (var w in AllWindows)
            {
                var hosts = new List<PageHost>(w._tabs);
                if (w._home != null) hosts.Add(w._home);
                if (w._active is PinnedSite site) hosts.Add(site);
                for (var i = 0; i < hosts.Count; i++)
                {
                    var h = hosts[i];
                    if (h.EngineWindow > 0 && h.EngineWindow != bridgeWindow) st.Tabs[h.EngineWindow] = (w._extVw, h == w._active, i);
                }
                int L(double v) => double.IsNaN(v) ? 0 : (int)Math.Round(v);
                st.Windows.Add((w._extVw, w == focused && w.IsActive, "normal", L(w.Left), L(w.Top), L(w.ActualWidth), L(w.ActualHeight)));
            }
            foreach (var (vw, page) in _extPopupWindows)
                st.Windows.Add((vw, page.IsActive, "popup", (int)page.Left, (int)page.Top, (int)page.ActualWidth, (int)page.ActualHeight));
            foreach (var (ew, owner) in _extPopups) st.Popups[ew] = owner;
            st.Focused = focused._extVw;
            return st;
        }

        public async Task<int> CreateTabAsync(string url, bool active, int? vw)
        {
            var w = WindowByVw(vw) ?? FocusedWindow();
            if (UrlUtil.IsSettings(url)) { w.OpenSettings(url); return 0; }
            var tab = w.CreateTab(insertAfter: w._active as BrowserTab);
            if (active) w.Activate(tab);
            w.UpdateTabStrip();
            await w.InitAsync(tab, url);
            if (tab.EngineWindow == 0) await RegisterExtHostAsync(tab);
            return tab.EngineWindow;
        }

        public void CloseTabs(IReadOnlyList<int> windows)
        {
            foreach (var id in windows)
            {
                if (!_extHosts.TryGetValue(id, out var host) || host is not BrowserTab tab) continue;
                if (WindowOf(tab) is { } w && w._tabs.Contains(tab)) w.CloseTab(tab);
            }
            ExtensionsHub.Runtime?.StateChanged();
        }

        public void ActivateTab(int window)
        {
            if (!_extHosts.TryGetValue(window, out var host) || WindowOf(host) is not { } w) return;
            if (w._active != host) w.Activate(host);
        }

        public async Task<int> CreateWindowAsync(IReadOnlyList<string> urls, string type, int? width, int? height, bool focused)
        {
            var from = FocusedWindow();
            if (type is "popup" or "panel" && _env != null)
            {
                var url = urls.FirstOrDefault() ?? "about:blank";
                var ext = url.StartsWith("chrome-extension://") ? url[19..].Split('/')[0] : "";
                var page = new ExtensionPageWindow(ExtensionPageKind.Options, ext, url, from, null, _env);
                if (width is > 100) page.Width = width.Value;
                if (height is > 100) page.Height = height.Value + 34;
                var vw = Interlocked.Increment(ref _extFakeSeq);
                _extPopupWindows[vw] = page;
                from.TrackPage(page, vw);
                page.Closed += (_, _) => _extPopupWindows.Remove(vw);
                page.Show();
                return vw;
            }
            var tab = new BrowserTab { ProfileName = MainProfile };
            var nw = OpenWindow(from: from, tab: tab) ?? throw new InvalidOperationException("Окно не открылось.");
            await from.InitAsync(tab, urls.FirstOrDefault() ?? from.StartUrl);
            foreach (var u in urls.Skip(1)) nw.OpenUrlInNewTab(u);
            if (!focused) from.Activate();
            return nw._extVw;
        }

        public void CloseWindow(int vw)
        {
            if (_extPopupWindows.TryGetValue(vw, out var page)) { page.Close(); return; }
            if (WindowByVw(vw) is { _isPrimary: false } w) w.Close(); // основное окно расширение не закрывает
        }

        public void FocusWindow(int? vw)
        {
            if (vw is { } v && _extPopupWindows.TryGetValue(v, out var page)) { page.Activate(); return; }
            var w = WindowByVw(vw) ?? FocusedWindow();
            w.ShowThisWindow();
        }

        public void OpenPopup(string extId, int? callerWindow)
        {
            var w = callerWindow is { } cw && _extHosts.TryGetValue(cw, out var h) && WindowOf(h) is { } hw ? hw
                : callerWindow is { } pw && _extPopups.TryGetValue(pw, out var owner) && WindowByVw(owner) is { } ow ? ow
                : FocusedWindow();
            w.OpenExtensionPopup(extId);
        }

        public void OpenOptions(string extId) => OpenExtensionOptions(extId);

        public void OpenSidePanel(string extId, string url) => OpenExtensionSidePanel(extId, url);

        public async Task<string> CaptureAsync(string format, int? quality)
        {
            var w = FocusedWindow();
            var cw = w._active?.View.CoreWebView2 ?? throw new InvalidOperationException("Нет открытой страницы.");
            using var ms = new MemoryStream();
            var png = format == "png";
            await cw.CapturePreviewAsync(png ? CoreWebView2CapturePreviewImageFormat.Png : CoreWebView2CapturePreviewImageFormat.Jpeg, ms);
            return "data:image/" + (png ? "png" : "jpeg") + ";base64," + Convert.ToBase64String(ms.ToArray());
        }

        public string? ChooseDownloadPath(string suggestedName, bool saveAs)
        {
            var name = string.Concat((suggestedName.Length > 0 ? suggestedName : "download").Split(Path.GetInvalidFileNameChars()));
            if (saveAs)
            {
                var dialog = new Microsoft.Win32.SaveFileDialog { FileName = Path.GetFileName(name), InitialDirectory = ExtensionRuntime.DownloadsFolder(), Title = "Сохранить" };
                return dialog.ShowDialog(FocusedWindow()) == true ? dialog.FileName : null;
            }
            var folder = ExtensionRuntime.DownloadsFolder();
            Directory.CreateDirectory(folder);
            var path = Path.Combine(folder, Path.GetFileName(name));
            var stem = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            for (var i = 1; File.Exists(path); i++) path = Path.Combine(folder, $"{stem} ({i}){ext}");
            return path;
        }

        /// <summary>Файл, скачанный расширением, — в менеджер загрузок (как любой другой).</summary>
        public void DownloadFinished(string extId, string path) => Downloads.AddFinished("", path);

        public void ShowNotification(string extId, string id, string title, string message, string? iconDataUrl, IReadOnlyList<string> buttons,
            Action click, Action<int> button, Action closed)
        {
            if (_notifier == null) return;
            var e = ExtensionLibrary.Find(extId);
            var record = new NotificationRecord
            {
                SiteId = "ext:" + extId, App = e != null ? ExtensionsHub.DisplayName(e) : "Расширение",
                Title = title, Body = message, Avatar = iconDataUrl is { Length: < 300_000 } ? iconDataUrl : null, TimeUtc = DateTime.UtcNow,
            };
            _notifier.ShowToast(record, e != null ? ExtensionsHub.Icon(e) : null, click);
        }

        public void CloseNotification(string extId, string id) { /* окно уведомления уходит само */ }

        public void ActionChanged(string extId) => ExtensionsHub.RaiseAction(extId);

        public BookmarkStore Bookmarks => _bookmarks;

        public void BookmarkCreated(string url) => (FocusedWindow() ?? AllWindows.FirstOrDefault())?.IconForNewBookmark(url);
    }
}
