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
/// Справа в строке — кнопки поиска (как на стартовой): обычный поиск, Claude, ChatGPT, YouTube и свои
/// (настраиваются там же). Видны, только пока курсор в строке адреса.
/// </summary>
public partial class MainWindow
{
    private static readonly HttpClient SuggestHttp = new() { Timeout = TimeSpan.FromSeconds(4) };
    private const int SuggestMax = 8;

    private readonly DispatcherTimer _suggestTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
    private CancellationTokenSource? _suggestCts;
    private readonly List<Border> _suggestItems = new();
    private int _suggestActive = -1;
    /// <summary>Что набрано руками — вернуть в строку, когда стрелками ушли с подсказок обратно.</summary>
    private string _suggestTyped = "";
    /// <summary>Текст строки меняет сама программа (выбор стрелками) — это не набор, подсказки не перезапрашиваем.</summary>
    private bool _suggestSetting;

    private void InitSuggest()
    {
        SuggestPopup.CustomPopupPlacementCallback = (_, box, _) =>
            [new CustomPopupPlacement(new Point(0, box.Height + 4), PopupPrimaryAxis.Horizontal)];
        AddressBox.TextChanged += (_, _) =>
        {
            if (_suggestSetting || !AddressBox.IsKeyboardFocusWithin) return;
            _suggestTimer.Stop();
            _suggestTimer.Start();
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
        SuggestPopup.IsOpen = false;
        _suggestActive = -1;
    }

    private async Task LoadSuggestionsAsync()
    {
        var q = AddressBox.Text.Trim();
        _suggestCts?.Cancel();
        // Адрес сайта и адрес настроек — не поисковый запрос: подсказки не нужны.
        if (q.Length < 2 || UrlUtil.IsSettings(q) || UrlUtil.TryNormalizeSite(q) != null)
        {
            HideSuggestions();
            return;
        }
        var cts = _suggestCts = new CancellationTokenSource();
        try
        {
            var list = await FetchSuggestionsAsync(_ui.SearchEngine, q, cts.Token);
            if (cts.IsCancellationRequested || !AddressBox.IsKeyboardFocusWithin || AddressBox.Text.Trim() != q) return;
            ShowSuggestions(q, list);
        }
        catch (OperationCanceledException) { }
        // Нет сети и т. п. — просто без подсказок. Но ошибка старого запроса не прячет подсказки более нового.
        catch { if (cts == _suggestCts && !cts.IsCancellationRequested) HideSuggestions(); }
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

    private void ShowSuggestions(string typed, List<string> list)
    {
        _suggestTyped = AddressBox.Text;
        _suggestActive = -1;
        _suggestItems.Clear();
        SuggestList.Children.Clear();
        // Подсказок нет — содержимое прячется, а сам попап остаётся открытым: закрывать и открывать его заново на каждую
        // букву — мигание. Закрывает его HideSuggestions (ушли из строки, Esc, Enter).
        if (SuggestPopup.Child is UIElement content) content.Visibility = list.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (list.Count == 0) return;
        foreach (var text in list)
        {
            var row = new DockPanel();
            var icon = new TextBlock
            {
                Text = "", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 13,
                Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 12, 0),
            };
            DockPanel.SetDock(icon, Dock.Left);
            row.Children.Add(icon);
            row.Children.Add(SuggestText(typed, text));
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
                SetAddressText(text);
                HideSuggestions();
                NavigateFromAddress();
            };
            _suggestItems.Add(item);
            SuggestList.Children.Add(item);
        }
        SuggestBox.Width = AddressFrame.ActualWidth;
        SuggestPopup.IsOpen = true;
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
        SetAddressText(index >= 0 && _suggestItems[index].Child is DockPanel { Children.Count: > 1 } row && row.Children[1] is TextBlock tb
            ? tb.Text.Length > 0 ? tb.Text : string.Concat(tb.Inlines.OfType<System.Windows.Documents.Run>().Select(r => r.Text))
            : _suggestTyped);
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
        if (!SuggestPopup.IsOpen || _suggestItems.Count == 0) return;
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
