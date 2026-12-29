using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Page translation: a "pill" button between the address bar and extensions. Visible only if the page is not in the system language.
// Left — "Translate" (then "Original"), right an arrow — the target language. Translation itself — PageTranslation.
public sealed partial class MainWindow
{
    private Border _translate = null!;
    private FontIcon _translateGlyph = null!;
    private TextBlock _translateText = null!;
    private Grid _translateArrow = null!;

    private void BuildTranslateButton(Grid bar)
    {
        var hover = Color.FromArgb(0x24, 0xFF, 0xFF, 0xFF);
        _translateGlyph = new FontIcon { Glyph = "\uF2B7", FontFamily = Look.IconFont, FontSize = 14, Foreground = Look.Brush(Look.Text) };
        _translateText = new TextBlock { FontSize = 13, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Text), VerticalAlignment = VerticalAlignment.Center };
        var label = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 7, Margin = new Thickness(12, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        label.Children.Add(_translateGlyph);
        label.Children.Add(_translateText);
        var main = Look.Button(label, double.NaN, 32, "", TranslateClick, hover);
        _translateArrow = Look.IconButton("\uE70D", 28, 32, 9, "", ShowTranslateMenu, hoverBackground: hover);

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(main);
        row.Children.Add(new Border { Width = 1, Height = 16, Background = Look.Brush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)), VerticalAlignment = VerticalAlignment.Center });
        row.Children.Add(_translateArrow);
        _translate = new Border
        {
            Height = 32, CornerRadius = new CornerRadius(16), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Background = Look.Brush(Color.FromArgb(0x1F, 0xFF, 0xFF, 0xFF)), Child = row, Visibility = Visibility.Collapsed,
        };
        Grid.SetColumn(_translate, 4);
        bar.Children.Add(_translate);
        // Narrow window — icon only, the address bar needs the room more.
        bar.SizeChanged += (_, e) => _translateText.Visibility = e.NewSize.Width < 640 ? Visibility.Collapsed : Visibility.Visible;
        Hint.Attach(main, TranslateHint, this, () => HintSide.Below);
        Hint.Attach(_translateArrow, () => L.T("translate.choose_language"), this, () => HintSide.Below);
    }

    private void WireTranslation(BrowserTab tab, CoreWebView2 cw)
    {
        tab.Translation = new PageTranslation(cw);
        tab.Translation.Changed += () => { if (Host(tab) is var w && tab == w._active) w.UpdateTranslateButton(); };
    }

    private void UpdateTranslateButton()
    {
        if (_translate == null) return;
        var t = _active?.Translation;
        if (t == null || t.State == TranslateState.None)
        {
            _translate.Visibility = Visibility.Collapsed;
            return;
        }
        _translateText.Text = t.State switch
        {
            TranslateState.Working => L.T("translate.working"),
            TranslateState.Translated => L.T("translate.original"),
            TranslateState.Failed => L.T("common.retry"),
            _ => L.T("translate.translate"),
        };
        _translateGlyph.Foreground = Look.Brush(t.HasTranslated ? Look.Accent : Look.Text);
        if (_translate.Visibility == Visibility.Visible) return;
        Motion.SetOpacity(_translate, 0);
        _translate.Visibility = Visibility.Visible;
        Motion.Fade(_translate, 1, Motion.Show);
    }

    private string TranslateHint() => _active?.Translation is not { } t ? "" : t.State switch
    {
        TranslateState.Working => L.T("translate.working_tip"),
        TranslateState.Translated => L.T("translate.translated_tip", ("from", PageTranslation.NameOf(t.From)), ("to", PageTranslation.NameOf(t.To))),
        TranslateState.Failed => L.T("translate.failed_tip"),
        _ => L.T("translate.offer_tip", ("from", PageTranslation.NameOf(t.From)), ("to", PageTranslation.NameOf(t.To))),
    };

    private void TranslateClick()
    {
        if (_active?.Translation is not { } t) return;
        if (t.State is TranslateState.Working or TranslateState.Translated) t.ShowOriginal();
        else t.Translate(t.To);
    }

    /// <summary>
    /// Translation in the right-click menu: on the page itself (not on a link, image, selected text or input field). Unlike
    /// the button it is there on pages in the system language or of undetermined language too — then only the language choice.
    /// </summary>
    private void AddTranslateItems(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, BrowserTab tab)
    {
        var target = e.ContextMenuTarget;
        if (tab.Translation is not { } t || !cw.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
        if (target.Kind != CoreWebView2ContextMenuTargetKind.Page || target.HasLinkUri || target.HasSelection || target.IsEditable) return;

        CoreWebView2ContextMenuItem Command(string label, Action run, Func<FrameworkElement>? badge = null)
        {
            var item = PageMenu.Item(cw, label, CoreWebView2ContextMenuItemKind.Command, badge);
            item.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() => run());
            return item;
        }

        var icon = PageMenu.Picture("translate"); // on the first item of the group
        var items = new List<CoreWebView2ContextMenuItem>();
        if (t.State == TranslateState.Offered) items.Add(Command(L.T("translate.menu_translate"), () => t.Translate(t.To), icon));
        if (t.State == TranslateState.Failed) items.Add(Command(L.T("translate.menu_retry"), () => t.Translate(t.To), icon));
        if (t.State == TranslateState.Working || t.HasTranslated) items.Add(Command(L.T("translate.menu_original"), t.ShowOriginal, items.Count == 0 ? icon : null));
        var languages = PageMenu.Item(cw, items.Count > 0 ? L.T("translate.menu_other_language") : L.T("translate.menu_to_language"), CoreWebView2ContextMenuItemKind.Submenu, items.Count == 0 ? icon : null);
        foreach (var code in PageTranslation.Languages.Select(l => l.Code).Prepend(PageLanguage.Own).Distinct())
            if (code != t.From) languages.Children.Add(Command(PageTranslation.NameOf(code), () => t.Translate(code)));
        items.Add(languages);

        // As its own group before the engine's "Inspect"; if absent — at the end.
        var at = e.MenuItems.Count;
        for (var i = 0; i < e.MenuItems.Count; i++)
            if (e.MenuItems[i].Name == "inspectElement") { at = i; break; }
        e.MenuItems.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
        foreach (var item in Enumerable.Reverse(items)) e.MenuItems.Insert(at, item);
        e.MenuItems.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
    }

    /// <summary>Choosing a language translates into it at once. The page language is not needed in the list.</summary>
    private void ShowTranslateMenu()
    {
        if (_active?.Translation is not { } t) return;
        var own = PageLanguage.Own;
        var items = new List<Look.MenuItem>();
        if (t.HasTranslated)
        {
            items.Add(new Look.MenuItem(L.T("translate.menu_original"), false, t.ShowOriginal));
            items.Add(Look.MenuItem.Separator);
        }
        foreach (var code in PageTranslation.Languages.Select(l => l.Code).Prepend(own).Distinct())
            if (code != t.From) items.Add(new Look.MenuItem(PageTranslation.NameOf(code), code == t.To, () => t.Translate(code)));
        Look.Menu(items).ShowAt(_translateArrow);
    }
}
