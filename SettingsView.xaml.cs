using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Что настройки умеют делать с браузером, кроме самих UiSettings: приложения, уведомления, данные.</summary>
public interface ISettingsHost
{
    IReadOnlyList<PinnedSite> MainApps { get; }
    IReadOnlyList<PinnedSite> ExtraAppsList { get; }
    void AddApp(bool extra);
    void RemoveApp(PinnedSite site);
    void MoveApp(PinnedSite site, int delta);
    void RenameApp(PinnedSite site, string name);
    void ExportData();
    void ImportData();
    void SetExtra(PinnedSite site, bool extra);
    void AppPreloadChanged(PinnedSite site);
    void AppsChanged();
    void ResetPopups();
    void ReloadAllApps();
    void OpenDataFolder();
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
    /// <summary>Текущие настройки интерфейса — с значениями открытого профиля (синхронизация закладок).</summary>
    UiSettings CurrentUi { get; }
    bool IsProfileBusy(ProfileInfo p);
    void AddProfile();
    void RenameProfile(ProfileInfo p, string name);
    void ChangeProfileAvatar(ProfileInfo p);
    void RemoveProfileAvatar(ProfileInfo p);
    void SetProfilePassword(ProfileInfo p);
    void RemoveProfilePassword(ProfileInfo p);
    void SetProfileBackgroundNotify(ProfileInfo p, bool on);
    void DeleteProfile(ProfileInfo p);
    void SwitchProfile(ProfileInfo p);
    /// <summary>Браузерный движок текущего профиля — для страницы «Данные сайтов».</summary>
    Task<Microsoft.Web.WebView2.Core.CoreWebView2?> SiteDataViewAsync();
}

/// <summary>
/// Настройки — страница внутри окна браузера. Слева разделы, справа строки: название, краткое описание, регулятор.
/// Изменения применяются сразу; на страницах всплывающей панели она на пару секунд выезжает, чтобы было видно результат.
/// Названия разделов и строк используют понятия из словаря в Models.cs (приложение, боковая панель, всплывающая панель, попап).
/// </summary>
public partial class SettingsView : UserControl
{
    private static readonly string[] PanelColors = { "#000000", "#101114", "#1B1B1F", "#1A2233", "#24182E", "#132620", "#F2F2F5" };
    private static readonly string[] MarkColors = { "#FFFFFF", "#FFD6F0", "#3E8BFF", "#30A46C", "#FF8A00", "#E5484D", "#8E4EC6" };
    private static readonly string[] FrameColors = { "#242630", "#111111", "#000000", "#1B1B1F", "#202124", "#1A2233", "#24182E", "#132620", "#2B2B2B" };
    private static readonly string[] BadgeColors = { "#E5484D", "#FF8A00", "#30A46C", "#3E8BFF", "#8E4EC6", "#FFFFFF" };

    /// <summary>Настройки изменились (копия); второй параметр — показать всплывающую панель для предпросмотра.</summary>
    public event Action<UiSettings, bool>? Changed;

    public event Action? CloseRequested;

    public ISettingsHost? Host { get; set; }

    private UiSettings _settings = new();
    private bool _ready;
    private int _page;

    private readonly (string Icon, string Title, string Hint, bool PreviewEdge, Action Build)[] _pages;

