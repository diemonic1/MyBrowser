using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>
/// Настройки — страница внутри окна браузера. Слева категории, справа строки: название, краткое описание, регулятор.
/// Изменения применяются сразу, а панель у края на пару секунд выезжает, чтобы было видно результат.
/// </summary>
public partial class SettingsView : UserControl
{
    private static readonly string[] PanelColors = { "#000000", "#101114", "#1B1B1F", "#1A2233", "#24182E", "#132620", "#F2F2F5" };
    private static readonly string[] BadgeColors = { "#E5484D", "#FF8A00", "#30A46C", "#3E8BFF", "#8E4EC6", "#FFFFFF" };

    /// <summary>Настройки изменились (копия).</summary>
    public event Action<UiSettings>? Changed;

    /// <summary>Нажали «Сбросить размеры и места окон».</summary>
    public event Action? ResetPopupsRequested;

    public event Action? CloseRequested;

    private UiSettings _settings = new();
    private bool _ready;
    private int _page;

    private readonly (string Icon, string Title, string Hint, Action Build)[] _pages;

    public SettingsView()
    {
        InitializeComponent();
        _pages =
        [
            ("", "Панель у края", "Когда и где появляется панель с сервисами и как быстро она реагирует на курсор.", BuildBehavior),
            ("", "Вид панели", "Цвет, форма и анимация панели у края экрана.", BuildLook),
            ("", "Иконки и счётчики", "Иконки сервисов на панели и счётчик непрочитанных.", BuildIcons),
            ("", "Тени", "Тени отделяют панель и окна сервисов от фона.", BuildShadows),
            ("", "Окна сервисов", "Окна, которые открываются по щелчку на сервис в панели.", BuildPopups),
            ("", "Браузер", "Окно самого браузера.", BuildBrowser),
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
            item.Checked += (_, _) => ShowPage(index);
            Nav.Children.Add(item);
        }

        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.OriginalSource is TextBox) return;
            e.Handled = true;
            CloseRequested?.Invoke();
        };
    }

    /// <summary>Открывает страницу с текущими настройками.</summary>
    public void Load(UiSettings settings)
    {
        _settings = settings.Clone();
        ShowPage(_page);
    }

    private void ShowPage(int index)
    {
        _page = index;
        var page = _pages[index];
        PageTitle.Text = page.Title;
        PageHint.Text = page.Hint;
        _ready = false;
        Body.Children.Clear();
        page.Build();
        Scroller.ScrollToTop();
        _ready = true;
    }

    private void Notify()
    {
        if (_ready) Changed?.Invoke(_settings.Clone());
    }

    // ───────────────────────────── страницы ─────────────────────────────

    private void BuildBehavior()
    {
        var s = _settings;
        Chips("Когда работает", "Панель может работать всегда или только пока браузер свёрнут в трей.",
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

    private void BuildLook()
    {
        var s = _settings;
        ColorRow("Цвет панели", "Фон панели у края экрана.", PanelColors, () => s.PanelColor, v => s.PanelColor = v);
        Slider("Непрозрачность", "Насколько сквозь панель видно то, что под ней.",
            20, 100, 5, s.PanelOpacity * 100, v => s.PanelOpacity = v / 100, v => $"{v:0}%");
        Slider("Скругление углов", "Радиус скругления нижних углов панели.",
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
    }

    private void BuildIcons()
    {
        var s = _settings;
        Slider("Размер иконок", "Размер иконок сервисов на панели у края. Сама панель от этого не меняется — её размер задаёт «Масштаб панели».",
            12, 40, 1, s.IconSize, v => s.IconSize = v, v => $"{v:0}");
        Slider("Расстояние между иконками", "Промежуток между иконками сервисов — на панели у края и в боковой панели браузера.",
            0, 30, 1, s.TileGap, v => s.TileGap = v, v => $"{v:0}");
        Slider("Расстояние до кнопки «Открыть браузер»", "Промежуток между последним сервисом и кнопкой, которая открывает окно браузера.",
            0, 40, 1, s.OpenButtonGap, v => s.OpenButtonGap = v, v => $"{v:0}");
        Slider("Размер кнопки «Открыть браузер»", "Размер значка последней кнопки на панели, которая открывает окно браузера.",
            8, 32, 1, s.OpenButtonSize, v => s.OpenButtonSize = v, v => $"{v:0}");
        Slider("Размер счётчика", "Размер значка с числом непрочитанных на иконках панели.",
            10, 26, 1, s.BadgeSize, v => s.BadgeSize = v, v => $"{v:0}");
        ColorRow("Цвет счётчика", "Цвет значка с числом непрочитанных — на панели у края и в боковой панели браузера.",
            BadgeColors, () => s.BadgeColor, v => s.BadgeColor = v);
        Chips("Где показывать счётчик", "В каком углу иконки стоит счётчик непрочитанных.",
            s.BadgeCorner, v => s.BadgeCorner = v,
            (BadgeCorner.BottomRight, "Справа снизу"), (BadgeCorner.BottomLeft, "Слева снизу"),
            (BadgeCorner.TopRight, "Справа сверху"), (BadgeCorner.TopLeft, "Слева сверху"));
    }

    private void BuildShadows()
    {
        var s = _settings;
        Group("Панель у края");
        Slider("Насыщенность тени", "Насколько тёмная тень под панелью.",
            0, 100, 5, s.PanelShadowOpacity * 100, v => s.PanelShadowOpacity = v / 100, v => v < 1 ? "без тени" : $"{v:0}%");
        Slider("Размер тени", "Насколько далеко тень расходится от панели.",
            0, 80, 2, s.PanelShadowSize, v => s.PanelShadowSize = v, v => v < 1 ? "без тени" : $"{v:0} px");
        Group("Окна сервисов");
        Slider("Насыщенность тени", "Насколько тёмная тень вокруг окна сервиса.",
            0, 100, 5, s.PopupShadowOpacity * 100, v => s.PopupShadowOpacity = v / 100, v => v < 1 ? "без тени" : $"{v:0}%");
        Slider("Размер тени", "Насколько далеко тень расходится от окна.",
            0, 120, 2, s.PopupShadowSize, v => s.PopupShadowSize = v, v => v < 1 ? "без тени" : $"{v:0} px");
    }

    private void BuildPopups()
    {
        var s = _settings;
        Switch("Анимация выезда", "Окно сервиса выезжает при открытии и уезжает обратно при закрытии. Выключено — появляется и исчезает сразу.",
            s.PopupAnimation, v => s.PopupAnimation = v);
        Chips("Откуда выезжает окно", "«Авто» — со стороны панели у края; широкое окно «от начала края» — слева.",
            s.PopupSlide, v => s.PopupSlide = v,
            (PopupSlide.Auto, "Авто"), (PopupSlide.FromLeft, "Слева"), (PopupSlide.FromTop, "Сверху"),
            (PopupSlide.FromRight, "Справа"), (PopupSlide.FromBottom, "Снизу"));

        var reset = new Button { Style = (Style)FindResource("DialogButton"), Content = "Сбросить" };
        reset.Click += (_, _) =>
        {
            ResetPopupsRequested?.Invoke();
            reset.Content = "Сброшено";
            reset.IsEnabled = false;
        };
        Row("Размеры и места окон",
            "Окно можно растянуть за любой край и перетащить за шапку — у каждого сервиса запоминаются свои размер и место. " +
            "Сброс вернёт всем окнам раскладку по умолчанию.", reset);
    }

    private void BuildBrowser()
    {
        var s = _settings;
        Slider("Масштаб боковой панели", "Размер боковой панели с сервисами в окне браузера.",
            50, 250, 1, s.SidebarScale * 100, v => s.SidebarScale = v / 100, v => $"{v:0}%");
        Slider("Ширина боковой панели", "Ширина полосы с сервисами слева в окне браузера (масштаб применяется поверх).",
            44, 120, 1, s.SidebarWidth, v => s.SidebarWidth = v, v => $"{v:0}");
        Chips("Иконки в боковой панели", "К какому краю боковой панели прижаты иконки сервисов.",
            s.SidebarAlign, v => s.SidebarAlign = v,
            (SidebarAlign.Bottom, "Снизу"), (SidebarAlign.Center, "По центру"), (SidebarAlign.Top, "Сверху"));
    }

    // ───────────────────────────── строительные блоки ─────────────────────────────

    private void Group(string text) =>
        Body.Children.Add(new TextBlock { Text = text.ToUpperInvariant(), Style = (Style)FindResource("Group") });

    /// <summary>Строка: название и описание слева, регулятор справа (или под текстом, если регулятор широкий).</summary>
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

    private void Chips<T>(string title, string hint, T current, Action<T> set, params (T Value, string Text)[] options)
        where T : struct, Enum
    {
        var panel = new WrapPanel { HorizontalAlignment = HorizontalAlignment.Right, MaxWidth = 420 };
        var group = "chips_" + title + "_" + _page;
        foreach (var (value, text) in options)
        {
            var chip = new RadioButton
            {
                Style = (Style)FindResource("Chip"),
                GroupName = group,
                Content = text,
                IsChecked = EqualityComparer<T>.Default.Equals(value, current),
            };
            chip.Checked += (_, _) => { set(value); Notify(); };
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
            Notify();
        };
        grid.Children.Add(slider);
        grid.Children.Add(text);
        Row(title, hint, grid);
    }

    private void Switch(string title, string hint, bool value, Action<bool> set)
    {
        var box = new CheckBox { Style = (Style)FindResource("Switch"), IsChecked = value };
        box.Checked += (_, _) => { set(true); Notify(); };
        box.Unchecked += (_, _) => { set(false); Notify(); };
        Row(title, hint, box);
    }

    private void ColorRow(string title, string hint, string[] presets, Func<string> get, Action<string> set)
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        var hex = new TextBox
        {
            Width = 88, Text = get(), Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4), FontSize = 13,
            Background = (Brush)FindResource("CardBrush"), Foreground = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"), CaretBrush = (Brush)FindResource("TextBrush"),
        };

        var group = "color_" + title + "_" + _page;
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
                Background = new SolidColorBrush(EdgePanel.ParseColor(c, Colors.Black)),
            };
            swatch.Click += (_, _) =>
            {
                set(c);
                hex.Text = c;
                Notify();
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
            Notify();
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
