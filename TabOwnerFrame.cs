using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Geometry;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// Вид особой вкладки (инкогнито или другого профиля): значок владельца, выглядывающий из-за иконки сайта, и обводка или полоса его цвета.
/// Слой лежит над подсветкой вкладки и под её содержимым; один и тот же — в полосе вкладок, у копии под курсором (<see cref="TabGhost"/>)
/// и в предпросмотре настроек. Размеры — <see cref="SpecialTabLook"/>.
/// </summary>
internal sealed class TabOwnerFrame : Canvas
{
    private readonly Border _outline = new() { BorderThickness = new Thickness(SpecialTabLook.OutlineWidth) };
    private readonly Border _bar = new();
    private readonly Canvas _mark = new();
    private string _markKey = "", _clipKey = "";

    public TabOwnerFrame()
    {
        IsHitTestVisible = false;
        Visibility = Visibility.Collapsed;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Children.Add(_outline);
        Children.Add(_bar);
        Children.Add(_mark);
    }

    public bool IsShown => Visibility == Visibility.Visible;

    public void Hide() => Visibility = Visibility.Collapsed;

    /// <param name="covered">Иконка сайта (или крутилка) есть; без неё значок владельца виден целиком.</param>
    public SpecialTabLook Show(TabOwner owner, SpecialTabStyle style, double width, double height, double radius, double icon, bool covered)
    {
        var look = SpecialTabLook.Of(width, height, radius, icon, mask: owner.Profile == null);
        var color = ColorText.Parse(owner.Color, Colors.Gray);
        Visibility = Visibility.Visible;

        _outline.Visibility = style == SpecialTabStyle.Outline ? Visibility.Visible : Visibility.Collapsed;
        _outline.Width = width;
        _outline.Height = height;
        _outline.CornerRadius = new CornerRadius(radius);
        Paint(_outline.BorderBrush, color, b => _outline.BorderBrush = b);

        _bar.Visibility = style == SpecialTabStyle.Bar ? Visibility.Visible : Visibility.Collapsed;
        SetLeft(_bar, look.Bar.Left);
        SetTop(_bar, look.Bar.Top);
        _bar.Width = look.Bar.Width;
        _bar.Height = look.Bar.Height;
        _bar.CornerRadius = new CornerRadius(look.Bar.Height / 2);
        Paint(_bar.Background, color, b => _bar.Background = b);

        var place = owner.Profile == null ? look.Mask : look.Badge;
        // Картинка аватарки читается с диска: заново — только когда сменился владелец, его цвет, имя или размер.
        var key = $"{owner.Profile?.Id}|{owner.Name}|{owner.Color}|{place.Size}|{covered}";
        if (key != _markKey)
        {
            _markKey = key;
            _mark.Children.Clear();
            _mark.Children.Add(owner.Profile is { } p ? ProfileBadge.Create(p, place.Size, covered ? look.Peek : null) : IncognitoMask.ForTab(place.Size));
        }
        SetLeft(_mark.Children[0], place.Left);
        SetTop(_mark.Children[0], place.Top);
        Cut(look, height, icon, covered);
        return look;
    }

    /// <summary>Аватарку сменили: прочитать заново при следующем показе.</summary>
    public void Forget() => _markKey = "";

    private static void Paint(Brush? now, Windows.UI.Color color, Action<Brush> set)
    {
        if (now is SolidColorBrush b) { if (b.Color != color) b.Color = color; }
        else set(new SolidColorBrush(color));
    }

    /// <summary>
    /// Под иконкой сайта значок вырезан: иконки бывают прозрачные, а фон вкладки — полупрозрачный, подложкой его не закрыть.
    /// </summary>
    private void Cut(SpecialTabLook look, double height, double icon, bool covered)
    {
        var key = $"{look.IconLeft}|{height}|{icon}|{covered}";
        if (key == _clipKey) return;
        _clipKey = key;
        var visual = Motion.VisualOf(_mark);
        if (!covered) { visual.Clip = null; return; }
        const float gap = (float)SpecialTabLook.Gap;
        var device = CanvasDevice.GetSharedDevice();
        using var all = CanvasGeometry.CreateRectangle(device, -8, -8, 80, 80);
        using var hole = CanvasGeometry.CreateRoundedRectangle(device, (float)look.IconLeft - gap, (float)(height - icon) / 2 - gap,
            (float)icon + 2 * gap, (float)icon + 2 * gap, (float)SpecialTabLook.GapRadius, (float)SpecialTabLook.GapRadius);
        var rest = all.CombineWith(hole, Matrix3x2.Identity, CanvasGeometryCombine.Exclude);
        visual.Clip = visual.Compositor.CreateGeometricClip(visual.Compositor.CreatePathGeometry(new CompositionPath(rest)));
    }
}
