using System.IO;
using System.Net.Http;
using System.Text.Json;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Suggestions below the address bar (plan stage 5; in the WPF version — MainWindow.Suggest.cs): while text (not an address) is typed,
/// a list of suggestions from the same search engine the bar searches with (Google or Yandex). On top — up to five matching
/// bookmarks (at once, without network; the other keyboard layout is considered), below a thin line — engine suggestions when they arrive.
/// Arrows choose a suggestion and put it into the bar, Enter — search, Esc — close the list, click — search the chosen one.
/// Between them — popular services (SiteSuggest). Only text typed by you goes to search engines.
///
/// At the right of the bar — search buttons (as on the start page): ordinary search, Claude, ChatGPT, YouTube and your own. Visible only while
/// the cursor is in the address bar.
///
/// The list is an ordinary element above the page: in WinUI this works without separate windows (the WPF version needed
/// a separate transparent Window, otherwise the page flickered on every letter).
/// </summary>
public sealed partial class MainWindow
{
    private const int SuggestBookmarksMax = 5;

    private Grid _suggestHost = null!;
    private Border _suggestBody = null!;
    private StackPanel _suggestList = null!;
    private StackPanel _searchButtons = null!;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer _suggestTimer = null!;
    private CancellationTokenSource? _suggestCts;

    private readonly List<Border> _suggestRows = new();
    /// <summary>What to put into the bar when chosen by arrows or click: a bookmark address or the suggestion text.</summary>
    private readonly List<string> _suggestFill = new();
    private int _suggestActive = -1;
    /// <summary>What was typed by hand — returned to the bar when arrows go from suggestions back.</summary>
    private string _suggestTyped = "";
    /// <summary>Matching bookmarks — top of the list. Searched on every letter at once: they are ours, no network.</summary>
    private readonly List<BookmarkNode> _suggestBookmarks = new();
    /// <summary>Engine suggestions — below the line. Stay from the previous letter until new ones arrive (no flicker).</summary>
    private readonly List<string> _suggestWeb = new();
    /// <summary>Popular services (SiteSuggest) — below bookmarks, above the line.</summary>
    private readonly List<SiteSuggest.Service> _suggestSites = new();

    private bool _suggestShown;
    private int _suggestVersion;
    /// <summary>Text the program itself put into the bar (page address, arrow choice): this is not typing.</summary>
    private string? _programmaticText = "";

