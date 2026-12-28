using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace MyBrowser.Next;

/// <summary>
/// Сочетание клавиш браузера. <see cref="Combos"/> — нажатия в виде кода клавиши из JS (e.code): KeyT, Digit1, Tab, PageUp, F4…
/// Native — сочетание, которое страница выполняет сама (обновить, назад…): пока фокус в странице, его не перехватываем,
/// а вне страницы (строка адреса, вкладки) выполняем сами. Без Combos — только для списка в настройках (это делает движок).
/// Та же таблица, что у WPF-версии.
/// </summary>
public sealed record BrowserShortcut(string Group, string Title, string Keys, string? Action,
    (bool Ctrl, bool Shift, bool Alt, string Code)[] Combos, bool Native = false, string Hint = "")
{
    public static string ComboId(bool ctrl, bool shift, bool alt, string code) =>
        $"{(ctrl ? 1 : 0)}|{(shift ? 1 : 0)}|{(alt ? 1 : 0)}|{code}";

    /// <summary>Все сочетания по группам — по ним работают клавиши и строится страница настроек «Сочетания клавиш».</summary>
    public static readonly BrowserShortcut[] All = Build();

    private static BrowserShortcut[] Build()
    {
        static (bool, bool, bool, string) C(string code, bool shift = false) => (true, shift, false, code);
        static (bool, bool, bool, string) A(string code) => (false, false, true, code);
        static (bool, bool, bool, string) K(string code) => (false, false, false, code);
        var digits = Enumerable.Range(1, 8).Select(i => C("Digit" + i)).ToArray();
        return
        [
            new(L.T("shortcuts.group_tabs"), L.T("tabs.new_tab"), "Ctrl+T", "newtab", [C("KeyT")]),
            new(L.T("shortcuts.group_tabs"), L.T("shortcuts.reopen_tab"), "Ctrl+Shift+T", "reopen", [C("KeyT", true)],
                Hint: L.T("shortcuts.reopen_tab_hint")),
            new(L.T("shortcuts.group_tabs"), L.T("tabs.close_tab"), "Ctrl+W  ·  Ctrl+F4", "close", [C("KeyW"), C("F4")]),
            new(L.T("shortcuts.group_tabs"), L.T("shortcuts.next_tab"), "Ctrl+Tab  ·  Ctrl+PgDn", "next", [C("Tab"), C("PageDown")]),
            new(L.T("shortcuts.group_tabs"), L.T("shortcuts.previous_tab"), "Ctrl+Shift+Tab  ·  Ctrl+PgUp", "prev", [C("Tab", true), C("PageUp")]),
            new(L.T("shortcuts.group_tabs"), L.T("shortcuts.tab_by_number"), "Ctrl+1 … Ctrl+8", "tabN", digits),
            new(L.T("shortcuts.group_tabs"), L.T("shortcuts.last_tab"), "Ctrl+9", "last", [C("Digit9")]),
            new(L.T("shortcuts.group_tabs"), L.T("shortcuts.toggle_mute"), "Ctrl+M", "mute", [C("KeyM")]),
            new(L.T("shortcuts.group_tabs"), L.T("common.new_window"), "Ctrl+N", "window", [C("KeyN")]),
            new(L.T("shortcuts.group_tabs"), L.T("shortcuts.incognito_window"), "Ctrl+Shift+N", "incognito", [C("KeyN", true)]),

            new(L.T("shortcuts.group_page"), L.T("shortcuts.address_bar"), "Ctrl+L  ·  Alt+D  ·  F6", "address", [C("KeyL"), A("KeyD"), K("F6")]),
            new(L.T("shortcuts.group_page"), L.T("common.back"), "Alt+←", "back", [A("ArrowLeft")], Native: true),
            new(L.T("shortcuts.group_page"), L.T("common.forward"), "Alt+→", "forward", [A("ArrowRight")], Native: true),
            new(L.T("shortcuts.group_page"), L.T("common.reload"), "F5  ·  Ctrl+R", "reload", [K("F5"), C("KeyR")], Native: true),
            new(L.T("shortcuts.group_page"), L.T("shortcuts.reload_no_cache"), "Ctrl+F5  ·  Ctrl+Shift+R", "hardreload", [C("F5"), C("KeyR", true)], Native: true),
            new(L.T("shortcuts.group_page"), L.T("page_menu.find_on_page"), "Ctrl+F", null, []),
            new(L.T("shortcuts.group_page"), L.T("shortcuts.zoom"), L.T("shortcuts.zoom_keys"), null, [],
                Hint: L.T("shortcuts.zoom_hint")),
            new(L.T("shortcuts.group_page"), L.T("page_menu.print"), "Ctrl+P", null, []),

            new(L.T("shortcuts.group_bookmarks"), L.T("shortcuts.add_bookmark"), "Ctrl+D", "bookmark", [C("KeyD")]),
            new(L.T("shortcuts.group_bookmarks"), L.T("history.title"), "Ctrl+H", "history", [C("KeyH")]),
            new(L.T("shortcuts.group_bookmarks"), L.T("downloads.title"), "Ctrl+J", "downloads", [C("KeyJ")],
                Hint: L.T("shortcuts.downloads_hint")),
        ];
    }

    /// <summary>Сочетания, которые скрипт страницы перехватывает и передаёт браузеру (все, кроме тех, что страница делает сама).</summary>
    public static IEnumerable<string> PageCombos() =>
        All.Where(s => s.Action != null && !s.Native).SelectMany(s => s.Combos.Select(c => ComboId(c.Ctrl, c.Shift, c.Alt, c.Code)));

    public static (BrowserShortcut Shortcut, int Index)? Find(string comboId)
    {
        foreach (var s in All)
        {
            if (s.Action == null) continue;
            for (var i = 0; i < s.Combos.Length; i++)
                if (ComboId(s.Combos[i].Ctrl, s.Combos[i].Shift, s.Combos[i].Alt, s.Combos[i].Code) == comboId) return (s, i);
        }
        return null;
    }

    /// <summary>Код клавиши из JS (e.code) в клавишу WinUI.</summary>
    public static VirtualKey? KeyOf(string code)
    {
        if (code.Length == 4 && code.StartsWith("Key") && code[3] is >= 'A' and <= 'Z') return VirtualKey.A + (code[3] - 'A');
        if (code.Length == 6 && code.StartsWith("Digit") && char.IsAsciiDigit(code[5])) return VirtualKey.Number0 + (code[5] - '0');
        if (code.Length is 2 or 3 && code[0] == 'F' && int.TryParse(code.AsSpan(1), out var f) && f is >= 1 and <= 12) return VirtualKey.F1 + (f - 1);
        return code switch
        {
            "Tab" => VirtualKey.Tab,
            "PageUp" => VirtualKey.PageUp,
            "PageDown" => VirtualKey.PageDown,
            "ArrowLeft" => VirtualKey.Left,
            "ArrowRight" => VirtualKey.Right,
            _ => null,
        };
    }
}

