using System.Windows;
using System.Windows.Input;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Сочетание клавиш браузера. <see cref="Combos"/> — нажатия в виде кода клавиши из JS (e.code): KeyT, Digit1, Tab, PageUp, F4…
/// Native — сочетание, которое страница выполняет сама (обновить, назад…): пока фокус в странице, его не перехватываем,
/// а вне страницы (строка адреса, вкладки) выполняем сами. Без Combos — только для списка в настройках (это делает движок).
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
            new("Вкладки", "Новая вкладка", "Ctrl+T", "newtab", [C("KeyT")]),
            new("Вкладки", "Открыть только что закрытую вкладку", "Ctrl+Shift+T", "reopen", [C("KeyT", true)],
                Hint: "Можно нажимать несколько раз — вкладки вернутся в обратном порядке."),
            new("Вкладки", "Закрыть вкладку", "Ctrl+W  ·  Ctrl+F4", "close", [C("KeyW"), C("F4")]),
            new("Вкладки", "Следующая вкладка", "Ctrl+Tab  ·  Ctrl+PgDn", "next", [C("Tab"), C("PageDown")]),
            new("Вкладки", "Предыдущая вкладка", "Ctrl+Shift+Tab  ·  Ctrl+PgUp", "prev", [C("Tab", true), C("PageUp")]),
            new("Вкладки", "Вкладка по номеру", "Ctrl+1 … Ctrl+8", "tabN", digits),
            new("Вкладки", "Последняя вкладка", "Ctrl+9", "last", [C("Digit9")]),
            new("Вкладки", "Выключить или включить звук вкладки", "Ctrl+M", "mute", [C("KeyM")]),
            new("Вкладки", "Новое окно", "Ctrl+N", "window", [C("KeyN")]),

            new("Страница", "Строка адреса", "Ctrl+L  ·  Alt+D  ·  F6", "address", [C("KeyL"), A("KeyD"), K("F6")]),
            new("Страница", "Назад", "Alt+←", "back", [A("ArrowLeft")], Native: true),
            new("Страница", "Вперёд", "Alt+→", "forward", [A("ArrowRight")], Native: true),
            new("Страница", "Обновить", "F5  ·  Ctrl+R", "reload", [K("F5"), C("KeyR")], Native: true),
            new("Страница", "Обновить мимо кэша", "Ctrl+F5  ·  Ctrl+Shift+R", "hardreload", [C("F5"), C("KeyR", true)], Native: true),
            new("Страница", "Найти на странице", "Ctrl+F", null, []),
            new("Страница", "Масштаб страницы", "Ctrl+Плюс  ·  Ctrl+Минус  ·  Ctrl+0", null, [],
                Hint: "Или Ctrl и колёсико мыши."),
            new("Страница", "Печать", "Ctrl+P", null, []),

            new("Закладки и история", "Добавить страницу в закладки или изменить закладку", "Ctrl+D", "bookmark", [C("KeyD")]),
            new("Закладки и история", "История", "Ctrl+H", "history", [C("KeyH")]),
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

    /// <summary>Клавиша WPF в виде кода клавиши из JS (e.code), чтобы сравнивать по одной таблице.</summary>
    public static string? CodeOf(Key key) => key switch
    {
        >= Key.A and <= Key.Z => "Key" + key,
        >= Key.D0 and <= Key.D9 => "Digit" + (key - Key.D0),
        >= Key.NumPad0 and <= Key.NumPad9 => "Digit" + (key - Key.NumPad0),
        >= Key.F1 and <= Key.F12 => "F" + (key - Key.F1 + 1),
        Key.Tab => "Tab",
        Key.PageUp => "PageUp",
        Key.PageDown => "PageDown",
        Key.Left => "ArrowLeft",
        Key.Right => "ArrowRight",
        _ => null,
    };
}

