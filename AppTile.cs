using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>Размеры и цвета иконок приложений — общие для всплывающей и боковой панели.</summary>

public sealed class TileLook
{
    public Window Owner = null!;
    public HintSide HintSide = HintSide.Right;
    public bool Vertical;
    public EdgeSide Side;
    public double Tile, CellWidth, CellHeight, Icon, Highlight, Badge, BadgeInset, ActiveBarLength, ActiveBackdropSize;
    public Color HoverColor, BadgeColor, PanelColor, ActiveBarColor, ActiveBackdropColor;
    /// <summary>Фон списка «⋯» — цвет и непрозрачность всплывающей панели (у обеих панелей, как в WPF-версии).</summary>
    public Color FlyoutColor = Color.FromArgb(255, 0x1B, 0x1B, 0x1F);
    /// <summary>Размер значка «⋯» — «Размер кнопок «⋯» и «Открыть браузер»» (OpenButtonSize).</summary>
    public double MoreGlyph = 16;
    /// <summary>«Масштаб боковой панели» (у всплывающей — 1): буква, полоски «загружено» и «открыто» растут вместе с ним.</summary>
    public double Scale = 1;
    public BadgeCorner BadgeCorner;
    public LoadedStyle LoadedStyle;
    public ActiveStyle ActiveStyle;

    /// <summary>Расстояние между ячейками вдоль панели.</summary>
    public double Gap => Math.Max(0, (Vertical ? CellHeight : CellWidth) - Tile);

    /// <summary>Те же размеры и цвета для списка «⋯»: он всегда вертикальный, окно — своё.</summary>
    public TileLook ForFlyout(Window owner, HintSide hint)
    {
        var l = (TileLook)MemberwiseClone();
        l.Owner = owner;
        l.HintSide = hint;
        l.Vertical = true;
        l.Side = EdgeSide.Left;
        l.CellWidth = Tile;
        l.CellHeight = Tile + Gap;
        return l;
    }

    /// <summary>Цвет панели с её непрозрачностью (не прозрачнее 20 %, как сама панель в настройках).</summary>
    public static Color FlyoutColorOf(UiSettings s)
    {
        var c = ColorText.Parse(s.PanelColor, Color.FromArgb(255, 0x1B, 0x1B, 0x1F));
        return Color.FromArgb((byte)Math.Round(255 * Math.Clamp(s.PanelOpacity, 0.2, 1)), c.R, c.G, c.B);
    }

    /// <summary>Иконки боковой панели — один в один как на всплывающей (ApplySidebarScale в WPF-версии).</summary>
    public static TileLook ForSidebar(UiSettings s, Window owner, double cellWidth)
    {
        // «Масштаб боковой панели»: иконки, промежутки и счётчик растут вместе с полосой (в WPF — LayoutTransform всей панели).
        var k = Math.Clamp(s.SidebarScale, 0.5, 3);
        var tile = Math.Clamp(s.TileSize, 24, 96) * k;
        var icon = Math.Clamp(s.IconSize, 12, 64) * k;
        var panel = Color.FromArgb(255, 0x11, 0x11, 0x11);
        return new TileLook
        {
            Owner = owner,
            HintSide = HintSide.Right,
            Vertical = true,
            Side = EdgeSide.Left,
            Tile = tile,
            CellWidth = cellWidth,
            CellHeight = tile + Math.Clamp(s.TileGap, 0, 40) * k,
            Icon = icon,
            Highlight = icon + 8 * k,
            HoverColor = ColorText.Lighten(panel, 26),
            Badge = Math.Clamp(s.BadgeSize, 10, 28) * k,
            BadgeColor = ColorText.Parse(s.BadgeColor, Color.FromArgb(255, 0xE5, 0x48, 0x4D)),
            PanelColor = panel,
            FlyoutColor = FlyoutColorOf(s),
            MoreGlyph = Math.Clamp(s.OpenButtonSize, 8, 32) * k,
            Scale = k,
            BadgeCorner = s.BadgeCorner,
            BadgeInset = Math.Max(0, (tile - icon) / 2 - 6),
            LoadedStyle = s.LoadedStyle,
            ActiveStyle = s.ActiveStyle,
            ActiveBarColor = ColorText.Parse(s.ActiveBarColor, Colors.White),
            ActiveBarLength = Math.Clamp(s.ActiveBarLength, 4, 40),
            ActiveBackdropColor = Color.FromArgb((byte)Math.Round(255 * Math.Clamp(s.ActiveBackdropOpacity, 0.02, 1)),
                ColorText.Parse(s.ActiveBackdropColor, Colors.White).R, ColorText.Parse(s.ActiveBackdropColor, Colors.White).G,
                ColorText.Parse(s.ActiveBackdropColor, Colors.White).B),
            ActiveBackdropSize = Math.Round((icon + 8) * Math.Clamp(s.ActiveBackdropSize, 50, 160) / 100),
        };
    }
}

