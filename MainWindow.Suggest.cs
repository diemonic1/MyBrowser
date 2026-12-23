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
/// Подсказки под строкой адреса (этап 5 плана; в WPF-версии — MainWindow.Suggest.cs): пока набирают текст (не адрес),
/// список подсказок той же поисковой системы, которой ищет строка (Google или Яндекс). Сверху — до пяти подходящих
/// закладок (сразу, без сети; с учётом другой раскладки), под тонкой чертой — подсказки поисковика, когда придут.
/// Стрелки выбирают подсказку и подставляют её в строку, Enter — искать, Esc — закрыть список, щелчок — искать выбранное.
/// Между ними — популярные сервисы (SiteSuggest). Запросы к поисковикам уходят только из набранного вами текста.
///
/// Справа в строке — кнопки поиска (как на стартовой): обычный поиск, Claude, ChatGPT, YouTube и свои. Видны, только пока
/// курсор в строке адреса.
///
/// Список — обычный элемент поверх страницы: в WinUI это работает без отдельных окон (в WPF-версии для этого был
/// отдельный прозрачный Window, иначе страница мигала на каждую букву).
/// </summary>
public sealed partial class MainWindow
{
    private static readonly HttpClient SuggestHttp = new() { Timeout = TimeSpan.FromSeconds(4) };
    private const int SuggestMax = 8;
    private const int SuggestBookmarksMax = 5;

    private Grid _suggestHost = null!;
    private Border _suggestBody = null!;
    private StackPanel _suggestList = null!;
    private StackPanel _searchButtons = null!;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer _suggestTimer = null!;
    private CancellationTokenSource? _suggestCts;

    private readonly List<Border> _suggestRows = new();
    /// <summary>Что подставить в строку при выборе стрелками или щелчком: адрес закладки или текст подсказки.</summary>
    private readonly List<string> _suggestFill = new();
    private int _suggestActive = -1;
    /// <summary>Что набрано руками — вернуть в строку, когда стрелками ушли с подсказок обратно.</summary>
    private string _suggestTyped = "";
    /// <summary>Подходящие закладки — сверху списка. Ищутся сразу на каждую букву: они свои, без сети.</summary>
    private readonly List<BookmarkNode> _suggestBookmarks = new();
    /// <summary>Подсказки поисковика — под чертой. Остаются от прошлой буквы, пока не придут новые (без мигания).</summary>
    private readonly List<string> _suggestWeb = new();
    /// <summary>Популярные сервисы (SiteSuggest) — под закладками, над чертой.</summary>
    private readonly List<SiteSuggest.Service> _suggestSites = new();

    private bool _suggestShown;
    private int _suggestVersion;
    /// <summary>Текст, который в строку поставила сама программа (адрес страницы, выбор стрелками): это не набор.</summary>
    private string? _programmaticText = "";