public partial class MainWindow
{
    // Сочетания клавиш внутри страницы: WebView2 забирает клавиатуру себе, поэтому ловим их скриптом.
    // hk| — для сочетания переключения профиля (Hotkey), sc| — сочетания браузера из BrowserShortcut.
    private static readonly string KeyScript = """
        (function () {
          if (window.top !== window) return;
          var combos = {COMBOS};
          window.addEventListener('keydown', function (e) {
            if ((e.altKey || e.ctrlKey) && /^(Key[A-Z]|Digit\d|F\d{1,2})$/.test(e.code || ''))
              window.chrome.webview.postMessage('hk|' + (e.ctrlKey ? 1 : 0) + '|' + (e.altKey ? 1 : 0) + '|' + (e.shiftKey ? 1 : 0) + '|' + e.code);
            var id = ((e.ctrlKey || e.metaKey) ? 1 : 0) + '|' + (e.shiftKey ? 1 : 0) + '|' + (e.altKey ? 1 : 0) + '|' + (e.code || '');
            if (combos[id]) {
              e.preventDefault(); e.stopPropagation();
              window.chrome.webview.postMessage('sc|' + id);
            }
          }, true);
          // Средний щелчок и Ctrl+щелчок: новая вкладка откроется в фоне, как в Chrome (см. OnNewWindow).
          window.addEventListener('mousedown', function (e) {
            if (e.button === 1 || (e.button === 0 && (e.ctrlKey || e.metaKey))) window.chrome.webview.postMessage('bgopen');
          }, true);
        })();
        """.Replace("{COMBOS}", "{" + string.Join(",", BrowserShortcut.PageCombos().Distinct().Select(c => $"'{c}':1")) + "}");

    /// <summary>Только что закрытые вкладки (адреса), последняя — в конце. Общие для всех окон.</summary>
    private static readonly List<string> _closedTabs = new();

    private void RememberClosedTab(BrowserTab tab)
    {
        var url = tab.IsSettings ? UrlUtil.SettingsUrl : tab.Url;
        if (tab.IsNewTab || string.IsNullOrEmpty(url) || url == "about:blank") return;
        _closedTabs.Add(url);
        if (_closedTabs.Count > 25) _closedTabs.RemoveAt(0);
    }

    private void ReopenClosedTab()
    {
        if (_closedTabs.Count == 0) return;
        var url = _closedTabs[^1];
        _closedTabs.RemoveAt(_closedTabs.Count - 1);
        OpenUrlInNewTab(url);
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (TryProfileHotkey(Hotkey.FromEvent(e))) { e.Handled = true; return; }
        if (TryImageSearchPaste(e)) { e.Handled = true; return; } // Ctrl+V с картинкой на стартовой — поиск по картинке
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (BrowserShortcut.CodeOf(key) is not { } code) return;
        var mods = Keyboard.Modifiers;
        var id = BrowserShortcut.ComboId(mods.HasFlag(ModifierKeys.Control), mods.HasFlag(ModifierKeys.Shift), mods.HasFlag(ModifierKeys.Alt), code);
        if (BrowserShortcut.Find(id) is not { } found) return;
        // То, что страница делает сама (обновить, назад…), пока фокус в странице — оставляем ей.
        if (found.Shortcut.Native && Keyboard.FocusedElement is DependencyObject d && IsInsideWebView(d)) return;
        e.Handled = true;
        RunShortcut(found.Shortcut.Action!, found.Index);
    }

    private static bool IsInsideWebView(DependencyObject d)
    {
        for (var x = d; x != null; x = System.Windows.Media.VisualTreeHelper.GetParent(x) ?? LogicalTreeHelper.GetParent(x))
            if (x is WebView2) return true;
        return false;
    }

    /// <summary>Сочетание из скрипта страницы (сообщение «sc|ctrl|shift|alt|code»).</summary>
    private void OnPageShortcut(string id)
    {
        if (BrowserShortcut.Find(id) is { } found) RunShortcut(found.Shortcut.Action!, found.Index);
    }

    private void RunShortcut(string action, int index)
    {
        var cw = _active?.View.CoreWebView2;
        switch (action)
        {
            case "newtab": _ = OpenStartAsync(); break;
            case "reopen": ReopenClosedTab(); break;
            case "close": if (_active is BrowserTab tab && tab != _home) CloseTab(tab); break;
            case "next": CycleTab(1); break;
            case "prev": CycleTab(-1); break;
            case "tabN": if (index < _tabs.Count) Activate(_tabs[index]); break;
            case "last": if (_tabs.Count > 0) Activate(_tabs[^1]); break;
            case "mute": if (_active is BrowserTab muteTab) ToggleTabMute(muteTab); break;
            case "window": OpenWindow(from: this); break;
            case "address": FocusAddress(); break;
            case "back": if (cw?.CanGoBack == true) cw.GoBack(); break;
            case "forward": if (cw?.CanGoForward == true) cw.GoForward(); break;
            case "reload": cw?.Reload(); break;
            case "hardreload": if (cw != null) _ = cw.CallDevToolsProtocolMethodAsync("Page.reload", "{\"ignoreCache\":true}"); break;
            case "bookmark": ToggleBookmark(); break;
            case "history": History_Click(this, new RoutedEventArgs()); break;
        }
    }
}