    public SettingsView()
    {
        InitializeComponent();
        VersionText.Text = "Версия " + App.Version;
        _pages =
        [
            ("", "Общие", "Запуск браузера и стартовая вкладка.", false, BuildGeneral),
            ("\uE77B", "Профили", "У каждого профиля свои приложения, входы в аккаунты, закладки, вкладки, уведомления и история. Настройки интерфейса и панелей — общие.", false, BuildProfiles),
            ("", "Оформление", "Акцентный цвет, окрашивание панелей и вид загруженных приложений.", false, BuildLook),
            ("", "Приложения", "Сайты, закреплённые на боковой и всплывающей панелях. Дополнительные приложения спрятаны за кнопкой «⋯».", false, BuildApps),
            ("", "Боковая панель", "Полоса с приложениями слева в окне браузера.", false, BuildSidebar),
            ("", "Попап приложения", "Окно, в котором открывается приложение по щелчку на боковой или всплывающей панели.", false, BuildPopups),
            ("", "Всплывающая панель", "Панель с приложениями у края экрана: когда и где она появляется и как быстро реагирует на курсор.", true, BuildEdgeBehavior),
            ("", "Вид всплывающей панели", "Цвет, форма, анимация и тень всплывающей панели.", true, BuildEdgeLook),
            ("", "Иконки приложений", "Размер иконок и счётчики непрочитанных — одинаково на боковой и всплывающей панелях.", true, BuildIcons),
            ("", "Уведомления", "Уведомления сайтов: «не беспокоить», звук и сколько они видны на экране.", false, BuildNotifications),
            ("", "Закладки", "Панель закладок под строкой адреса: когда она видна, импорт из других браузеров и экспорт.", false, BuildBookmarks),
            ("\uE737", "Вкладки", "Вид вкладок вверху окна: иконки сайтов и названия.", false, BuildTabs),
            ("\uE896", "Загрузки", "Менеджер загрузок: кнопка у строки адреса, папка для файлов и список скачанного.", false, BuildDownloads),
            ("\uEA86", "Расширения", "Расширения Chrome: менеджер у строки адреса, установка из Chrome Web Store, распакованные (dev) и импорт из других браузеров.", false, BuildExtensions),
            ("\uE721", "Поиск", "Чем ищет строка адреса и кнопки поиска справа в ней — как на стартовой странице.", false, BuildSearch),
            ("\uE765", "Сочетания клавиш", "Сочетания клавиш браузера — как в Chrome, Edge и Яндексе. Работают и в строке адреса, и на странице.", false, BuildShortcuts),
            ("\uEDA2", "Данные сайтов", "Cookie и хранилища сайтов текущего профиля: сколько и чего сохранено. Удаление сайта выходит из его аккаунтов.", false, BuildSiteData),
        ];

        for (var i = 0; i < _pages.Length; i++)
        {
            var index = i;
            var item = new RadioButton
            {
                Style = (Style)FindResource("NavItem"),
                Content = _pages[i].Title,
                Tag = _pages[i].Icon,
                IsChecked = i == 0,
            };
            item.Checked += (_, _) => { ClearSearch(); ShowPage(index); };
            // Щелчок по уже выбранному разделу во время поиска — вернуться в раздел.
            item.Click += (_, _) => { if (Searching) { ClearSearch(); ShowPage(index); } };
            Nav.Children.Add(item);
        }

        InitExtensionDrop();

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.OriginalSource is TextBox) return;
            e.Handled = true;
            CloseRequested?.Invoke();
        };
    }

    /// <summary>Переходит на страницу «Закладки» (из меню панели закладок).</summary>
    public void ShowBookmarksPage()
    {
        var index = Array.FindIndex(_pages, p => p.Build == BuildBookmarks);
        if (index >= 0 && Nav.Children[index] is RadioButton item) item.IsChecked = true;
    }

    /// <summary>Переходит на страницу «Данные сайтов» (chrome://settings/siteData).</summary>
    public void ShowSiteDataPage()
    {
        var index = Array.FindIndex(_pages, p => p.Build == BuildSiteData);
        if (index >= 0 && Nav.Children[index] is RadioButton item) item.IsChecked = true;
    }

    /// <summary>Переходит на страницу «Профили» (из меню кнопки профиля).</summary>
    public void ShowProfilesPage()
    {
        var index = Array.FindIndex(_pages, p => p.Build == BuildProfiles);
        if (index >= 0 && Nav.Children[index] is RadioButton item)
        {
            if (item.IsChecked == true) Rebuild();
            else item.IsChecked = true;
        }
    }

    /// <summary>
    /// Перерисовывает открытую страницу (например, «не беспокоить» включили с уведомления). Значения, которые у каждого
    /// профиля свои (синхронизация закладок), берутся заново — после смены профиля в копии настроек остались бы старые.
    /// </summary>
    public void RefreshPage()
    {
        if (Host?.CurrentUi is { } ui)
        {
            _settings.BookmarkSync = ui.BookmarkSync;
            _settings.BookmarkSyncFile = ui.BookmarkSyncFile;
            _settings.BookmarkLastImportUtc = ui.BookmarkLastImportUtc;
        }
        if (IsVisible) Rebuild();
    }

    /// <summary>Всплывающую панель перетащили к другому месту: открытая страница показывает новые край и сдвиг.</summary>
    public void EdgePlacementChanged(EdgeSide side, double offset)
    {
        _settings.EdgeSide = side;
        _settings.EdgeOffset = offset;
        if (IsVisible) Rebuild();
    }

    /// <summary>
    /// Открывает страницу с текущими настройками. <paramref name="keepScroll"/> — вернулись на ту же вкладку настроек
    /// (с другой вкладки): страница остаётся прокрученной, где была. Вкладку открыли заново — с начала.
    /// </summary>
    public void Load(UiSettings settings, bool keepScroll = false)
    {
        _settings = settings.Clone();
        if (Searching) ShowSearch(keepScroll);
        else ShowPage(_page, keepScroll);
        if (keepScroll && _hiddenOffset is { } offset)
            Dispatcher.BeginInvoke(() => Scroller.ScrollToVerticalOffset(offset), System.Windows.Threading.DispatcherPriority.Loaded);
        _hiddenOffset = null;
    }

    private double? _hiddenOffset;

    /// <summary>Вкладку настроек оставили ради другой — запомнить, где была прокрутка.</summary>
    public void RememberScroll() => _hiddenOffset = Scroller.VerticalOffset;

    private void ShowPage(int index, bool keepScroll = false)
    {
        _rebuildPending = false;
        _page = index;
        _buildPage = index;
        var page = _pages[index];
        PageTitle.Text = page.Title;
        PageHint.Text = page.Hint;
        var offset = Scroller.VerticalOffset;
        _ready = false;
        Body.Children.Clear();
        page.Build();
        if (keepScroll) Dispatcher.BeginInvoke(() => Scroller.ScrollToVerticalOffset(offset), System.Windows.Threading.DispatcherPriority.Loaded);
        else Scroller.ScrollToTop();
        _ready = true;
    }

    /// <summary>Раздел, который сейчас строится: регуляторы запоминают его (для предпросмотра всплывающей панели в поиске).</summary>
    private int _buildPage;
    private bool _rebuildPending;

    /// <summary>
    /// Перерисовать страницу — чуть позже, одним разом: несколько вызовов подряд (щелчок по пункту и следом
    /// RefreshPage от браузера) дают одну перерисовку.
    /// </summary>
    private void Rebuild()
    {
        if (_rebuildPending) return;
        _rebuildPending = true;
        Dispatcher.BeginInvoke(() =>
        {
            if (!_rebuildPending) return; // страницу уже построили заново
            _rebuildPending = false;
            if (Searching) ShowSearch(keepScroll: true);
            else ShowPage(_page, keepScroll: true);
        }, System.Windows.Threading.DispatcherPriority.Input);
    }

    // ───────────────────────────── поиск по всем разделам ─────────────────────────────

    private string _query = "";
    private bool _settingQuery;
    private bool Searching => _query.Length > 0;

    private void SearchBox_MouseDown(object sender, MouseButtonEventArgs e) => SearchInput.Focus();

    private void SearchClear_Click(object sender, RoutedEventArgs e)
    {
        SearchInput.Clear();
        SearchInput.Focus();
    }

    private void SearchInput_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || SearchInput.Text.Length == 0) return;
        e.Handled = true;
        SearchInput.Clear();
    }

    private System.Windows.Threading.DispatcherTimer? _searchTimer;

    private void SearchInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        SearchPlaceholder.Visibility = SearchInput.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        SearchClear.Visibility = SearchInput.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (_settingQuery) return;
        _searchTimer?.Stop();
        if (SearchInput.Text.Trim().Length == 0) { RunSearch(); return; } // поле очистили — раздел сразу
        // Поиск строит все разделы — ждём, пока перестанут печатать (~0,25 с), а не на каждую букву.
        if (_searchTimer == null)
        {
            _searchTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
            _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); RunSearch(); };
        }
        _searchTimer.Start();
    }

    private void RunSearch()
    {
        var query = SearchInput.Text.Trim();
        if (query == _query && (Searching || query.Length > 0)) return;
        _query = query;
        if (Searching) ShowSearch();
        else ShowPage(_page);
    }

    /// <summary>Сбрасывает поиск без перерисовки (дальше откроется раздел).</summary>
    private void ClearSearch()
    {
        _searchTimer?.Stop();
        if (!Searching && SearchInput.Text.Length == 0) return;
        _settingQuery = true;
        SearchInput.Clear();
        _settingQuery = false;
        _query = "";
    }

    private static string Fold(string s) => s.ToLowerInvariant().Replace('ё', 'е');

    /// <summary>Весь текст элемента: названия, описания, подписи кнопок и вариантов.</summary>
    private static void CollectText(object node, System.Text.StringBuilder sb)
    {
        switch (node)
        {
            case TextBlock tb: sb.Append(tb.Text).Append(' '); break;
            case TextBox box: sb.Append(box.Text).Append(' '); break;
            case ContentControl { Content: string str }: sb.Append(str).Append(' '); break;
        }
        if (node is DependencyObject d)
            foreach (var child in LogicalTreeHelper.GetChildren(d)) CollectText(child, sb);
    }

    private static bool Matches(string text, string[] words)
    {
        var t = Fold(text);
        return words.All(t.Contains);
    }

    /// <summary>
    /// Ищет сразу во всех разделах: строит каждый раздел и оставляет строки, где есть все слова запроса
    /// (в названии, описании или вариантах), под заголовком раздела; заголовок ведёт в раздел целиком.
    /// Регуляторы в найденном работают как обычно.
    /// </summary>
    private void ShowSearch(bool keepScroll = false)
    {
        var words = Fold(_query).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        PageTitle.Text = "Поиск: " + _query;
        var offset = Scroller.VerticalOffset;
        _rebuildPending = false;
        _ready = false;
        Body.Children.Clear();
        var groupStyle = (Style)FindResource("Group");
        var found = 0;

        for (var i = 0; i < _pages.Length; i++)
        {
            var page = _pages[i];
            var pageMatch = Matches(page.Title + " " + page.Hint, words);
            var kept = new List<UIElement>();
            // «Данные сайтов» строятся долго и ищут сами по себе — только ссылка на раздел.
            if (page.Build != BuildSiteData)
            {
                _buildPage = i;
                var start = Body.Children.Count;
                try { page.Build(); } catch { /* раздел не построился — просто пропускаем */ }
                var items = Body.Children.Cast<UIElement>().Skip(start).ToList();
                Body.Children.RemoveRange(start, items.Count);

                TextBlock? group = null;
                var groupMatch = false;
                TextBlock? groupShown = null;
                foreach (var el in items)
                {
                    if (el is TextBlock tb && tb.Style == groupStyle)
                    {
                        group = tb;
                        groupMatch = Matches(tb.Text, words);
                        continue;
                    }
                    var sb = new System.Text.StringBuilder();
                    CollectText(el, sb);
                    if (!groupMatch && !Matches(sb.ToString(), words)) continue;
                    if (group != null && groupShown != group) { kept.Add(group); groupShown = group; }
                    kept.Add(el);
                }
            }
            if (kept.Count == 0 && !pageMatch) continue;

            Body.Children.Add(SearchSectionHeader(i));
            foreach (var el in kept) Body.Children.Add(el);
            found += kept.Count(e => e is not TextBlock t || t.Style != groupStyle);
            if (kept.Count == 0) found++;
        }

        PageHint.Text = found == 0 ? "Ничего не нашлось. Попробуйте другое слово." : "Найденное во всех разделах. Щёлкните название раздела, чтобы открыть его целиком.";
        if (keepScroll) Dispatcher.BeginInvoke(() => Scroller.ScrollToVerticalOffset(offset), System.Windows.Threading.DispatcherPriority.Loaded);
        else Scroller.ScrollToTop();
        _ready = true;
    }

    /// <summary>Заголовок раздела в результатах поиска: значок, название, стрелка; щелчок — открыть раздел.</summary>
    private FrameworkElement SearchSectionHeader(int index)
    {
        var page = _pages[index];
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(new TextBlock
        {
            Text = page.Icon, FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 15, Width = 24,
            VerticalAlignment = VerticalAlignment.Center,
        });
        panel.Children.Add(new TextBlock { Text = page.Title, FontSize = 16, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
        panel.Children.Add(new TextBlock
        {
            Text = "\uE76C", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 11, Margin = new Thickness(8, 2, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        });
        var header = new Border
        {
            Child = panel, Background = Brushes.Transparent, Cursor = Cursors.Hand, Margin = new Thickness(0, 22, 0, 4),
            HorizontalAlignment = HorizontalAlignment.Left, ToolTip = "Открыть раздел «" + page.Title + "»",
        };
        header.SetResourceReference(TextElement.ForegroundProperty, "AccentBrush");
        header.MouseLeftButtonUp += (_, _) =>
        {
            ClearSearch();
            if (Nav.Children[index] is RadioButton item && item.IsChecked != true) item.IsChecked = true;
            else ShowPage(index);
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
        var preview = page is { } p ? _pages[p].PreviewEdge : !Searching && _pages[_page].PreviewEdge;
        Changed?.Invoke(_settings.Clone(), preview);
    }

    // ───────────────────────────── страницы ─────────────────────────────

    private void BuildGeneral()
    {
        var s = _settings;
        Switch("Запускаться свёрнутым в трей", "При запуске окно браузера не открывается: остаются значок в трее и всплывающая панель.",
            s.StartInTray, v => s.StartInTray = v);
        Chips("Крестик окна браузера", "Что делает кнопка «×» в правом верхнем углу окна. Закрыть программу совсем можно и из меню значка в трее.",
            s.CloseToTray, v => s.CloseToTray = v,
            (false, "Закрывает программу"), (true, "Сворачивает в трей"));
        Switch("Не показывать значок в трее", "Свёрнутая в трей программа работает в фоне без значка: приложения, уведомления " +
            "и всплывающая панель продолжают работать. Вернуть окно — кнопкой «Открыть браузер» на всплывающей панели " +
            "или запустив MyBrowser ещё раз.",
            s.HideTrayIcon, v => s.HideTrayIcon = v);

        Switch("Аппаратное ускорение", "Интерфейс и страницы рисует видеокарта — всё плавнее и меньше нагружает процессор. " +
            "Выключайте, только если страницы чернеют или мигают из-за драйвера видеокарты. Действует после перезапуска программы.",
            s.HardwareAcceleration, v => s.HardwareAcceleration = v);

        Group("Прокрутка");
        Switch("Плавная прокрутка колесом", "Страница едет к цели плавно и замедляясь. Прокрутка при этом ждёт скрипты " +
            "страницы, поэтому на тяжёлых сайтах рывков может быть больше. Выключено — обычная " +
            "прокрутка движка. Тачпад и колёса с плавным шагом прокручиваются как обычно.",
            s.SmoothScroll, v => { s.SmoothScroll = v; Dispatcher.BeginInvoke(Rebuild); });
        if (s.SmoothScroll)
        {
            Slider("Плавность", "Сколько длится доводка страницы после шага колеса. Меньше — резче, больше — мягче.",
                100, 700, 10, s.SmoothScrollMs, v => s.SmoothScrollMs = v, v => $"{v:0} мс");
            Slider("Длина шага", "Насколько страница сдвигается за один щелчок колеса — относительно обычной прокрутки Windows.",
                0.5, 3, 0.1, s.SmoothScrollStep, v => s.SmoothScrollStep = v, v => $"×{v:0.0}");
            Switch("Гасить рывки страницы", "Если страница на миг подвисла (тяжёлая анимация, как шапка Steam при смене " +
                "направления), прокрутка продолжается плавно с того же места, а не прыгает на пропущенное расстояние.",
                s.SmoothScrollDamp, v => s.SmoothScrollDamp = v);
        }

        Group("Панели");
        Switch("Боковая панель", "Полоса с приложениями слева в окне браузера. Выключена — остаются только кнопки настроек и уведомлений.",
            s.ShowSidebar, v => s.ShowSidebar = v);
        Switch("Всплывающая панель", "Панель с приложениями у края экрана. Когда именно она работает — в разделе «Всплывающая панель».",
            s.EdgeMode != EdgeMode.Off, v => s.EdgeMode = v ? EdgeMode.Always : EdgeMode.Off);

        Group("Ссылки из приложений");
        Chips("Приложение с боковой панели", "Где открываются ссылки, по которым щёлкнули в приложении, открытом с боковой панели " +
            "(или прямо в окне браузера).",
            s.SidebarLinks, v => s.SidebarLinks = v,
            (LinkTarget.Internal, "В этом браузере"), (LinkTarget.External, "Во внешнем браузере"));
        Chips("Приложение со всплывающей панели", "Где открываются ссылки из приложения, открытого со всплывающей панели. " +
            "Внешний браузер — тот, что выбран браузером по умолчанию в Windows. Окна входа в аккаунт всегда открываются здесь.",
            s.EdgeLinks, v => s.EdgeLinks = v,
            (LinkTarget.Internal, "В этом браузере"), (LinkTarget.External, "Во внешнем браузере"));

        Group("Окно браузера");
        Chips("Где открывать окно браузера", "При запуске программы и при открытии из трея. «Там, где закрыли» — на том же мониторе " +
            "и того же размера, что было в прошлый раз. Запуск свёрнутым в трей на это не влияет. " +
            "Монитор можно указать и в команде запуска: MyBrowser.exe --monitor 2.",
            s.WindowMonitor, v => { s.WindowMonitor = v; Dispatcher.BeginInvoke(Rebuild); },
            (WindowMonitorMode.Primary, "На основном мониторе"), (WindowMonitorMode.Remember, "Там, где закрыли"),
            (WindowMonitorMode.Specific, "На выбранном мониторе"));
        if (s.WindowMonitor == WindowMonitorMode.Specific)
        {
            var monitors = MainWindow.NumberedMonitors();
            var options = monitors.Select((m, i) => (i + 1,
                $"{i + 1}: {m.Bounds.Width}×{m.Bounds.Height}" + (m.IsPrimary ? ", основной" : ""))).ToList();
            if (s.WindowMonitorNumber > monitors.Count)
                options.Add((s.WindowMonitorNumber, $"{s.WindowMonitorNumber}: не подключён"));
            Chips("Монитор", "Мониторы пронумерованы слева направо. Если выбранный монитор отключён, окно откроется на основном.",
                s.WindowMonitorNumber, v => s.WindowMonitorNumber = v, options.ToArray());
        }
        Chips("Как открываются новые окна", "Окно вынесенной вкладки и «Новое окно». Развёрнутое — на весь экран того монитора, " +
            "где отпустили вкладку (или где открыто текущее окно). Оконное — обычного размера: вынесенная вкладка — под курсором.",
            s.NewWindowsMaximized, v => s.NewWindowsMaximized = v,
            (true, "Развёрнутыми"), (false, "Оконными"));
        Row("Новое окно", "Ctrl+N, правый щелчок по пустому месту в шапке окна или по значку программы на панели задач. " +
            "Вкладку можно вытащить мышью за пределы полосы вкладок — она откроется отдельным окном.",
            new TextBlock());

        Group("Стартовая вкладка");
        TextField("Адрес стартовой вкладки", "Страница, которая открывается по «+» и Ctrl+T. По умолчанию — Google.",
            s.StartUrl, UiSettings.DefaultStartUrl, v =>
            {
                var url = UrlUtil.TryNormalizeSite(v);
                if (url == null) return false;
                s.StartUrl = url;
                return true;
            });
        Chips("Сколько стартовых вкладок", "«Одна» — стартовая страница всегда в памяти и не рисуется как вкладка, переходы с неё открываются новыми вкладками. " +
            "«Сколько угодно» — как в Chrome: каждая стартовая — отдельная вкладка, закрытая выгружается из памяти.",
            s.StartMode, v => s.StartMode = v,
            (StartTabMode.Single, "Одна"), (StartTabMode.Multiple, "Сколько угодно"));
        Switch("Поиск по картинке из буфера", "Ctrl+V на стартовой вкладке, когда в буфере обмена картинка (скриншот, " +
            "скопированное изображение или файл-картинка), открывает поиск по картинке в новой вкладке и сразу ищет по ней. " +
            "Выключено — картинка вставляется в стартовую страницу как обычно.",
            s.PasteImageSearch, v => s.PasteImageSearch = v);
        Chips("Где искать по картинке", "Сайт для поиска по картинке: из буфера на стартовой вкладке и пункт «Найти по картинке» " +
            "в меню правой кнопки у картинки на странице (он есть всегда, даже если поиск из буфера выключен).",
            s.ImageSearchEngine, v => s.ImageSearchEngine = v,
            (ImageSearchEngine.Yandex, "Яндекс Картинки"), (ImageSearchEngine.Google, "Google"));

        Group("Вкладки");
        Chips("После закрытия вкладки", "Какая вкладка открывается, когда закрыли открытую.",
            s.TabCloseTarget, v => s.TabCloseTarget = v,
            (TabCloseTarget.Previous, "Предыдущая открытая"), (TabCloseTarget.Rightmost, "Самая правая"),
            (TabCloseTarget.NewTab, "Новая вкладка"));

        Group("Данные");
        var transfer = new StackPanel { Orientation = Orientation.Horizontal };
        var export = new Button { Style = (Style)FindResource("DialogButton"), Content = "Экспорт…" };
        export.Click += (_, _) => Host?.ExportData();
        var import = new Button { Style = (Style)FindResource("DialogButton"), Content = "Импорт…", Margin = new Thickness(8, 0, 0, 0) };
        import.Click += (_, _) => Host?.ImportData();
        transfer.Children.Add(export);
        transfer.Children.Add(import);
        Row("Все данные в одном файле",
            "Настройки, приложения, история уведомлений и входы в аккаунты вместе с cookie и данными сайтов — в zip-архив, " +
            "чтобы сохранить или перенести на другой компьютер. Для этого браузер перезапустится. Архив храните как пароль.", transfer);
        ButtonRow("Папка с данными", "Настройки, иконки приложений и журнал ошибок.", "Открыть", () => Host?.OpenDataFolder());
        ButtonRow("Перезагрузить все приложения", "Обновляет страницы всех загруженных приложений.", "Перезагрузить", () => Host?.ReloadAllApps());
    }

    private void BuildLook()
    {
        var s = _settings;
        ColorRow("Акцентный цвет", "Цвет открытой вкладки, переключателей, выделения и рамок — как в Lokal.",
            Theme.AccentPresets, () => s.AccentColor, v => s.AccentColor = v);
        Slider("Окрашивание боковой и верхней панелей", "На стартовой вкладке боковая панель и верх окна (вкладки, строка адреса, закладки) " +
            "продолжают её картинку размытым градиентом, как в Яндекс Браузере. 0 — не окрашиваются.",
            0, 100, 1, s.SidebarTint * 100, v => s.SidebarTint = v / 100, v => v < 1 ? "выключено" : $"{v:0}%");
        ColorRow("Цвет боковой и верхней панелей", "Цвет рамки окна, когда открыта любая вкладка, кроме стартовой.",
            FrameColors, () => s.FrameColor, v => s.FrameColor = v);
        Chips("Загруженное приложение", "Как на обеих панелях видно, что приложение загружено в память: белой полоской рядом с иконкой " +
            "или затемнением иконок незагруженных приложений.",
            s.LoadedStyle, v => s.LoadedStyle = v,
            (LoadedStyle.Bar, "Полоска"), (LoadedStyle.Dim, "Затемнение"));

        Group("Открытое приложение");
        Chips("Выделение открытого приложения", "Как на обеих панелях выделено приложение, которое сейчас открыто: " +
            "чёрточкой у края панели, подложкой под иконкой или никак.",
            s.ActiveStyle, v => { s.ActiveStyle = v; Rebuild(); },
            (ActiveStyle.Bar, "Чёрточка"), (ActiveStyle.Backdrop, "Подложка"), (ActiveStyle.None, "Без выделения"));
        if (s.ActiveStyle == ActiveStyle.Bar)
        {
            ColorRow("Цвет чёрточки", "Цвет чёрточки у открытого приложения.", MarkColors, () => s.ActiveBarColor, v => s.ActiveBarColor = v);
            Slider("Длина чёрточки", "Чёрточка загруженного приложения — 8; у открытого она длиннее.",
                4, 40, 1, s.ActiveBarLength, v => s.ActiveBarLength = v, v => $"{v:0}");
        }
        else if (s.ActiveStyle == ActiveStyle.Backdrop)
        {
            ColorRow("Цвет подложки", "Цвет круга под иконкой открытого приложения.", MarkColors, () => s.ActiveBackdropColor, v => s.ActiveBackdropColor = v);
            Slider("Насыщенность подложки", "Насколько подложка заметна.",
                5, 100, 1, s.ActiveBackdropOpacity * 100, v => s.ActiveBackdropOpacity = v / 100, v => $"{v:0}%");
            Slider("Размер подложки", "Относительно круга подсветки под курсором.",
                50, 160, 1, s.ActiveBackdropSize, v => s.ActiveBackdropSize = v, v => $"{v:0}%");
        }
    }

    private void BuildProfiles()
    {
        if (Host == null) return;
        var s = _settings;

        var add = new Button { Style = (Style)FindResource("PrimaryButton"), Content = "Добавить профиль" };
        add.Click += (_, _) => { Host.AddProfile(); Rebuild(); };
        Row("Новый профиль", "Пустой профиль: без приложений, закладок и входов в аккаунты.", add);

        Group("Профили");
        foreach (var p in Host.Profiles.ToList()) ProfileRow(p);
        Note("Профиль с паролем хранит все свои данные зашифрованными — без пароля не видно ни приложений, ни истории, " +
             "ни того, что им вообще пользовались. Открыты только его имя и аватарка. При каждом входе в него спрашивается пароль.");

        Group("Быстрое переключение");
        HotkeyRow("На основной профиль", "Сочетание клавиш в окне браузера, попапе или отдельном окне приложения — сразу открывает основной профиль.",
            s.ProfileHotkey, Hotkey.DefaultProfileSwitch, v => { s.ProfileHotkey = v; Notify(); });
    }

    /// <summary>Строка профиля: аватарка, имя (щёлкнуть — переименовать), отметки и меню «⋯».</summary>
    private void ProfileRow(ProfileInfo p)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var avatar = MainWindow.ProfileBadge(p, 30);
        avatar.Margin = new Thickness(0, 0, 14, 0);
        avatar.VerticalAlignment = VerticalAlignment.Center;
        avatar.Cursor = Cursors.Hand;
        avatar.ToolTip = "Сменить аватарку";
        avatar.MouseLeftButtonUp += (_, _) => { Host!.ChangeProfileAvatar(p); Rebuild(); };
        grid.Children.Add(avatar);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = p.Name, Style = (Style)FindResource("RowTitle"), Cursor = Cursors.IBeam, ToolTip = "Щёлкните, чтобы переименовать" };
        title.MouseLeftButtonUp += (_, _) => StartTextEdit(text, title, p.Name, name => Host!.RenameProfile(p, name));
        text.Children.Add(title);
        var flags = new List<string>();
        if (p.IsDefault) flags.Add("основной");
        if (p == Host!.CurrentProfile) flags.Add("открыт сейчас");
        if (p.HasPassword) flags.Add("с паролем, зашифрован");
        if (p.NotifyInBackground) flags.Add("уведомления в фоне");
        if (Host.IsProfileBusy(p)) flags.Add("сохраняется…");
        text.Children.Add(new TextBlock { Text = flags.Count > 0 ? string.Join(" · ", flags) : "без пароля", Style = (Style)FindResource("RowHint") });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        if (p != Host.CurrentProfile)
        {
            var open = new Button { Style = (Style)FindResource("DialogButton"), Content = "Открыть", Margin = new Thickness(0, 0, 6, 0) };
            open.Click += (_, _) => Host.SwitchProfile(p);
            buttons.Children.Add(open);
        }
        var more = new Button { Style = (Style)FindResource("IconButton"), Content = "\uE712", ToolTip = "Ещё", FontSize = 12, Width = 32, Height = 30 };
        more.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = more, Placement = PlacementMode.Bottom };
            MenuItem Item(string header, Action click, bool enabled = true, bool rebuild = true)
            {
                var m = new MenuItem { Header = header, IsEnabled = enabled };
                m.Click += (_, _) => { click(); if (rebuild) Rebuild(); };
                menu.Items.Add(m);
                return m;
            }
            Item("Переименовать", () => StartTextEdit(text, title, p.Name, name => Host.RenameProfile(p, name)), rebuild: false);
            Item("Сменить аватарку…", () => Host.ChangeProfileAvatar(p));
            if (System.IO.File.Exists(ProfileStore.AvatarPath(p.Id))) Item("Убрать аватарку", () => Host.RemoveProfileAvatar(p));
            if (!p.IsDefault)
            {
                menu.Items.Add(new Separator());
                if (p.HasPassword)
                {
                    Item("Сменить пароль…", () => Host.SetProfilePassword(p));
                    Item("Снять пароль…", () => Host.RemoveProfilePassword(p));
                }
                else Item("Задать пароль…", () => Host.SetProfilePassword(p));
                if (!p.HasPassword)
                {
                    var bg = Item("Уведомления, когда открыт другой профиль", () => Host.SetProfileBackgroundNotify(p, !p.NotifyInBackground));
                    bg.IsCheckable = true;
                    bg.IsChecked = p.NotifyInBackground;
                    bg.ToolTip = "Приложения этого профиля, которые загружаются сразу или держатся в памяти, работают в фоне и присылают уведомления.";
                }
                menu.Items.Add(new Separator());
                Item("Удалить профиль…", () => Host.DeleteProfile(p));
            }
            menu.IsOpen = true;
        };
        buttons.Children.Add(more);
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);

        Body.Children.Add(new Border { Style = (Style)FindResource("Row"), Child = grid, Padding = new Thickness(16, 10, 10, 10) });
    }

    /// <summary>Поле «нажмите сочетание»: запоминает сочетание с Ctrl или Alt.</summary>
    private void HotkeyRow(string title, string hint, string value, string reset, Action<string> set)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var box = new TextBox
        {
            Width = 180, Text = value, IsReadOnly = true, IsReadOnlyCaretVisible = false, VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 5, 8, 5), FontSize = 13, Cursor = Cursors.Hand, ToolTip = "Щёлкните и нажмите сочетание",
            Background = (Brush)FindResource("BarBrush"), Foreground = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"), CaretBrush = Brushes.Transparent,
            SelectionBrush = (Brush)FindResource("AccentBrush"),
        };
        var current = value;
        box.GotKeyboardFocus += (_, _) => { box.Text = "Нажмите сочетание…"; box.BorderBrush = (Brush)FindResource("AccentBrush"); };
        box.LostKeyboardFocus += (_, _) => { box.Text = current; box.BorderBrush = (Brush)FindResource("LineBrush"); };
        box.PreviewKeyDown += (_, e) =>
        {
            e.Handled = true;
            var key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (key == Key.Escape) { Keyboard.ClearFocus(); Focus(); return; }
            if (Hotkey.FromEvent(e) is not { } hk) return; // ждём основную клавишу
            if ((hk.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0) { box.Text = "Нужен Ctrl или Alt"; return; }
            current = hk.ToString();
            set(current);
            Keyboard.ClearFocus();
            Focus();
        };
        var def = new Button { Style = (Style)FindResource("DialogButton"), Content = "По умолчанию", Margin = new Thickness(8, 0, 0, 0) };
        def.Click += (_, _) => { current = reset; box.Text = reset; set(reset); };
        panel.Children.Add(box);
        panel.Children.Add(def);
        Row(title, hint, panel);
    }

    /// <summary>Правка текста прямо в строке: Enter или уход из поля — сохранить, Esc — отменить.</summary>
    private void StartTextEdit(StackPanel text, TextBlock title, string value, Action<string> save)
    {
        if (text.Children.OfType<TextBox>().Any()) return;
        var box = new TextBox
        {
            Text = value, FontSize = 14, Padding = new Thickness(6, 3, 6, 3), Width = 260,
            HorizontalAlignment = HorizontalAlignment.Left,
            Background = (Brush)FindResource("BarBrush"), Foreground = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("AccentBrush"), CaretBrush = (Brush)FindResource("TextBrush"),
            SelectionBrush = (Brush)FindResource("AccentBrush"),
        };
        var index = text.Children.IndexOf(title);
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
            text.Children.Insert(index, title);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Finish(true); e.Handled = true; }
            else if (e.Key == Key.Escape) { Finish(false); e.Handled = true; }
        };
        box.LostKeyboardFocus += (_, _) => Finish(true);
        box.Loaded += (_, _) => { box.Focus(); box.SelectAll(); };
    }

    private void BuildApps()
    {
        if (Host == null) return;

        var add = new StackPanel { Orientation = Orientation.Horizontal };
        var addMain = new Button { Style = (Style)FindResource("PrimaryButton"), Content = "Добавить приложение" };
        addMain.Click += (_, _) => { Host.AddApp(false); Rebuild(); };
        var addExtra = new Button { Style = (Style)FindResource("DialogButton"), Content = "В дополнительные", Margin = new Thickness(8, 0, 0, 0) };
        addExtra.Click += (_, _) => { Host.AddApp(true); Rebuild(); };
        add.Children.Add(addMain);
        add.Children.Add(addExtra);
        Row("Добавить", "Сайт из каталога или по адресу. Приложение появится на боковой и всплывающей панелях.", add);

        Group("Основные приложения");
        if (Host.MainApps.Count == 0) Note("Основных приложений нет.");
        foreach (var site in Host.MainApps.ToList()) AppRow(site);

        Group("Дополнительные — за кнопкой «⋯»");
        if (Host.ExtraAppsList.Count == 0)
            Note("Дополнительных приложений нет — кнопки «⋯» на панелях не видно. Перенесите сюда редко нужные приложения через меню «⋯» в строке приложения.");
        foreach (var site in Host.ExtraAppsList.ToList()) AppRow(site);

        Note("Порядок можно менять и прямо на боковой панели: удерживайте приложение секунду и перетащите его.");
    }

    private void BuildSidebar()
    {
        var s = _settings;
        Switch("Показывать боковую панель", "Выключена — в окне браузера слева остаются только кнопки настроек и уведомлений.",
            s.ShowSidebar, v => s.ShowSidebar = v);
        Slider("Масштаб боковой панели", "Размер боковой панели вместе с иконками.",
            50, 250, 1, s.SidebarScale * 100, v => s.SidebarScale = v / 100, v => $"{v:0}%");
        Slider("Ширина боковой панели", "Ширина полосы с приложениями (масштаб применяется поверх).",
            44, 120, 1, s.SidebarWidth, v => s.SidebarWidth = v, v => $"{v:0}");
        Chips("Иконки на боковой панели", "К какому краю боковой панели прижаты иконки приложений.",
            s.SidebarAlign, v => s.SidebarAlign = v,
            (SidebarAlign.Bottom, "Снизу"), (SidebarAlign.Center, "По центру"), (SidebarAlign.Top, "Сверху"));
    }

    private void BuildPopups()
    {
        var s = _settings;
        Switch("Анимация выезда", "Попап выезжает при открытии и уезжает обратно при закрытии. Выключено — появляется и исчезает сразу.",
            s.PopupAnimation, v => s.PopupAnimation = v);
        Chips("Откуда выезжает попап", "«Авто» — со стороны панели, с которой его открыли; широкий попап «от начала края» — слева.",
            s.PopupSlide, v => s.PopupSlide = v,
            (PopupSlide.Auto, "Авто"), (PopupSlide.FromLeft, "Слева"), (PopupSlide.FromTop, "Сверху"),
            (PopupSlide.FromRight, "Справа"), (PopupSlide.FromBottom, "Снизу"));

        Group("Тень попапа");
        Slider("Насыщенность тени", "Насколько тёмная тень вокруг попапа.",
            0, 100, 5, s.PopupShadowOpacity * 100, v => s.PopupShadowOpacity = v / 100, v => v < 1 ? "без тени" : $"{v:0}%");
        Slider("Размер тени", "Насколько далеко тень расходится от попапа.",
            0, 120, 2, s.PopupShadowSize, v => s.PopupShadowSize = v, v => v < 1 ? "без тени" : $"{v:0} px");

        Group("Размеры и места");
        var reset = new Button { Style = (Style)FindResource("DialogButton"), Content = "Сбросить" };
        reset.Click += (_, _) =>
        {
            Host?.ResetPopups();
            reset.Content = "Сброшено";
            reset.IsEnabled = false;
        };
        Row("Размеры и места попапов",
            "Попап можно растянуть за любой край и перетащить за шапку, а в меню «≡» выбрать раскладку, в том числе «Отдельным окном» — " +
            "окно на панели задач, которое запоминает своё место. У каждого приложения запоминаются два набора: для открытия с боковой панели и со всплывающей. " +
            "Сброс вернёт всем попапам раскладку по умолчанию.", reset);
    }

    private void BuildEdgeBehavior()
    {
        var s = _settings;
        Chips("Когда работает", "Всплывающая панель может работать всегда или только пока браузер свёрнут в трей.",
            s.EdgeMode, v => s.EdgeMode = v,
            (EdgeMode.Always, "Всегда"), (EdgeMode.OnlyInTray, "Когда браузер в трее"), (EdgeMode.Off, "Выключена"));
        Chips("Край экрана", "У какого края экрана выезжает панель.",
            s.EdgeSide, v => s.EdgeSide = v,
            (EdgeSide.Top, "Сверху"), (EdgeSide.Bottom, "Снизу"), (EdgeSide.Left, "Слева"), (EdgeSide.Right, "Справа"));
        Chips("Мониторы", "На каких мониторах есть панель.",
            s.EdgeMonitors, v => s.EdgeMonitors = v,
            (EdgeMonitors.All, "Все"), (EdgeMonitors.PrimaryOnly, "Только основной"), (EdgeMonitors.AllExceptPrimary, "Кроме основного"));
        Slider("Положение вдоль края", "Сдвиг панели от центра края к углу экрана.",
            -100, 100, 5, s.EdgeOffset * 100, v => s.EdgeOffset = v / 100,
            v => Math.Abs(v) < 0.5 ? "по центру" : v < 0 ? $"{-v:0}% к началу" : $"{v:0}% к концу");
        Slider("Зона срабатывания", "На каком расстоянии от края экрана курсор уже открывает панель. 0 — только вплотную к краю.",
            0, 150, 2, s.TriggerDistance, v => s.TriggerDistance = (int)v, v => v < 1 ? "вплотную" : $"{v:0} px");
        Slider("Скорость отклика", "Сколько курсор должен задержаться у края, прежде чем панель откроется. Меньше — быстрее, но чаще случайные открытия.",
            0, 600, 10, s.HoverDelayMs, v => s.HoverDelayMs = (int)v, v => v < 1 ? "сразу" : $"{v:0} мс");
        Switch("Язычок на месте закрытой панели", "Тонкая полоска у края экрана показывает, где спрятана панель.",
            s.ShowHandle, v => s.ShowHandle = v);
    }

    private void BuildEdgeLook()
    {
        var s = _settings;
        ColorRow("Цвет панели", "Фон всплывающей панели.", PanelColors, () => s.PanelColor, v => s.PanelColor = v);
        Slider("Непрозрачность", "Насколько сквозь панель видно то, что под ней.",
            20, 100, 5, s.PanelOpacity * 100, v => s.PanelOpacity = v / 100, v => $"{v:0}%");
        Slider("Скругление углов", "Радиус скругления углов панели.",
            0, 40, 1, s.PanelRadius, v => s.PanelRadius = v, v => $"{v:0}");
        Slider("Внутренний отступ", "Расстояние от иконок до края панели.",
            0, 30, 1, s.PanelPadding, v => s.PanelPadding = v, v => $"{v:0}");
        Slider("Масштаб панели", "Размер панели вместе с иконками.",
            50, 250, 1, s.EdgeScale * 100, v => s.EdgeScale = v / 100, v => $"{v:0}%");
        Slider("Скорость анимации", "Сколько длится выезд панели. 0 — без анимации.",
            0, 1000, 20, s.AnimationMs, v => s.AnimationMs = v, v => v < 1 ? "без анимации" : $"{v:0} мс");
        Switch("Переход в край экрана", "Вогнутые «плечи», которыми панель плавно перетекает в край экрана, как чёлка.",
            s.PanelNotch, v => s.PanelNotch = v);
        Switch("Стекло", "Мягкий свет под курсором на панели.", s.PanelGlass, v => s.PanelGlass = v);
        Slider("Яркость света под курсором", "Насколько заметен свет стекла.",
            0, 100, 5, s.GlowIntensity * 100, v => s.GlowIntensity = v / 100, v => v < 1 ? "без света" : $"{v:0}%");

        Group("Тень панели");
        Slider("Насыщенность тени", "Насколько тёмная тень под панелью.",
            0, 100, 5, s.PanelShadowOpacity * 100, v => s.PanelShadowOpacity = v / 100, v => v < 1 ? "без тени" : $"{v:0}%");
        Slider("Размер тени", "Насколько далеко тень расходится от панели.",
            0, 80, 2, s.PanelShadowSize, v => s.PanelShadowSize = v, v => v < 1 ? "без тени" : $"{v:0} px");
    }

    private void BuildIcons()
    {
        var s = _settings;
        Slider("Размер иконок", "Размер иконок приложений на обеих панелях. Сама всплывающая панель от этого не меняется — её размер задаёт «Масштаб панели».",
            12, 40, 1, s.IconSize, v => s.IconSize = v, v => $"{v:0}");
        Slider("Расстояние между иконками", "Промежуток между иконками приложений — на всплывающей и на боковой панели.",
            0, 30, 1, s.TileGap, v => s.TileGap = v, v => $"{v:0}");
        Slider("Расстояние до кнопки «Открыть браузер»", "Промежуток между последним приложением и кнопкой всплывающей панели, которая открывает окно браузера.",
            0, 40, 1, s.OpenButtonGap, v => s.OpenButtonGap = v, v => $"{v:0}");
        Slider("Размер кнопок «⋯» и «Открыть браузер»", "Размер значков служебных кнопок всплывающей панели.",
            8, 32, 1, s.OpenButtonSize, v => s.OpenButtonSize = v, v => $"{v:0}");
        Slider("Размер счётчика", "Размер значка с числом непрочитанных на иконках приложений.",
            10, 26, 1, s.BadgeSize, v => s.BadgeSize = v, v => $"{v:0}");
        ColorRow("Цвет счётчика", "Цвет значка с числом непрочитанных — на обеих панелях.",
            BadgeColors, () => s.BadgeColor, v => s.BadgeColor = v);
        Chips("Где показывать счётчик", "В каком углу иконки стоит счётчик непрочитанных.",
            s.BadgeCorner, v => s.BadgeCorner = v,
            (BadgeCorner.BottomRight, "Справа снизу"), (BadgeCorner.BottomLeft, "Слева снизу"),
            (BadgeCorner.TopRight, "Справа сверху"), (BadgeCorner.TopLeft, "Слева сверху"));
    }

    private static readonly string[] TabTextColors = { "#DDDDDD", "#FFFFFF", "#BBBBBB", "#A0A0A0", "#888888", "#6E6E6E" };

    private void BuildTabs()
    {
        var s = _settings;
        Slider("Размер иконок сайтов", "Иконки сайтов на вкладках — общий размер с иконками на панели закладок.",
            12, 28, 1, s.BookmarkIconPx, v => s.BookmarkIconPx = v, v => v.ToString("0"));
        Slider("Размер текста", "Названия страниц на вкладках.",
            9, 18, 0.5, s.TabTextSize, v => s.TabTextSize = v, v => v.ToString("0.#"));
        ColorRow("Цвет текста неоткрытой вкладки", "Цвет названий фоновых вкладок. У открытой вкладки и под курсором название светлое.",
            TabTextColors, () => s.TabTextColor, v => s.TabTextColor = v);
    }

    private void BuildBookmarks()
    {
        var s = _settings;
        Chips("Панель закладок", "Где видна панель закладок под строкой адреса. Добавить страницу — звёздочкой в строке адреса или Ctrl+D.",
            s.BookmarksBar, v => s.BookmarksBar = v,
            (BookmarksBarMode.StartPage, "Только на стартовой"), (BookmarksBarMode.Always, "На всех страницах"), (BookmarksBarMode.Never, "Не показывать"));
        Slider("Размер шрифта", "Названия закладок и папок на панели закладок.",
            10, 20, 0.5, s.BookmarkTextSize, v => s.BookmarkTextSize = v, v => v.ToString("0.#"));
        Slider("Размер иконок сайтов", "Иконки закладок на панели и в папках — и иконки сайтов на вкладках.",
            12, 28, 1, s.BookmarkIconPx, v => s.BookmarkIconPx = v, v => v.ToString("0"));
        Slider("Ширина открытых папок", "Наибольшая ширина окна открытой папки закладок. Длинные названия не помещаются — обрезаются многоточием.",
            200, 800, 10, s.BookmarkFolderMaxWidth, v => s.BookmarkFolderMaxWidth = v, v => v.ToString("0"));

        BuildBookmarkSync();

        // Пока включена синхронизация, импорт недоступен: кнопки бледные, а по нажатию — объяснение (его показывает Host).
        var blocked = BookmarkSync.IsEnabled;
        Group("Импорт из браузера");
        var sources = Host?.BookmarkSources() ?? [];
        if (sources.Count == 0)
            Row("Браузеры не найдены", "На этом компьютере нет закладок Яндекс Браузера, Chrome, Edge, Brave, Vivaldi или Оперы. " +
                "Можно импортировать файл закладок (HTML) — его сохраняет любой браузер.", new FrameworkElement());
        foreach (var src in sources)
            ButtonRow(src.Title, "Панель закладок браузера и «Другие закладки». При повторном импорте закладки из этого браузера " +
                "заменяются свежими, а добавленные здесь вами остаются.", "Импортировать", () => Host?.ImportBookmarks(src), blocked);

        if (sources.Count > 0 && blocked)
        {
            Group("Автоимпорт");
            Note($"Недоступен, пока закладки синхронизируются с «{BookmarkSync.Browser}».");
        }
        else if (sources.Count > 0)
        {
            Group("Автоимпорт");
            Chips("Обновлять закладки", "Закладки сами подтягиваются из выбранного браузера в фоне, без сообщений: " +
                "когда с последнего импорта прошло больше этого срока. Добавленные здесь вами закладки остаются.",
                s.BookmarkSync, v => s.BookmarkSync = v,
                (BookmarkSyncInterval.Off, "Выключено"), (BookmarkSyncInterval.Hours6, "Раз в 6 часов"),
                (BookmarkSyncInterval.Hours12, "Раз в 12 часов"), (BookmarkSyncInterval.Day, "Раз в день"),
                (BookmarkSyncInterval.Week, "Раз в неделю"));
            var current = sources.FirstOrDefault(x => string.Equals(x.File, s.BookmarkSyncFile, StringComparison.OrdinalIgnoreCase));
            if (current == null) s.BookmarkSyncFile = sources[0].File; // по умолчанию — первый найденный (обычно Яндекс)
            Chips("Из какого браузера", s.BookmarkLastImportUtc is { } last
                    ? $"Последний импорт: {last.ToLocalTime():dd.MM.yyyy HH:mm}."
                    : "Закладки из этого браузера ещё не импортировались.",
                Math.Max(0, sources.ToList().FindIndex(x => x.File == s.BookmarkSyncFile)),
                v => s.BookmarkSyncFile = sources[v].File,
                sources.Select((x, i) => (i, x.Title)).ToArray());
        }

        Group("Файл закладок");
        ButtonRow("Импорт из файла", "HTML-файл закладок, который сохраняет любой браузер (Chrome, Яндекс, Firefox, Edge…).",
            "Выбрать файл…", () => Host?.ImportBookmarksHtml(), blocked);
        ButtonRow("Экспорт в файл", "Сохраняет все закладки в HTML-файл — его можно импортировать в любой браузер.",
            "Сохранить…", () => Host?.ExportBookmarks());
    }

    /// <summary>Синхронизация закладок с другим браузером через его расширение (<see cref="BookmarkSync"/>).</summary>
    private void BuildBookmarkSync()
    {
        Group("Синхронизация с браузером");
        if (BookmarkSync.IsEnabled)
        {
            var state = BookmarkSync.Connected
                ? "Расширение подключено."
                : "Браузер закрыт — при ваших правках MyBrowser запустит его в фоне без окон, передаст правки и закроет.";
            var last = BookmarkSync.LastSyncUtc is { } t ? $" Последняя сверка: {t.ToLocalTime():dd.MM.yyyy HH:mm}." : "";
            ButtonRow($"Синхронизация с «{BookmarkSync.Browser}»",
                "Закладки этого профиля и браузера меняются вместе: добавили, переименовали, перенесли или удалили здесь — " +
                "то же происходит там, и наоборот (если он закрыт — через 10 секунд после последней правки). Его «Другие закладки» — " +
                "папка «Другие закладки» на панели. Состояние — значок под аватаркой профиля. " + state + last,
                "Отключить", () =>
                {
                    if (Dialogs.Confirm(Window.GetWindow(this), "Отключить синхронизацию закладок?",
                            $"Закладки здесь и в «{BookmarkSync.Browser}» останутся как есть, но дальше будут меняться отдельно. " +
                            "Импорт закладок снова станет доступен. Включить заново можно кнопкой в расширении.", "Отключить"))
                        BookmarkSync.Disable();
                });
            return;
        }
        Row("Синхронизация выключена",
            "Установите в Chrome, Яндекс Браузер или другой браузер на Chromium расширение «D!EMONIC | MyBrowser Sync» — " +
            "MyBrowser сам предложит синхронизировать закладки с ним. В каждом профиле — с одним браузером.", new FrameworkElement());
        foreach (var (id, browser) in BookmarkSync.Waiting)
            ButtonRow($"«{browser}»", "Расширение подключено, синхронизация с этим браузером не включена. " +
                "Закладки объединятся (одинаковые не удвоятся) и дальше будут меняться вместе.", "Включить", () =>
                {
                    if (Dialogs.Confirm(Window.GetWindow(this), $"Синхронизировать закладки с «{browser}»?",
                            "Закладки этого профиля и браузера объединятся и дальше будут меняться вместе. " +
                            "Пока синхронизация включена, импорт закладок недоступен.", "Включить"))
                        BookmarkSync.Enable(id);
                });
    }

    private void BuildSearch()
    {
        var s = _settings;
        Chips("Поисковая система", "Ею ищется текст, набранный в строке адреса, и от неё же подсказки под строкой.",
            s.SearchEngine, v => s.SearchEngine = v,
            (SearchEngine.Google, "Google"), (SearchEngine.Yandex, "Яндекс"));

        Group("Список подсказок");
        Slider("Анимация выезда", "Сколько длится выезд списка подсказок (закладки и поиск) из-под строки адреса. 0 — появляется сразу.",
            0, 600, 20, s.SuggestAnimationMs, v => s.SuggestAnimationMs = v, v => v < 1 ? "без анимации" : $"{v:0} мс");
        Switch("Плавное проявление", "При выезде список ещё и плавно проявляется из прозрачного.",
            s.SuggestAnimationFade, v => s.SuggestAnimationFade = v);

        Group("Кнопки в строке адреса");
        Note("Кнопки справа в строке адреса ищут набранный текст на своём сайте. Видны, только пока курсор в строке адреса. " +
             "Ctrl или колёсико — открыть в новой вкладке.");
        var list = s.SearchButtons ??= SearchButton.Defaults();
        void Commit() { Notify(); Rebuild(); }
        for (var i = 0; i < list.Count; i++) SearchButtonRow(list, i, Commit);

        var add = new Button { Style = (Style)FindResource("DialogButton"), Content = "Добавить кнопку…" };
        add.Click += (_, _) =>
        {
            var dialog = new SearchButtonDialog(Window.GetWindow(this), new SearchButton(), isNew: true);
            if (dialog.ShowDialog() != true) return;
            list.Add(dialog.Result);
            Commit();
        };
        var reset = new Button { Style = (Style)FindResource("DialogButton"), Content = "Как было", Margin = new Thickness(8, 0, 0, 0) };
        reset.Click += (_, _) => { s.SearchButtons = SearchButton.Defaults(); Commit(); };
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(add);
        panel.Children.Add(reset);
        Row("Своя кнопка", "Любой сайт с поиском: укажите адрес поиска, где {q} — запрос. «Как было» — вернуть набор по умолчанию.", panel);
    }

    /// <summary>Строка кнопки поиска: иконка, название и адрес; показывать, порядок, изменить, удалить.</summary>
    private void SearchButtonRow(List<SearchButton> list, int index, Action commit)
    {
        var b = list[index];
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new Border { Width = 26, Height = 26, Margin = new Thickness(0, 0, 14, 0), Child = SearchIcons.Create(b, 22) };
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock { Text = b.Hint.Length > 0 ? b.Hint : b.Name, Style = (Style)FindResource("RowTitle") });
        text.Children.Add(new TextBlock
        {
            Text = b.Builtin ? "Обычный поиск — выбранной выше поисковой системой" : b.Url,
            Style = (Style)FindResource("RowHint"), TextTrimming = TextTrimming.CharacterEllipsis,
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        var on = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = b.On, ToolTip = "Показывать", Margin = new Thickness(0, 0, 10, 0) };
        on.Click += (_, _) => { b.On = on.IsChecked == true; commit(); };
        buttons.Children.Add(on);
        Button Icon(string glyph, string tip, Action click)
        {
            var x = new Button { Style = (Style)FindResource("IconButton"), Content = glyph, ToolTip = tip, FontSize = 12, Width = 32, Height = 30 };
            x.Click += (_, _) => click();
            buttons.Children.Add(x);
            return x;
        }
        Icon("\uE76B", "Левее", () => { (list[index - 1], list[index]) = (list[index], list[index - 1]); commit(); }).IsEnabled = index > 0;
        Icon("\uE76C", "Правее", () => { (list[index + 1], list[index]) = (list[index], list[index + 1]); commit(); }).IsEnabled = index < list.Count - 1;
        Icon("\uE70F", "Изменить", () =>
        {
            var dialog = new SearchButtonDialog(Window.GetWindow(this), b, isNew: false);
            if (dialog.ShowDialog() != true) return;
            list[index] = dialog.Result;
            commit();
        });
        Icon("\uE74D", "Удалить", () => { list.RemoveAt(index); commit(); }).IsEnabled = !b.Builtin;
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);

        Body.Children.Add(new Border { Style = (Style)FindResource("Row"), Child = grid, Padding = new Thickness(16, 10, 10, 10) });
    }

    private void BuildShortcuts()
    {
        foreach (var group in BrowserShortcut.All.GroupBy(x => x.Group))
        {
            Group(group.Key);
            foreach (var sc in group) Row(sc.Title, sc.Hint, KeyChips(sc.Keys));
        }
        Group("Профили");
        Row("На основной профиль", "Своё сочетание — в разделе «Профили».", KeyChips(_settings.ProfileHotkey));
    }

    /// <summary>Сочетания в виде «клавиш»: «Ctrl+W  ·  Ctrl+F4» — две плашки.</summary>
    private FrameworkElement KeyChips(string keys)
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 360 };
        foreach (var k in keys.Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            panel.Children.Add(new Border
            {
                Background = (Brush)FindResource("CardHoverBrush"), BorderBrush = (Brush)FindResource("Line2Brush"),
                BorderThickness = new Thickness(1, 1, 1, 2), CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(6, 3, 0, 3),
                Child = new TextBlock { Text = k, FontSize = 12.5, Foreground = (Brush)FindResource("TextBrush") },
            });
        return panel;
    }

    private void BuildNotifications()
    {
        var s = _settings;

        // «Не беспокоить» — те же варианты, что под кнопкой с колокольчиком.
        var dnd = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 440 };
        var until = Host?.DndUntil;
        foreach (var (text, when) in MainWindow.DndOptions())
        {
            var chip = new RadioButton
            {
                Style = (Style)FindResource("Chip"), Content = text, GroupName = "dnd_settings",
                IsChecked = text == "Выкл." && until == null,
            };
            chip.Click += (_, _) => { Host?.SetDnd(when()); Rebuild(); };
            dnd.Children.Add(chip);
        }
        var status = until == null ? "сейчас выключено"
            : until == DateTime.MaxValue ? "включено, пока не выключите"
            : "включено до " + until.Value.ToLocalTime().ToString("HH:mm");
        Row("Не беспокоить", "На какое время отключить показ уведомлений и звук приложений (" + status + "). " +
            "Уведомления при этом всё равно попадают в историю, счётчики продолжают считать.", dnd);

        Switch("Скрывать уведомления во время трансляции", "Пока экран транслируют, записывают или показывают в звонке (OBS, Discord, Zoom, Telegram, " +
            "демонстрация из браузера и т. п.), в уведомлении видно только, из какого сервиса оно пришло — без текста и отправителя, " +
            "и не чаще раза в 3 минуты. Полный текст — в истории уведомлений. Telegram не сообщает Windows, что показывает экран, " +
            "поэтому так скрываются уведомления во время любого звонка или видеочата в Telegram.",
            s.QuietWhileSharing, v => s.QuietWhileSharing = v);
        Slider("Громкость звука", "Звук нового уведомления. 0 — без звука.",
            0, 100, 1, s.NotifyVolume * 100, v => s.NotifyVolume = v / 100, v => v < 1 ? "без звука" : $"{v:0}%");
        Slider("Сколько показывать", "Сколько секунд уведомление видно на экране (пока курсор над ним — не исчезает).",
            1, 10, 1, s.NotifySeconds, v => s.NotifySeconds = v, v => $"{v:0} с");

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var test = new Button { Style = (Style)FindResource("DialogButton"), Content = "Показать пример" };
        test.Click += (_, _) => Host?.TestNotification();
        var sound = new Button { Style = (Style)FindResource("DialogButton"), Content = "Звук", Margin = new Thickness(8, 0, 0, 0) };
        sound.Click += (_, _) => Host?.PlayNotificationSound(_settings.NotifyVolume);
        buttons.Children.Add(test);
        buttons.Children.Add(sound);
        Row("Проверить", "Показать пробное уведомление с текущими настройками.", buttons);

        var clear = new Button { Style = (Style)FindResource("DialogButton"), Content = "Очистить" };
        clear.Click += (_, _) =>
        {
            Host?.ClearNotifications();
            clear.Content = "Очищено";
            clear.IsEnabled = false;
        };
        Row("История уведомлений", "Последние 10 уведомлений видны под кнопкой с колокольчиком в левом верхнем углу.", clear);
    }

    // ───────────────────────────── строительные блоки ─────────────────────────────

    private void Group(string text) =>
        Body.Children.Add(new TextBlock { Text = text.ToUpperInvariant(), Style = (Style)FindResource("Group") });

    private void Note(string text) =>
        Body.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("RowHint"), Margin = new Thickness(4, 2, 4, 10) });

    /// <summary>Строка: название и описание слева, регулятор справа.</summary>
    private void Row(string title, string hint, FrameworkElement control, double controlWidth = double.NaN)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 220 });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 24, 0) };
        text.Children.Add(new TextBlock { Text = title, Style = (Style)FindResource("RowTitle") });
        text.Children.Add(new TextBlock { Text = hint, Style = (Style)FindResource("RowHint") });
        grid.Children.Add(text);

        control.VerticalAlignment = VerticalAlignment.Center;
        if (!double.IsNaN(controlWidth)) control.Width = controlWidth;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);

        Body.Children.Add(new Border { Style = (Style)FindResource("Row"), Child = grid });
    }

    /// <param name="dimmed">Действие сейчас недоступно: кнопка бледная, но нажимается — объяснить почему.</param>
    private void ButtonRow(string title, string hint, string button, Action click, bool dimmed = false)
    {
        var b = new Button { Style = (Style)FindResource("DialogButton"), Content = button, Opacity = dimmed ? 0.4 : 1 };
        b.Click += (_, _) => click();
        Row(title, hint, b);
    }

    /// <summary>Строка приложения: иконка, название и адрес; стрелки порядка и меню «⋯».</summary>
    private void AppRow(PinnedSite site)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        FrameworkElement icon = site.Icon != null
            ? new Image { Source = site.Icon, Width = 26, Height = 26 }
            : new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = site.LetterBrush,
                Child = new TextBlock
                {
                    Text = site.Letter, Foreground = Brushes.White, FontWeight = FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
        RenderOptions.SetBitmapScalingMode(icon, BitmapScalingMode.HighQuality);
        icon.Margin = new Thickness(0, 0, 14, 0);
        icon.VerticalAlignment = VerticalAlignment.Center;
        grid.Children.Add(icon);

        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var title = new TextBlock { Text = site.Name, Style = (Style)FindResource("RowTitle"), Cursor = Cursors.IBeam, ToolTip = "Щёлкните, чтобы переименовать" };
        title.MouseLeftButtonUp += (_, _) => StartRename(text, title, site);
        text.Children.Add(title);
        var flags = new List<string>();
        if (site.Preload) flags.Add("загружается сразу");
        if (site.KeepAlive) flags.Add("держится в памяти");
        if (site.IsAlive) flags.Add("сейчас загружено");
        text.Children.Add(new TextBlock
        {
            Text = UrlUtil.HostOf(site.StartUrl) + (flags.Count > 0 ? " · " + string.Join(", ", flags) : ""),
            Style = (Style)FindResource("RowHint"),
        });
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Button Icon(string glyph, string tip, Action click)
        {
            var b = new Button { Style = (Style)FindResource("IconButton"), Content = glyph, ToolTip = tip, FontSize = 12, Width = 32, Height = 30 };
            b.Click += (_, _) => click();
            buttons.Children.Add(b);
            return b;
        }
        var list = site.IsExtra ? Host!.ExtraAppsList : Host!.MainApps;
        var index = list.ToList().IndexOf(site);
        Icon("", "Выше", () => { Host.MoveApp(site, -1); Rebuild(); }).IsEnabled = index > 0;
        Icon("", "Ниже", () => { Host.MoveApp(site, 1); Rebuild(); }).IsEnabled = index < list.Count - 1;
        var more = Icon("", "Ещё", () => { });
        more.Click += (_, _) =>
        {
            var menu = new ContextMenu { PlacementTarget = more, Placement = PlacementMode.Bottom };
            var preload = new MenuItem { Header = "Загружать в память сразу", IsCheckable = true, IsChecked = site.Preload };
            preload.Click += (_, _) => { site.Preload = preload.IsChecked; Host.AppPreloadChanged(site); Rebuild(); };
            var keep = new MenuItem { Header = "Держать в памяти постоянно", IsCheckable = true, IsChecked = site.KeepAlive };
            keep.Click += (_, _) => { site.KeepAlive = keep.IsChecked; Host.AppsChanged(); Rebuild(); };
            var rename = new MenuItem { Header = "Переименовать" };
            rename.Click += (_, _) => StartRename(text, title, site);
            var move = new MenuItem { Header = site.IsExtra ? "Перенести в основные" : "Перенести в дополнительные (за «⋯»)" };
            move.Click += (_, _) => { Host.SetExtra(site, !site.IsExtra); Rebuild(); };
            var remove = new MenuItem { Header = "Удалить с панелей" };
            remove.Click += (_, _) => { Host.RemoveApp(site); Rebuild(); };
            menu.Items.Add(preload);
            menu.Items.Add(keep);
            menu.Items.Add(new Separator());
            menu.Items.Add(rename);
            menu.Items.Add(move);
            menu.Items.Add(remove);
            menu.IsOpen = true;
        };
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);

        Body.Children.Add(new Border { Style = (Style)FindResource("Row"), Child = grid, Padding = new Thickness(16, 10, 10, 10) });
    }

    /// <summary>Переименование приложения прямо в строке: Enter или уход из поля — сохранить, Esc — отменить.</summary>
    private void StartRename(StackPanel text, TextBlock title, PinnedSite site)
    {
        if (Host is { } host) StartTextEdit(text, title, site.Name, name => host.RenameApp(site, name));
    }

    /// <summary>Текстовое поле: Enter или уход из поля — применить (если <paramref name="commit"/> принял значение), Esc — отменить.</summary>
    private void TextField(string title, string hint, string value, string reset, Func<string, bool> commit)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        var box = new TextBox
        {
            Width = 300, Text = value, VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 5, 8, 5), FontSize = 13,
            Background = (Brush)FindResource("BarBrush"), Foreground = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"), CaretBrush = (Brush)FindResource("TextBrush"),
            SelectionBrush = (Brush)FindResource("AccentBrush"),
        };
        var current = value;
        var page = _buildPage;
        void Apply()
        {
            if (box.Text.Trim() == current) return;
            if (commit(box.Text.Trim()))
            {
                current = box.Text = UrlUtil.TryNormalizeSite(box.Text.Trim()) ?? box.Text.Trim();
                box.BorderBrush = (Brush)FindResource("LineBrush");
                Notify(page);
            }
            else box.BorderBrush = (Brush)FindResource("DangerBrush");
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Apply(); e.Handled = true; }
            else if (e.Key == Key.Escape) { box.Text = current; box.BorderBrush = (Brush)FindResource("LineBrush"); e.Handled = true; }
        };
        box.LostKeyboardFocus += (_, _) => Apply();
        var def = new Button { Style = (Style)FindResource("DialogButton"), Content = "По умолчанию", Margin = new Thickness(8, 0, 0, 0) };
        def.Click += (_, _) => { box.Text = reset; Apply(); };
        panel.Children.Add(box);
        panel.Children.Add(def);
        Row(title, hint, panel);
    }

    private void Chips<T>(string title, string hint, T current, Action<T> set, params (T Value, string Text)[] options)
        where T : struct
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 420 };
        var page = _buildPage;
        var group = "chips_" + title + "_" + page;
        foreach (var (value, text) in options)
        {
            var chip = new RadioButton
            {
                Style = (Style)FindResource("Chip"),
                GroupName = group,
                Content = text,
                IsChecked = EqualityComparer<T>.Default.Equals(value, current),
            };
            chip.Checked += (_, _) => { set(value); Notify(page); };
            panel.Children.Add(chip);
        }
        Row(title, hint, panel);
    }

    private void Slider(string title, string hint, double min, double max, double step, double value, Action<double> set,
        Func<double, string> format)
    {
        var grid = new Grid { Width = 320 };
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(96) });
        var slider = new Slider
        {
            Minimum = min, Maximum = max, TickFrequency = step, IsSnapToTickEnabled = true,
            Value = Math.Clamp(value, min, max), VerticalAlignment = VerticalAlignment.Center,
        };
        // Значение справа — это поле: щёлкнуть и ввести число с клавиатуры (Enter — применить, Esc — отменить).
        var text = new TextBox
        {
            Foreground = (Brush)FindResource("TextBrush"), FontSize = 13,
            Background = Brushes.Transparent, BorderThickness = new Thickness(0, 0, 0, 1),
            BorderBrush = Brushes.Transparent, CaretBrush = (Brush)FindResource("TextBrush"),
            SelectionBrush = (Brush)FindResource("AccentBrush"),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Right, MinWidth = 40, Padding = new Thickness(2, 2, 0, 2),
            Text = format(slider.Value), ToolTip = "Щёлкните, чтобы ввести число",
        };
        Grid.SetColumn(text, 1);
        var editing = false;
        var page = _buildPage;
        text.GotKeyboardFocus += (_, _) =>
        {
            editing = true;
            text.BorderBrush = (Brush)FindResource("AccentBrush");
            text.Text = slider.Value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
            text.Dispatcher.BeginInvoke(text.SelectAll);
        };
        void Commit()
        {
            if (!editing) return;
            editing = false;
            text.BorderBrush = Brushes.Transparent;
            var raw = new string(text.Text.Trim().Replace(',', '.').TakeWhile(c => char.IsDigit(c) || c is '.' or '-').ToArray());
            if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v))
                slider.Value = Math.Clamp(v, min, max);
            text.Text = format(slider.Value);
        }
        text.LostKeyboardFocus += (_, _) => Commit();
        text.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Commit(); Keyboard.ClearFocus(); e.Handled = true; }
            else if (e.Key == Key.Escape) { editing = false; text.Text = format(slider.Value); Keyboard.ClearFocus(); e.Handled = true; }
        };
        slider.ValueChanged += (_, e) =>
        {
            if (!editing) text.Text = format(e.NewValue);
            set(e.NewValue);
            Notify(page);
        };
        grid.Children.Add(slider);
        grid.Children.Add(text);
        Row(title, hint, grid);
    }

    private void Switch(string title, string hint, bool value, Action<bool> set)
    {
        var box = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = value };
        var page = _buildPage;
        box.Checked += (_, _) => { set(true); Notify(page); };
        box.Unchecked += (_, _) => { set(false); Notify(page); };
        Row(title, hint, box);
    }

    private void ColorRow(string title, string hint, string[] presets, Func<string> get, Action<string> set)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var swatches = new WrapPanel { Orientation = Orientation.Horizontal, MaxWidth = 340 };
        var hex = new TextBox
        {
            Width = 88, Text = get(), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4), FontSize = 13,
            Background = (Brush)FindResource("CardBrush"), Foreground = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"), CaretBrush = (Brush)FindResource("TextBrush"),
            ToolTip = "Свой цвет в виде #RRGGBB",
        };

        var page = _buildPage;
        var group = "color_" + title + "_" + page;
        void Mark()
        {
            foreach (RadioButton r in swatches.Children)
                r.IsChecked = string.Equals((string)r.Tag, get(), StringComparison.OrdinalIgnoreCase);
        }

        foreach (var c in presets)
        {
            var swatch = new RadioButton
            {
                Style = (Style)FindResource("Swatch"),
                GroupName = group,
                Tag = c,
                ToolTip = c,
                Margin = new Thickness(0, 2, 5, 2),
                Background = new SolidColorBrush(EdgePanel.ParseColor(c, Colors.Black)),
            };
            swatch.Click += (_, _) =>
            {
                set(c);
                hex.Text = c;
                Notify(page);
            };
            swatches.Children.Add(swatch);
        }
        Mark();

        hex.TextChanged += (_, _) =>
        {
            var t = hex.Text.Trim();
            if (!t.StartsWith('#')) t = "#" + t;
            if (t.Length is not (7 or 9)) return;
            try { ColorConverter.ConvertFromString(t); } catch { return; }
            if (string.Equals(t, get(), StringComparison.OrdinalIgnoreCase)) return;
            set(t.ToUpperInvariant());
            Mark();
            Notify(page);
        };

        row.Children.Add(swatches);
        row.Children.Add(hex);
        Row(title, hint, row);
    }

    // ───────────────────────────── кнопки ─────────────────────────────

    private void ResetAll_Click(object sender, RoutedEventArgs e)
    {
        _settings = new UiSettings();
        ShowPage(_page);
        Notify();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
