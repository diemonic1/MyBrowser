using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using System.Numerics;
using Windows.Foundation;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>Что настройки умеют делать с браузером, кроме самих UiSettings (как ISettingsHost WPF-версии).</summary>
public interface ISettingsHost
{
    Window Owner { get; }
    DialogHost Dialogs { get; }
    nint Hwnd { get; }
    IReadOnlyList<Site> MainApps { get; }
    IReadOnlyList<Site> ExtraApps { get; }
    Task AddApp(bool extra);
    void RemoveApp(Site site);
    void MoveApp(Site site, int delta);
    void RenameApp(Site site, string name);
    void SetExtra(Site site, bool extra);
    void AppPreloadChanged(Site site);
    void ResetPopups();
    void ReloadAllApps();
    void OpenDataFolder();
    /// <summary>Открыть табло и показать на нём правку плитки или анимацию папки (<see cref="TabloPage.Show"/>).</summary>
    void ShowOnTablo(System.Text.Json.Nodes.JsonObject show);
    void ExportData();
    void ImportData();
    DateTime? DndUntil { get; }
    void SetDnd(DateTime? untilUtc);
    void ClearNotifications();
    void TestNotification();
    void PlayNotificationSound(double volume);
    IReadOnlyList<BookmarkTransfer.Source> BookmarkSources();
    void ImportBookmarks(BookmarkTransfer.Source source);
    void ImportBookmarksHtml();
    void ExportBookmarks();
    IReadOnlyList<ProfileInfo> Profiles { get; }
    ProfileInfo? CurrentProfile { get; }
    UiSettings CurrentUi { get; }
    void AddProfile();
    void RenameProfile(ProfileInfo p, string name);
    /// <summary>«Уведомления, когда открыт другой профиль» (только у профиля без пароля).</summary>
    void SetProfileBackgroundNotify(ProfileInfo p, bool on);
    void ChangeProfileAvatar(ProfileInfo p);
    void RemoveProfileAvatar(ProfileInfo p);
    /// <summary>null — вернуть цвет по умолчанию. Страницу настроек не перестраивает: цвет меняют, пока открыта палитра.</summary>
    void SetProfileColor(ProfileInfo p, string? color);
    void DeleteProfile(ProfileInfo p);
    void SwitchProfile(ProfileInfo p);
    void SetProfilePassword(ProfileInfo p);
    void RemoveProfilePassword(ProfileInfo p);
    bool IsProfileBusy(ProfileInfo p);
    /// <summary>Движок текущего профиля — для страницы «Данные сайтов».</summary>
    Task<Microsoft.Web.WebView2.Core.CoreWebView2?> SiteDataViewAsync();
}

/// <summary>Строки в линию с переносом: варианты выбора и квадратики с цветом.</summary>
public sealed class WrapPanel : Panel
{
    protected override Size MeasureOverride(Size available)
    {
        double x = 0, y = 0, line = 0, widest = 0;
        foreach (var child in Children)
        {
            child.Measure(new Size(available.Width, double.PositiveInfinity));
            var s = child.DesiredSize;
            if (x > 0 && x + s.Width > available.Width)
            {
                widest = Math.Max(widest, x);
                y += line;
                x = 0;
                line = 0;
            }
            x += s.Width;
            line = Math.Max(line, s.Height);
        }
        return new Size(Math.Max(widest, x), y + line);
    }

    protected override Size ArrangeOverride(Size final)
    {
        double x = 0, y = 0, line = 0;
        foreach (var child in Children)
        {
            var s = child.DesiredSize;
            if (x > 0 && x + s.Width > final.Width + 0.5)
            {
                y += line;
                x = 0;
                line = 0;
            }
            child.Arrange(new Rect(x, y, s.Width, s.Height));
            x += s.Width;
            line = Math.Max(line, s.Height);
        }
        return final;
    }
}

/// <summary>
/// Настройки — страница внутри окна браузера (вкладка «Настройки»). Слева разделы и поиск, справа строки: название,
/// краткое описание, регулятор. Изменения применяются сразу. Названия используют понятия из словаря в Models.cs.
/// Вид — как у SettingsView WPF-версии. Строки разделов лежат в списке (<see cref="Add"/>), а не в дереве элементов:
/// так поиск по всем разделам просто фильтрует текст строк.
/// </summary>
public sealed partial class SettingsPage : Grid
{
    private static readonly Color RowBg = Color.FromArgb(255, 0x1B, 0x1B, 0x1B);

    private sealed record Item(FrameworkElement El, string Text, bool IsGroup);

    private sealed record PageDef(string Icon, string Title, string Hint, bool PreviewEdge, Action Build);

    /// <summary>Настройки изменились (копия); второй параметр — показать всплывающую панель для предпросмотра.</summary>
    public event Action<UiSettings, bool>? Changed;
    public event Action? CloseRequested;

    public ISettingsHost? Host { get; set; }

    private UiSettings _settings = new();
    private bool _ready;
    private int _page;
    private int _buildPage;
    private bool _rebuildPending;
    private double? _hiddenOffset;
    private readonly PageDef[] _pages;
    private readonly List<(HandGrid Cell, Border Back, FontIcon Icon, TextBlock Label)> _nav = new();
    private readonly StackPanel _body = new() { Margin = new Thickness(36, 8, 36, 30), HorizontalAlignment = HorizontalAlignment.Center };
    private readonly ScrollViewer _scroller = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBlock _title = new() { FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Look.Brush(Look.Text), FontFamily = Look.UiFont };
    private readonly TextBlock _hint = new() { FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Look.Brush(Look.Muted), Margin = new Thickness(0, 4, 60, 0), FontFamily = Look.UiFont };
    private readonly TextBox _searchBox = new();
    private const string SearchPlaceholder = "Поиск настроек";
    private Grid _searchClear = null!;
    private List<Item> _cur = new();

