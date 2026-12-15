using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Кнопка «⋯» на панели: за ней спрятаны дополнительные приложения (список открывается при наведении).
/// На ней — сумма непрочитанных, полоска «загружено» и «открыто», если хоть одно приложение такое.
/// </summary>
public sealed class MoreTile
{
    private readonly TileLook _look;
    private IReadOnlyList<Site> _extras = [];
    public readonly Grid Cell = new HandGrid { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly Grid _tile = new();
    private readonly Ellipse _hover;
    private readonly Ellipse _backdrop = new();
    private readonly Border _badge = new();
    private readonly TextBlock _badgeText = new();
    private readonly Border _loadedBar = new() { CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };
    private readonly Border _activeBar = new() { CornerRadius = new CornerRadius(1.5), IsHitTestVisible = false };

    public MoreTile(TileLook look)
    {
        _look = look;
        Cell.Width = look.CellWidth;
        Cell.Height = look.CellHeight;
        Hint.Attach(Cell, () => "Дополнительные приложения", look.Owner, () => look.HintSide);

        _tile.Width = _tile.Height = look.Tile;
        _hover = new Ellipse { Width = look.Highlight, Height = look.Highlight, Fill = new SolidColorBrush(look.HoverColor) };
        _backdrop.Width = _backdrop.Height = look.ActiveBackdropSize;
        _backdrop.Fill = new SolidColorBrush(look.ActiveBackdropColor);
        var glyph = new FontIcon
        {
            Glyph = "", FontFamily = Look.IconFont, FontSize = Math.Clamp(look.Icon * 0.8, 12, 28),
            Foreground = new SolidColorBrush(Color.FromArgb(255, 0xB8, 0xB8, 0xC4)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };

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

        _tile.Children.Add(_hover);
        _tile.Children.Add(_backdrop);
        _tile.Children.Add(glyph);
        _tile.Children.Add(_badge);
        Cell.Children.Add(_tile);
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
        _loadedBar.Width = look.Vertical ? 3 : 8;
        _loadedBar.Height = look.Vertical ? 8 : 3;
        _loadedBar.Background = new SolidColorBrush(Color.FromArgb(255, 0xF2, 0xF2, 0xF2));
        _activeBar.Width = look.Vertical ? 3 : look.ActiveBarLength;
        _activeBar.Height = look.Vertical ? look.ActiveBarLength : 3;
        _activeBar.Background = new SolidColorBrush(look.ActiveBarColor);

        Motion.AttachHover(Cell, _hover);
        AppTile.AttachScale(Cell, _tile, releaseTo: 1.05f);
    }

    /// <summary>Какие приложения за кнопкой — от них считаются счётчик и отметки.</summary>
    public void SetExtras(IReadOnlyList<Site> extras)
    {
        Detach();
        _extras = extras;
        foreach (var s in extras) s.Changed += Update;
        Update();
    }

    public void Detach()
    {
        foreach (var s in _extras) s.Changed -= Update;
        _extras = [];
    }

    private void Update()
    {
        var badge = _extras.Sum(s => s.Badge);
        _badge.Visibility = badge > 0 ? Visibility.Visible : Visibility.Collapsed;
        _badgeText.Text = badge > 99 ? "99+" : badge.ToString();
        _loadedBar.Visibility = _extras.Any(s => s.IsAlive) && _look.LoadedStyle == LoadedStyle.Bar ? Visibility.Visible : Visibility.Collapsed;
        var open = _extras.Any(s => s.IsInPopup);
        _activeBar.Visibility = open && _look.ActiveStyle == ActiveStyle.Bar ? Visibility.Visible : Visibility.Collapsed;
        _backdrop.Visibility = open && _look.ActiveStyle == ActiveStyle.Backdrop ? Visibility.Visible : Visibility.Collapsed;
    }

    public Native.RECT ScreenRect(nint hwnd) => Native.ElementRect(Cell, hwnd);

    public void Highlight(bool on)
    {
        Motion.Fade(_hover, on ? 1 : 0, on ? Motion.HoverIn : Motion.HoverOut);
        Motion.Scale(_tile, on ? 1.05f : 1f, TimeSpan.FromMilliseconds(120));
    }
}
