using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>
/// Настройки панели у края экрана и боковой панели браузера. Изменения применяются сразу,
/// а панель на пару секунд выезжает, чтобы было видно результат.
/// </summary>
public partial class SettingsWindow : Window
{
    private static readonly string[] PanelColors = { "#000000", "#101114", "#1B1B1F", "#1A2233", "#24182E", "#132620", "#F2F2F5" };
    private static readonly string[] TileColors = { "#1E1F24", "#2A2A31", "#000000", "#243049", "#3A2A4A", "#1F3A32", "#FFFFFF" };
    private static readonly string[] BadgeColors = { "#E5484D", "#FF8A00", "#30A46C", "#3E8BFF", "#8E4EC6", "#FFFFFF" };

    private UiSettings _settings;
    private readonly Action<UiSettings> _changed;
    private readonly Action? _resetPopups;
    private bool _ready;

    public SettingsWindow(UiSettings settings, Action<UiSettings> changed, Action? resetPopups = null)
    {
        InitializeComponent();
        Dwm.Dark(this);
        _settings = settings.Clone();
        _changed = changed;
        _resetPopups = resetPopups;
        Scroller.MaxHeight = Math.Max(360, SystemParameters.WorkArea.Height * 0.86 - 90);
        Build();
    }

    private void Notify()
    {
        if (_ready) _changed(_settings.Clone());
    }

    private void Build()
    {
        _ready = false;
        while (Body.Children.Count > 1) Body.Children.RemoveAt(1);
        var s = _settings;

        Section("Панель у края экрана");
        Hint("Подведите курсор к краю экрана — выедет панель с сервисами. Щелчок по сервису открывает его во всплывающем окне.");

        Label("Когда работает");
        Chips(s.EdgeMode, v => s.EdgeMode = v,
            (EdgeMode.OnlyInTray, "Когда браузер в трее"), (EdgeMode.Always, "Всегда"), (EdgeMode.Off, "Выключена"));
        Label("Край экрана");
        Chips(s.EdgeSide, v => s.EdgeSide = v,
            (EdgeSide.Left, "Слева"), (EdgeSide.Right, "Справа"), (EdgeSide.Top, "Сверху"), (EdgeSide.Bottom, "Снизу"));
        Label("Мониторы");
        Chips(s.EdgeMonitors, v => s.EdgeMonitors = v,
            (EdgeMonitors.All, "Все мониторы"), (EdgeMonitors.PrimaryOnly, "Только основной"),
            (EdgeMonitors.AllExceptPrimary, "Все, кроме основного"));

        Slider("Положение вдоль края", -100, 100, 5, s.EdgeOffset * 100, v => s.EdgeOffset = v / 100,
            v => Math.Abs(v) < 0.5 ? "по центру" : v < 0 ? $"{-v:0}% к началу" : $"{v:0}% к концу",
            "−100% и 100% — вплотную к углу экрана (к верхнему/левому или нижнему/правому).");
        Slider("Открывать, когда курсор ближе к краю, чем", 0, 150, 2, s.TriggerDistance, v => s.TriggerDistance = (int)v,
            v => v < 1 ? "вплотную" : $"{v:0} px",
            "0 — только когда курсор упирается в край. Больше — панель открывается заранее, на подлёте к краю напротив неё.");
        Switch("Тонкий язычок на месте закрытой панели", s.ShowHandle, v => s.ShowHandle = v);

        Section("Вид панели");
        ColorRow("Цвет панели", PanelColors, () => s.PanelColor, v => s.PanelColor = v);
        Slider("Непрозрачность", 20, 100, 5, s.PanelOpacity * 100, v => s.PanelOpacity = v / 100, v => $"{v:0}%");
        Slider("Скругление углов", 0, 40, 1, s.PanelRadius, v => s.PanelRadius = v, v => $"{v:0}");
        Slider("Внутренний отступ", 0, 30, 1, s.PanelPadding, v => s.PanelPadding = v, v => $"{v:0}");
        Slider("Масштаб панели", 60, 200, 10, s.EdgeScale * 100, v => s.EdgeScale = v / 100, v => $"{v:0}%");
        Slider("Скорость анимации", 0, 1000, 20, s.AnimationMs, v => s.AnimationMs = v,
            v => v < 1 ? "без анимации" : $"{v:0} мс");
        Switch("Плавный переход в край экрана (как у чёлки)", s.PanelNotch, v => s.PanelNotch = v);
        Switch("Стекло: мягкий свет под курсором", s.PanelGlass, v => s.PanelGlass = v);
        Slider("Яркость света под курсором", 0, 100, 5, s.GlowIntensity * 100, v => s.GlowIntensity = v / 100,
            v => v < 1 ? "без света" : $"{v:0}%");

        Section("Квадратики сервисов");
        Slider("Размер", 28, 80, 2, s.TileSize, v => s.TileSize = v, v => $"{v:0}");
        Slider("Скругление", 0, 40, 1, s.TileRadius, v => s.TileRadius = v, v => $"{v:0}");
        Slider("Расстояние между ними", 0, 30, 1, s.TileGap, v => s.TileGap = v, v => $"{v:0}");
        Switch("Подложка под иконкой", s.ShowTiles, v => s.ShowTiles = v);
        ColorRow("Цвет подложки", TileColors, () => s.TileColor, v => s.TileColor = v);
        ColorRow("Цвет счётчика непрочитанных (и в боковой панели браузера)", BadgeColors, () => s.BadgeColor, v => s.BadgeColor = v);
        Label("Где показывать счётчик");
        Chips(s.BadgeCorner, v => s.BadgeCorner = v,
            (BadgeCorner.BottomRight, "Справа снизу"), (BadgeCorner.BottomLeft, "Слева снизу"),
            (BadgeCorner.TopRight, "Справа сверху"), (BadgeCorner.TopLeft, "Слева сверху"));

        Label("Тень панели");
        Slider("Насыщенность тени панели", 0, 100, 5, s.PanelShadowOpacity * 100, v => s.PanelShadowOpacity = v / 100, v => $"{v:0}%");
        Slider("Размер тени панели", 0, 80, 2, s.PanelShadowSize, v => s.PanelShadowSize = v, v => $"{v:0} px");

        Section("Окно сервиса");
        Slider("Насыщенность тени окна", 0, 100, 5, s.PopupShadowOpacity * 100, v => s.PopupShadowOpacity = v / 100, v => $"{v:0}%");
        Slider("Размер тени окна", 0, 120, 2, s.PopupShadowSize, v => s.PopupShadowSize = v, v => $"{v:0} px");
        Hint("Окно можно растянуть за любой край и перетащить за шапку — у каждого сервиса запоминаются свои размер и место.");
        var reset = new Button
        {
            Style = (Style)FindResource("DialogButton"),
            Content = "Сбросить размеры и места окон",
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 10, 0, 0),
        };
        reset.Click += (_, _) => _resetPopups?.Invoke();
        Body.Children.Add(reset);