    public SettingsPage()
    {
        Background = Look.Brush(Look.ContentBg);
        IsTabStop = true;
        _pages =
        [
            new("", "Общие", "Запуск программы, браузер по умолчанию, ссылки из приложений и данные.", false, BuildGeneral),
            new("", "Профили", "У каждого профиля свои приложения, входы в аккаунты, закладки, вкладки, уведомления и история. Настройки интерфейса и панелей — общие.", false, BuildProfiles),
            new("\uE895", "Синхронизация", "Одни и те же профили, приложения, закладки, история и настройки на всех ваших устройствах — через ваше S3-хранилище.", false, BuildSync),
            new("", "Оформление", "Акцентный цвет, окрашивание панелей и вид загруженных приложений.", false, BuildLook),
            new("\uE737", "Окно браузера", "На каком мониторе и какого размера открываются окна.", false, BuildWindow),
            new("\uE80F", "Стартовая вкладка", "Что открывается по «+» и Ctrl+T, и весь вид встроенного табло: часы, дата, погода, поиск, плитки и обои. То же самое — под шестерёнкой на самом табло.", false, BuildStart),
            new("", "Вкладки", "Что открывается после закрытия вкладки и вид вкладок вверху окна.", false, BuildTabs),
            new("", "Закладки", "Панель закладок под строкой адреса: когда она видна, импорт из других браузеров и экспорт.", false, BuildBookmarks),
            new("", "Поиск", "Чем ищет строка адреса и кнопки поиска справа в ней — как на стартовой странице.", false, BuildSearch),
            new("\uE8CB", "Прокрутка", "Плавная прокрутка страниц колесом мыши.", false, BuildScroll),
            new("", "Приложения", "Сайты, закреплённые на боковой и всплывающей панелях. Дополнительные приложения спрятаны за кнопкой «⋯».", false, BuildApps),
            new("", "Боковая панель", "Полоса с приложениями слева в окне браузера.", false, BuildSidebar),
            new("", "Попап приложения", "Окно, в котором открывается приложение по щелчку на боковой или всплывающей панели.", false, BuildPopups),
            new("", "Всплывающая панель", "Панель с приложениями у края экрана: когда и где она появляется и как быстро реагирует на курсор.", true, BuildEdgeBehavior),
            new("", "Вид всплывающей панели", "Цвет, форма, анимация и тень всплывающей панели.", true, BuildEdgeLook),
            new("", "Иконки приложений", "Размер иконок и счётчики непрочитанных — одинаково на боковой и всплывающей панелях.", true, BuildIcons),
            new("", "Уведомления", "Уведомления сайтов: «не беспокоить», звук и сколько они видны на экране.", false, BuildNotifications),
            new("", "Загрузки", "Менеджер загрузок: кнопка у строки адреса, папка для файлов и список скачанного.", false, BuildDownloads),
            new("", "Расширения", "Расширения Chrome: менеджер у строки адреса, установка из Chrome Web Store, распакованные (dev) и импорт из других браузеров.", false, BuildExtensions),
            new("", "Сочетания клавиш", "Сочетания клавиш браузера — как в Chrome, Edge и Яндексе.", false, BuildShortcuts),
            new("\uEDA2", "Данные сайтов", "Cookie и хранилища сайтов текущего профиля: сколько и чего сохранено. Удаление сайта выходит из его аккаунтов.", false, BuildSiteData),
            new("\uE71B", "Ссылки на приложения", "Сайт может попросить открыть приложение компьютера (tg:, mailto:, videoplayer:). Браузер спрашивает, а выбравшие «Всегда открывать» — здесь.", false, BuildAppLinks),
        ];

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(260) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        BuildNav();

        var right = new Grid();
        right.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        right.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        var head = new StackPanel { Margin = new Thickness(36, 22, 24, 6) };
        head.Children.Add(_title);
        head.Children.Add(_hint);
        right.Children.Add(head);
        _scroller.Content = _body;
        // Ширина — явная: растянутый столбец с MaxWidth WinUI ставит по ширине содержимого, и он прыгал вбок от раздела к разделу.
        _scroller.SizeChanged += (_, e) => _body.Width = Math.Clamp(e.NewSize.Width - _body.Margin.Left - _body.Margin.Right, 0, 900);
        Grid.SetRow(_scroller, 1);
        right.Children.Add(_scroller);
        SetColumn(right, 1);
        Children.Add(right);
        InitExtensionDrop();

        KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || e.OriginalSource is TextBox) return;
            e.Handled = true;
            CloseRequested?.Invoke();
        };
    }

    // ───────────────────────────── разделы слева и поиск ─────────────────────────────

    private void BuildNav()
    {
        var side = new Border { Background = Look.Brush(Color.FromArgb(255, 0x14, 0x14, 0x14)), BorderBrush = Look.Brush(Look.Line), BorderThickness = new Thickness(0, 0, 1, 0) };
        var dock = new Grid { Margin = new Thickness(14, 20, 14, 16) };
        dock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        dock.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        dock.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        dock.Children.Add(new TextBlock
        {
            Text = "НАСТРОЙКИ", FontSize = 12, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Look.Brush(Look.Muted),
            Margin = new Thickness(12, 0, 0, 14), FontFamily = Look.UiFont,
        });

        // Поиск сразу по всем разделам.
        var box = new Grid { Height = 36 };
        var frame = new Border
        {
            Background = Look.Brush(RowBg), BorderBrush = Look.Brush(Look.Line), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Margin = new Thickness(0, 0, 0, 12), Child = box,
        };
        Grid.SetRow(frame, 1);
        box.Children.Add(new FontIcon
        {
            Glyph = "", FontFamily = Look.IconFont, FontSize = 13, Foreground = Look.Brush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(12, 0, 0, 0), IsHitTestVisible = false,
        });
        // Подсказка — собственная у поля (PlaceholderText): отдельная надпись поверх не совпадала с местом курсора.
        // Текст начинается с Margin + рамка 1 + Padding = 34, как раньше подсказка.
        _searchBox.FontSize = 13.5;
        _searchBox.FontFamily = Look.UiFont;
        _searchBox.Margin = new Thickness(33, 0, 28, 0);
        _searchBox.Padding = new Thickness(0, 5, 6, 6);
        _searchBox.VerticalAlignment = VerticalAlignment.Center;
        _searchBox.IsSpellCheckEnabled = false;
        _searchBox.PlaceholderText = SearchPlaceholder;
        Look.BareTextBox(_searchBox);
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
            _searchBox.Resources["TextControlPlaceholderForeground" + state] = Look.Brush(Look.Muted);
        _searchBox.TextChanged += (_, _) => OnSearchTyped();
        _searchBox.KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape || _searchBox.Text.Length == 0) return;
            e.Handled = true;
            _searchBox.Text = "";
        };
        box.Children.Add(_searchBox);
        _searchClear = Look.IconButton("", 24, 24, 9, "", () => { _searchBox.Text = ""; _searchBox.Focus(FocusState.Programmatic); });
        _searchClear.HorizontalAlignment = HorizontalAlignment.Right;
        _searchClear.Margin = new Thickness(0, 0, 4, 0);
        _searchClear.Visibility = Visibility.Collapsed;
        box.Children.Add(_searchClear);
        dock.Children.Add(frame);

        var list = new StackPanel();
        for (var i = 0; i < _pages.Length; i++)
        {
            var index = i;
            var back = new Border { CornerRadius = new CornerRadius(9), Background = Look.Brush(Colors.Transparent) };
            var icon = new FontIcon { Glyph = _pages[i].Icon, FontFamily = Look.IconFont, FontSize = 15, Width = 22, Foreground = Look.Brush(Look.Muted), VerticalAlignment = VerticalAlignment.Center };
            var label = new TextBlock { Text = _pages[i].Title, FontSize = 13.5, Foreground = Look.Brush(Look.Muted), VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(12, 9, 12, 9), Spacing = 10 };
            row.Children.Add(icon);
            row.Children.Add(label);
            var cell = new HandGrid { Margin = new Thickness(0, 0, 0, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(back);
            cell.Children.Add(row);
            cell.PointerEntered += (_, _) => { if (Selected != index || Searching) Look_NavState(index, hover: true); };
            cell.PointerExited += (_, _) => Look_NavState(index, hover: false);
            cell.Tapped += (_, _) =>
            {
                ClearSearch();
                if (_page != index || !_ready) { _page = index; ShowPage(index); }
                UpdateNav();
            };
            _nav.Add((cell, back, icon, label));
            list.Children.Add(cell);
        }
        var version = new TextBlock
        {
            Text = "Версия " + (typeof(SettingsPage).Assembly.GetName().Version?.ToString(3) ?? ""), FontSize = 12,
            Foreground = Look.Brush(Color.FromArgb(255, 0x55, 0x55, 0x55)), Margin = new Thickness(12, 14, 0, 0), FontFamily = Look.UiFont,
        };
        list.Children.Add(version);
        // Разделов много: в невысоком окне список прокручивается, а кнопка под ним остаётся на месте.
        var scroll = new ScrollViewer { Content = list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, -10, 10), Padding = new Thickness(0, 0, 10, 0) };
        Grid.SetRow(scroll, 2);
        dock.Children.Add(scroll);

        var reset = DialogHost.ButtonOf("Вернуть всё по умолчанию", false, ResetAll);
        reset.HorizontalAlignment = HorizontalAlignment.Stretch;
        Grid.SetRow(reset, 3);
        dock.Children.Add(reset);
        side.Child = dock;
        Children.Add(side);
        UpdateNav();
    }

    private int Selected => _page;

    private void Look_NavState(int index, bool hover)
    {
        var selected = index == _page && !Searching;
        _nav[index].Back.Background = Look.Brush(hover || selected ? Look.CardHover : Colors.Transparent);
        _nav[index].Label.Foreground = Look.Brush(selected ? Look.Accent : hover ? Look.Text : Look.Muted);
        _nav[index].Icon.Foreground = Look.Brush(selected ? Look.Accent : hover ? Look.Text : Look.Muted);
    }

    private void UpdateNav()
    {
        for (var i = 0; i < _nav.Count; i++)
        {
            Look_NavState(i, hover: false);
            _nav[i].Label.FontWeight = i == _page && !Searching ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
        }
    }

    // ───────────────────────────── вход и выход ─────────────────────────────

    public void ShowPageNamed(string title)
    {
        var index = Array.FindIndex(_pages, p => p.Title == title);
        if (index < 0) return;
        ClearSearch();
        _page = index;
        ShowPage(index);
        UpdateNav();
    }

    public void ShowBookmarksPage() => ShowPageNamed("Закладки");
    public void ShowSiteDataPage() => ShowPageNamed("Данные сайтов");
    public void ShowDownloadsPage() => ShowPageNamed("Загрузки");
    public void ShowExtensionsPage() => ShowPageNamed("Расширения");

    /// <summary>Перерисовывает открытую страницу (например, «не беспокоить» включили с уведомления, сменился профиль).</summary>
    public void RefreshPage()
    {
        if (Host?.CurrentUi is { } ui)
        {
            _settings.BookmarkSync = ui.BookmarkSync;
            _settings.BookmarkSyncFile = ui.BookmarkSyncFile;
            _settings.BookmarkLastImportUtc = ui.BookmarkLastImportUtc;
        }
        if (Visibility == Visibility.Visible && XamlRoot != null) Rebuild();
    }

    /// <summary>Настройки сменились не здесь (пришли с другого устройства).</summary>
    public void TakeSettings(UiSettings settings)
    {
        _settings = settings.Clone();
        if (Visibility == Visibility.Visible && XamlRoot != null) Rebuild();
    }

    /// <summary>Всплывающую панель перетащили к другому месту: открытая страница показывает новые край и сдвиг.</summary>
    public void EdgePlacementChanged(EdgeSide side, double offset)
    {
        _settings.EdgeSide = side;
        _settings.EdgeOffset = offset;
        if (Visibility == Visibility.Visible && XamlRoot != null) Rebuild();
    }

    /// <summary>Открывает страницу с текущими настройками; <paramref name="keepScroll"/> — вернулись на ту же вкладку настроек.</summary>
    public void Load(UiSettings settings, bool keepScroll = false)
    {
        _settings = settings.Clone();
        if (Searching) ShowSearch(keepScroll);
        else ShowPage(_page, keepScroll);
        if (keepScroll && _hiddenOffset is { } offset)
            DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _scroller.ChangeView(null, offset, null, true));
        _hiddenOffset = null;
        UpdateNav();
    }

    public void RememberScroll() => _hiddenOffset = _scroller.VerticalOffset;

    // ───────────────────────────── показ раздела ─────────────────────────────

    private List<Item> BuildPageItems(int index)
    {
        _buildPage = index;
        var saved = _cur;
        _cur = new List<Item>();
        try { _pages[index].Build(); }
        catch (Exception ex) { Journal.Log(ex); }
        var result = _cur;
        _cur = saved;
        return result;
    }

    private void Fill(IEnumerable<FrameworkElement> elements, bool keepScroll)
    {
        var offset = _scroller.VerticalOffset;
        _body.Children.Clear();
        foreach (var e in elements) _body.Children.Add(e);
        if (keepScroll) DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => _scroller.ChangeView(null, offset, null, true));
        else _scroller.ChangeView(null, 0, null, true);
    }

    private void ShowPage(int index, bool keepScroll = false)
    {
        _rebuildPending = false;
        _page = index;
        _title.Text = _pages[index].Title;
        _hint.Text = _pages[index].Hint;
        _ready = false;
        Fill(BuildPageItems(index).Select(i => i.El), keepScroll);
        _ready = true;
        UpdateNav();
    }

    /// <summary>Перерисовать страницу чуть позже, одним разом (несколько вызовов подряд — одна перерисовка).</summary>
    private void Rebuild()
    {
        if (_rebuildPending) return;
        _rebuildPending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Normal, () =>
        {
            if (!_rebuildPending) return;
            _rebuildPending = false;
            if (Searching) ShowSearch(keepScroll: true);
            else ShowPage(_page, keepScroll: true);
        });
    }

    // ───────────────────────────── поиск по всем разделам ─────────────────────────────

    private string _query = "";
    private bool _settingQuery;
    private bool Searching => _query.Length > 0;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _searchTimer;

    private void OnSearchTyped()
    {
        _searchClear.Visibility = _searchBox.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_settingQuery) return;
        _searchTimer?.Stop();
        if (_searchBox.Text.Trim().Length == 0) { RunSearch(); return; }
        // Поиск строит все разделы — ждём, пока перестанут печатать (~0,25 с), а не на каждую букву.
        if (_searchTimer == null)
        {
            _searchTimer = DispatcherQueue.CreateTimer();
            _searchTimer.Interval = TimeSpan.FromMilliseconds(250);
            _searchTimer.IsRepeating = false;
            _searchTimer.Tick += (_, _) => RunSearch();
        }
        _searchTimer.Start();
    }

    private void RunSearch()
    {
        var query = _searchBox.Text.Trim();
        if (query == _query) return;
        _query = query;
        if (Searching) ShowSearch();
        else ShowPage(_page);
        UpdateNav();
    }

    private void ClearSearch()
    {
        _searchTimer?.Stop();
        if (!Searching && _searchBox.Text.Length == 0) return;
        _settingQuery = true;
        _searchBox.Text = "";
        _settingQuery = false;
        _query = "";
        _searchClear.Visibility = Visibility.Collapsed;
    }

    private static string Fold(string s) => s.ToLowerInvariant().Replace('ё', 'е');

    private static bool Matches(string text, string[] words)
    {
        var t = Fold(text);
        return words.All(t.Contains);
    }

    /// <summary>Строит каждый раздел и оставляет строки, где есть все слова запроса, под заголовком раздела.</summary>
    private void ShowSearch(bool keepScroll = false)
    {
        var words = Fold(_query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        _title.Text = "Поиск: " + _query;
        _rebuildPending = false;
        _ready = false;
        var result = new List<FrameworkElement>();
        var found = 0;
        for (var i = 0; i < _pages.Length; i++)
        {
            var page = _pages[i];
            var pageMatch = Matches(page.Title + " " + page.Hint, words);
            // «Данные сайтов» строятся долго и ищут сами по себе — в общем поиске только ссылка на раздел.
            if (page.Build == BuildSiteData)
            {
                if (!pageMatch) continue;
                result.Add(SearchSectionHeader(i));
                found++;
                continue;
            }
            var kept = new List<Item>();
            var items = BuildPageItems(i);
            var group = (Item?)null;
            var groupMatch = false;
            Item? groupShown = null;
            foreach (var item in items)
            {
                if (item.IsGroup)
                {
                    group = item;
                    groupMatch = Matches(item.Text, words);
                    continue;
                }
                if (!groupMatch && !Matches(item.Text, words)) continue;
                if (group != null && groupShown != group) { kept.Add(group); groupShown = group; }
                kept.Add(item);
            }
            if (kept.Count == 0 && !pageMatch) continue;
            // «Стартовая вкладка» разбита на части — открыть ту, где нашлось.
            result.Add(SearchSectionHeader(i, kept.FirstOrDefault()?.El.Tag as string));
            result.AddRange(kept.Select(k => k.El));
            found += kept.Count(k => !k.IsGroup);
            if (kept.Count == 0) found++;
        }
        _hint.Text = found == 0 ? "Ничего не нашлось. Попробуйте другое слово." : "Найденное во всех разделах. Щёлкните название раздела, чтобы открыть его целиком.";
        Fill(result, keepScroll);
        _ready = true;
        UpdateNav();
    }

    private FrameworkElement SearchSectionHeader(int index, string? part = null)
    {
        var page = _pages[index];
        var accent = Look.Brush(Look.Accent);
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(new FontIcon { Glyph = page.Icon, FontFamily = Look.IconFont, FontSize = 15, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock { Text = page.Title, FontSize = 16, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = accent, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont });
        panel.Children.Add(new FontIcon { Glyph = "", FontFamily = Look.IconFont, FontSize = 11, Foreground = accent, VerticalAlignment = VerticalAlignment.Center });
        var header = new HandGrid { Margin = new Thickness(0, 22, 0, 4), HorizontalAlignment = HorizontalAlignment.Left, Background = Look.Brush(Colors.Transparent) };
        header.Children.Add(panel);
        header.Tapped += (_, _) =>
        {
            ClearSearch();
            if (part != null) _startPart = part;
            _page = index;
            ShowPage(index);
        };
        return header;
    }

    /// <summary>
    /// Настройки изменились. <paramref name="page"/> — раздел регулятора: в результатах поиска регуляторы из разных
    /// разделов, и всплывающая панель выезжает для предпросмотра, только если регулятор из её раздела.
    /// </summary>
    private void Notify(int? page = null)
    {
        if (!_ready) return;
        _tabSample?.Update(_settings);
        var preview = page is { } p ? _pages[p].PreviewEdge : !Searching && _pages[_page].PreviewEdge;
        Changed?.Invoke(_settings.Clone(), preview);
    }

    /// <summary>
    /// Всё, что есть на странице, — по умолчанию. То, что программа запоминает сама и на странице не настраивается
    /// (звук, отключённый у сайтов насовсем, размеры попапов, время импорта, закрытая подсказка закладок), остаётся — как в WPF-версии.
    /// </summary>
    private void ResetAll()
    {
        var old = _settings;
        _settings = new UiSettings
        {
            MutedSites = new List<string>(old.MutedSites ?? new()),
            AppLinks = new List<string>(old.AppLinks),
            BookmarksHintHidden = old.BookmarksHintHidden,
            BookmarkLastImportUtc = old.BookmarkLastImportUtc,
            ExtProWidth = old.ExtProWidth, ExtProHeight = old.ExtProHeight,
            ExtCompactWidth = old.ExtCompactWidth, ExtCompactHeight = old.ExtCompactHeight,
            ExtSidePanelWidth = old.ExtSidePanelWidth,
            DownloadsWidth = old.DownloadsWidth, DownloadsHeight = old.DownloadsHeight,
            TileSize = old.TileSize,
            // Не null: «не выбрано» синхронизация вернула бы к прежнему выбору.
            SpecialTabs = old.SpecialTabs == null ? null : SpecialTabStyle.Outline,
        };
        if (Searching) ShowSearch(); else ShowPage(_page);
        Notify();
    }

    // ───────────────────────────── строительные блоки ─────────────────────────────

    private void Add(FrameworkElement el, string text) => _cur.Add(new Item(el, text, false));

    private void Group(string text) =>
        _cur.Add(new Item(new TextBlock
        {
            Text = text.ToUpperInvariant(), FontSize = 11.5, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Look.Brush(Look.Muted), Margin = new Thickness(4, 18, 0, 8), FontFamily = Look.UiFont,
        }, text, true));

    private void Note(string text) =>
        Add(new TextBlock
        {
            Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Look.Brush(Look.Muted),
            Margin = new Thickness(4, 2, 4, 10), FontFamily = Look.UiFont,
        }, text);

    private static TextBlock RowTitle(string text) => new()
    {
        Text = text, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap,
        Foreground = Look.Brush(Look.Text), FontFamily = Look.UiFont,
    };

    private static TextBlock RowHint(string text) => new()
    {
        Text = text, FontSize = 12.5, TextWrapping = TextWrapping.Wrap, Foreground = Look.Brush(Look.Muted),
        Margin = new Thickness(0, 3, 0, 0), FontFamily = Look.UiFont,
    };

    private static Border RowFrame(UIElement child, Thickness? padding = null) => new()
    {
        Background = Look.Brush(RowBg), BorderBrush = Look.Brush(Look.Line), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10),
        Padding = padding ?? new Thickness(18, 14, 18, 14), Margin = new Thickness(0, 0, 0, 6), Child = child,
    };

    /// <summary>Строка: название и описание слева, регулятор справа.</summary>
    private void Row(string title, string hint, FrameworkElement control, string extraSearch = "")
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 220 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
        text.Children.Add(RowTitle(title));
        if (hint.Length > 0) text.Children.Add(RowHint(hint));
        grid.Children.Add(text);
        control.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(control, 1);
        grid.Children.Add(control);
        Add(RowFrame(grid), title + " " + hint + " " + extraSearch);
    }

    private FrameworkElement Button(string text, Action click, bool primary = false, double opacity = 1)
    {
        var b = DialogHost.ButtonOf(text, primary, click);
        b.Opacity = opacity;
        return b;
    }

    private void ButtonRow(string title, string hint, string button, Action click, bool dimmed = false) =>
        Row(title, hint, Button(button, click, opacity: dimmed ? 0.4 : 1), button);

    private static StackPanel Line(params FrameworkElement[] items)
    {
        var p = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var i in items) p.Children.Add(i);
        return p;
    }

    /// <summary>Поле ввода в оформлении программы (фон #121212, рамка, акцент при фокусе).</summary>
    internal static TextBox Box(string text, double width = double.NaN, bool readOnly = false)
    {
        var box = new TextBox
        {
            Text = text, FontSize = 13, Padding = new Thickness(8, 6, 8, 6), IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
            VerticalAlignment = VerticalAlignment.Center, IsReadOnly = readOnly, CornerRadius = new CornerRadius(6), FontFamily = Look.UiFont,
            SelectionHighlightColor = Look.Brush(Look.SelectionColor),
            SelectionHighlightColorWhenNotFocused = Look.Brush(Look.SelectionColor),
        };
        if (!double.IsNaN(width)) box.Width = width;
        var fill = Look.Brush(Color.FromArgb(255, 0x11, 0x11, 0x11));
        foreach (var state in new[] { "", "PointerOver", "Focused", "Disabled" })
        {
            box.Resources["TextControlBackground" + state] = fill;
            box.Resources["TextControlBorderBrush" + state] = Look.Brush(state == "Focused" ? Look.Accent : Look.Line);
            box.Resources["TextControlForeground" + state] = Look.Brush(Look.Text);
        }
        box.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1);
        return box;
    }

    /// <summary>Строка-вариант выбора («чип»): выбранный — цвета акцента.</summary>
    private void Chips<T>(string title, string hint, T current, Action<T> set, params (T Value, string Text)[] options)
        where T : notnull
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 420 };
        var page = _buildPage;
        var chips = new List<(T Value, Border Face, TextBlock Label)>();
        void Mark(T value)
        {
            foreach (var (v, face, label) in chips)
            {
                var on = EqualityComparer<T>.Default.Equals(v, value);
                face.Background = Look.Brush(on ? Look.Accent : Color.FromArgb(255, 0x20, 0x20, 0x20));
                face.BorderBrush = Look.Brush(on ? Look.Accent : Look.Line2);
                label.Foreground = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Look.Text);
                label.FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            }
        }
        foreach (var (value, text) in options)
        {
            var label = new TextBlock { Text = text, FontSize = 13, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont };
            var face = new Border { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(13, 6, 13, 7), Child = label };
            var hover = new Border { CornerRadius = new CornerRadius(8), Background = Look.Brush(Color.FromArgb(0x22, 0xFF, 0xFF, 0xFF)), IsHitTestVisible = false };
            var cell = new HandGrid { Margin = new Thickness(0, 2, 6, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(face);
            cell.Children.Add(hover);
            Motion.AttachHover(cell, hover);
            Motion.AttachPress(face);
            var captured = value;
            cell.Tapped += (_, _) =>
            {
                Mark(captured);
                set(captured);
                Notify(page);
            };
            chips.Add((value, face, label));
            panel.Children.Add(cell);
        }
        Mark(current);
        Row(title, hint, panel, string.Join(" ", options.Select(o => o.Text)));
    }

    private void Switch(string title, string hint, bool value, Action<bool> set)
    {
        var page = _buildPage;
        var track = new Border { Width = 42, Height = 24, CornerRadius = new CornerRadius(12) };
        var knob = new Ellipse { Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center };
        var holder = new HandGrid { Width = 42, Height = 24, Background = Look.Brush(Colors.Transparent) };
        holder.Children.Add(track);
        holder.Children.Add(knob);
        var on = value;
        void Paint(bool animate)
        {
            track.Background = Look.Brush(on ? Look.Accent : Look.CardHover);
            knob.Fill = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Color.FromArgb(255, 0x9B, 0x9B, 0xA8));
            var to = new Vector3(on ? 22 : 4, 0, 0);
            if (animate) Motion.Translate(knob, to, Motion.HoverIn);
            else Motion.SetTranslation(knob, to);
        }
        Paint(false);
        holder.Tapped += (_, _) =>
        {
            on = !on;
            Paint(true);
            set(on);
            Notify(page);
        };
        Row(title, hint, holder);
    }

    private void Slider(string title, string hint, double min, double max, double step, double value, Action<double> set, Func<double, string> format)
    {
        var page = _buildPage;
        var grid = new Grid { Width = 320 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        var slider = new Microsoft.UI.Xaml.Controls.Slider
        {
            Minimum = min, Maximum = max, StepFrequency = step, SnapsTo = Microsoft.UI.Xaml.Controls.Primitives.SliderSnapsTo.StepValues,
            Value = Math.Clamp(value, min, max), VerticalAlignment = VerticalAlignment.Center, IsThumbToolTipEnabled = false,
        };
        slider.Resources["SliderTrackValueFill"] = Look.Brush(Look.Accent);
        slider.Resources["SliderTrackValueFillPointerOver"] = Look.Brush(Look.Accent);
        slider.Resources["SliderTrackValueFillPressed"] = Look.Brush(Look.Accent);
        slider.Resources["SliderTrackFill"] = Look.Brush(Look.CardHover);
        slider.Resources["SliderTrackFillPointerOver"] = Look.Brush(Look.CardHover);
        slider.Resources["SliderTrackFillPressed"] = Look.Brush(Look.CardHover);
        slider.Resources["SliderThumbBackground"] = Look.Brush(Look.Accent);
        slider.Resources["SliderThumbBackgroundPointerOver"] = Look.Brush(Look.Accent);
        slider.Resources["SliderThumbBackgroundPressed"] = Look.Brush(Look.Accent);
        var box = new TextBox
        {
            FontSize = 13, BorderThickness = new Thickness(0, 0, 0, 1), HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            TextAlignment = TextAlignment.Right, MinWidth = 40, Padding = new Thickness(2, 2, 0, 2), Text = format(slider.Value), FontFamily = Look.UiFont,
            IsSpellCheckEnabled = false, IsTextPredictionEnabled = false,
        };
        Look.BareTextBox(box);
        SetColumn(box, 1);
        Tip(box, "Щёлкните, чтобы ввести число");
        var editing = false;
        box.GotFocus += (_, _) =>
        {
            editing = true;
            box.Text = slider.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            DispatcherQueue.TryEnqueue(() => box.SelectAll());
        };
        void Commit()
        {
            if (!editing) return;
            editing = false;
            var raw = new string(box.Text.Trim().Replace(',', '.').TakeWhile(c => char.IsDigit(c) || c is '.' or '-').ToArray());
            if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                slider.Value = Math.Clamp(v, min, max);
            box.Text = format(slider.Value);
        }
        box.LostFocus += (_, _) => Commit();
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { Commit(); slider.Focus(FocusState.Programmatic); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { editing = false; box.Text = format(slider.Value); slider.Focus(FocusState.Programmatic); e.Handled = true; }
        };
        slider.ValueChanged += (_, e) =>
        {
            if (!editing) box.Text = format(e.NewValue);
            set(e.NewValue);
            Notify(page);
        };
        grid.Children.Add(slider);
        grid.Children.Add(box);
        Row(title, hint, grid);
    }

    private void ColorRow(string title, string hint, string[] presets, Func<string> get, Action<string> set)
    {
        var page = _buildPage;
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var swatches = new WrapPanel { MaxWidth = 340 };
        var hex = Box(get(), 92);
        hex.Padding = new Thickness(6, 4, 6, 4);
        ToolTipService.SetToolTip(hex, null);
        Tip(hex, "Свой цвет в виде #RRGGBB");
        var rings = new List<(string Color, Border Ring)>();
        // Ячейка «свой цвет»: радуга со значком палитры, а когда выбран цвет не из готовых — сам этот цвет в рамке акцента.
        var customFace = new Border { CornerRadius = new CornerRadius(5), BorderBrush = Look.Brush(Color.FromArgb(0x44, 255, 255, 255)), BorderThickness = new Thickness(1) };
        var customGlyph = new FontIcon { Glyph = "\uE790", FontFamily = Look.IconFont, FontSize = 12, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        var customInner = new Grid();
        customInner.Children.Add(customFace);
        customInner.Children.Add(customGlyph);
        var customRing = new Border
        {
            Width = 26, Height = 26, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2), Padding = new Thickness(2), Child = customInner,
        };
        void Mark()
        {
            var cur = get();
            var inPresets = false;
            foreach (var (c, ring) in rings)
            {
                var on = string.Equals(c, cur, StringComparison.OrdinalIgnoreCase);
                inPresets |= on;
                ring.BorderBrush = Look.Brush(on ? Look.Accent : Colors.Transparent);
            }
            customRing.BorderBrush = Look.Brush(inPresets ? Colors.Transparent : Look.Accent);
            if (inPresets)
            {
                customFace.Background = Rainbow();
                customGlyph.Foreground = Look.Brush(Colors.White);
            }
            else
            {
                var c = ColorText.Parse(cur, Colors.Black);
                customFace.Background = Look.Brush(c);
                customGlyph.Foreground = Look.Brush(0.299 * c.R + 0.587 * c.G + 0.114 * c.B > 150 ? Colors.Black : Colors.White);
            }
        }
        foreach (var c in presets)
        {
            var color = ColorText.Parse(c, Colors.Black);
            var ring = new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(2), Padding = new Thickness(2),
                Child = new Border { CornerRadius = new CornerRadius(5), Background = Look.Brush(color), BorderBrush = Look.Brush(Color.FromArgb(0x44, 255, 255, 255)), BorderThickness = new Thickness(1) },
            };
            var cell = new HandGrid { Margin = new Thickness(0, 2, 5, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(ring);
            var captured = c;
            cell.Tapped += (_, _) =>
            {
                set(captured);
                hex.Text = captured;
                Mark();
                Notify(page);
            };
            rings.Add((c, ring));
            swatches.Children.Add(cell);
        }
        var customCell = new HandGrid { Margin = new Thickness(0, 2, 5, 2), Background = Look.Brush(Colors.Transparent) };
        customCell.Children.Add(customRing);
        Tip(customCell, "Свой цвет — выбрать на палитре");
        customCell.Tapped += (_, e) =>
        {
            e.Handled = true;
            Hint.HideNow();
            ShowPalette(customCell, get(), presets.Any(p => p.Trim().Length == 9) || get().Trim().Length == 9, v =>
            {
                if (string.Equals(v, get(), StringComparison.OrdinalIgnoreCase)) return;
                set(v);
                hex.Text = v;
                Mark();
                Notify(page);
            });
        };
        swatches.Children.Add(customCell);
        Mark();
        hex.TextChanged += (_, _) =>
        {
            var t = hex.Text.Trim();
            if (!t.StartsWith('#')) t = "#" + t;
            if (t.Length is not (7 or 9) || !t.Skip(1).All(Uri.IsHexDigit)) return;
            if (string.Equals(t, get(), StringComparison.OrdinalIgnoreCase)) return;
            set(t.ToUpperInvariant());
            Mark();
            Notify(page);
        };
        row.Children.Add(swatches);
        row.Children.Add(hex);
        Row(title, hint, row, get()); // поиск находит и по самому цвету (#…)
    }

    /// <summary>Радуга для ячейки «свой цвет».</summary>
    private static LinearGradientBrush Rainbow()
    {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 1) };
        Color[] stops =
        [
            Color.FromArgb(255, 0xFF, 0x4D, 0x4D), Color.FromArgb(255, 0xFF, 0xC1, 0x3B), Color.FromArgb(255, 0x5C, 0xD6, 0x5C),
            Color.FromArgb(255, 0x3B, 0xB8, 0xFF), Color.FromArgb(255, 0x9B, 0x5C, 0xFF), Color.FromArgb(255, 0xFF, 0x4D, 0xC4),
        ];
        for (var i = 0; i < stops.Length; i++) b.GradientStops.Add(new GradientStop { Color = stops[i], Offset = i / (double)(stops.Length - 1) });
        return b;
    }

    /// <summary>
    /// Палитра (ColorPicker WinUI: поле оттенка и яркости, ползунок, при <paramref name="alpha"/> — прозрачность) в окошке у ячейки.
    /// Цвет применяется сразу, пока тянешь, но не чаще раза в 60 мс: каждое изменение перестраивает окно браузера.
    /// </summary>
    private void ShowPalette(FrameworkElement target, string current, bool alpha, Action<string> apply)
    {
        var picker = new ColorPicker
        {
            Color = ColorText.Parse(current, Look.Accent),
            ColorSpectrumShape = ColorSpectrumShape.Box,
            IsAlphaEnabled = alpha, IsAlphaSliderVisible = alpha, IsAlphaTextInputVisible = false,
            IsColorPreviewVisible = true, IsColorSliderVisible = true, IsColorChannelTextInputVisible = false,
            IsHexInputVisible = false, IsMoreButtonVisible = false,
            Width = 300,
        };
        var body = new StackPanel { Margin = new Thickness(16, 16, 16, 14), Spacing = 12, RequestedTheme = ElementTheme.Dark };
        body.Children.Add(picker);

        string pending = "";
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(60);
        timer.IsRepeating = false;
        void Flush()
        {
            timer.Stop();
            if (pending.Length == 0) return;
            var v = pending;
            pending = "";
            apply(v);
        }
        timer.Tick += (_, _) => Flush();
        picker.ColorChanged += (_, e) =>
        {
            var c = e.NewColor;
            pending = alpha && c.A != 255 ? $"#{c.A:X2}{c.R:X2}{c.G:X2}{c.B:X2}" : $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            if (!timer.IsRunning) timer.Start();
        };

        var flyout = new Flyout
        {
            Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight,
            AreOpenCloseAnimationsEnabled = false, ShouldConstrainToRootBounds = false, Content = body,
        };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(DialogHost.ButtonOf("Отмена", false, () =>
        {
            timer.Stop();
            pending = "";
            apply(current);
            flyout.Hide();
        }));
        buttons.Children.Add(DialogHost.ButtonOf("Готово", true, () => flyout.Hide()));
        body.Children.Add(buttons);

        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.BackgroundProperty, Look.Brush(Color.FromArgb(255, 0x1A, 0x1A, 0x1A))));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, Look.Brush(Look.Line2)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(12)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 1000d));
        style.Setters.Add(new Setter(FrameworkElement.MaxHeightProperty, 1000d));
        style.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Disabled));
        flyout.FlyoutPresenterStyle = style;
        flyout.Closed += (_, _) => Flush();
        flyout.ShowAt(target);
    }

    /// <summary>Текстовое поле: Enter или уход из поля — применить (если <paramref name="commit"/> принял значение), Esc — отменить.</summary>
    private void TextField(string title, string hint, string value, string reset, Func<string, bool> commit, string placeholder = "")
    {
        var page = _buildPage;
        var box = Box(value, 300);
        box.PlaceholderText = placeholder;
        var current = value;
        void Paint(bool ok)
        {
            box.Resources["TextControlBorderBrush"] = Look.Brush(ok ? Look.Line : Color.FromArgb(255, 0xE5, 0x48, 0x4D));
            box.Resources["TextControlBorderBrushPointerOver"] = box.Resources["TextControlBorderBrush"];
        }
        void Apply()
        {
            if (box.Text.Trim() == current) return;
            if (commit(box.Text.Trim()))
            {
                current = box.Text = UrlUtil.TryNormalizeSite(box.Text.Trim()) ?? box.Text.Trim();
                Paint(true);
                Notify(page);
            }
            else Paint(false);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { Apply(); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { box.Text = current; Paint(true); e.Handled = true; }
        };
        box.LostFocus += (_, _) => Apply();
        Row(title, hint, Line(box, Button("По умолчанию", () => { box.Text = reset; Apply(); })), value + " По умолчанию"); // и по введённому значению
    }

    /// <summary>Поле «нажмите сочетание»: запоминает сочетание с Ctrl или Alt.</summary>
    private void HotkeyRow(string title, string hint, string value, string reset, Action<string> set)
    {
        var box = Box(value, 180, readOnly: true);
        var current = value;
        box.GotFocus += (_, _) => box.Text = "Нажмите сочетание…";
        Tip(box, "Щёлкните и нажмите сочетание");
        box.LostFocus += (_, _) => box.Text = current;
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            if (e.Key == VirtualKey.Escape) { Focus(FocusState.Programmatic); return; }
            if (e.Key is VirtualKey.Control or VirtualKey.Shift or VirtualKey.Menu or VirtualKey.LeftControl or VirtualKey.RightControl
                or VirtualKey.LeftShift or VirtualKey.RightShift or VirtualKey.LeftMenu or VirtualKey.RightMenu or VirtualKey.LeftWindows or VirtualKey.RightWindows) return;
            bool Down(VirtualKey k) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(k).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
            var parts = new List<string>();
            if (Down(VirtualKey.Control)) parts.Add("Ctrl");
            if (Down(VirtualKey.Menu)) parts.Add("Alt");
            if (Down(VirtualKey.Shift)) parts.Add("Shift");
            if (Down(VirtualKey.LeftWindows) || Down(VirtualKey.RightWindows)) parts.Add("Win");
            if (!parts.Contains("Ctrl") && !parts.Contains("Alt")) { box.Text = "Нужен Ctrl или Alt"; return; }
            // Только клавиши, которые узнаёт и скрипт страниц (буквы, цифры, F1–F12): знаки вроде «,» записались бы как «Alt+188»
            // и в странице не сработали бы.
            string? key = e.Key switch
            {
                >= VirtualKey.Number0 and <= VirtualKey.Number9 => ((int)(e.Key - VirtualKey.Number0)).ToString(),
                >= VirtualKey.NumberPad0 and <= VirtualKey.NumberPad9 => ((int)(e.Key - VirtualKey.NumberPad0)).ToString(),
                >= VirtualKey.A and <= VirtualKey.Z => e.Key.ToString(),
                >= VirtualKey.F1 and <= VirtualKey.F12 => e.Key.ToString(),
                _ => null,
            };
            if (key == null) { box.Text = "Буква, цифра или F1–F12"; return; }
            parts.Add(key);
            current = string.Join("+", parts);
            set(current);
            Focus(FocusState.Programmatic);
        };
        Row(title, hint, Line(box, Button("По умолчанию", () => { current = reset; box.Text = reset; set(reset); })), value + " По умолчанию");
    }

    /// <summary>Небольшая кнопка-значок в строке списка (выше, ниже, ещё…).</summary>
    private static Grid SmallIcon(string glyph, string tip, Action click, bool enabled = true)
    {
        var b = Look.IconButton(glyph, 32, 30, 12, tip, click);
        if (!enabled) Look.SetEnabled(b, false);
        return b;
    }

    /// <summary>Строка списка: значок слева, название и описание, кнопки справа. Название — поле для правки по щелчку.</summary>
    /// <param name="renameStarter">Получает действие «начать переименование» — для пункта «Переименовать» в меню строки.</param>
    private FrameworkElement ListRow(FrameworkElement icon, string title, string hint, Action<string>? rename, FrameworkElement buttons, string nameForEdit,
        Action<Action>? renameStarter = null)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        icon.Margin = new Thickness(0, 0, 14, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var name = RowTitle(title);
        // Название, которое можно переименовать, — с курсором «I» и подсказкой, как в WPF-версии.
        FrameworkElement shown = name;
        if (rename != null)
        {
            var holder = new CursorGrid(Microsoft.UI.Input.InputSystemCursorShape.IBeam) { HorizontalAlignment = HorizontalAlignment.Left };
            holder.Children.Add(name);
            Tip(holder, "Щёлкните, чтобы переименовать");
            shown = holder;
        }
        text.Children.Add(shown);
        text.Children.Add(new TextBlock
        {
            Text = hint, FontSize = 12.5, Foreground = Look.Brush(Look.Muted), Margin = new Thickness(0, 3, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = Look.UiFont,
        });
        if (rename != null)
        {
            shown.PointerReleased += (_, _) => StartRename(text, shown, name, nameForEdit, rename);
            ToolTipService.SetToolTip(name, null);
            renameStarter?.Invoke(() => StartRename(text, shown, name, nameForEdit, rename));
        }
        SetColumn(text, 1);
        grid.Children.Add(text);
        buttons.VerticalAlignment = VerticalAlignment.Center;
        SetColumn(buttons, 2);
        grid.Children.Add(buttons);
        return RowFrame(grid, new Thickness(16, 10, 10, 10));
    }

    /// <summary>Переименование прямо в строке: Enter или уход из поля — сохранить, Esc — отменить.</summary>
    private void StartRename(StackPanel text, FrameworkElement shown, TextBlock title, string value, Action<string> save)
    {
        if (text.Children.OfType<TextBox>().Any()) return;
        Hint.HideNow();
        var box = Box(value, 260);
        box.FontSize = 14;
        box.HorizontalAlignment = HorizontalAlignment.Left;
        var index = text.Children.IndexOf(shown);
        text.Children.RemoveAt(index);
        text.Children.Insert(index, box);
        var done = false;
        void Finish(bool ok)
        {
            if (done) return;
            done = true;
            var name = box.Text.Trim();
            if (ok && name.Length > 0 && name != value) { save(name); title.Text = name; }
            text.Children.Remove(box);
            text.Children.Insert(index, shown);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) { Finish(true); e.Handled = true; }
            else if (e.Key == VirtualKey.Escape) { Finish(false); e.Handled = true; }
        };
        box.LostFocus += (_, _) => Finish(true);
        DispatcherQueue.TryEnqueue(() => { box.Focus(FocusState.Programmatic); box.SelectAll(); });
    }

    private static FrameworkElement Spacer() => new Border { Width = 1, Height = 1 };

    /// <summary>Подсказка программы у элемента (как у кнопок окна).</summary>
    private void Tip(FrameworkElement e, string text)
    {
        if (Host?.Owner is { } owner) Hint.Attach(e, text, owner);
    }
}