    /// <summary>Таймер, кнопки поиска справа в строке и клавиши. Список подсказок строится в <see cref="BuildOverlays"/>.</summary>
    private void InitSuggest(Grid inner)
    {
        _suggestTimer = DispatcherQueue.CreateTimer();
        _suggestTimer.Interval = TimeSpan.FromMilliseconds(120);
        _suggestTimer.IsRepeating = false;
        _suggestTimer.Tick += async (_, _) => await LoadSuggestionsAsync();

        _searchButtons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 2, 0) };
        Grid.SetColumn(_searchButtons, 1);
        inner.Children.Add(_searchButtons);
        RenderSearchButtons();

        _address.PreviewKeyDown += AddressSuggest_KeyDown;
        Activated += (_, e) => { if (e.WindowActivationState == WindowActivationState.Deactivated) HideSuggestions(); };
        Root.SizeChanged += (_, _) => HideSuggestions();
    }

    /// <summary>Тело списка: подложка с тенью и сама рамка. Добавляется в окно поверх страницы.</summary>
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
        PanelShadow.Attach(shadow, 10, bg);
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

    // ───────────────────────────── набор текста ─────────────────────────────

    private void SetAddressText(string text)
    {
        _programmaticText = text;
        _address.Text = text;
        _address.SelectionStart = text.Length;
    }

    /// <summary>В строке изменился текст: подсказки нужны, только если его набрали руками.</summary>
    private void OnAddressTextChanged()
    {
        if (!AddressFocused || _address.Text == _programmaticText) return;
        OnAddressTyped();
    }

    /// <summary>Набрали букву: закладки — сразу, подсказки поисковика — после короткой паузы (таймер).</summary>
    private void OnAddressTyped()
    {
        var q = _address.Text.Trim();
        if (q.Length == 0) { HideSuggestions(); return; }
        _suggestBookmarks.Clear();
        _suggestBookmarks.AddRange(MatchBookmarks(q));
        // Адрес сайта — не поисковый запрос: подсказки поисковика не нужны (закладки — нужны).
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

    // ───────────────────────────── закладки в подсказках ─────────────────────────────

    /// <summary>
    /// До пяти закладок, которые лучше всего подходят к набранному: по названию и адресу, и так же — набранное
    /// в другой раскладке («ghbdtn» найдёт «привет», «куьфлу» — «remake»).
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

    /// <summary>Насколько закладка подходит: каждое слово запроса должно найтись в названии или адресе; начало слова ценнее.</summary>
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

    // ───────────────────────────── подсказки поисковика ─────────────────────────────

    private async Task LoadSuggestionsAsync()
    {
        var q = _address.Text.Trim();
        _suggestCts?.Cancel();
        if (!SiteSuggest.IsQuery(q)) return;
        var cts = _suggestCts = new CancellationTokenSource();
        _ = LoadSitesAsync(q, cts.Token);
        try
        {
            var list = await FetchSuggestionsAsync(_ui.SearchEngine, q, cts.Token);
            if (cts.IsCancellationRequested || !AddressFocused || _address.Text.Trim() != q) return;
            _suggestWeb.Clear();
            _suggestWeb.AddRange(list);
            ShowSuggestions(q);
        }
        catch (OperationCanceledException) { }
        // Нет сети и т. п. — просто без подсказок поисковика (закладки остаются).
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

    /// <summary>Подсказки для запроса от поисковика строки адреса. Оба отвечают в одном виде: ["запрос", ["подсказка", …]].</summary>
    internal static async Task<List<string>> FetchSuggestionsAsync(SearchEngine engine, string q, CancellationToken ct)
    {
        var url = (engine == SearchEngine.Yandex
            ? "https://suggest.yandex.ru/suggest-ff.cgi?uil=ru&part="
            : "https://suggestqueries.google.com/complete/search?client=firefox&hl=ru&ie=utf-8&oe=utf-8&q=")
            + Uri.EscapeDataString(q);
        using var resp = await SuggestHttp.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        var json = await resp.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var result = new List<string>();
        if (doc.RootElement.ValueKind == JsonValueKind.Array && doc.RootElement.GetArrayLength() > 1
            && doc.RootElement[1].ValueKind == JsonValueKind.Array)
            foreach (var s in doc.RootElement[1].EnumerateArray())
                if (s.ValueKind == JsonValueKind.String && s.GetString() is { Length: > 0 } text && result.Count < SuggestMax)
                    result.Add(text);
        return result;
    }

    // ───────────────────────────── список ─────────────────────────────

    /// <summary>Рисует список: сверху закладки (их иконки), тонкая черта, ниже подсказки поисковика (лупа).</summary>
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
        var muted = new SolidColorBrush(Look.Muted);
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

    /// <summary>Значок-глиф строки (лупа у подсказок поисковика) — той же ширины, что иконка закладки: тексты на одной линии.</summary>
    private static FrameworkElement Glyph(string glyph) => new FontIcon
    {
        Glyph = glyph, FontFamily = Look.IconFont, FontSize = 13, Foreground = new SolidColorBrush(Look.Muted),
        VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center,
    };

    /// <summary>Значок сайта закладки: сохранённый значок страницы, пока его нет — глобус.</summary>
    private FrameworkElement SiteIcon(string url) => IconHolder(async () => await Icons.ForBookmarkAsync(url));

    private FrameworkElement ServiceIcon(SiteSuggest.Service site) =>
        IconHolder(async () => await SiteSuggest.IconAsync(site) is { } bytes ? await TabIcons.DecodeAsync(bytes) : null);

    private FrameworkElement IconHolder(Func<Task<BitmapImage?>> load)
    {
        var holder = new Grid();
        holder.Children.Add(Glyph(""));
        var size = Math.Clamp(_ui.BookmarkIconPx, 12, 28); // «Размер иконок сайтов», как в WPF-версии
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
            holder.Children.RemoveAt(0); // глобус — только у записи без значка: иначе он просвечивает сквозь прозрачные места значка
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Строка списка: значок слева, содержимое; выбор подставляет <paramref name="fill"/> в строку адреса.</summary>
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
        // По нажатию, а не по отпусканию: к отпусканию строка могла бы уже потерять фокус и закрыть список.
        cell.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            SetAddressText(fill);
            HideSuggestions();
            OpenFromAddress(AddressTarget(fill), newTab: false);
        };
        _suggestRows.Add(hover);
        _suggestFill.Add(fill);
        _suggestList.Children.Add(cell);
    }

    /// <summary>Сайт закладки для строки подсказки: без «https://» и «www.».</summary>
    internal static string BookmarkHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return url;
        var host = uri.Host;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }

    /// <summary>Текст подсказки: набранная часть обычным шрифтом, дописанная поисковиком — жирным (как у Google).</summary>
    private static TextBlock SuggestText(string typed, string text)
    {
        var tb = new TextBlock
        {
            FontSize = 14, Foreground = new SolidColorBrush(Look.Text), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (text.StartsWith(typed, StringComparison.CurrentCultureIgnoreCase) && text.Length > typed.Length)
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
            _suggestRows[i].Background = new SolidColorBrush(i == index ? Look.CardHover : Colors.Transparent);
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
                // Первый Esc закрывает подсказки (и возвращает набранное), второй — как раньше, уходит из строки.
                e.Handled = true;
                if (_suggestActive >= 0) SetAddressText(_suggestTyped);
                HideSuggestions();
                break;
            case VirtualKey.Enter:
                HideSuggestions(); // дальше Enter обработает строка адреса: искать то, что в ней
                break;
        }
    }

    // ───────────────────────────── показ и скрытие ─────────────────────────────

    /// <summary>
    /// Список выезжает вниз из-под строки адреса: чуть сдвинут вверх и проявляется. Длительность и проявление —
    /// в настройках («Поиск» → «Список подсказок»). Пока список открыт, новые буквы только меняют строки — без новой анимации.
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
        var ms = Math.Clamp(_ui.SuggestAnimationMs, 0, 600); // как ползунок в настройках (WPF: до 600 мс)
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

    // ───────────────────────────── кнопки поиска ─────────────────────────────

    /// <summary>Перерисовывает кнопки поиска по настройкам (при запуске; настройки — этап 12).</summary>
    private void RenderSearchButtons()
    {
        _searchButtons.Children.Clear();
        foreach (var b in (_ui.SearchButtons ?? SearchButton.Defaults()).Where(b => b.On))
        {
            var target = b;
            var button = Look.Button(SearchButtonIcon(b, 16), 30, 26, "",
                () => RunSearchButton(target, IsControlDown()));
            button.Margin = new Thickness(0);
            Hint.Attach(button, b.Hint.Length > 0 ? b.Hint : b.Name, this, HintSide.Below);
            // Колёсико — в новой вкладке.
            button.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
            {
                if (e.GetCurrentPoint(button).Properties.PointerUpdateKind != Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased) return;
                e.Handled = true;
                RunSearchButton(target, newTab: true);
            }), true);
            _searchButtons.Children.Add(button);
        }
        UpdateSearchButtonsVisibility();
    }

    private static bool IsControlDown() =>
        Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private void UpdateSearchButtonsVisibility() =>
        _searchButtons.Visibility = AddressFocused ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Иконка кнопки: встроенный поиск — лупа, иначе картинка (из программы или своя) или буква.</summary>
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

    /// <summary>Кнопка поиска: набранный текст — в её сервис (встроенная — выбранным поисковиком). Ctrl или колёсико — в новой вкладке.</summary>
    private void RunSearchButton(SearchButton b, bool newTab)
    {
        var q = _address.Text.Trim();
        if (q.Length == 0) { FocusAddress(); return; }
        HideSuggestions();
        OpenFromAddress(b.Builtin ? AddressTarget(q) : b.UrlFor(q), newTab);
    }
}
