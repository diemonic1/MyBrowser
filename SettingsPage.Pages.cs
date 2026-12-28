using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Разделы настроек (порт SettingsView.xaml.cs WPF-версии). «Данные сайтов» — отдельным шагом (нужен движок страницы настроек).
public sealed partial class SettingsPage
{
    private static readonly string[] PanelColors = { "#000000", "#101114", "#1B1B1F", "#1A2233", "#24182E", "#132620", "#F2F2F5" };
    private static readonly string[] MarkColors = { "#FFFFFF", "#FFD6F0", "#3E8BFF", "#30A46C", "#FF8A00", "#E5484D", "#8E4EC6" };
    private static readonly string[] FrameColors = { "#202024", "#242630", "#111111", "#000000", "#1B1B1F", "#202124", "#1A2233", "#24182E", "#132620", "#2B2B2B" };
    private static readonly string[] BadgeColors = { "#E5484D", "#FF8A00", "#30A46C", "#3E8BFF", "#8E4EC6", "#FFFFFF" };
    private static readonly string[] TabTextColors = { "#DDDDDD", "#FFFFFF", "#BBBBBB", "#A0A0A0", "#888888", "#6E6E6E" };
    private static readonly string[] TabActiveColors = { "#26FFFFFF", "#1AFFFFFF", "#59FFFFFF", "#3E8BFF", "#30A46C", "#8E4EC6", "#E5484D", "#FFD6F0", "#FFFFFF" };
    private static readonly string[] AccentPresets = { "#FFD6F0", "#C8FF57", "#7C6AFF", "#FF57C8", "#FF9F43", "#57B8FF", "#FF5757", "#57FFD4", "#FFFFFF", "#FFEC57", "#888888" };

    // ───────────────────────────── Общие ─────────────────────────────

    private void BuildGeneral()
    {
        var s = _settings;
        DefaultBrowserRow();
        Switch("Запускаться свёрнутым в трей", "При запуске окно браузера не открывается: остаются значок в трее и всплывающая панель.",
            s.StartInTray, v => s.StartInTray = v);
        Chips("Крестик окна браузера", "Что делает кнопка «×» в правом верхнем углу окна. Закрыть программу совсем можно и из меню значка в трее.",
            s.CloseToTray, v => s.CloseToTray = v,
            (false, "Закрывает программу"), (true, "Сворачивает в трей"));
        Switch("Не показывать значок в трее", "Свёрнутая в трей программа работает в фоне без значка: приложения, уведомления " +
            "и всплывающая панель продолжают работать. Вернуть окно — кнопкой «Открыть браузер» на всплывающей панели " +
            "или запустив MyBrowser ещё раз.", s.HideTrayIcon, v => s.HideTrayIcon = v);
        Switch("Аппаратное ускорение", "Страницы сайтов рисует видеокарта — плавнее и меньше нагружает процессор (окно программы видеокарта рисует всегда). " +
            "Выключайте, только если страницы чернеют или мигают из-за драйвера видеокарты. Действует после перезапуска программы.",
            s.HardwareAcceleration, v => s.HardwareAcceleration = v);
        Switch("Отправлять анонимные отчёты об ошибках", "Помогают разработчикам находить и исправлять сбои. " + ErrorConsent.What,
            Session.Config.ErrorReports == true, ErrorConsent.Set);

        Group("Ссылки из приложений");
        Chips("Приложение с боковой панели", "Где открываются ссылки, по которым щёлкнули в приложении, открытом с боковой панели.",
            s.SidebarLinks, v => s.SidebarLinks = v,
            (LinkTarget.Internal, "В этом браузере"), (LinkTarget.External, "Во внешнем браузере"));
        Chips("Приложение со всплывающей панели", "Где открываются ссылки из приложения, открытого со всплывающей панели. " +
            "Внешний браузер — тот, что выбран по умолчанию в Windows (если это MyBrowser, ссылки откроются здесь). Окна входа в аккаунт всегда открываются здесь.",
            s.EdgeLinks, v => s.EdgeLinks = v,
            (LinkTarget.Internal, "В этом браузере"), (LinkTarget.External, "Во внешнем браузере"));

        Group("Ссылки на приложения");
        Note("Сайт может попросить открыть приложение компьютера (tg:, mailto:, videoplayer:). Браузер спрашивает, а выбравшие «Всегда открывать» — здесь.");
        var links = MyBrowser.Next.Session.Ui.AppLinks;
        if (links.Count == 0) Note("Пока никому не разрешено без вопроса.");
        foreach (var key in links.ToList())
        {
            var (site, scheme) = AppLinks.Describe(key);
            ButtonRow(site, "Открывает ссылки " + scheme + " без вопроса.", "Спрашивать", () =>
            {
                links.Remove(key);
                Session.SaveSoon();
                Rebuild();
            });
        }

        Group("Данные");
        Row("Все данные в одном файле",
            "Настройки, приложения, история уведомлений и входы в аккаунты вместе с cookie и данными сайтов — в zip-архив, " +
            "чтобы сохранить или перенести на другой компьютер. Для этого браузер перезапустится. Архив храните как пароль.",
            Line(Button("Экспорт…", () => Host?.ExportData()), Button("Импорт…", () => Host?.ImportData())), "Экспорт Импорт");
        ButtonRow("Папка с данными", "Настройки, иконки приложений и журнал ошибок.", "Открыть", () => Host?.OpenDataFolder());
        ButtonRow("Перезагрузить все приложения", "Обновляет страницы всех загруженных приложений.", "Перезагрузить", () => Host?.ReloadAllApps());
    }

    private bool _watchDefault;

    /// <summary>«Браузер по умолчанию»: назначает его сам пользователь на странице Windows, мы её открываем и показываем, что получилось.</summary>
    private void DefaultBrowserRow()
    {
        var missing = DefaultBrowser.Missing();
        var hint = missing.Count == 0
            ? "MyBrowser открывает ссылки из других программ и файлы .html и .htm."
            : "Ссылки из других программ и файлы .html и .htm будут открываться в MyBrowser. Назначить браузер Windows разрешает только вам: " +
              "откроется её страница MyBrowser — нажмите на ней «По умолчанию»." +
              (missing.Count < DefaultBrowser.All.Count ? " Пока открывает другая программа: " + string.Join(", ", missing) + "." : "");
        ButtonRow("Браузер по умолчанию", hint, missing.Count == 0 ? "Настройки Windows…" : "Сделать браузером по умолчанию", () =>
        {
            DefaultBrowser.Ask();
            if (_watchDefault || Host?.Owner is not { } owner) return;
            // Вернулись из параметров Windows — показать, что получилось.
            _watchDefault = true;
            var shown = string.Join(",", missing);
            owner.Activated += (_, e) =>
            {
                if (e.WindowActivationState == WindowActivationState.Deactivated) return;
                var now = string.Join(",", DefaultBrowser.Missing());
                if (now == shown) return;
                shown = now;
                RefreshPage();
            };
        });
    }

    // ───────────────────────────── Окно браузера ─────────────────────────────

    private void BuildWindow()
    {
        var s = _settings;
        Chips("Где открывать окно браузера", "При запуске программы и при открытии из трея. «Там, где закрыли» — на том же мониторе " +
            "и того же размера, что было в прошлый раз. Если окон было несколько, после перезапуска все вернутся на свои места, а не по этой настройке. Запуск свёрнутым в трей на это не влияет. " +
            "Монитор можно указать и в команде запуска: MyBrowser.exe --monitor 2. Несколько окон сразу, со ссылками и пустые: " +
            "MyBrowser.exe --window 1 https://ya.ru --window 2.",
            s.WindowMonitor, v => { s.WindowMonitor = v; Rebuild(); },
            (WindowMonitorMode.Primary, "На основном мониторе"), (WindowMonitorMode.Remember, "Там, где закрыли"),
            (WindowMonitorMode.Specific, "На выбранном мониторе"));
        if (s.WindowMonitor == WindowMonitorMode.Specific)
        {
            var monitors = MainWindow.NumberedMonitors();
            var options = monitors.Select((m, i) => (i + 1, $"{i + 1}: {m.Bounds.Width}×{m.Bounds.Height}" + (m.IsPrimary ? ", основной" : ""))).ToList();
            if (s.WindowMonitorNumber > monitors.Count) options.Add((s.WindowMonitorNumber, $"{s.WindowMonitorNumber}: не подключён"));
            Chips("Монитор", "Мониторы пронумерованы слева направо. Если выбранный монитор отключён, окно откроется на основном.",
                s.WindowMonitorNumber, v => s.WindowMonitorNumber = v, options.ToArray());
        }
        Chips("Как открываются новые окна", "Окно вынесенной вкладки и «Новое окно»: развёрнутое или обычного размера.",
            s.NewWindowsMaximized, v => s.NewWindowsMaximized = v,
            (true, "Развёрнутыми"), (false, "Оконными"));
    }

