using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Поисковые подсказки под строкой адреса: пока набирают текст (не адрес), список подсказок той же поисковой системы,
/// которой ищет строка адреса (Google или Яндекс — в настройках «Поиск»). Как на стартовой странице: стрелки выбирают
/// подсказку и подставляют её в строку, Enter — искать, Esc — закрыть список, щелчок — искать выбранное.
/// Запросы к поисковику уходят только из набранного вами текста.
///
/// Сверху списка — до пяти подходящих закладок (сразу, без сети; с учётом другой раскладки), под тонкой чертой —
/// подсказки поисковика, когда придут.
///
/// Справа в строке — кнопки поиска (как на стартовой): обычный поиск, Claude, ChatGPT, YouTube и свои
/// (настраиваются там же). Видны, только пока курсор в строке адреса.
/// </summary>
public partial class MainWindow
{
    private static readonly HttpClient SuggestHttp = new() { Timeout = TimeSpan.FromSeconds(4) };
    private const int SuggestMax = 8;

    private readonly DispatcherTimer _suggestTimer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(120) };
    private CancellationTokenSource? _suggestCts;
    private readonly List<Border> _suggestItems = new();
    private int _suggestActive = -1;
    /// <summary>Что набрано руками — вернуть в строку, когда стрелками ушли с подсказок обратно.</summary>
    private string _suggestTyped = "";
    /// <summary>Текст строки меняет сама программа (выбор стрелками) — это не набор, подсказки не перезапрашиваем.</summary>
    private bool _suggestSetting;

    private void InitSuggest()
    {
        AddressBox.TextChanged += (_, _) =>
        {
            if (_suggestSetting || !AddressBox.IsKeyboardFocusWithin) return;
            OnAddressTyped();
        };
        _suggestTimer.Tick += async (_, _) =>
        {
            _suggestTimer.Stop();
            await LoadSuggestionsAsync();
        };
        AddressBox.PreviewKeyDown += AddressSuggest_KeyDown;
        AddressBox.LostKeyboardFocus += (_, _) => { HideSuggestions(); UpdateSearchButtonsVisibility(); };
        AddressBox.GotKeyboardFocus += (_, _) => UpdateSearchButtonsVisibility();
        RenderSearchButtons();
        Deactivated += (_, _) => HideSuggestions();
        LocationChanged += (_, _) => HideSuggestions();
        SizeChanged += (_, _) => HideSuggestions();
    }

    private void HideSuggestions()
    {
        _suggestTimer.Stop();
        _suggestCts?.Cancel();
        CloakSuggestWindow();
        _suggestActive = -1;
        _suggestBookmarks.Clear();
        _suggestWeb.Clear();
    }

    // ───────────────────────────── закладки в подсказках ─────────────────────────────

    private const int SuggestBookmarksMax = 5;
    /// <summary>Подходящие закладки — сверху списка. Ищутся сразу на каждую букву: они свои, без сети.</summary>
    private readonly List<BookmarkNode> _suggestBookmarks = new();
    /// <summary>Подсказки поисковика — под чертой. Остаются от прошлой буквы, пока не придут новые (без мигания).</summary>
    private readonly List<string> _suggestWeb = new();
    /// <summary>Что подставить в строку при выборе стрелками: адрес закладки или текст подсказки.</summary>
    private readonly List<string> _suggestFill = new();

    /// <summary>Набрали букву: закладки — сразу, подсказки поисковика — после короткой паузы (таймер).</summary>
    private void OnAddressTyped()
    {
        var q = AddressBox.Text.Trim();
        if (q.Length == 0) { HideSuggestions(); return; }
        _suggestBookmarks.Clear();
        _suggestBookmarks.AddRange(MatchBookmarks(q));
        // Адрес сайта — не поисковый запрос: подсказки поисковика не нужны (закладки — нужны).
        if (q.Length < 2 || UrlUtil.IsSettings(q) || UrlUtil.TryNormalizeSite(q) != null) _suggestWeb.Clear();
        ShowSuggestions(q);
        _suggestTimer.Stop();
        _suggestTimer.Start();
    }

    /// <summary>
    /// До пяти закладок, которые лучше всего подходят к набранному: по названию и адресу, и так же — набранное
    /// в другой раскладке («ghbdtn» найдёт «привет», «куьфлу» — «remake»).
    /// </summary>
    private static List<BookmarkNode> MatchBookmarks(string q)
    {
        var variants = new[] { q.ToLowerInvariant(), KeyboardLayout.ToRussian(q), KeyboardLayout.ToEnglish(q) }
            .Distinct().Select(v => v.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Where(w => w.Length > 0).ToList();
        var seen = new HashSet<string>();
        return _bookmarks.AllLinks()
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

    private async Task LoadSuggestionsAsync()
    {
        var q = AddressBox.Text.Trim();
        _suggestCts?.Cancel();
        if (q.Length < 2 || UrlUtil.IsSettings(q) || UrlUtil.TryNormalizeSite(q) != null) return;
        var cts = _suggestCts = new CancellationTokenSource();
        try
        {
            var list = await FetchSuggestionsAsync(_ui.SearchEngine, q, cts.Token);
            if (cts.IsCancellationRequested || !AddressBox.IsKeyboardFocusWithin || AddressBox.Text.Trim() != q) return;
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

    /// <summary>Подсказки для запроса от поисковика строки адреса. Оба отвечают в одном виде: ["запрос", ["подсказка", …]].</summary>
    private static async Task<List<string>> FetchSuggestionsAsync(SearchEngine engine, string q, CancellationToken ct)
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

    /// <summary>Рисует список: сверху закладки (их иконки), тонкая черта, ниже подсказки поисковика (лупа).</summary>
    private void ShowSuggestions(string typed)
    {
        _suggestTyped = AddressBox.Text;
        _suggestActive = -1;
        _suggestItems.Clear();
        _suggestFill.Clear();
        SuggestList.Children.Clear();
        var any = _suggestBookmarks.Count + _suggestWeb.Count > 0;
        // Подсказок нет — содержимое прячется, а сам попап остаётся открытым: закрывать и открывать его заново на каждую
        // букву — мигание. Закрывает его HideSuggestions (ушли из строки, Esc, Enter).
        SuggestContent().Visibility = any ? Visibility.Visible : Visibility.Collapsed;
        if (!any) return;

        foreach (var node in _suggestBookmarks)
        {
            var url = node.Url!;
            var text = new DockPanel();
            var host = new TextBlock
            {
                Text = BookmarkHost(url), FontSize = 12.5, Foreground = (Brush)FindResource("MutedBrush"),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0),
            };
            DockPanel.SetDock(host, Dock.Right);
            text.Children.Add(host);
            text.Children.Add(new TextBlock
            {
                Text = node.Title.Length > 0 ? node.Title : url, FontSize = 14, Foreground = (Brush)FindResource("TextBrush"),
                TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
            });
            // Иконка самой закладки (сайта), как на панели закладок.
            var icon = SiteIcon(url);
            icon.Margin = new Thickness(0, 0, 12, 0);
            AddSuggestRow(icon, text, url);
        }
        if (_suggestBookmarks.Count > 0 && _suggestWeb.Count > 0)
            SuggestList.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF)), Margin = new Thickness(10, 4, 10, 4) });
        foreach (var text in _suggestWeb)
            AddSuggestRow(GlyphIcon("\uE721"), SuggestText(typed, text), text);

        SuggestBox.Width = AddressFrame.ActualWidth;
        OpenSuggestWindow();
    }

    // ───────────────────────────── окно списка ─────────────────────────────

    /// <summary>
    /// Список подсказок — отдельное окно без рамки (как история), а не WPF Popup: прозрачный Popup поверх страницы
    /// при каждой перерисовке (а подсказки меняются на каждую букву) заставлял окно страницы перерисоваться — страница
    /// мигала. Окно не берёт фокус (WS_EX_NOACTIVATE): курсор остаётся в строке адреса, щелчки по строкам доходят.
    /// Содержимое описано в MainWindow.xaml внутри SuggestPopup и при первом показе переезжает сюда.
    /// </summary>
    private Window? _suggestWindow;
    private FrameworkElement? _suggestContent;

    /// <summary>Список виден (окно не спрятано).</summary>
    private bool _suggestShown;

    private bool SuggestOpen => _suggestShown;

    /// <summary>
    /// Спрятать список. Окно не закрывается и не прячется (Hide), а скрывается средствами DWM, и содержимое в нём
    /// срезается в пустоту: прозрачное окно при показе сначала показывает последний нарисованный кадр — после Hide это
    /// был бы прошлый список, мелькающий на кадр до выезда. Теперь последний кадр — пустой.
    /// </summary>
    private void CloakSuggestWindow()
    {
        if (_suggestWindow == null) return;
        _suggestShown = false;
        StopSuggestAnimation();
        if (_suggestContent != null) _suggestContent.Clip = Geometry.Empty;
        Native.Cloak(_suggestWindow, true);
    }

    private FrameworkElement SuggestContent()
    {
        if (_suggestContent == null)
        {
            _suggestContent = (FrameworkElement)SuggestPopup.Child;
            SuggestPopup.Child = null;
        }
        return _suggestContent;
    }

    private void OpenSuggestWindow()
    {
        if (_suggestWindow == null)
        {
            var w = new Window
            {
                Owner = this, Title = "Подсказки", WindowStyle = WindowStyle.None, AllowsTransparency = true,
                Background = Brushes.Transparent, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
                ShowActivated = false, Focusable = false, SizeToContent = SizeToContent.WidthAndHeight,
                Content = SuggestContent(),
            };
            Native.MakeNoActivate(w);
            // Окно показывается один раз и дальше живёт скрытым средствами DWM (см. CloakSuggestWindow).
            SuggestContent().Clip = Geometry.Empty;
            Native.Cloak(w, true);
            _suggestWindow = w;
            w.Show();
        }
        if (_suggestShown) return;
        _suggestShown = true;
        // Под строкой адреса с зазором 4; место на экране — в единицах WPF (с учётом масштаба монитора).
        var screen = AddressFrame.PointToScreen(new Point(0, AddressFrame.ActualHeight + 4));
        if (PresentationSource.FromVisual(AddressFrame)?.CompositionTarget is { } target)
            screen = target.TransformFromDevice.Transform(screen);
        _suggestWindow.Left = screen.X;
        _suggestWindow.Top = screen.Y;
        // Сначала — исходное состояние выезда (список ещё целиком за строкой адреса), потом окно открывается.
        AnimateSuggestOpen();
        Native.Cloak(_suggestWindow, false);
    }

    private readonly TranslateTransform _suggestSlide = new();

    /// <summary>
    /// Список выезжает вниз из-под строки адреса: сдвинут вверх на свою высоту и срезан по верхнему краю окна — виден
    /// только выехавший кусок. Длительность и проявление — в настройках («Поиск» → «Список подсказок»).
    /// </summary>
    private void AnimateSuggestOpen()
    {
        var content = SuggestContent();
        StopSuggestAnimation();
        var ms = _ui.SuggestAnimationMs;
        if (ms < 1) return;
        _suggestWindow!.UpdateLayout();
        var height = content.ActualHeight;
        if (height <= 0) return;
        content.RenderTransform = _suggestSlide;
        // Срез только сверху (по строке адреса); с боков и снизу — с запасом под тень.
        content.Clip = new RectangleGeometry(new Rect(-40, 0, content.ActualWidth + 80, height + 80));
        // Срез движется вместе с содержимым — сдвигаем его навстречу, чтобы край стоял на месте.
        var clipShift = new TranslateTransform();
        content.Clip.Transform = clipShift;
        var duration = new Duration(TimeSpan.FromMilliseconds(ms));
        var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
        var slide = new System.Windows.Media.Animation.DoubleAnimation(-height, 0, duration) { EasingFunction = ease };
        slide.Completed += (_, _) => { if (content.Clip?.Transform == clipShift) StopSuggestAnimation(); };
        _suggestSlide.BeginAnimation(TranslateTransform.YProperty, slide);
        clipShift.BeginAnimation(TranslateTransform.YProperty,
            new System.Windows.Media.Animation.DoubleAnimation(height, 0, duration) { EasingFunction = ease });
        if (_ui.SuggestAnimationFade)
            content.BeginAnimation(UIElement.OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, duration) { EasingFunction = ease });
    }

    private void StopSuggestAnimation()
    {
        if (_suggestContent is not { } content) return;
        _suggestSlide.BeginAnimation(TranslateTransform.YProperty, null);
        _suggestSlide.Y = 0;
        content.BeginAnimation(UIElement.OpacityProperty, null);
        content.Opacity = 1;
        content.Clip = null;
    }

    /// <summary>Значок-глиф для строки подсказки (лупа у подсказок поисковика).</summary>
    private TextBlock GlyphIcon(string glyph) => new()
    {
        Text = glyph, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13,
        Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
        // Ширина как у иконок закладок: тексты закладок и подсказок начинаются на одной линии.
        Width = _ui.BookmarkIconPx, TextAlignment = TextAlignment.Center, Margin = new Thickness(0, 0, 12, 0),
    };

    /// <summary>Строка списка: значок слева, содержимое; выбор подставляет <paramref name="fill"/> в строку адреса.</summary>
    private void AddSuggestRow(FrameworkElement icon, FrameworkElement body, string fill)
    {
        var row = new DockPanel();
        DockPanel.SetDock(icon, Dock.Left);
        row.Children.Add(icon);
        row.Children.Add(body);
        var item = new Border
        {
            Child = row, Padding = new Thickness(12, 7, 12, 7), CornerRadius = new CornerRadius(7),
            Background = Brushes.Transparent, Cursor = Cursors.Hand,
        };
        var index = _suggestItems.Count;
        item.MouseEnter += (_, _) => SelectSuggestion(index, fillText: false);
        // По нажатию, а не по отпусканию: к отпусканию строка могла бы уже потерять фокус и закрыть список.
        item.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            SetAddressText(fill);
            HideSuggestions();
            NavigateFromAddress();
        };
        _suggestItems.Add(item);
        _suggestFill.Add(fill);
        SuggestList.Children.Add(item);
    }

    /// <summary>Сайт закладки для строки подсказки: без «https://» и «www.».</summary>
    private static string BookmarkHost(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || string.IsNullOrEmpty(uri.Host)) return url;
        var host = uri.Host;
        return host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? host[4..] : host;
    }

    /// <summary>Текст подсказки: набранная часть обычным шрифтом, дописанная поисковиком — жирным (как у Google).</summary>
    private TextBlock SuggestText(string typed, string text)
    {
        var tb = new TextBlock
        {
            FontSize = 14, Foreground = (Brush)FindResource("TextBrush"), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        if (text.StartsWith(typed, StringComparison.CurrentCultureIgnoreCase) && text.Length > typed.Length)
        {
            tb.Inlines.Add(new System.Windows.Documents.Run(text[..typed.Length]));
            tb.Inlines.Add(new System.Windows.Documents.Run(text[typed.Length..]) { FontWeight = FontWeights.SemiBold });
        }
        else tb.Text = text;
        return tb;
    }

    private void SelectSuggestion(int index, bool fillText)
    {
        _suggestActive = index;
        for (var i = 0; i < _suggestItems.Count; i++)
            _suggestItems[i].Background = i == index ? (Brush)FindResource("CardHoverBrush") : Brushes.Transparent;
        if (!fillText) return;
        SetAddressText(index >= 0 && index < _suggestFill.Count ? _suggestFill[index] : _suggestTyped);
    }

    private void SetAddressText(string text)
    {
        _suggestSetting = true;
        AddressBox.Text = text;
        AddressBox.CaretIndex = text.Length;
        _suggestSetting = false;
    }

    private void AddressSuggest_KeyDown(object sender, KeyEventArgs e)
    {
        if (!SuggestOpen || _suggestItems.Count == 0) return;
        switch (e.Key)
        {
            case Key.Down or Key.Up:
                e.Handled = true;
                var next = _suggestActive + (e.Key == Key.Down ? 1 : -1);
                if (next >= _suggestItems.Count) next = -1;
                if (next < -1) next = _suggestItems.Count - 1;
                SelectSuggestion(next, fillText: true);
                break;
            case Key.Escape:
                // Первый Esc закрывает подсказки (и возвращает набранное), второй — как раньше, уходит из строки.
                e.Handled = true;
                if (_suggestActive >= 0) SetAddressText(_suggestTyped);
                HideSuggestions();
                break;
            case Key.Enter:
                HideSuggestions(); // дальше Enter обработает строка адреса: искать то, что в ней
                break;
        }
    }

    // ───────────────────────────── кнопки поиска ─────────────────────────────

    /// <summary>Перерисовывает кнопки поиска по настройкам (при запуске и после изменения настроек).</summary>
    private void RenderSearchButtons()
    {
        SearchButtonsPanel.Children.Clear();
        foreach (var b in (_ui.SearchButtons ?? SearchButton.Defaults()).Where(b => b.On))
        {
            var button = new Button
            {
                Style = (Style)FindResource("IconButton"), Width = 30, Height = 26,
                Content = SearchIcons.Create(b, 16), ToolTip = b.Hint.Length > 0 ? b.Hint : b.Name,
            };
            var target = b;
            button.Click += (_, _) => RunSearchButton(target, Keyboard.Modifiers.HasFlag(ModifierKeys.Control));
            button.MouseUp += (_, e) =>
            {
                if (e.ChangedButton != MouseButton.Middle) return;
                e.Handled = true;
                RunSearchButton(target, newTab: true);
            };
            SearchButtonsPanel.Children.Add(button);
        }
        UpdateSearchButtonsVisibility();
    }

    private void UpdateSearchButtonsVisibility() =>
        SearchButtonsPanel.Visibility = AddressBox.IsKeyboardFocusWithin ? Visibility.Visible : Visibility.Collapsed;

    /// <summary>Кнопка поиска: набранный текст — в её сервис (встроенная — выбранным поисковиком). Ctrl или колёсико — в новой вкладке.</summary>
    private void RunSearchButton(SearchButton b, bool newTab)
    {
        var q = AddressBox.Text.Trim();
        if (q.Length == 0) { FocusAddress(); return; }
        HideSuggestions();
        OpenFromAddress(b.Builtin ? UrlUtil.NormalizeAddress(q, _ui.SearchEngine) : b.UrlFor(q), newTab);
    }
}