// Горячие клавиши браузера: акселераторы окна (фокус вне страницы) и скрипт в странице (фокус в WebView2 — туда XAML клавиши не пускает).
public sealed partial class MainWindow
{
    // hk| — для сочетания переключения профиля, sc| — сочетания браузера из BrowserShortcut, bgopen — средний щелчок и Ctrl+щелчок.
    private static readonly string KeyScript = """
        (function () {
          if (window.top !== window) return;
          var combos = {COMBOS};
          window.addEventListener('keydown', function (e) {
            if ((e.altKey || e.ctrlKey) && /^(Key[A-Z]|Digit\d|F\d{1,2})$/.test(e.code || ''))
              window.chrome.webview.postMessage('hk|' + (e.ctrlKey ? 1 : 0) + '|' + (e.altKey ? 1 : 0) + '|' + (e.shiftKey ? 1 : 0) + '|' + e.code);
            if (e.code === 'Escape') window.chrome.webview.postMessage('esc');
            var code = (e.code || '').replace(/^Numpad(\d)$/, 'Digit$1'); // цифры с цифровой клавиатуры — как обычные
            var id = ((e.ctrlKey || e.metaKey) ? 1 : 0) + '|' + (e.shiftKey ? 1 : 0) + '|' + (e.altKey ? 1 : 0) + '|' + code;
            if (combos[id]) {
              e.preventDefault(); e.stopPropagation();
              window.chrome.webview.postMessage('sc|' + id);
            }
          }, true);
          // Средний щелчок и Ctrl+щелчок: новая вкладка откроется в фоне, как в Chrome (см. NewWindowRequested).
          window.addEventListener('mousedown', function (e) {
            if (e.button === 1 || (e.button === 0 && (e.ctrlKey || e.metaKey))) window.chrome.webview.postMessage('bgopen');
          }, true);
        })();
        """.Replace("{COMBOS}", "{" + string.Join(",", BrowserShortcut.PageCombos().Distinct().Select(c => $"'{c}':1")) + "}");

