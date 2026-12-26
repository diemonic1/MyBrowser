using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Color = Windows.UI.Color;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace MyBrowser.Next;

/// <summary>
/// Значок инкогнито — один на всю программу: «venetian-mask» из Lucide (лицензия ISC, Assets\licenses\Lucide.txt), тот же, что на телефоне.
/// Контур переписан без сокращений, форма прежняя.
/// </summary>
public static class IncognitoMask
{
    /// <summary>Контур в поле 24×24; линии — толщиной 2 со скруглёнными концами.</summary>
    public const string Body =
        "M4,6 A2,2 0 0 0 2,8 L2,12 A5,5 0 0 0 7,17 A8,8 0 0 1 12,19 A8,8 0 0 1 17,17 A5,5 0 0 0 22,12 L22,8 A2,2 0 0 0 20,6 L17,6 A8,8 0 0 0 12,8 A8,8 0 0 0 7,6 L4,6 Z";
    public const string Eyes = "M6,11 C7.5,11 8.5,11.5 9,13 M18,11 C16.5,11 15.5,11.5 15,13";

    public static Color Purple => ColorText.Parse(TabContext.IncognitoColor, Colors.Purple);

    /// <summary>Контуром, одним цветом — для меню и кнопок, рядом с обычными значками.</summary>
    public static FrameworkElement Line(double size, Color color) => Draw(size, Shape(Body, null, color), Shape(Eyes, null, color));

    /// <summary>Залитая, с белыми глазами — видна на любом фоне и наполовину закрытая.</summary>
    public static FrameworkElement Filled(double size) => Draw(size, Shape(Body, Purple, null), Shape(Eyes, null, Colors.White));

    /// <summary>Белая маска на фиолетовом круге — там, где у профилей аватарка (<see cref="ProfileBadge"/>).</summary>
    public static FrameworkElement Badge(double size)
    {
        var mask = Line(Math.Round(size * 0.72), Colors.White);
        mask.HorizontalAlignment = HorizontalAlignment.Center;
        mask.VerticalAlignment = VerticalAlignment.Center;
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = new SolidColorBrush(Purple), Child = mask };
    }

    private static Viewbox Draw(double size, params Path[] shapes)
    {
        var field = new Canvas { Width = 24, Height = 24 };
        foreach (var s in shapes) field.Children.Add(s);
        return new Viewbox { Width = size, Height = size, Child = field, IsHitTestVisible = false };
    }

    private static Path Shape(string data, Color? fill, Color? line)
    {
        // Геометрия принадлежит одной фигуре — каждый раз новая.
        var path = new Path { Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data) };
        if (fill is { } f) path.Fill = new SolidColorBrush(f);
        if (line is not { } c) return path;
        path.Stroke = new SolidColorBrush(c);
        path.StrokeThickness = 2;
        path.StrokeStartLineCap = path.StrokeEndLineCap = PenLineCap.Round;
        path.StrokeLineJoin = PenLineJoin.Round;
        return path;
    }
}