/// <summary>Иконка приложения на панели: подсветка под курсором, отклик на нажатие, «загружено», «открыто», счётчик.</summary>
public sealed class AppTile
{
    private readonly Site _site;
    private readonly TileLook _look;
    public readonly Grid Cell = new HandGrid { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly Grid _tile = new();
    private readonly Grid _card = new();
    private readonly Ellipse _backdrop = new();
    private readonly Border _badge = new();
    private readonly TextBlock _badgeText = new();
    private readonly Border _loadedBar = new() { CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };
    private readonly Border _activeBar = new() { CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };

    public event Action? Clicked;
    /// <summary>Правая кнопка по иконке: меню приложения.</summary>
    public event Action<Site, FrameworkElement, Windows.Foundation.Point>? ContextRequested;

    private readonly Ellipse _hoverEllipse;

    public Site Site => _site;

    /// <summary>Прямоугольник иконки на экране в пикселях (<paramref name="hwnd"/> — окно, где она стоит).</summary>
    public Native.RECT ScreenRect(nint hwnd) => Native.ElementRect(Cell, hwnd);

    /// <summary>Подсветка, как при наведении курсора (файлы тащат над иконкой: событий мыши у окон тогда нет).</summary>
    public void Highlight(bool on)
    {
        Motion.Fade(_hoverEllipse, on ? 1 : 0, on ? Motion.HoverIn : Motion.HoverOut);
        Motion.Scale(_tile, on ? 1.05f : 1f, TimeSpan.FromMilliseconds(120));
    }

    public AppTile(Site site, TileLook look)
    {
        _site = site;
        _look = look;
        Cell.Width = look.CellWidth;
        Cell.Height = look.CellHeight;
        Hint.Attach(Cell, () => site.Name, look.Owner, () => look.HintSide);

        _tile.Width = _tile.Height = look.Tile;
        var highlight = new Ellipse { Width = look.Highlight, Height = look.Highlight, Fill = new SolidColorBrush(look.HoverColor) };
        _hoverEllipse = highlight;
        _backdrop.Width = _backdrop.Height = look.ActiveBackdropSize;
        _backdrop.Fill = new SolidColorBrush(look.ActiveBackdropColor);
        if (site.Icon != null)
        {
            _card.Children.Add(new Image
            {
                Source = site.Icon,
                Width = look.Icon,
                Height = look.Icon,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        else
        {
            // Буква — кружок размером со значок, шрифт 13 (как в WPF-версии; на боковой — с её масштабом).
            _card.Children.Add(new Border
            {
                Width = look.Icon,
                Height = look.Icon,
                CornerRadius = new CornerRadius(look.Icon / 2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Background = new SolidColorBrush(site.LetterColor),
                Child = new TextBlock
                {
                    Text = site.Letter,
                    Foreground = new SolidColorBrush(Colors.White),
                    FontSize = 13 * look.Scale,
                    FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                },
            });
        }

        // Счётчик прижат к иконке и не выходит за край квадратика — значит, и за край панели и экрана.
        var right = look.BadgeCorner is BadgeCorner.BottomRight or BadgeCorner.TopRight;
        var bottom = look.BadgeCorner is BadgeCorner.BottomRight or BadgeCorner.BottomLeft;
        var x = look.BadgeInset;
        _badge.HorizontalAlignment = right ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        _badge.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Top;
        _badge.Margin = new Thickness(right ? 0 : x, bottom ? 0 : x, right ? x : 0, bottom ? x : 0);
        _badge.MinWidth = _badge.Height = look.Badge;
        _badge.CornerRadius = new CornerRadius(look.Badge / 2);
        _badge.Background = new SolidColorBrush(look.BadgeColor);
        _badge.BorderBrush = new SolidColorBrush(look.PanelColor);
        _badge.BorderThickness = new Thickness(look.Badge >= 14 ? 1.5 : 1);
        _badgeText.Foreground = new SolidColorBrush(Colors.White);
        _badgeText.FontSize = Math.Round(look.Badge * 0.57, 1);
        _badgeText.FontWeight = Microsoft.UI.Text.FontWeights.Bold;
        _badgeText.Margin = new Thickness(3, 0, 3, 0);
        _badgeText.HorizontalAlignment = HorizontalAlignment.Center;
        _badgeText.VerticalAlignment = VerticalAlignment.Center;
        _badge.Child = _badgeText;

        _tile.Children.Add(highlight);
        _tile.Children.Add(_backdrop);
        _tile.Children.Add(_card);
        _tile.Children.Add(_badge);
        Cell.Children.Add(_tile);

        // Полоска «загружено» и чёрточка «открыто» — со стороны края экрана.
        foreach (var bar in new[] { _loadedBar, _activeBar })
        {
            bar.HorizontalAlignment = look.Side switch
            {
                EdgeSide.Left => HorizontalAlignment.Left,
                EdgeSide.Right => HorizontalAlignment.Right,
                _ => HorizontalAlignment.Center,
            };
            bar.VerticalAlignment = look.Side switch
            {
                EdgeSide.Top => VerticalAlignment.Top,
                EdgeSide.Bottom => VerticalAlignment.Bottom,
                _ => VerticalAlignment.Center,
            };
            bar.Margin = new Thickness(1);
            Cell.Children.Add(bar);
        }
        double thin = 3 * look.Scale, loaded = 8 * look.Scale, length = look.ActiveBarLength * look.Scale;
        _loadedBar.CornerRadius = _activeBar.CornerRadius = new CornerRadius(thin / 2);
        _loadedBar.Width = look.Vertical ? thin : loaded;
        _loadedBar.Height = look.Vertical ? loaded : thin;
        _loadedBar.Background = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF2));
        _activeBar.Width = look.Vertical ? thin : length;
        _activeBar.Height = look.Vertical ? length : thin;
        _activeBar.Background = new SolidColorBrush(look.ActiveBarColor);

        Motion.AttachHover(Cell, highlight);
        AttachScale(Cell, _tile, releaseTo: 1.05f);
        // Нажатие после перетаскивания (или сдвинули, не дождавшись) — не щелчок.
        Cell.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _suppressTap = false), true);
        Cell.Tapped += (_, _) =>
        {
            if (_suppressTap) { _suppressTap = false; return; }
            Clicked?.Invoke();
        };
        Cell.RightTapped += (_, e) =>
        {
            e.Handled = true;
            ContextRequested?.Invoke(site, Cell, e.GetPosition(Cell));
        };
        site.Changed += Update;
        Update();
    }

    public void Detach() => _site.Changed -= Update;

    private bool _suppressTap;

    /// <summary>Отпускание, которое закончило перетаскивание: следующий Tapped не открывает приложение.</summary>
    public void SuppressTap() => _suppressTap = true;

    /// <summary>Приложение удерживают и переставляют: иконка крупнее и подсвечена (как в WPF-версии).</summary>
    public void SetDragging(bool on)
    {
        Motion.Fade(_hoverEllipse, on ? 1 : 0, on ? Motion.HoverIn : Motion.HoverOut);
        Motion.Scale(_tile, on ? 1.15f : 1f, TimeSpan.FromMilliseconds(120));
    }

    private void Update()
    {
        var alive = _site.IsAlive;
        _loadedBar.Visibility = alive && _look.LoadedStyle == LoadedStyle.Bar ? Visibility.Visible : Visibility.Collapsed;
        _card.Opacity = !alive && _look.LoadedStyle == LoadedStyle.Dim ? 0.45 : 1;
        var open = _site.IsInPopup;
        _activeBar.Visibility = open && _look.ActiveStyle == ActiveStyle.Bar ? Visibility.Visible : Visibility.Collapsed;
        _backdrop.Visibility = open && _look.ActiveStyle == ActiveStyle.Backdrop ? Visibility.Visible : Visibility.Collapsed;
        _badge.Visibility = _site.Badge > 0 ? Visibility.Visible : Visibility.Collapsed;
        _badgeText.Text = _site.BadgeText;
    }

    /// <summary>
    /// Как в WPF-версии: под курсором иконка чуть больше (1.05), при нажатии — меньше (0.94), отпустили — снова 1.05;
    /// только быстрее.
    /// </summary>
    public static void AttachScale(UIElement cell, UIElement target, float releaseTo)
    {
        var enter = TimeSpan.FromMilliseconds(120);
        cell.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => Motion.Scale(target, releaseTo == 1f ? 1.05f : releaseTo, enter)), true);
        cell.AddHandler(UIElement.PointerExitedEvent, new PointerEventHandler((_, _) => Motion.Scale(target, 1f, enter)), true);
        cell.AddHandler(UIElement.PointerCanceledEvent, new PointerEventHandler((_, _) => Motion.Scale(target, 1f, enter)), true);
        cell.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Motion.Scale(target, 0.94f, TimeSpan.FromMilliseconds(60))), true);
        cell.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => Motion.Scale(target, 1.05f, TimeSpan.FromMilliseconds(110))), true);
    }
}