    /// <summary>Timer, search buttons at the right of the bar and keys. The suggestion list is built in <see cref="BuildOverlays"/>.</summary>
    private void InitSuggest(Grid inner)
    {
        _suggestTimer = DispatcherQueue.CreateTimer();
        _suggestTimer.Interval = TimeSpan.FromMilliseconds(120);
        _suggestTimer.IsRepeating = false;
        _suggestTimer.Tick += async (_, _) => await LoadSuggestionsAsync();

        _searchButtons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
        inner.Children.Add(_searchButtons);
        RenderSearchButtons();

        _address.PreviewKeyDown += AddressSuggest_KeyDown;
        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated) HideSuggestions(); };
        Root.SizeChanged += (_, _) => HideSuggestions();
    }

    /// <summary>List body: a shadow backing and the frame itself. Added to the window above the page.</summary>
    private void BuildSuggestOverlay()
    {
        var bg = Look.MenuBg;
        _suggestList = new StackPanel();
        _suggestBody = new Border
        {
            Background = new SolidColorBrush(bg), BorderBrush = new SolidColorBrush(Look.Line2), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(4), Child = _suggestList,
        };
        var shadow = new Border { IsHitTestVisible = false };
        Glass.Attach(shadow, _suggestBody, 10, bg, PanelShadow.Attach(shadow, 10, bg));
        _suggestHost = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Visibility = Visibility.Collapsed,
        };
        _suggestHost.Children.Add(shadow);
        _suggestHost.Children.Add(_suggestBody);
        Grid.SetRowSpan(_suggestHost, 4);
        Grid.SetColumnSpan(_suggestHost, 2);
        Root.Children.Add(_suggestHost);
    }

    // ───────────────────────────── typing ─────────────────────────────

    private void SetAddressText(string text)
    {
        _programmaticText = text;
        _address.Text = text;
        _address.SelectionStart = text.Length;
    }

    /// <summary>The bar text changed: suggestions are needed only if it was typed by hand.</summary>
    private void OnAddressTextChanged()
    {
        if (!AddressFocused || _address.Text == _programmaticText) return;
        OnAddressTyped();
    }

    /// <summary>A letter typed: bookmarks at once, engine suggestions after a short pause (timer).</summary>
    private void OnAddressTyped()
    {
        var q = _address.Text.Trim();
        if (q.Length == 0) { HideSuggestions(); return; }
        _suggestBookmarks.Clear();
        if (!IsOther) _suggestBookmarks.AddRange(MatchBookmarks(q)); // bookmarks belong to the open profile
        // A site address is not a search query: engine suggestions are not needed (bookmarks are).
        if (!SiteSuggest.IsQuery(q)) { _suggestWeb.Clear(); _suggestSites.Clear(); }
        ShowSuggestions(q);
        _suggestTimer.Stop();
        _suggestTimer.Start();
    }

    private void HideSuggestions()
    {
        _suggestTimer?.Stop();
        _suggestCts?.Cancel();
        _suggestActive = -1;
        _suggestBookmarks.Clear();
        _suggestSites.Clear();
        _suggestWeb.Clear();
        CloseSuggestHost();
    }

    // ───────────────────────────── bookmarks in suggestions ─────────────────────────────

    /// <summary>
    /// Up to five bookmarks that best match the typed text: by title and address, and likewise the text typed
    /// in the other layout (a word typed with the wrong layout on).
    /// </summary>
    internal static List<BookmarkNode> MatchBookmarks(string q)
    {
        if (!Session.Ui.SuggestBookmarks) return [];
        var variants = new[] { q.ToLowerInvariant(), KeyboardLayout.ToRussian(q), KeyboardLayout.ToEnglish(q) }
            .Distinct().Select(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Length > 0).ToList();
        var seen = new HashSet<string>();
        return Session.Bookmarks.AllLinks()
            .Select((n, i) => (Node: n, Index: i, Score: variants.Max(w => BookmarkScore(n, w))))
            .Where(x => x.Score > 0 && seen.Add(BookmarkStore.Key(x.Node.Url!)))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Index)
            .Take(SuggestBookmarksMax).Select(x => x.Node).ToList();
    }

    /// <summary>How well a bookmark matches: every query word must be in the title or address; a word start is worth more.</summary>
    private static int BookmarkScore(BookmarkNode n, string[] words)
    {
        var title = n.Title.ToLowerInvariant();
        var url = n.Url!.ToLowerInvariant();
        foreach (var prefix in new[] { "https://", "http://" })
            if (url.StartsWith(prefix)) { url = url[prefix.Length..]; break; }
        if (url.StartsWith("www.")) url = url[4..];
        var score = 0;
        foreach (var w in words)
        {
            var at = title.IndexOf(w, StringComparison.Ordinal);
            if (at == 0) score += 30;
            else if (at > 0 && !char.IsLetterOrDigit(title[at - 1])) score += 22;
            else if (at > 0) score += 10;
            else if (url.StartsWith(w, StringComparison.Ordinal)) score += 18;
            else if (url.Contains(w, StringComparison.Ordinal)) score += 5;
            else return 0;
        }
        if (title.StartsWith(string.Join(' ', words), StringComparison.Ordinal)) score += 20;
        return score;
    }

    // ───────────────────────────── engine suggestions ─────────────────────────────

    private async Task LoadSuggestionsAsync()
    {
        var q = _address.Text.Trim();
        _suggestCts?.Cancel();
        if (!SiteSuggest.IsQuery(q)) return;
        var cts = _suggestCts = new CancellationTokenSource();
        _ = LoadSitesAsync(q, cts.Token);
        try
        {
            var list = await SearchSuggest.FetchAsync(_ui.SearchEngine, q, cts.Token);
            if (cts.IsCancellationRequested || !AddressFocused || _address.Text.Trim() != q) return;
            _suggestWeb.Clear();
            _suggestWeb.AddRange(list);
            ShowSuggestions(q);
        }
        catch (OperationCanceledException) { }
        // No network etc. — just without engine suggestions (bookmarks stay).
        catch
        {
            if (cts != _suggestCts || cts.IsCancellationRequested) return;
            _suggestWeb.Clear();
            ShowSuggestions(q);
        }
    }

    private async Task LoadSitesAsync(string q, CancellationToken ct)
    {
        try
        {
            var sites = await SiteSuggest.FindAsync(q, ct);
            if (ct.IsCancellationRequested || !AddressFocused || _address.Text.Trim() != q || sites.SequenceEqual(_suggestSites)) return;
            _suggestSites.Clear();
            _suggestSites.AddRange(sites);
            ShowSuggestions(q);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── list ─────────────────────────────

    /// <summary>Draws the list: bookmarks on top (their icons), a thin line, engine suggestions below (magnifier).</summary>
    private void ShowSuggestions(string typed)
    {
        _suggestTyped = _address.Text;
        _suggestActive = -1;
        _suggestRows.Clear();
        _suggestFill.Clear();
        _suggestList.Children.Clear();
        var sites = SiteSuggest.Without(_suggestSites, _suggestBookmarks.Select(n => n.Url!)).ToList();
        if (_suggestBookmarks.Count + sites.Count + _suggestWeb.Count == 0)
        {
            CloseSuggestHost();
            return;
        }

        var text = new SolidColorBrush(Look.Text);
        var muted = new SolidColorBrush(Look.PopupMuted);
        foreach (var node in _suggestBookmarks)
            AddSite(SiteIcon(node.Url!), node.Title.Length > 0 ? node.Title : node.Url!, node.Url!);
        foreach (var site in sites) AddSite(ServiceIcon(site), site.Title, site.Url);
        void AddSite(FrameworkElement icon, string title, string url)
        {
            var body = new Grid();
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            body.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            body.Children.Add(new TextBlock
            {
                Text = title, FontSize = 14, Foreground = text,
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            });
            var host = new TextBlock
            {
                Text = BookmarkHost(url), FontSize = 12.5, Foreground = muted, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(12, 0, 0, 0),
            };
            Grid.SetColumn(host, 1);
            body.Children.Add(host);
            AddSuggestRow(icon, body, url);
        }
        if (_suggestRows.Count > 0 && _suggestWeb.Count > 0)
            _suggestList.Children.Add(new Border
            {
                Height = 1, Background = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF)), Margin = new Thickness(10, 4, 10, 4),
            });
        foreach (var web in _suggestWeb)
            AddSuggestRow(Glyph(""), SuggestText(typed, web), web);

        OpenSuggestHost();
    }

    /// <summary>Row glyph icon (magnifier of engine suggestions) — same width as a bookmark icon: texts align.</summary>
    private static FrameworkElement Glyph(string glyph) => new FontIcon
    {
        Glyph = glyph, FontFamily = Look.IconFont, FontSize = 13, Foreground = new SolidColorBrush(Look.PopupMuted),
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
    };

    /// <summary>Bookmark site icon: the saved page icon, a globe until there is one.</summary>
    private FrameworkElement SiteIcon(string url) => IconHolder(async () => await Icons.ForBookmarkAsync(url));

    private FrameworkElement ServiceIcon(SiteSuggest.Service site) =>
        IconHolder(async () => await SiteSuggest.IconAsync(site) is { } bytes ? await TabIcons.DecodeAsync(bytes) : null);

    private FrameworkElement IconHolder(Func<Task<BitmapImage?>> load)
    {
        var holder = new Grid();
        holder.Children.Add(Glyph(""));
        var size = Math.Clamp(_ui.BookmarkIconPx, 12, 28); // "Site icon size", as in the WPF version
        var image = new Image { Width = size, Height = size };
        holder.Children.Add(image);
        _ = FillIconAsync(image, holder, load);
        return holder;
    }

    private async Task FillIconAsync(Image image, Grid holder, Func<Task<BitmapImage?>> load)
    {
        try
        {
            if (await load() is not { } icon) return;
            image.Source = icon;
            holder.Children.RemoveAt(0); // the globe only for an entry without an icon: otherwise it shows through the icon's transparent parts
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>A list row: icon on the left, content; choosing puts <paramref name="fill"/> into the address bar.</summary>
    private void AddSuggestRow(FrameworkElement icon, FrameworkElement body, string fill)
    {
        var content = new Grid { Margin = new Thickness(12, 7, 12, 7) };
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(Math.Clamp(_ui.BookmarkIconPx, 16, 28)) });
        content.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        icon.Margin = new Thickness(0);
        body.Margin = new Thickness(12, 0, 0, 0);
        Grid.SetColumn(body, 1);
        content.Children.Add(icon);
        content.Children.Add(body);

        var hover = new Border { CornerRadius = new CornerRadius(7), Background = new SolidColorBrush(Colors.Transparent) };
        var cell = new HandGrid { Background = new SolidColorBrush(Colors.Transparent) };
        cell.Children.Add(hover);
        cell.Children.Add(content);
        var index = _suggestRows.Count;
        cell.PointerEntered += (_, _) => SelectSuggestion(index, fillText: false);
        // On press, not release: by release the bar could already have lost focus and closed the list.
        cell.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            SetAddressText(fill);
            HideSuggestions();
            OpenFromAddress(AddressTarget(fill), newTab: false, ActiveContext);
        };
        _suggestRows.Add(hover);
        _suggestFill.Add(fill);
        _suggestList.Children.Add(cell);
    }

    /// <summary>Bookmark site for a suggestion row: without "https://" and "www.".</summary>
    internal static string BookmarkHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return url;
        var host = uri.Host;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }

    /// <summary>Suggestion text: the typed part in regular type, the engine's completion in bold (as in Google).</summary>
    private static TextBlock SuggestText(string typed, string text)
    {
        var tb = new TextBlock
        {
            FontSize = 14, Foreground = new SolidColorBrush(Look.Text), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (SearchText.StartsWith(text, typed) && text.Length > typed.Length)
        {
            tb.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text[..typed.Length] });
            tb.Inlines.Add(new Microsoft.UI.Xaml.Documents.Run { Text = text[typed.Length..], FontWeight = Microsoft.UI.Text.FontWeights.SemiBold });
        }
        else tb.Text = text;
        return tb;
    }

    private void SelectSuggestion(int index, bool fillText)
    {
        _suggestActive = index;
        for (var i = 0; i < _suggestRows.Count; i++)
            _suggestRows[i].Background = new SolidColorBrush(i == index ? Look.RowHover : Colors.Transparent);
        if (!fillText) return;
        SetAddressText(index >= 0 && index < _suggestFill.Count ? _suggestFill[index] : _suggestTyped);
    }

    private void AddressSuggest_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!_suggestShown || _suggestRows.Count == 0) return;
        switch (e.Key)
        {
            case VirtualKey.Down or VirtualKey.Up:
                e.Handled = true;
                var next = _suggestActive + (e.Key == VirtualKey.Down ? 1 : -1);
                if (next >= _suggestRows.Count) next = -1;
                if (next < -1) next = _suggestRows.Count - 1;
                SelectSuggestion(next, fillText: true);
                break;
            case VirtualKey.Escape:
                // The first Esc closes suggestions (and returns the typed text), the second, as before, leaves the bar.
                e.Handled = true;
                if (_suggestActive >= 0) SetAddressText(_suggestTyped);
                HideSuggestions();
                break;
            case VirtualKey.Enter:
                HideSuggestions(); // the address bar handles Enter from here: search what is in it
                break;
        }
    }

    // ───────────────────────────── show and hide ─────────────────────────────

    /// <summary>
    /// The list slides down from under the address bar: slightly shifted up and fading in. Duration and fade are
    /// in settings ("Search" → "Suggestions list"). While the list is open, new letters only change rows — no new animation.
    /// </summary>
    private void OpenSuggestHost()
    {
        if (_addressFrame.XamlRoot == null) return;
        var at = _addressFrame.TransformToVisual(Root).TransformPoint(new Windows.Foundation.Point(0, _addressFrame.ActualHeight + 4));
        _suggestBody.Width = _addressFrame.ActualWidth;
        _suggestHost.Margin = new Thickness(at.X, at.Y, 0, 0);
        if (_suggestShown) return;
        _suggestShown = true;
        _suggestVersion++;
        _suggestHost.Visibility = Visibility.Visible;
        _suggestHost.IsHitTestVisible = true;
        var ms = Math.Clamp(_ui.SuggestAnimationMs, 0, 600); // like the slider in settings (WPF: up to 600 ms)
        if (ms < 1)
        {
            Motion.SetOpacity(_suggestHost, 1);
            Motion.SetTranslation(_suggestHost, System.Numerics.Vector3.Zero);
            return;
        }
        var time = TimeSpan.FromMilliseconds(ms);
        Motion.SetOpacity(_suggestHost, _ui.SuggestAnimationFade ? 0 : 1);
        Motion.SetTranslation(_suggestHost, new System.Numerics.Vector3(0, -10, 0));
        if (_ui.SuggestAnimationFade) Motion.Fade(_suggestHost, 1, time);
        Motion.Translate(_suggestHost, System.Numerics.Vector3.Zero, time);
    }

    private void CloseSuggestHost()
    {
        if (!_suggestShown || _suggestHost == null) return;
        _suggestShown = false;
        var version = ++_suggestVersion;
        _suggestHost.IsHitTestVisible = false;
        Motion.Fade(_suggestHost, 0, Motion.Hide, () =>
        {
            if (version == _suggestVersion) _suggestHost.Visibility = Visibility.Collapsed;
        });
    }

    // ───────────────────────────── search buttons ─────────────────────────────

    /// <summary>Redraws the search buttons from settings (at start; settings are stage 12).</summary>
    private void RenderSearchButtons()
    {
        _searchButtons.Children.Clear();
        foreach (var b in (_ui.SearchButtons ?? SearchButton.Defaults()).Where(b => b.On))
        {
            var target = b;
            var button = Look.Button(SearchButtonIcon(b, 16), SearchButtonWidth, 26, "",
                () => RunSearchButton(target, IsControlDown()));
            button.Margin = new Thickness(0);
            Hint.Attach(button, b.Hint.Length > 0 ? b.Hint : b.Name, this, HintSide.Below);
            // Wheel click — in a new tab.
            button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
            {
                if (e.GetCurrentPoint(button).Properties.PointerUpdateKind != Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased) return;
                e.Handled = true;
                RunSearchButton(target, newTab: true);
            }), true);
            _searchButtons.Children.Add(button);
        }
        using (Motion.Instantly()) ShowSearchButtons(AddressFocused);
    }

    private static bool IsControlDown() =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private const double SearchButtonWidth = 30;
    /// <summary>As long as the same movement on the start page (.sbtn in tablo.css).</summary>
    private static readonly TimeSpan SearchButtonsTime = TimeSpan.FromMilliseconds(200);
    private bool _searchButtonsShown;

    private void UpdateSearchButtonsVisibility()
    {
        if (_searchButtonsShown != AddressFocused) ShowSearchButtons(AddressFocused);
    }

    /// <summary>
    /// The buttons unfold from the right end of the bar and fold back into it, as on the start page: there each one's width grows from zero,
    /// here the same picture is made by composition (shift + scale + opacity), without a layout pass per frame.
    /// The buttons lie over the bar and the text gives way by its margin at once: otherwise the page title, centred in the bar,
    /// would jump when the folded buttons are removed.
    /// </summary>
    private void ShowSearchButtons(bool show)
    {
        _searchButtonsShown = show;
        var buttons = _searchButtons.Children;
        _address.Margin = new Thickness(0, 0, show ? buttons.Count * SearchButtonWidth + _searchButtons.Margin.Right : 0, 0);
        _searchButtons.IsHitTestVisible = show;
        if (show && _searchButtons.Visibility == Visibility.Collapsed)
        {
            using (Motion.Instantly()) Fold(1);
            _searchButtons.Visibility = Visibility.Visible;
        }
        Fold(show ? 0 : 1, () =>
        {
            if (!_searchButtonsShown) _searchButtons.Visibility = Visibility.Collapsed; // not if the cursor came back meanwhile
        });
        if (buttons.Count == 0) _searchButtons.Visibility = Visibility.Collapsed;

        // 1 — everything is squeezed into the right end, 0 — in place.
        void Fold(float folded, Action? done = null)
        {
            var easing = Motion.EaseLikePage(_searchButtons);
            for (var i = 0; i < buttons.Count; i++)
            {
                var toEnd = (float)((buttons.Count - i - 0.5) * SearchButtonWidth);
                Motion.Translate(buttons[i], new System.Numerics.Vector3(toEnd * folded, 0, 0), SearchButtonsTime, null, easing);
                Motion.Scale(buttons[i], 1 - folded, SearchButtonsTime, null, easing);
                Motion.Fade(buttons[i], 1 - folded, SearchButtonsTime, i == buttons.Count - 1 ? done : null, easing);
            }
        }
    }

    /// <summary>Button icon: built-in search — magnifier, otherwise a picture (from the program or own) or a letter.</summary>
    internal static FrameworkElement SearchButtonIcon(SearchButton b, double size)
    {
        if (b.Builtin)
            return new FontIcon
            {
                Glyph = "", FontFamily = Look.IconFont, FontSize = size * 0.85, Foreground = new SolidColorBrush(Look.Text),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            };
        var image = new Image { Width = size, Height = size, Stretch = Stretch.Uniform, IsHitTestVisible = false };
        if (!string.IsNullOrEmpty(b.Icon))
        {
            if (b.Icon.StartsWith("res:"))
            {
                var path = Path.Combine(AppContext.BaseDirectory, "Assets", $"search-{b.Icon[4..]}.png");
                if (File.Exists(path))
                {
                    image.Source = new BitmapImage(new Uri(path)) { DecodePixelType = DecodePixelType.Logical };
                    return image;
                }
            }
            else if (b.Icon.StartsWith("data:") && b.Icon.IndexOf("base64,", StringComparison.Ordinal) is var i and >= 0)
            {
                _ = SetDataIconAsync(image, b.Icon[(i + 7)..]);
                return image;
            }
        }
        var name = b.Name.Length > 0 ? b.Name : UrlUtil.HostOf(b.Url);
        var letter = new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = new SolidColorBrush(Color.FromArgb(255, 0x4A, 0x4A, 0x52)),
            Child = new TextBlock
            {
                Text = name.Length > 0 ? char.ToUpperInvariant(name[0]).ToString() : "?", FontSize = size * 0.6,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
        return letter;
    }

    private static async Task SetDataIconAsync(Image image, string base64)
    {
        try { image.Source = await TabIcons.DecodeAsync(Convert.FromBase64String(base64)); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Search button: the typed text goes to its service (the built-in one — to the chosen engine). Ctrl or wheel click — in a new tab.</summary>
    private void RunSearchButton(SearchButton b, bool newTab)
    {
        var q = _address.Text.Trim();
        if (q.Length == 0) { FocusAddress(); return; }
        HideSuggestions();
        OpenFromAddress(b.Builtin ? AddressTarget(q) : b.UrlFor(q), newTab, ActiveContext);
    }
}