    // ───────────────────────────── Стартовая вкладка (сами настройки табло — SettingsPage.Start.cs) ─────────────────────────────

    private void BuildStartOpen()
    {
        var s = _settings;
        TextField("Адрес стартовой вкладки", "Страница, которая открывается по «+» и Ctrl+T. Пусто — встроенное табло: часы, поиск и плитки.",
            s.StartUrl == UiSettings.DefaultStartUrl ? "" : s.StartUrl, "", v =>
            {
                if (v.Length == 0) { s.StartUrl = UiSettings.DefaultStartUrl; return true; }
                var url = UrlUtil.TryNormalizeSite(v);
                if (url == null) return false;
                s.StartUrl = url;
                return true;
            }, "Встроенное табло");
        Chips("Сколько стартовых вкладок", "«Одна» — стартовая страница всегда в памяти и не рисуется как вкладка. «Сколько угодно» — как в Chrome: " +
            "«+» и Ctrl+T открывают новую стартовую вкладку, переход по ссылке идёт в ней же.",
            s.StartMode, v => s.StartMode = v,
            (StartTabMode.Single, "Одна"), (StartTabMode.Multiple, "Сколько угодно"));
        Switch("Поиск по картинке из буфера", "Ctrl+V на стартовой вкладке, когда в буфере обмена картинка (скриншот, " +
            "скопированное изображение или файл-картинка), или файл-картинка, перетащенный на неё из Проводника, открывает поиск по картинке в новой вкладке и сразу ищет по ней. " +
            "Выключено — картинка вставляется в стартовую страницу как обычно, а перетащенный файл открывается.", s.PasteImageSearch, v => s.PasteImageSearch = v);
        Chips("Где искать по картинке", "Сайт для поиска по картинке: из буфера на стартовой вкладке и пункт «Найти по картинке» " +
            "в меню правой кнопки у картинки на странице.", s.ImageSearchEngine, v => s.ImageSearchEngine = v,
            (ImageSearchEngine.Yandex, "Яндекс Картинки"), (ImageSearchEngine.Google, "Google"));
    }

    // ───────────────────────────── Прокрутка ─────────────────────────────

    private void BuildScroll()
    {
        var s = _settings;
        Switch("Плавная прокрутка колесом", "Страница сразу трогается за колесом и мягко останавливается. Выключено — обычная прокрутка движка. " +
            "Тачпад и колёса с плавным шагом прокручиваются как обычно, карты и редакторы, которые сами следят за колесом, — тоже.",
            s.WheelGlide, v => { s.WheelGlide = v; Rebuild(); });
        if (s.WheelGlide)
        {
            Slider("Плавность", "Как долго страница тормозит после щелчка колеса. Меньше — резче, больше — мягче.",
                30, 400, 5, s.WheelGlideMs, v => s.WheelGlideMs = v, v => $"{v:0} мс");
            Slider("Длина шага", "Насколько страница сдвигается за один щелчок колеса — относительно обычной прокрутки Windows.",
                0.5, 5, 0.1, s.WheelGlideStep, v => s.WheelGlideStep = v, v => $"×{v:0.0}");
            Slider("Разгон", "Чем быстрее крутите колесо, тем длиннее становится каждый щелчок — удобно на длинных страницах. " +
                "Число — во сколько раз он может вырасти.",
                1, 5, 0.1, s.WheelGlideAccel, v => s.WheelGlideAccel = v, v => v < 1.05 ? "выкл." : $"до ×{v:0.0}");
            Switch("Плавно прокручивать вбок", "Shift и колесо двигают страницу вбок так же плавно.",
                s.WheelGlideHorizontal, v => s.WheelGlideHorizontal = v);
            WheelSitesRow();
        }
        ButtonRow("Сбросить настройки прокрутки", "Вернуть по умолчанию всё в этом разделе, вместе со списком сайтов. Остальные настройки браузера не изменятся.",
            "Сбросить", () =>
            {
                _settings.ResetWheelGlide();
                Rebuild();
                Notify();
            });
    }

