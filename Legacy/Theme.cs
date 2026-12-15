using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>Акцентный цвет интерфейса (как в Lokal): кисти в ресурсах приложения меняются на лету.</summary>
public static class Theme
{
    /// <summary>
    /// Ресурсы выделения открытого приложения (ActiveBar*, ActiveBackdrop*) — одни и те же для боковой и всплывающей панелей.
    /// <paramref name="barAcross"/> — чёрточка вытянута поперёк края (панель у верхнего или нижнего края экрана).
    /// </summary>
    public static void ApplyActiveLook(ResourceDictionary res, UiSettings s, bool barAcross, double highlight)
    {
        var bar = s.ActiveStyle == ActiveStyle.Bar;
        var backdrop = s.ActiveStyle == ActiveStyle.Backdrop;
        var length = Math.Clamp(s.ActiveBarLength, 4, 40);
        Set(res, "ActiveBarVisibility", bar ? Visibility.Visible : Visibility.Collapsed);
        Set(res, "ActiveBarWidth", barAcross ? length : 3.0);
        Set(res, "ActiveBarHeight", barAcross ? 3.0 : length);
        SetBrush(res, "ActiveBarBrush", EdgePanel.ParseColor(s.ActiveBarColor, Colors.White));

        Set(res, "ActiveBackdropVisibility", backdrop ? Visibility.Visible : Visibility.Collapsed);
        Set(res, "ActiveBackdropSize", Math.Round(highlight * Math.Clamp(s.ActiveBackdropSize, 50, 160) / 100));
        var c = EdgePanel.ParseColor(s.ActiveBackdropColor, Colors.White);
        c.A = (byte)Math.Round(255 * Math.Clamp(s.ActiveBackdropOpacity, 0.02, 1));
        SetBrush(res, "ActiveBackdropBrush", c);
    }

    /// <summary>
    /// Кладёт значение в ресурсы, только если оно другое: замена ресурса — даже на равный — заново пересчитывает
    /// все элементы, которые на него ссылаются (DynamicResource), и окно лишний раз перекладывается.
    /// </summary>
    public static void Set(ResourceDictionary res, object key, object value)
    {
        if (res.Contains(key) && Equals(res[key], value)) return;
        res[key] = value;
    }

    /// <summary>Сплошная кисть в ресурсах (замороженная); тот же цвет — кисть не меняется.</summary>
    public static void SetBrush(ResourceDictionary res, object key, Color color)
    {
        if (res.Contains(key) && res[key] is SolidColorBrush old && old.Color == color) return;
        res[key] = Frozen(color);
    }

    /// <summary>Готовые акцентные цвета — те же, что в Lokal.</summary>
    public static readonly string[] AccentPresets =
    {
        "#FFD6F0", "#C8FF57", "#7C6AFF", "#FF57C8", "#FF9F43", "#57B8FF",
        "#FF5757", "#57FFD4", "#FFFFFF", "#FFEC57", "#888888",
    };

    public static Color Accent { get; private set; } = Color.FromRgb(0xFF, 0xD6, 0xF0);

    public static void Apply(UiSettings s)
    {
        var accent = EdgePanel.ParseColor(s.AccentColor, Color.FromRgb(0xFF, 0xD6, 0xF0));
        accent.A = 255;
        Accent = accent;
        var res = Application.Current.Resources;
        SetBrush(res, "AccentBrush", accent);
        SetBrush(res, "AccentSoftBrush", Color.FromArgb(0x33, accent.R, accent.G, accent.B));
        // Текст на акцентном фоне: тёмный на светлом акценте, белый на тёмном.
        var light = 0.2126 * accent.R + 0.7152 * accent.G + 0.0722 * accent.B > 140;
        SetBrush(res, "OnAccentBrush", light ? Color.FromRgb(0x11, 0x11, 0x11) : Colors.White);
    }

    public static SolidColorBrush Frozen(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public static Color Mix(Color a, Color b, double t)
    {
        t = Math.Clamp(t, 0, 1);
        return Color.FromRgb(
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }
}

/// <summary>
/// Окно со своей шапкой (WindowChrome): развёрнутое окно Windows ставит чуть за края экрана —
/// на эти пиксели сдвигаем содержимое, чтобы ничего не обрезалось.
/// </summary>
public static class MaximizeFix
{
    public static void Attach(Window w, FrameworkElement root)
    {
        void Update()
        {
            // Работа (запрос монитора) — только у развёрнутого окна; у оконного отступ просто нулевой.
            if (w.WindowState != WindowState.Maximized || w.WindowStyle == WindowStyle.None)
            {
                if (root.Margin != default) root.Margin = new Thickness(0);
                return;
            }
            var h = new WindowInteropHelper(w).Handle;
            if (h == IntPtr.Zero || !Native.GetWindowRect(h, out var r)) return;
            var m = Native.MonitorOf(h);
            if (m == null) return;
            var k = m.Scale;
            var margin = new Thickness(
                Math.Max(0, m.Work.Left - r.Left) / k,
                Math.Max(0, m.Work.Top - r.Top) / k,
                Math.Max(0, r.Right - m.Work.Right) / k,
                Math.Max(0, r.Bottom - m.Work.Bottom) / k);
            if (root.Margin != margin) root.Margin = margin;
        }

        w.StateChanged += (_, _) => Update();
        w.SizeChanged += (_, _) => Update();
        w.LocationChanged += (_, _) => Update();
        w.DpiChanged += (_, _) => Update();
        w.SourceInitialized += (_, _) => Update();
    }
}