    /// <summary>Во вкладке только что нажали среднюю кнопку или Ctrl+щелчок: новое окно от неё открывается в фоне.</summary>
    // Метка страницы, где нажали: вкладка или (если вкладки нет) стартовая страница.
    private static readonly object StartKey = new();
    private object? _backgroundHost;
    private DateTime _backgroundUntil;

    private void BuildKeys()
    {
        foreach (var s in BrowserShortcut.All)
        {
            if (s.Action == null) continue;
            for (var i = 0; i < s.Combos.Length; i++)
            {
                var (ctrl, shift, alt, code) = s.Combos[i];
                if (BrowserShortcut.KeyOf(code) is not { } key) continue;
                var mods = (ctrl ? VirtualKeyModifiers.Control : 0) | (shift ? VirtualKeyModifiers.Shift : 0) | (alt ? VirtualKeyModifiers.Menu : 0);
                var (action, index) = (s.Action, i);
                var a = new KeyboardAccelerator { Modifiers = mods, Key = key };
                a.Invoked += (_, e) => { e.Handled = true; RunShortcut(action, index); };
                Root.KeyboardAccelerators.Add(a);
                // Ctrl+1…9 и с цифровой клавиатуры (как в WPF-версии)
                if (key is >= VirtualKey.Number0 and <= VirtualKey.Number9)
                {
                    var pad = new KeyboardAccelerator { Modifiers = mods, Key = VirtualKey.NumberPad0 + (key - VirtualKey.Number0) };
                    pad.Invoked += (_, e) => { e.Handled = true; RunShortcut(action, index); };
                    Root.KeyboardAccelerators.Add(pad);
                }
            }
        }
        // Ctrl+V с картинкой на стартовой, когда клавиатура не в странице и не в поле ввода (например, на кнопке), —
        // поиск по картинке, как при вставке в саму страницу (в WPF-версии так же).
        var paste = new KeyboardAccelerator { Modifiers = VirtualKeyModifiers.Control, Key = VirtualKey.V };
        paste.Invoked += (sender, e) =>
        {
            if (!_ui.PasteImageSearch || _active != null) return;
            var focused = Microsoft.UI.Xaml.Input.FocusManager.GetFocusedElement(Root.XamlRoot);
            if (focused is Microsoft.UI.Xaml.Controls.TextBox or Microsoft.UI.Xaml.Controls.RichEditBox or Microsoft.UI.Xaml.Controls.PasswordBox
                or Microsoft.UI.Xaml.Controls.AutoSuggestBox or Microsoft.UI.Xaml.Controls.WebView2) return;
            try
            {
                if (!Windows.ApplicationModel.DataTransfer.Clipboard.GetContent().Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.Bitmap)) return;
            }
            catch { return; } // буфер занят другой программой
            e.Handled = true;
            _ = SearchImageFromClipboardAsync(WindowContext);
        };
        Root.KeyboardAccelerators.Add(paste);
        ApplyProfileHotkey();
    }

    private void RunShortcut(string action, int index)
    {
        var cw = CurrentView?.CoreWebView2;
        var tabs = _strip.Tabs;
        switch (action)
        {
            case "newtab": OpenStart(); break;
            case "window": OpenWindow(from: this, profile: SameOwner); break;
            case "incognito": OpenIncognito(this); break;
            case "reopen": ReopenClosedTab(); break;
            case "close": if (_active != null) CloseTab(_active); break;
            case "next": CycleTab(1); break;
            case "prev": CycleTab(-1); break;
            case "tabN": if (index < tabs.Count) Activate(tabs[index]); break;
            case "last": if (tabs.Count > 0) Activate(tabs[^1]); break;
            case "mute": if (_active != null) ToggleTabMute(_active); break;
            case "address": FocusAddress(); break;
            case "back": if (cw?.CanGoBack == true) cw.GoBack(); break;
            case "forward": if (cw?.CanGoForward == true) cw.GoForward(); break;
            case "reload": cw?.Reload(); break;
            case "hardreload": if (cw != null) _ = cw.CallDevToolsProtocolMethodAsync("Page.reload", "{\"ignoreCache\":true}").AsTask(); break;
            case "bookmark": ToggleBookmark(); break;
            case "history": ToggleHistory(); break;
            case "downloads": ToggleDownloads(); break;
        }
    }

    /// <summary>Сообщение страницы с клавиатурой и мышью (hk|, sc|, bgopen). Страница приложения (<paramref name="site"/>) шлёт только переключение профиля.</summary>
    private void OnPageKeyMessage(string message, BrowserTab? tab, Site? site)
    {
        if (message == "esc")
        {
            // Esc, когда клавиатура у страницы: открытая папка закладок закрывается, перетаскивание отменяется (как в WPF-версии).
            if (site != null) return;
            if (_drag != null) CancelDrag();
            else if (_panels.Count > 0) CloseBookmarkPanels();
        }
        else if (message == "bgopen")
        {
            if (site != null) return; // приложения открывают ссылки сами (Site.NewWindowRequested)
            _backgroundHost = (object?)tab ?? StartKey;
            _backgroundUntil = DateTime.UtcNow.AddSeconds(3);
        }
        else if (message.StartsWith("hk|", StringComparison.Ordinal))
        {
            var p = message.Split('|');
            if (p.Length != 5 || ParseHotkey(_ui.ProfileHotkey) is not { } want || BrowserShortcut.KeyOf(p[4]) is not { } key) return;
            var mods = (p[1] == "1" ? VirtualKeyModifiers.Control : 0) | (p[2] == "1" ? VirtualKeyModifiers.Menu : 0) | (p[3] == "1" ? VirtualKeyModifiers.Shift : 0);
            if (mods == want.Modifiers && key == want.Key) SwitchToMainProfile();
        }
        else if (message.StartsWith("sc|", StringComparison.Ordinal))
        {
            // Только страница, которая сейчас на экране: у стартовой tab и site пусты, у вкладки — вкладка.
            if (site != null || tab != _active) return;
            if (BrowserShortcut.Find(message[3..]) is { } found) RunShortcut(found.Shortcut.Action!, found.Index);
        }
    }

    private static void SwitchToMainProfile()
    {
        if (Session.Config.Profiles.FirstOrDefault(p => p.IsDefault) is { } main)
            _ = ChooseProfileAsync(main, showRegular: FocusedAny is { IsRegular: false });
    }

    /// <summary>
    /// Сочетание «на основной профиль» (Alt+S) в окне приложения — попапе или отдельном окне, — когда клавиатура у его рамки,
    /// а не у страницы (из страницы его ловит скрипт, hk|).
    /// </summary>
    internal static void AttachProfileHotkey(UIElement root)
    {
        root.AddHandler(UIElement.KeyDownEvent, new KeyEventHandler((_, e) =>
        {
            if (ParseHotkey(Session.Ui.ProfileHotkey) is not { } want || e.Key != want.Key) return;
            static bool Down(VirtualKey k) =>
                Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var mods = (Down(VirtualKey.Control) ? VirtualKeyModifiers.Control : 0) | (Down(VirtualKey.Menu) ? VirtualKeyModifiers.Menu : 0)
                | (Down(VirtualKey.Shift) ? VirtualKeyModifiers.Shift : 0)
                | (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows) ? VirtualKeyModifiers.Windows : 0);
            if (mods != want.Modifiers) return;
            e.Handled = true;
            SwitchToMainProfile();
        }), true);
    }

    /// <summary>Ссылку открыли средней кнопкой или Ctrl+щелчком — вкладка в фоне после открытой (и после прежних фоновых). Иначе false.</summary>
    private bool TryOpenInBackground(BrowserTab? source, string url, TabContext context)
    {
        // source == null — стартовая страница: её ссылки тоже можно открыть в фоне.
        if (_backgroundHost == null || _backgroundHost != (object?)source && !(source == null && _backgroundHost == StartKey) || DateTime.UtcNow >= _backgroundUntil) return false;
        _backgroundHost = null;
        // Несколько ссылок подряд встают друг за другом (общие _backgroundTail/_backgroundFrom — как у закладок).
        var after = _backgroundFrom == _active && _backgroundTail is { Removed: false } tail ? tail : source ?? _active;
        _backgroundTail = IsWebUrl(url) ? OpenBackgroundTab(url, null, context, after) : OpenTab(url, context, activate: false, after: after);
        _backgroundFrom = _active;
        return true;
    }
}
