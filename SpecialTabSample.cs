using System.IO;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Предпросмотр особых вкладок в «Настройки → Вкладки»: инкогнито и другой профиль, открытая и нет, одна загружается.
/// Показывает и остальные настройки вида вкладок — высоту, закругление, размер иконок, цвета.
/// </summary>
internal sealed class SpecialTabSample : Grid
{
    private sealed record Cell(TabOwner Owner, bool Active, bool Loading, Grid Box, Border Pill, TabOwnerFrame Frame, FrameworkElement Icon, TextBlock Title);

    private readonly List<Cell> _cells = [];

    /// <param name="other">Чей значок показать; null — других профилей нет, берётся выдуманный.</param>
    public SpecialTabSample(ProfileInfo? other)
    {
        CornerRadius = new CornerRadius(8);
        BorderThickness = new Thickness(1);
        BorderBrush = Look.Brush(Look.Line2);
        Padding = new Thickness(6, 7, 6, 7);
        HorizontalAlignment = HorizontalAlignment.Left;
        var incognito = new TabOwner(null);
        var profile = new TabOwner(other ?? new ProfileInfo { Id = "sample", Name = L.T("special_tabs.sample_other") });
        var rows = new StackPanel { Spacing = 7 };
        rows.Children.Add(Line(Add(incognito, true, false, "telegram.png", L.T("special_tabs.sample_incognito_open")), Add(profile, false, false, "search-youtube.png", L.T("special_tabs.sample_profile"))));
        rows.Children.Add(Line(Add(incognito, false, true, null, L.T("special_tabs.sample_incognito_loading")), Add(profile, true, false, "vk.png", L.T("special_tabs.sample_profile_open"))));
        Children.Add(rows);
    }

    private static StackPanel Line(params Grid[] cells)
    {
        var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        foreach (var c in cells) line.Children.Add(c);
        return line;
    }

    private Grid Add(TabOwner owner, bool active, bool loading, string? image, string title)
    {
        FrameworkElement icon;
        if (loading)
        {
            icon = new FontIcon { Glyph = TabStrip.SpinnerGlyph, FontFamily = Look.IconFont, FontSize = 13, Foreground = Look.Brush(Look.Text) };
            icon.Loaded += (_, _) => TabStrip.Spin(icon);
            icon.Unloaded += (_, _) => Motion.VisualOf(icon).StopAnimation("RotationAngleInDegrees");
        }
        else
        {
            icon = new Image
            {
                Stretch = Stretch.Uniform,
                Source = new BitmapImage(new Uri(Path.Combine(AppContext.BaseDirectory, "Assets", image!))) { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = 22 },
            };
        }
        icon.HorizontalAlignment = HorizontalAlignment.Left;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var text = new TextBlock
        {
            Text = title, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
        };
        var cell = new Cell(owner, active, loading, new Grid(), new Border(), new TabOwnerFrame(), icon, text);
        cell.Box.Children.Add(cell.Pill);
        cell.Box.Children.Add(cell.Frame);
        cell.Box.Children.Add(icon);
        cell.Box.Children.Add(text);
        _cells.Add(cell);
        return cell.Box;
    }

    public void Update(UiSettings s)
    {
        Background = new SolidColorBrush(ColorText.Parse(s.FrameColor, Look.Bar));
        var (height, radius, icon) = (TabStrip.HeightOf(s), TabStrip.RadiusOf(s), TabStrip.IconOf(s));
        var width = Math.Clamp(s.TabWidth, 100, 230) - 6; // две в ряд помещаются в окно обычной ширины
        foreach (var c in _cells)
        {
            (c.Box.Width, c.Box.Height) = (width, height);
            c.Pill.CornerRadius = new CornerRadius(radius);
            c.Pill.Background = new SolidColorBrush(c.Active ? TabStrip.ActiveColorOf(s) : Colors.Transparent);
            var look = c.Frame.Show(c.Owner, s.SpecialTabs ?? SpecialTabStyle.Outline, width, height, radius, icon, covered: true);
            if (c.Loading) c.Icon.Margin = new Thickness(look.IconLeft + (icon - 13) / 2, 0, 0, 0);
            else
            {
                (c.Icon.Width, c.Icon.Height) = (icon, icon);
                c.Icon.Margin = new Thickness(look.IconLeft, 0, 0, 0);
            }
            c.Title.Margin = new Thickness(look.IconLeft + icon + 8, 0, 8, 0);
            c.Title.FontSize = TabStrip.TextOf(s);
            c.Title.Foreground = new SolidColorBrush(!c.Active ? TabStrip.TextColorOf(s) : TabStrip.IsActiveLight(s) ? TabStrip.DarkText : Colors.White);
        }
    }
}
