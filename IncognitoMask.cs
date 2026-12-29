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
/// The incognito icon, one for the whole program: a smiling mask with a gap on the right, the same as on the phone (IncognitoLook.kt). The picture and colors
/// were chosen by the user, the contour is traced from it.
/// </summary>
public static class IncognitoMask
{
    /// <summary>Contour in a 24×24 box (takes 20 of 24 in height); lines of <see cref="Thickness"/> with rounded ends.</summary>
    private const string Body =
        "M20.57,10.95 L20.57,11.92 C20.57,16.66 17.23,19.55 13.33,21.03 C12.48,21.23 12.19,21.2 12,21.2 C11.81,21.2 11.52,21.23 10.67,21.03 C6.77,19.55 3.43,16.66 3.43,11.92 L3.43,6.19 C3.43,3.87 3.56,2.53 6.05,2.86 C7.45,3 10.71,3.69 12,3.69 C13.29,3.69 16.55,3 17.95,2.86 C20.44,2.53 20.57,3.87 20.57,6.19 L20.57,7.16";
    private const string Eyes = "M6.77,9.06 C7.4,7.79 9.95,7.79 10.58,9.06 M13.42,9.06 C14.05,7.79 16.6,7.79 17.23,9.06";
    private const string Smile = "M8.66,13.82 C10.22,15.09 13.78,15.09 15.34,13.82";
    private const double Thickness = 1.43;

    /// <summary>The icon circle. The tab outline is lighter: <see cref="TabContext.IncognitoColor"/>.</summary>
    private static readonly Color Circle = Color.FromArgb(255, 0x42, 0x2F, 0xCB);
    /// <summary>The mask behind the site icon.</summary>
    private static readonly Color Behind = Color.FromArgb(255, 0x94, 0x94, 0x94);
    /// <summary>The mask narrows downwards and looks raised exactly at the middle of the circle: it is lowered by this fraction of the circle.</summary>
    private const double Drop = 0.035;

    /// <summary>Outlined, one color: for menus and buttons, next to ordinary icons.</summary>
    public static FrameworkElement Line(double size, Color color) => Draw(size, Shape(Body, color), Shape(Eyes, color), Shape(Smile, color));

    /// <summary>Peeks from behind the site icon of a special tab.</summary>
    public static FrameworkElement ForTab(double size) => Line(size, Behind);

    /// <summary>A white mask on a colored circle, where profiles have an avatar (<see cref="ProfileBadge"/>).</summary>
    public static FrameworkElement Badge(double size)
    {
        var mask = Line(Math.Round(size * 0.72), Colors.White);
        mask.HorizontalAlignment = HorizontalAlignment.Center;
        mask.VerticalAlignment = VerticalAlignment.Center;
        mask.RenderTransform = new TranslateTransform { Y = size * Drop };
        return new Border { Width = size, Height = size, CornerRadius = new CornerRadius(size / 2), Background = new SolidColorBrush(Circle), Child = mask };
    }

    private static Viewbox Draw(double size, params Path[] shapes)
    {
        var field = new Canvas { Width = 24, Height = 24 };
        foreach (var s in shapes) field.Children.Add(s);
        return new Viewbox { Width = size, Height = size, Child = field, IsHitTestVisible = false };
    }

    private static Path Shape(string data, Color color)
    {
        // Geometry belongs to one shape: a new one every time.
        var path = new Path { Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), data) };
        path.Stroke = new SolidColorBrush(color);
        path.StrokeThickness = Thickness;
        path.StrokeStartLineCap = path.StrokeEndLineCap = PenLineCap.Round;
        path.StrokeLineJoin = PenLineJoin.Round;
        return path;
    }
}