        Section("Окно браузера");
        Slider("Масштаб боковой панели", 60, 200, 10, s.SidebarScale * 100, v => s.SidebarScale = v / 100, v => $"{v:0}%");

        _ready = true;
    }

    // ───────────────────────────── строительные блоки ─────────────────────────────

    private void Section(string text) =>
        Body.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Section") });

    private void Hint(string text) =>
        Body.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Hint") });

    private void Label(string text) =>
        Body.Children.Add(new TextBlock { Text = text, Style = (Style)FindResource("Label") });

    private void Chips<T>(T current, Action<T> set, params (T Value, string Text)[] options) where T : struct, Enum
    {
        var panel = new WrapPanel();
        var group = typeof(T).Name;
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
        Body.Children.Add(panel);
    }

    private void Slider(string label, double min, double max, double step, double value, Action<double> set,
        Func<double, string> format, string? hint = null)
    {
        Label(label);
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(130) });
        var slider = new Slider
        {
            Minimum = min, Maximum = max, TickFrequency = step, IsSnapToTickEnabled = true,
            Value = Math.Clamp(value, min, max), VerticalAlignment = VerticalAlignment.Center,
        };
        var text = new TextBlock
        {
            Foreground = (Brush)FindResource("TextBrush"), FontSize = 13,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Text = format(slider.Value),
        };
        Grid.SetColumn(text, 1);
        slider.ValueChanged += (_, e) =>
        {
            text.Text = format(e.NewValue);
            set(e.NewValue);
            Notify();
        };
        grid.Children.Add(slider);
        grid.Children.Add(text);
        Body.Children.Add(grid);
        if (hint != null) Hint(hint);
    }

    private void Switch(string text, bool value, Action<bool> set)
    {
        var box = new CheckBox { Style = (Style)FindResource("Switch"), Content = text, IsChecked = value };
        box.Checked += (_, _) => { set(true); Notify(); };
        box.Unchecked += (_, _) => { set(false); Notify(); };
        Body.Children.Add(box);
    }

    private void ColorRow(string label, string[] presets, Func<string> get, Action<string> set)
    {
        Label(label);
        var row = new DockPanel();
        var swatches = new StackPanel { Orientation = Orientation.Horizontal };
        var hex = new TextBox
        {
            Width = 96, Text = get(), Margin = new Thickness(10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(6, 4, 6, 4), FontSize = 13,
            Background = (Brush)FindResource("CardBrush"), Foreground = (Brush)FindResource("TextBrush"),
            BorderBrush = (Brush)FindResource("LineBrush"), CaretBrush = (Brush)FindResource("TextBrush"),
        };
        DockPanel.SetDock(hex, Dock.Right);

        var group = "color_" + label;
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

        row.Children.Add(hex);
        row.Children.Add(swatches);
        Body.Children.Add(row);
    }

    // ───────────────────────────── кнопки ─────────────────────────────

    private void ResetLook_Click(object sender, RoutedEventArgs e)
    {
        var d = new UiSettings();
        var s = _settings;
        s.PanelColor = d.PanelColor;
        s.PanelOpacity = d.PanelOpacity;
        s.PanelRadius = d.PanelRadius;
        s.PanelPadding = d.PanelPadding;
        s.PanelNotch = d.PanelNotch;
        s.PanelGlass = d.PanelGlass;
        s.GlowIntensity = d.GlowIntensity;
        s.AnimationMs = d.AnimationMs;
        s.EdgeScale = d.EdgeScale;
        s.TileSize = d.TileSize;
        s.TileRadius = d.TileRadius;
        s.TileGap = d.TileGap;
        s.ShowTiles = d.ShowTiles;
        s.TileColor = d.TileColor;
        s.BadgeColor = d.BadgeColor;
        s.BadgeCorner = d.BadgeCorner;
        s.PopupShadowOpacity = d.PopupShadowOpacity;
        s.PopupShadowSize = d.PopupShadowSize;
        s.PanelShadowOpacity = d.PanelShadowOpacity;
        s.PanelShadowSize = d.PanelShadowSize;
        var offset = Scroller.VerticalOffset;
        Build();
        Scroller.ScrollToVerticalOffset(offset);
        Notify();
    }

    private void Done_Click(object sender, RoutedEventArgs e) => Close();
}