    /// <summary>Сайты с обычной прокруткой: адреса через запятую, из вставленной ссылки остаётся сам сайт.</summary>
    private void WheelSitesRow()
    {
        var page = _buildPage;
        var box = Box(_settings.WheelGlideExcept, 300);
        box.PlaceholderText = "example.com, maps.example.com";
        void Apply()
        {
            var sites = box.Text.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries)
                .Select(x => Uri.TryCreate(x.Contains("://") ? x : "https://" + x, UriKind.Absolute, out var u) ? u.Host : "")
                .Select(h => h.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? h[4..] : h)
                .Where(h => h.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
            box.Text = string.Join(", ", sites);
            if (box.Text == _settings.WheelGlideExcept) return;
            _settings.WheelGlideExcept = box.Text;
            Notify(page);
        }
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter) { Apply(); e.Handled = true; }
            else if (e.Key == Windows.System.VirtualKey.Escape) { box.Text = _settings.WheelGlideExcept; e.Handled = true; }
        };
        box.LostFocus += (_, _) => Apply();
        Row("Сайты с обычной прокруткой", "Где плавная прокрутка мешает, впишите адрес сайта. Несколько — через запятую.", box, "исключения");
    }

    // ───────────────────────────── Оформление ─────────────────────────────

    private void BuildLook()
    {
        var s = _settings;
        ColorRow("Акцентный цвет", "Цвет открытой вкладки, переключателей, выделения и рамок — как в Lokal. " +
            "Часть элементов окна перекрасится после перезапуска программы.", AccentPresets, () => s.AccentColor, v => s.AccentColor = v);
        Slider("Окрашивание боковой и верхней панелей", "На стартовой вкладке боковая панель и верх окна продолжают её картинку размытым градиентом. 0 — не окрашиваются.",
            0, 100, 1, s.SidebarTint * 100, v => s.SidebarTint = v / 100, v => v < 1 ? "выключено" : $"{v:0}%");
        ColorRow("Цвет боковой и верхней панелей", "Цвет рамки окна, когда открыта любая вкладка, кроме стартовой.",
            FrameColors, () => s.FrameColor, v => s.FrameColor = v);
        Chips("Загруженное приложение", "Как на обеих панелях видно, что приложение загружено в память: белой полоской рядом с иконкой " +
            "или затемнением иконок незагруженных приложений.", s.LoadedStyle, v => s.LoadedStyle = v,
            (LoadedStyle.Bar, "Полоска"), (LoadedStyle.Dim, "Затемнение"));

        Group("Открытое приложение");
        Chips("Выделение открытого приложения", "Как на обеих панелях выделено приложение, которое сейчас открыто: " +
            "чёрточкой у края панели, подложкой под иконкой или никак.", s.ActiveStyle, v => { s.ActiveStyle = v; Rebuild(); },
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

    // ───────────────────────────── Профили ─────────────────────────────

    private void BuildProfiles()
    {
        if (Host == null) return;
        var s = _settings;
        Row("Новый профиль", "Пустой профиль: без приложений, закладок и входов в аккаунты.",
            Button("Добавить профиль", () => { Host.AddProfile(); }, primary: true), "Добавить профиль");

        Group("Профили");
        foreach (var p in Host.Profiles.ToList()) ProfileRow(p);
        Note("Профиль с паролем хранит все свои данные зашифрованными: без пароля их не открыть, а забытый пароль восстановить нельзя. " +
             "Основной профиль пароля не имеет. Уведомления профиля, пока открыт другой, в новой версии пока не работают.");

        Group("Быстрое переключение");
        HotkeyRow("На основной профиль", "Сочетание клавиш в окне браузера — сразу открывает основной профиль.",
            s.ProfileHotkey, UiSettings.DefaultProfileHotkey, v => { s.ProfileHotkey = v; Notify(); });
    }

    private void ProfileRow(ProfileInfo p)
    {
        var host = Host!;
        var avatar = new HandGrid { Width = 30, Height = 30, Background = Look.Brush(Colors.Transparent) };
        var colorFace = new Border { CornerRadius = new CornerRadius(5), BorderBrush = Look.Brush(Color.FromArgb(0x44, 255, 255, 255)), BorderThickness = new Thickness(1) };
        void Paint()
        {
            avatar.Children.Clear();
            avatar.Children.Add(ProfileBadge.Create(p, 30));
            colorFace.Background = Look.Brush(ColorText.Parse(ProfileColor.Of(p), Colors.Gray));
        }
        Paint();
        avatar.Tapped += (_, _) => host.ChangeProfileAvatar(p);

        var flags = new List<string>();
        if (p.IsDefault) flags.Add("основной");
        if (p == host.CurrentProfile) flags.Add("открыт сейчас");
        if (p.HasPassword) flags.Add("с паролем, зашифрован");
        if (host.IsProfileBusy(p)) flags.Add("сохраняется…");
        if (p.NotifyInBackground) flags.Add("уведомления в фоне");

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var colorCell = new HandGrid { Width = 26, Height = 26, Padding = new Thickness(2), Background = Look.Brush(Colors.Transparent), VerticalAlignment = VerticalAlignment.Center };
        colorCell.Children.Add(colorFace);
        Tip(colorCell, "Цвет профиля");
        colorCell.Tapped += (_, e) =>
        {
            e.Handled = true;
            Hint.HideNow();
            // «Отмена» в палитре возвращает показанный цвет: если он был по умолчанию, выбранным он от этого не становится.
            var (chosen, shown) = (p.Color, ProfileColor.Of(p));
            ShowPalette(colorCell, shown, false, v =>
            {
                host.SetProfileColor(p, v == shown ? chosen : v);
                Paint();
            });
        };
        buttons.Children.Add(colorCell);
        Action? rename = null;
        if (p != host.CurrentProfile)
        {
            var open = Button("Открыть", () => host.SwitchProfile(p));
            buttons.Children.Add(open);
        }
        Grid? more = null;
        more = SmallIcon("", "Ещё", () =>
        {
            var items = new List<Look.MenuItem>
            {
                new("Переименовать", false, () => rename?.Invoke()),
                new("Сменить аватарку…", false, () => host.ChangeProfileAvatar(p)),
            };
            if (System.IO.File.Exists(ProfileStore.AvatarPath(p.Id)))
                items.Add(new("Убрать аватарку", false, () => host.RemoveProfileAvatar(p)));
            if (p.Color != null)
                items.Add(new("Вернуть цвет по умолчанию", false, () =>
                {
                    host.SetProfileColor(p, null);
                    Paint();
                }));
            if (!p.HasPassword)
            {
                items.Add(Look.MenuItem.Separator);
                items.Add(new("Уведомления, когда открыт другой профиль", p.NotifyInBackground, () => host.SetProfileBackgroundNotify(p, !p.NotifyInBackground))
                {
                    Tip = "Приложения этого профиля, которые загружаются сразу или держатся в памяти, работают в фоне и присылают уведомления.",
                });
            }
            if (!p.IsDefault)
            {
                items.Add(Look.MenuItem.Separator);
                if (p.HasPassword)
                {
                    items.Add(new("Сменить пароль…", false, () => host.SetProfilePassword(p)));
                    items.Add(new("Снять пароль…", false, () => host.RemoveProfilePassword(p)));
                }
                else items.Add(new("Задать пароль…", false, () => host.SetProfilePassword(p)));
                items.Add(Look.MenuItem.Separator);
                items.Add(new("Удалить профиль…", false, () => host.DeleteProfile(p)));
            }
            Look.Menu(items).ShowAt(more, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        });
        buttons.Children.Add(more);
        Tip(avatar, "Сменить аватарку");
        Add(ListRow(avatar, p.Name, flags.Count > 0 ? string.Join(" · ", flags) : "без пароля", name => host.RenameProfile(p, name), buttons, p.Name,
                start => rename = start),
            p.Name + " цвет профиля " + string.Join(" ", flags));
    }

    // ───────────────────────────── Приложения ─────────────────────────────

    private void BuildApps()
    {
        if (Host == null) return;
        Row("Добавить", "Сайт из каталога или по адресу. Приложение появится на боковой и всплывающей панелях.",
            Line(Button("Добавить приложение", () => _ = AddAppAsync(false), primary: true), Button("В дополнительные", () => _ = AddAppAsync(true))),
            "Добавить приложение");

        Group("Основные приложения");
        if (Host.MainApps.Count == 0) Note("Основных приложений нет.");
        foreach (var site in Host.MainApps.ToList()) AppRow(site);

        Group("Дополнительные — за кнопкой «⋯»");
        if (Host.ExtraApps.Count == 0)
            Note("Дополнительных приложений нет — кнопки «⋯» на панелях не видно. Перенесите сюда редко нужные приложения через меню в строке приложения.");
        foreach (var site in Host.ExtraApps.ToList()) AppRow(site);
    }

    private async Task AddAppAsync(bool extra)
    {
        if (Host == null) return;
        await Host.AddApp(extra);
        Rebuild();
    }

    private void AppRow(Site site)
    {
        var host = Host!;
        FrameworkElement icon = site.Icon != null
            ? new Image { Source = site.Icon, Width = 26, Height = 26 }
            : new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = Look.Brush(site.LetterColor),
                Child = new TextBlock
                {
                    Text = site.Letter, Foreground = Look.Brush(Colors.White), FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                },
            };
        var flags = new List<string>();
        if (site.Preload) flags.Add("загружается сразу");
        if (site.KeepAlive) flags.Add("держится в памяти");
        if (site.IsAlive) flags.Add("сейчас загружено");
        var list = site.IsExtra ? host.ExtraApps : host.MainApps;
        var index = list.ToList().IndexOf(site);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Action? rename = null;
        buttons.Children.Add(SmallIcon("", "Выше", () => { host.MoveApp(site, -1); Rebuild(); }, index > 0));
        buttons.Children.Add(SmallIcon("", "Ниже", () => { host.MoveApp(site, 1); Rebuild(); }, index < list.Count - 1));
        Grid? more = null;
        more = SmallIcon("", "Ещё", () =>
        {
            var items = new List<Look.MenuItem>
            {
                new("Переименовать", false, () => rename?.Invoke()),
                Look.MenuItem.Separator,
                new("Загружать в память сразу", site.Preload, () => { site.Preload = !site.Preload; host.AppPreloadChanged(site); Rebuild(); }),
                new("Держать в памяти постоянно", site.KeepAlive, () => { site.KeepAlive = !site.KeepAlive; Rebuild(); }),
                Look.MenuItem.Separator,
                new(site.IsExtra ? "Перенести в основные" : "Перенести в дополнительные (за «⋯»)", false, () => { host.SetExtra(site, !site.IsExtra); Rebuild(); }),
                new("Удалить с панелей", false, () => { host.RemoveApp(site); Rebuild(); }),
            };
            Look.Menu(items).ShowAt(more, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        });
        buttons.Children.Add(more);
        Add(ListRow(icon, site.Name, UrlUtil.HostOf(site.StartUrl) + (flags.Count > 0 ? " · " + string.Join(", ", flags) : ""),
            name => host.RenameApp(site, name), buttons, site.Name, start => rename = start), site.Name + " " + site.StartUrl);
    }

    // ───────────────────────────── Боковая панель, попап, всплывающая панель ─────────────────────────────

    private void BuildSidebar()
    {
        var s = _settings;
        Switch("Показывать боковую панель", "Выключена — панель скрыта целиком, а профиль, синхронизация, настройки, уведомления и история " +
            "стоят справа вверху, рядом с кнопками окна.",
            s.ShowSidebarPanel, v => s.ShowSidebarPanel = v);
        Switch("Кнопки синхронизации, настроек, уведомлений и истории", "Стоят на боковой панели (или справа вверху, если она скрыта). Выключены — остаётся только значок профиля: " +
            "всё это всегда есть в его меню, а состояние синхронизации показывает цветное кольцо вокруг него.",
            s.ShowQuickButtons, v => s.ShowQuickButtons = v);
        Switch("Показывать приложения на боковой панели", "Выключено — на боковой панели остаются только кнопки: профиль, настройки, уведомления, история.",
            s.ShowSidebar, v => s.ShowSidebar = v);
        Slider("Масштаб боковой панели", "Размер боковой панели вместе с иконками.",
            50, 300, 1, s.SidebarScale * 100, v => s.SidebarScale = v / 100, v => $"{v:0}%");
        Slider("Ширина боковой панели", "Ширина полосы с приложениями.",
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
        Chips("Откуда выезжает попап", "«Авто» — со стороны панели, с которой его открыли.",
            s.PopupSlide, v => s.PopupSlide = v,
            (PopupSlide.Auto, "Авто"), (PopupSlide.FromLeft, "Слева"), (PopupSlide.FromTop, "Сверху"),
            (PopupSlide.FromRight, "Справа"), (PopupSlide.FromBottom, "Снизу"));

        Group("Тень попапа");
        Slider("Насыщенность тени", "Насколько тёмная тень вокруг попапа.",
            0, 100, 5, s.PopupShadowOpacity * 100, v => s.PopupShadowOpacity = v / 100, v => v < 1 ? "без тени" : $"{v:0}%");
        Slider("Размер тени", "Насколько далеко тень расходится от попапа.",
            0, 120, 2, s.PopupShadowSize, v => s.PopupShadowSize = v, v => v < 1 ? "без тени" : $"{v:0} px");

        Group("Размеры и места");
        var reset = Button("Сбросить", () => { });
        var label = DialogHost.LabelOf(reset);
        reset.Tapped += (_, _) =>
        {
            Host?.ResetPopups();
            label.Text = "Сброшено";
            reset.IsHitTestVisible = false;
            reset.Opacity = 0.5;
        };
        Row("Размеры и места попапов",
            "Попап можно растянуть за любой край и перетащить за шапку, а в меню «≡» выбрать раскладку, в том числе «Отдельным окном» — " +
            "окно на панели задач, которое запоминает своё место. У каждого приложения запоминаются два набора: для открытия с боковой панели и со всплывающей. " +
            "Сброс вернёт всем попапам раскладку по умолчанию.", reset, "Сбросить");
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
        Slider("Скругление углов", "Радиус скругления углов панели.", 0, 40, 1, s.PanelRadius, v => s.PanelRadius = v, v => $"{v:0}");
        Slider("Внутренний отступ", "Расстояние от иконок до края панели.", 0, 30, 1, s.PanelPadding, v => s.PanelPadding = v, v => $"{v:0}");
        Slider("Масштаб панели", "Размер панели вместе с иконками.", 50, 250, 1, s.EdgeScale * 100, v => s.EdgeScale = v / 100, v => $"{v:0}%");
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
        ColorRow("Цвет счётчика", "Цвет значка с числом непрочитанных — на обеих панелях.", BadgeColors, () => s.BadgeColor, v => s.BadgeColor = v);
        Chips("Где показывать счётчик", "В каком углу иконки стоит счётчик непрочитанных.",
            s.BadgeCorner, v => s.BadgeCorner = v,
            (BadgeCorner.BottomRight, "Справа снизу"), (BadgeCorner.BottomLeft, "Слева снизу"),
            (BadgeCorner.TopRight, "Справа сверху"), (BadgeCorner.TopLeft, "Слева сверху"));
    }

    // ───────────────────────────── Уведомления ─────────────────────────────

    private void BuildNotifications()
    {
        var s = _settings;
        var dnd = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 440 };
        var until = Host?.DndUntil;
        foreach (var (text, when) in MainWindow.DndOptions())
        {
            var on = text == "Выкл." && until == null;
            var label = new TextBlock
            {
                Text = text, FontSize = 13, FontFamily = Look.UiFont,
                Foreground = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Look.Text),
                FontWeight = on ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
            };
            var face = new Border
            {
                CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(13, 6, 13, 7), Child = label,
                Background = Look.Brush(on ? Look.Accent : Color.FromArgb(255, 0x20, 0x20, 0x20)), BorderBrush = Look.Brush(on ? Look.Accent : Look.Line2),
            };
            var cell = new HandGrid { Margin = new Thickness(0, 2, 6, 2), Background = Look.Brush(Colors.Transparent) };
            cell.Children.Add(face);
            Motion.AttachPress(face);
            cell.Tapped += (_, _) => { Host?.SetDnd(when()); Rebuild(); };
            dnd.Children.Add(cell);
        }
        var status = until == null ? "сейчас выключено"
            : until == DateTime.MaxValue ? "включено, пока не выключите"
            : "включено до " + until.Value.ToLocalTime().ToString("HH:mm");
        Row("Не беспокоить", "На какое время отключить показ уведомлений и звук приложений (" + status + "). " +
            "Уведомления при этом всё равно попадают в историю, счётчики продолжают считать.", dnd, "Выкл. 30 мин 1 час До утра");

        Switch("Скрывать уведомления во время трансляции", "Пока экран транслируют, записывают или показывают в звонке (OBS, Discord, Zoom, Telegram, " +
            "демонстрация из браузера и т. п.), в уведомлении видно только, из какого сервиса оно пришло — без текста и отправителя, " +
            "и не чаще раза в 3 минуты. Полный текст — в истории уведомлений.",
            s.QuietWhileSharing, v => s.QuietWhileSharing = v);
        Slider("Громкость звука", "Звук нового уведомления. 0 — без звука.",
            0, 100, 1, s.NotifyVolume * 100, v => s.NotifyVolume = v / 100, v => v < 1 ? "без звука" : $"{v:0}%");
        Slider("Сколько показывать", "Сколько секунд уведомление видно на экране (пока курсор над ним — не исчезает).",
            1, 10, 1, s.NotifySeconds, v => s.NotifySeconds = v, v => $"{v:0} с");
        Row("Проверить", "Показать пробное уведомление с текущими настройками.",
            Line(Button("Показать пример", () => Host?.TestNotification()), Button("Звук", () => Host?.PlayNotificationSound(_settings.NotifyVolume))),
            "Показать пример Звук");
        var clear = Button("Очистить", () => { });
        clear.Tapped += (_, _) =>
        {
            Host?.ClearNotifications();
            DialogHost.LabelOf(clear).Text = "Очищено"; // отклик, как в WPF-версии: видно, что сработало
            clear.IsHitTestVisible = false;
            clear.Opacity = 0.5;
        };
        Row("История уведомлений", "Последние 10 уведомлений видны под кнопкой с колокольчиком в левом верхнем углу.", clear, "Очистить");
    }

    // ───────────────────────────── Закладки ─────────────────────────────

    private void BuildBookmarks()
    {
        var s = _settings;
        Chips("Панель закладок", "Где видна панель закладок под строкой адреса. Добавить страницу — звёздочкой в строке адреса или Ctrl+D.",
            s.BookmarksBar, v => s.BookmarksBar = v,
            (BookmarksBarMode.StartPage, "Только на стартовой"), (BookmarksBarMode.Always, "На всех страницах"), (BookmarksBarMode.Never, "Не показывать"));
        Switch("Предлагать закладки в подсказках поиска", "Подходящие закладки — вверху списка, когда вы набираете в строке адреса или в поиске на стартовой странице.",
            s.SuggestBookmarks, v => s.SuggestBookmarks = v);
        Slider("Размер шрифта", "Названия закладок и папок на панели закладок.",
            10, 20, 0.5, s.BookmarkTextSize, v => s.BookmarkTextSize = v, v => v.ToString("0.#"));
        Slider("Размер иконок сайтов", "Иконки закладок на панели и в папках — и иконки сайтов на вкладках.",
            12, 28, 1, s.BookmarkIconPx, v => s.BookmarkIconPx = v, v => v.ToString("0"));
        Slider("Ширина открытых папок", "Наибольшая ширина окна открытой папки закладок. Длинные названия не помещаются — обрезаются многоточием.",
            200, 800, 10, s.BookmarkFolderMaxWidth, v => s.BookmarkFolderMaxWidth = v, v => v.ToString("0"));

        Group("Импорт из браузера");
        var sources = Host?.BookmarkSources() ?? [];
        if (sources.Count == 0)
            Row("Браузеры не найдены", "На этом компьютере нет закладок Яндекс Браузера, Chrome, Edge, Brave, Vivaldi или Оперы. " +
                "Можно импортировать файл закладок (HTML) — его сохраняет любой браузер.", Spacer());
        foreach (var src in sources)
            ButtonRow(src.Title, "Панель закладок браузера и «Другие закладки». При повторном импорте закладки из этого браузера " +
                "заменяются свежими, а добавленные здесь вами остаются.", "Импортировать", () => Host?.ImportBookmarks(src));

        if (sources.Count > 0)
        {
            Group("Автоимпорт");
            Chips("Обновлять закладки", "Закладки сами подтягиваются из выбранного браузера в фоне, без сообщений: " +
                "когда с последнего импорта прошло больше этого срока. Добавленные здесь вами закладки остаются. " +
                "Если включена синхронизация между устройствами, включайте автоимпорт только на одном из них.",
                s.BookmarkSync, v => s.BookmarkSync = v,
                (BookmarkSyncInterval.Off, "Выключено"), (BookmarkSyncInterval.Hours6, "Раз в 6 часов"),
                (BookmarkSyncInterval.Hours12, "Раз в 12 часов"), (BookmarkSyncInterval.Day, "Раз в день"),
                (BookmarkSyncInterval.Week, "Раз в неделю"));
            if (!sources.Any(x => string.Equals(x.File, s.BookmarkSyncFile, StringComparison.OrdinalIgnoreCase)))
                s.BookmarkSyncFile = sources[0].File; // по умолчанию — первый найденный (обычно Яндекс)
            Chips("Из какого браузера", s.BookmarkLastImportUtc is { } last
                    ? $"Последний импорт: {last.ToLocalTime():dd.MM.yyyy HH:mm}."
                    : "Закладки из этого браузера ещё не импортировались.",
                Math.Max(0, sources.ToList().FindIndex(x => x.File == s.BookmarkSyncFile)),
                v => s.BookmarkSyncFile = sources[v].File,
                sources.Select((x, i) => (i, x.Title)).ToArray());
        }

        Group("Импорт и экспорт в HTML-файл");
        ButtonRow("Импорт из HTML-файла", "HTML-файл закладок, который сохраняет любой браузер (Chrome, Яндекс, Firefox, Edge…).",
            "Выбрать файл…", () => Host?.ImportBookmarksHtml());
        ButtonRow("Экспорт в HTML-файл", "Сохраняет все закладки в HTML-файл — его можно импортировать в любой браузер.",
            "Сохранить…", () => Host?.ExportBookmarks());
    }

    // ───────────────────────────── Вкладки ─────────────────────────────

    private void BuildTabs()
    {
        var s = _settings;
        Chips("После закрытия вкладки", "Какая вкладка открывается, когда закрыли открытую.",
            s.TabCloseTarget, v => s.TabCloseTarget = v,
            (TabCloseTarget.Previous, "Предыдущая открытая"), (TabCloseTarget.Rightmost, "Самая правая"), (TabCloseTarget.NewTab, "Новая вкладка"));
        Switch("Смайлики на вкладках", "Строка со смайликами в меню правой кнопки: выбранный остаётся на вкладке, пока её не закроют. Нажать на него ещё раз — убрать.",
            s.TabReactions, v => s.TabReactions = v);

        Group("Вид");
        Slider("Размер иконок сайтов", "Иконки сайтов на вкладках — общий размер с иконками на панели закладок.",
            12, 28, 1, s.BookmarkIconPx, v => s.BookmarkIconPx = v, v => v.ToString("0"));
        Slider("Размер текста", "Названия страниц на вкладках.", 9, 18, 0.5, s.TabTextSize, v => s.TabTextSize = v, v => v.ToString("0.#"));
        ColorRow("Цвет текста неоткрытой вкладки", "Цвет названий фоновых вкладок. У открытой вкладки и под курсором название светлое.",
            TabTextColors, () => s.TabTextColor, v => s.TabTextColor = v);
        ColorRow("Цвет фона открытой вкладки", "Подсветка вкладки, которая сейчас открыта. На светлом фоне название становится тёмным.",
            TabActiveColors, () => s.TabActiveColor, v => s.TabActiveColor = v);
        Slider("Ширина вкладок", "Пока вкладки помещаются в полосу. Когда их много, они сжимаются, чтобы поместиться все.",
            100, 400, 10, s.TabWidth, v => s.TabWidth = v, v => v.ToString("0"));
        Slider("Высота вкладок", "Шапка окна становится выше или ниже вместе с вкладками, отступы вокруг них не меняются.",
            26, 41, 1, s.TabHeight, v => s.TabHeight = v, v => v.ToString("0"));
        Slider("Закругление углов", "Скругление подсветки открытой вкладки и вкладки под курсором. 0 — прямые углы.",
            0, 14, 1, s.TabRadius, v => s.TabRadius = v, v => v.ToString("0"));

        Group("Вкладки инкогнито и других профилей");
        Chips("Выделение особых вкладок", "Вкладка инкогнито или другого профиля в обычном окне выделяется цветом — фиолетовым или цветом профиля, " +
            "а из-за иконки сайта выглядывает маска или значок профиля.",
            s.SpecialTabs ?? SpecialTabStyle.Outline, v => s.SpecialTabs = v,
            (SpecialTabStyle.Outline, "Обводка"), (SpecialTabStyle.Bar, "Полоса снизу"));
        _tabSample = new SpecialTabSample(Host?.Profiles.FirstOrDefault(p => p != Host.CurrentProfile));
        _tabSample.Update(s);
        var sample = new StackPanel { Spacing = 10 };
        sample.Children.Add(RowHint("Так они будут выглядеть. Самих таких вкладок в программе пока нет — появятся в следующих версиях."));
        sample.Children.Add(_tabSample);
        Add(RowFrame(sample), "Выделение особых вкладок инкогнито другого профиля обводка полоса");
    }

    private SpecialTabSample? _tabSample;

    // ───────────────────────────── Загрузки ─────────────────────────────

    private void BuildDownloads()
    {
        var s = _settings;
        Chips("Кнопка у строки адреса", "Кнопка со стрелкой справа от расширений открывает менеджер загрузок. Если её скрыть, загрузки видны по Ctrl+J и в списке ниже.",
            s.DownloadButton, v => s.DownloadButton = v,
            (DownloadButtonMode.Always, "Всегда"), (DownloadButtonMode.WhenActive, "Пока качается или есть новые файлы"), (DownloadButtonMode.Never, "Не показывать"));

        // Значок кнопки: стандартная стрелка или своя картинка.
        FrameworkElement preview = new FontIcon { Glyph = "", FontFamily = Look.IconFont, FontSize = 18, Foreground = Look.Brush(Look.Text) };
        if (!string.IsNullOrEmpty(s.DownloadButtonIcon)) preview = IconImage(s.DownloadButtonIcon, 22);
        var tile = new Border
        {
            Width = 36, Height = 36, CornerRadius = new CornerRadius(8), Background = Look.Brush(Look.Bar), Child = preview,
        };
        var iconRow = Line(tile, Button("Своя картинка…", async () =>
        {
            if (await PickIconAsync() is not { } icon) return;
            s.DownloadButtonIcon = icon;
            Notify();
            Rebuild();
        }));
        if (s.DownloadButtonIcon != null)
            iconRow.Children.Add(Button("Стандартный", () => { s.DownloadButtonIcon = null; Notify(); Rebuild(); }));
        Row("Значок кнопки", "Кнопка менеджера загрузок справа от строки адреса.", iconRow, "Своя картинка Стандартный");

        var folderText = new TextBlock
        {
            Text = Downloads.Folder(), Foreground = Look.Brush(Look.Muted), FontSize = 12.5, MaxWidth = 260,
            TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        };
        ToolTipService.SetToolTip(folderText, folderText.Text);
        var folderRow = Line(folderText, Button("Изменить…", async () =>
        {
            var picker = new Windows.Storage.Pickers.FolderPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Host?.Hwnd ?? 0);
            picker.FileTypeFilter.Add("*");
            var folder = await picker.PickSingleFolderAsync();
            if (folder == null) return;
            s.DownloadFolder = folder.Path;
            Notify();
            Rebuild();
        }));
        if (!string.IsNullOrWhiteSpace(s.DownloadFolder))
            folderRow.Children.Add(Button("По умолчанию", () => { s.DownloadFolder = null; Notify(); Rebuild(); }));
        Row("Папка для загрузок", "Куда сохраняются скачанные файлы — со страниц и из расширений.", folderRow, "Изменить");
        Switch("Спрашивать, куда сохранить", "Перед каждой загрузкой выбирать папку и имя файла.", s.DownloadAsk, v => s.DownloadAsk = v);

        Group("Загрузки");
        Row("Список загрузок", "Щелчок по файлу в списке открывает его. Очистка убирает законченные загрузки из списка (сами файлы остаются). " +
            "Тот же список — по кнопке у строки адреса и по Ctrl+J.",
            Line(Button("Открыть папку", () => Downloads.OpenFolder()), Button("Очистить список", () => Downloads.Clear())), "Открыть папку Очистить список Ctrl+J");
        if (_downloadsWatch == null)
        {
            _downloadsWatch = (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                if (Visibility == Visibility.Visible && !Searching && _pages[_page].Build == BuildDownloads) Rebuild();
            });
            Downloads.Items.CollectionChanged += _downloadsWatch;
            Unloaded += (_, _) => { if (_downloadsWatch != null) Downloads.Items.CollectionChanged -= _downloadsWatch; _downloadsWatch = null; };
        }
        if (Downloads.Items.Count == 0) Note("Загрузок пока нет.");
        foreach (var d in Downloads.Items.Take(50)) DownloadRow(d);
    }

    private System.Collections.Specialized.NotifyCollectionChangedEventHandler? _downloadsWatch;

    /// <summary>Строка загрузки в настройках (как в WPF-версии): значок, имя, состояние; щелчок по имени открывает файл.</summary>
    private void DownloadRow(DownloadRecord d)
    {
        var icon = new Image { Source = FileIcons.For(d.Path), Width = 26, Height = 26 };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        if (d.FileExists)
        {
            buttons.Children.Add(SmallIcon("", "Открыть", () => Downloads.OpenFile(d)));
            buttons.Children.Add(SmallIcon("", "Показать в папке", () => Downloads.ShowInFolder(d)));
        }
        else if (!d.IsActive && d.Url.Length > 0)
            buttons.Children.Add(SmallIcon("", "Скачать снова", () => Downloads.Again(d)));
        if (d.IsActive) buttons.Children.Add(SmallIcon("", "Отменить", () => Downloads.Cancel(d)));
        else buttons.Children.Add(SmallIcon("", "Убрать из списка", () => Downloads.Remove(d)));
        Add(ListRow(icon, d.FileName, d.StatusText, null, buttons, ""), d.FileName);
    }

    /// <summary>Картинка из data-адреса (значок кнопки, кнопка поиска).</summary>
    private static FrameworkElement IconImage(string? icon, double size)
    {
        var image = new Image { Width = size, Height = size, Stretch = Stretch.Uniform };
        if (icon != null && icon.IndexOf("base64,", StringComparison.Ordinal) is var i and >= 0)
            _ = SetImageAsync(image, icon[(i + 7)..]);
        return image;
    }

    private static async Task SetImageAsync(Image image, string base64)
    {
        try { image.Source = await TabIcons.DecodeAsync(Convert.FromBase64String(base64)); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Своя картинка для значка: выбор файла, уменьшение до 96 пикселей; null — отменили или не прочиталась.</summary>
    private async Task<string?> PickIconAsync()
    {
        try
        {
            var picker = new Windows.Storage.Pickers.FileOpenPicker();
            WinRT.Interop.InitializeWithWindow.Initialize(picker, Host?.Hwnd ?? 0);
            foreach (var ext in new[] { ".png", ".jpg", ".jpeg", ".ico", ".bmp", ".gif" }) picker.FileTypeFilter.Add(ext);
            var file = await picker.PickSingleFileAsync();
            if (file == null) return null;
            return await ImageFiles.ToDataUrlAsync(file.Path, 96);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (Host != null) await Host.Dialogs.Info("Картинка не открылась", "Этот файл не удалось прочитать как картинку. Попробуйте PNG.");
            return null;
        }
    }

    // ───────────────────────────── Расширения ─────────────────────────────

    private Action? _extChanged;

    private void BuildExtensions()
    {
        if (_extChanged == null)
        {
            _extChanged = () => { if (Visibility == Visibility.Visible && !Searching && _pages[_page].Build == BuildExtensions) Rebuild(); };
            ExtensionsHub.Changed += _extChanged;
            Unloaded += (_, _) => { if (_extChanged != null) ExtensionsHub.Changed -= _extChanged; _extChanged = null; };
        }

        Group("Менеджер расширений");
        Row("Значок кнопки", "Кнопка менеджера справа от строки адреса.", ManagerIconPicker(), "Своя картинка");
        Slider("Размер значков у строки адреса", "Закреплённые расширения, кнопки менеджера расширений и менеджера загрузок.",
            12, 28, 1, _settings.AddressBarIconSize, v => _settings.AddressBarIconSize = v, v => v.ToString("0"));
        Slider("Отступ между значками у строки адреса", "Промежуток между закреплёнными расширениями и кнопками менеджеров.",
            0, 16, 1, _settings.AddressBarIconSpacing, v => _settings.AddressBarIconSpacing = v, v => v.ToString("0"));
        Chips("Вид попапа", "Профессиональный — подробный список с кнопками. Компактный — короткий, как в Яндекс Браузере.",
            _settings.ExtPopupMode, v => _settings.ExtPopupMode = v,
            (ExtPopupMode.Professional, "Профессиональный"), (ExtPopupMode.Compact, "Компактный"));
        GroupsEditor();

        Group("Установка");
        ButtonRow("Chrome Web Store", "Расширения ставятся обычной кнопкой «Установить» на странице расширения.", "Открыть магазин",
            () => ExtensionsHub.OpenUrl("https://chromewebstore.google.com/"));
        ButtonRow("Загрузить распакованное", "Папка с manifest.json. Расширение помечается dev, правки в его папке подхватываются сами. " +
            "Несколько папок сразу — перетащите их мышью на эту страницу.",
            "Выбрать папку…", () => _ = ExtensionsHub.LoadUnpackedAsync());
        ImportRow();
        Switch("Обновлять автоматически", "Раз в 6 часов проверять обновления расширений из Chrome Web Store.",
            _settings.ExtAutoUpdate, v => _settings.ExtAutoUpdate = v);
        var checkLabel = new TextBlock();
        var check = Button("Проверить сейчас", () => { });
        check.Tapped += async (_, _) =>
        {
            var text = DialogHost.LabelOf(check);
            check.IsHitTestVisible = false;
            text.Text = "Проверяется…";
            var updated = await ExtensionsHub.CheckUpdatesAsync();
            text.Text = updated.Count == 0 ? "Всё обновлено" : "Обновлено: " + updated.Count;
            check.IsHitTestVisible = true;
        };
        Row("Проверить обновления", "Обновления берутся только с сервера Chrome Web Store.", check, "Проверить сейчас");

        Group("Импорт и экспорт");
        ButtonRow("Сохранить список", "Текстовый файл с расширениями этого профиля: имя, версия, включено ли и адрес в Chrome Web Store. " +
            "Настройки и данные расширений в него не входят. Файл появится в папке загрузок.", "Сохранить", () => _ = ExtensionsHub.ExportListAsync());
        ButtonRow("Установить из списка", "Ставит все расширения из такого файла: из Chrome Web Store — свежими версиями, распакованные — из их папок. " +
            "Подойдёт и свой список: по ссылке или id на строку.", "Выбрать файл…", () => _ = ExtensionsHub.ImportListAsync());

        var visible = ExtensionsHub.Visible;
        Group("Расширения (" + visible.Count + ")");
        if (ExtensionsHub.Runtime == null)
        {
            Note("Расширения ещё загружаются…");
            return;
        }
        if (ExtensionsHub.Paused)
            ButtonRow("Все расширения отключены", "Когда включите обратно, заработают те, что были включены.", "Включить обратно",
                () => _ = ExtensionsHub.SetPausedAsync(false));
        foreach (var section in ExtensionsHub.Sections())
        {
            if (section.Title != null) Note(section.Title);
            foreach (var e in section.Items) ExtensionRow(e);
        }
        Note("Включено, закреплено и данные расширений — свои в каждом профиле. Файлы расширений общие: поставили один раз — " +
             "в другом профиле расширение появится выключенным.");
        Note("Разрешить в режиме инкогнито — тоже своё в каждом профиле. " + ExtensionsHub.IncognitoAbout);
    }

    // ───────────── папку перетащили на настройки — это распакованное расширение (как в WPF-версии) ─────────────

    private Border? _dropOverlay;

    private void InitExtensionDrop()
    {
        AllowDrop = true;
        _dropOverlay = new Border
        {
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
            Background = Look.Brush(Color.FromArgb(0xD8, 0x10, 0x10, 0x10)), BorderBrush = Look.Brush(Look.Accent),
            BorderThickness = new Thickness(2), CornerRadius = new CornerRadius(14), Margin = new Thickness(12),
        };
        var text = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new FontIcon { Glyph = "\uEA86", FontFamily = Look.IconFont, FontSize = 44, Foreground = Look.Brush(Look.Accent), Margin = new Thickness(0, 0, 0, 14) });
        text.Children.Add(new TextBlock
        {
            Text = "Отпустите, чтобы добавить распакованное расширение", FontSize = 20, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            Foreground = Look.Brush(Look.Text), HorizontalAlignment = HorizontalAlignment.Center, FontFamily = Look.UiFont,
        });
        text.Children.Add(new TextBlock
        {
            Text = "Оно появится с пометкой dev, правки в его папке будут подхватываться сами", FontSize = 13, Foreground = Look.Brush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 8, 0, 0), FontFamily = Look.UiFont,
        });
        _dropOverlay.Child = text;
        SetColumnSpan(_dropOverlay, 2);
        Children.Add(_dropOverlay);

        DragOver += (_, e) =>
        {
            var ok = e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems);
            e.AcceptedOperation = ok ? Windows.ApplicationModel.DataTransfer.DataPackageOperation.Copy : Windows.ApplicationModel.DataTransfer.DataPackageOperation.None;
            if (ok) e.DragUIOverride.Caption = "Добавить расширение";
            _dropOverlay.Visibility = ok ? Visibility.Visible : Visibility.Collapsed;
        };
        DragLeave += (_, _) => _dropOverlay.Visibility = Visibility.Collapsed;
        Drop += async (_, e) =>
        {
            _dropOverlay.Visibility = Visibility.Collapsed;
            if (!e.DataView.Contains(Windows.ApplicationModel.DataTransfer.StandardDataFormats.StorageItems)) return;
            var deferral = e.GetDeferral();
            List<string> folders;
            try
            {
                var items = await e.DataView.GetStorageItemsAsync();
                folders = items.OfType<Windows.Storage.StorageFolder>().Select(f => f.Path).Where(ExtensionsHub.LooksLikeExtension).ToList();
            }
            catch (Exception ex) { Journal.Log(ex); return; }
            finally { deferral.Complete(); }
            if (folders.Count == 0)
            {
                if (Host != null) await Host.Dialogs.Info("Это не расширение", "В перенесённых папках нет manifest.json — так выглядит распакованное расширение Chrome.");
                return;
            }
            ShowExtensionsPage();
            await ExtensionsHub.LoadUnpackedFoldersAsync(folders);
        };
    }

    private void ExtensionRow(ExtensionEntry e)
    {
        FrameworkElement icon = ExtensionsHub.Icon(e, 32) is { } img
            ? new Image { Source = img, Width = 26, Height = 26 }
            : new Border { Width = 26, Height = 26, CornerRadius = new CornerRadius(6), Background = Look.Brush(Look.CardHover) };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        var on = ExtensionsHub.IsOn(e.Id);
        var toggle = new Border { Width = 42, Height = 24, CornerRadius = new CornerRadius(12), Background = Look.Brush(on ? Look.Accent : Look.CardHover) };
        var knob = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Fill = Look.Brush(on ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Color.FromArgb(255, 0x9B, 0x9B, 0xA8)),
        };
        Motion.SetTranslation(knob, new System.Numerics.Vector3(on ? 22 : 4, 0, 0));
        var holder = new HandGrid { Width = 42, Height = 24, Background = Look.Brush(Colors.Transparent), Margin = new Thickness(0, 0, 4, 0) };
        holder.Children.Add(toggle);
        holder.Children.Add(knob);
        holder.Tapped += async (_, _) => await ExtensionsHub.SetEnabledAsync(e.Id, !ExtensionsHub.IsOn(e.Id));
        buttons.Children.Add(holder);
        var pinned = ExtensionsHub.IsPinned(e.Id);
        buttons.Children.Add(SmallIcon(pinned ? "" : "", pinned ? "Открепить от строки адреса" : "Закрепить у строки адреса",
            () => _ = ExtensionsHub.TogglePinWithMessageAsync(e.Id)));
        buttons.Children.Add(SmallIcon("", "О расширении", async () =>
        {
            if (Host == null) return;
            var action = await Host.Dialogs.ExtensionInfo(e);
            if (action == "store") ExtensionsHub.OpenUrl(ExtensionLibrary.StoreUrl(e.Id));
            else if (action == "options") ExtensionsHub.OpenOptions(e.Id);
        }));
        // Как в менеджере расширений: «Параметры» и «Скачать CRX/ZIP» (WPF-версия показывала тот же список).
        buttons.Children.Add(SmallIcon("\uE713", "Параметры расширения", () => ExtensionsHub.OpenOptions(e.Id), ExtensionsHub.IsEnabled(e.Id) && ExtensionsHub.HasOptions(e)));
        Grid? download = null;
        download = SmallIcon("\uE896", "Скачать (CRX или ZIP)", () => Look.Menu(new List<Look.MenuItem>
        {
            new("Скачать CRX", false, () => _ = ExtensionsHub.DownloadPackageAsync(e, true)),
            new("Скачать ZIP", false, () => _ = ExtensionsHub.DownloadPackageAsync(e, false)),
        }).ShowAt(download, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight }));
        buttons.Children.Add(download);
        buttons.Children.Add(SmallIcon("", "Удалить", () => _ = ExtensionsHub.AskRemoveAsync(e)));
        Add(ListRow(icon, ExtensionsHub.DisplayName(e), "Версия " + e.Version + " · " + ExtensionsHub.TypeText(e), null, buttons, ""),
            ExtensionsHub.DisplayName(e));
        var incognito = IncognitoCheck.Create(e, about: false);
        incognito.Margin = new Thickness(18, -2, 18, 12);
        Add(incognito, "Разрешить в режиме инкогнито");
    }

    private FrameworkElement ManagerIconPicker()
    {
        var panel = new WrapPanel { MaxWidth = 430, HorizontalAlignment = HorizontalAlignment.Right };
        var variants = ExtensionsHub.ManagerIconVariants.ToList();
        if (!string.IsNullOrEmpty(_settings.ExtButtonCustomIcon)) variants.Add("custom");
        foreach (var v in variants)
        {
            var selected = string.Equals(v, _settings.ExtButtonIcon, StringComparison.OrdinalIgnoreCase);
            var img = new Image { Source = ExtensionsHub.ManagerIcon(v, _settings.ExtButtonCustomIcon), Width = 22, Height = 22 };
            var tile = new HandGrid
            {
                Width = 36, Height = 36, Margin = new Thickness(3), Background = Look.Brush(Colors.Transparent),
            };
            tile.Children.Add(new Border
            {
                CornerRadius = new CornerRadius(8), Background = Look.Brush(selected ? Look.ActiveCard : Look.Bar),
                BorderBrush = Look.Brush(selected ? Look.Accent : Colors.Transparent), BorderThickness = new Thickness(1.5), Child = img,
            });
            var value = v;
            tile.Tapped += (_, _) =>
            {
                _settings.ExtButtonIcon = value;
                Notify();
                Rebuild();
            };
            panel.Children.Add(tile);
        }
        var pick = Button("Своя картинка…", async () =>
        {
            if (await PickIconAsync() is not { } icon) return;
            _settings.ExtButtonCustomIcon = icon;
            _settings.ExtButtonIcon = "custom";
            Notify();
            Rebuild();
        });
        pick.Margin = new Thickness(3);
        panel.Children.Add(pick);
        return panel;
    }

    /// <summary>Группы: имена с одним из ключевых слов идут своим разделом (по порядку групп), остальные — в конце.</summary>
    private void GroupsEditor()
    {
        _settings.ExtGroups ??= new();
        var list = new StackPanel { Width = 430, Spacing = 6 };
        for (var i = 0; i < _settings.ExtGroups.Count; i++)
        {
            var index = i;
            var g = _settings.ExtGroups[i];
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var box = Box(g.Keywords);
            void Commit()
            {
                if (box.Text.Trim() == g.Keywords) return;
                g.Keywords = box.Text.Trim();
                GroupsChanged(rebuild: false);
            }
            box.LostFocus += (_, _) => Commit();
            box.KeyDown += (_, e) => { if (e.Key == Windows.System.VirtualKey.Enter) { Commit(); e.Handled = true; } };
            ToolTipService.SetToolTip(box, "Ключевые слова через запятую, например: D!EMONIC, YouTube");
            row.Children.Add(box);
            var buttons = new StackPanel { Orientation = Orientation.Horizontal };
            buttons.Children.Add(SmallIcon("", "Выше", () => MoveGroup(index, -1), index > 0));
            buttons.Children.Add(SmallIcon("", "Ниже", () => MoveGroup(index, 1), index < _settings.ExtGroups.Count - 1));
            buttons.Children.Add(SmallIcon("", "Удалить группу", () => { _settings.ExtGroups.RemoveAt(index); GroupsChanged(); }));
            SetColumn(buttons, 1);
            row.Children.Add(buttons);
            list.Children.Add(row);
        }
        var add = Button("Добавить группу", () => { _settings.ExtGroups.Add(new ExtGroup()); GroupsChanged(); });
        add.HorizontalAlignment = HorizontalAlignment.Left;
        list.Children.Add(add);
        Row("Группы", "Расширения, в названии которых есть одно из ключевых слов, идут своим разделом. Порядок групп — порядок разделов.", list);
    }

    private void MoveGroup(int index, int delta)
    {
        var to = index + delta;
        if (to < 0 || to >= _settings.ExtGroups.Count) return;
        (_settings.ExtGroups[index], _settings.ExtGroups[to]) = (_settings.ExtGroups[to], _settings.ExtGroups[index]);
        GroupsChanged();
    }

    private void GroupsChanged(bool rebuild = true)
    {
        // Списки расширений перестраиваются, когда группы уже применены (ApplyUi → ExtensionsHub.RaiseChanged), а не на шаг раньше.
        Notify();
        if (rebuild) Rebuild();
    }

    private void ImportRow()
    {
        Grid? b = null;
        b = (Grid)Button("Выбрать браузер…", () =>
        {
            var sources = ExtensionImport.FindSources();
            var items = new List<Look.MenuItem>();
            if (sources.Count == 0) items.Add(new("Яндекс Браузер и Google Chrome не найдены", false, () => { }) { Enabled = false });
            foreach (var src in sources)
            {
                var captured = src;
                items.Add(new(captured.Title, false, () => { if (Host != null) _ = Host.Dialogs.ImportExtensions(captured); }));
            }
            Look.Menu(items).ShowAt(b, new FlyoutShowOptions { Placement = FlyoutPlacementMode.BottomEdgeAlignedRight });
        });
        Row("Импорт из другого браузера", "Расширения из Яндекс Браузера или Google Chrome — вместе с их настройками.", b, "Выбрать браузер");
    }

    // ───────────────────────────── Поиск ─────────────────────────────

    private void BuildSearch()
    {
        var s = _settings;
        Chips("Поисковая система", "Ею ищется текст, набранный в строке адреса и в поиске на стартовой странице, и от неё же подсказки.",
            s.SearchEngine, v => s.SearchEngine = v,
            (SearchEngine.Google, "Google"), (SearchEngine.Yandex, "Яндекс"));

        Group("Список подсказок");
        Slider("Анимация выезда", "Сколько длится выезд списка подсказок (закладки и поиск) из-под строки адреса. 0 — появляется сразу.",
            0, 600, 20, s.SuggestAnimationMs, v => s.SuggestAnimationMs = v, v => v < 1 ? "без анимации" : $"{v:0} мс");
        Switch("Плавное проявление", "При выезде список ещё и плавно проявляется из прозрачного.",
            s.SuggestAnimationFade, v => s.SuggestAnimationFade = v);

        Group("Кнопки в строке адреса");
        Note("Кнопки справа в строке адреса и в поиске на стартовой странице ищут набранный текст на своём сайте. Видны, только пока курсор в строке. " +
             "Ctrl или колёсико — открыть в новой вкладке.");
        var list = s.SearchButtons ??= SearchButton.Defaults();
        void Commit() { Notify(); Rebuild(); }
        for (var i = 0; i < list.Count; i++) SearchButtonRow(list, i, Commit);

        Row("Своя кнопка", "Любой сайт с поиском: укажите адрес поиска, где {q} — запрос. «Как было» — вернуть набор по умолчанию.",
            Line(Button("Добавить кнопку…", async () =>
            {
                if (Host == null) return;
                var result = await Host.Dialogs.SearchButtonEdit(new SearchButton(), isNew: true, PickIconAsync);
                if (result == null) return;
                list.Add(result);
                Commit();
            }), Button("Как было", () => { s.SearchButtons = SearchButton.Defaults(); Commit(); })), "Добавить кнопку Как было");
    }

    private void SearchButtonRow(List<SearchButton> list, int index, Action commit)
    {
        var b = list[index];
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        var on = new Border { Width = 42, Height = 24, CornerRadius = new CornerRadius(12), Background = Look.Brush(b.On ? Look.Accent : Look.CardHover) };
        var knob = new Microsoft.UI.Xaml.Shapes.Ellipse
        {
            Width = 16, Height = 16, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Center,
            Fill = Look.Brush(b.On ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Color.FromArgb(255, 0x9B, 0x9B, 0xA8)),
        };
        Motion.SetTranslation(knob, new System.Numerics.Vector3(b.On ? 22 : 4, 0, 0));
        var holder = new HandGrid { Width = 42, Height = 24, Background = Look.Brush(Colors.Transparent), Margin = new Thickness(0, 0, 10, 0) };
        holder.Children.Add(on);
        holder.Children.Add(knob);
        holder.Tapped += (_, _) => { b.On = !b.On; commit(); };
        buttons.Children.Add(holder);
        buttons.Children.Add(SmallIcon("", "Левее", () => { (list[index - 1], list[index]) = (list[index], list[index - 1]); commit(); }, index > 0));
        buttons.Children.Add(SmallIcon("", "Правее", () => { (list[index + 1], list[index]) = (list[index], list[index + 1]); commit(); }, index < list.Count - 1));
        buttons.Children.Add(SmallIcon("", "Изменить", async () =>
        {
            if (Host == null) return;
            var result = await Host.Dialogs.SearchButtonEdit(b, isNew: false, PickIconAsync);
            if (result == null) return;
            list[index] = result;
            commit();
        }));
        buttons.Children.Add(SmallIcon("", "Удалить", () => { list.RemoveAt(index); commit(); }, !b.Builtin));
        var icon = new Border { Width = 26, Height = 26, Child = MainWindow.SearchButtonIcon(b, 22) };
        Add(ListRow(icon, b.Hint.Length > 0 ? b.Hint : b.Name,
                b.Builtin ? "Обычный поиск — выбранной выше поисковой системой" : b.Url, null, buttons, ""),
            b.Name + " " + b.Hint + " " + b.Url);
    }

    // ───────────────────────────── Сочетания клавиш ─────────────────────────────

    private void BuildShortcuts()
    {
        foreach (var group in BrowserShortcut.All.GroupBy(x => x.Group))
        {
            Group(group.Key);
            foreach (var sc in group) Row(sc.Title, sc.Hint, KeyChips(sc.Keys), sc.Keys);
        }
        Group("Профили");
        Row("На основной профиль", "Своё сочетание — в разделе «Профили».", KeyChips(_settings.ProfileHotkey), _settings.ProfileHotkey);
    }

    /// <summary>Сочетания в виде «клавиш»: «Ctrl+W  ·  Ctrl+F4» — две плашки.</summary>
    private static FrameworkElement KeyChips(string keys)
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 360 };
        foreach (var k in keys.Split('·', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            panel.Children.Add(new Border
            {
                Background = Look.Brush(Look.CardHover), BorderBrush = Look.Brush(Look.Line2), BorderThickness = new Thickness(1, 1, 1, 2),
                CornerRadius = new CornerRadius(6), Padding = new Thickness(9, 3, 9, 3), Margin = new Thickness(6, 3, 0, 3),
                Child = new TextBlock { Text = k, FontSize = 12.5, Foreground = Look.Brush(Look.Text), FontFamily = Look.UiFont },
            });
        return panel;
    }
}
