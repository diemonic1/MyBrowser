namespace MyBrowser;

/// <summary>How a special tab (incognito or another profile) is highlighted: with its owner's color.</summary>
public enum SpecialTabStyle { Outline, Bar }

/// <summary>
/// Special tab dimensions: the owner's badge peeks out from behind the site icon on the left, around the tab is an outline, or under it a stripe.
/// Measured from the top left corner of the tab itself (of the open-tab highlight), in layout pixels. Checked by tests (SpecialTabTests) at all
/// sizes from settings: nothing sticks out of the tab or overlaps each other.
/// </summary>
public sealed class SpecialTabLook
{
    /// <summary>Narrower than this the tab is squeezed to a single icon: there is no room for the close button and title.</summary>
    public const double NarrowWidth = 54;
    /// <summary>Outline thickness; on screen up to 2 (rounding to whole monitor pixels).</summary>
    public const double OutlineWidth = 1.5;
    /// <summary>Gap between the badge and the site icon: they do not merge even if they are of one color.</summary>
    public const double Gap = 1.5;
    /// <summary>Rounding of the gap at the icon's corners.</summary>
    public const double GapRadius = 4;
    private const double Edge = 3, MaskField = 20;

    /// <summary>Fractions of the 24×24 field in which the mask is drawn (IncognitoMask).</summary>
    public const double MaskLeft = 2.71 / 24, MaskWidth = 18.58 / 24, MaskTop = 2 / 24d, MaskHeight = 20 / 24d;
    /// <summary>Rounding of the mask's top corners.</summary>
    public const double MaskCorner = 2 / 24d;

    /// <summary>Where the site icon begins (it stands in the middle of the height).</summary>
    public double IconLeft { get; private init; }
    /// <summary>How much of the badge is visible to the left of the icon.</summary>
    public double Peek { get; private init; }
    /// <summary>A round avatar.</summary>
    public (double Left, double Top, double Size) Badge { get; private init; }
    /// <summary>The mask's field: the mask itself does not occupy all of it.</summary>
    public (double Left, double Top, double Size) Mask { get; private init; }
    public (double Left, double Top, double Width, double Height) Bar { get; private init; }

    /// <param name="width">Tab width without the gaps between neighbors.</param>
    /// <param name="icon">Site icon size.</param>
    /// <param name="mask">Incognito. More of the mask is visible than of an avatar: it cannot be recognized by one edge, you need an eye and the notch in the middle.</param>
    public static SpecialTabLook Of(double width, double height, double radius, double icon, bool mask)
    {
        var step = mask ? 12 : Math.Clamp(Math.Round(icon * 0.6), 8, 10);
        step = Math.Min(step, width - 2 - Edge - icon); // a squeezed tab with a large icon
        // On a low tab with large icons the circle would run into the rounded outline.
        var badge = Math.Min(icon, height - 6);

        var free = (height - icon) / 2;
        var bar = Math.Clamp(free, 1, 3);
        var under = free >= 4 ? 1 : 0;
        var r = Math.Min(Math.Max(0, radius), height / 2);
        // How far the rounding departs from the tab's side at height y from its bottom; at the stripe itself the ends are round too.
        double Curve(double y) => y >= r ? 0 : r - Math.Sqrt(r * r - (r - y) * (r - y));
        var inset = Math.Max(2, Math.Max(Curve(under + bar / 2), Curve(under) - bar / 2) + 1);
        // The mask is tall: on a strongly rounded tab its top corner would go outside the outline, then it is a little to the right.
        var (corner, top) = (MaskField * MaskCorner, height / 2 - MaskField * (MaskTop + MaskHeight / 2) + MaskField * MaskTop);
        var (reach, rise) = (r - 2 - corner, r - top - corner);
        var maskLeft = rise > 0 && reach > rise ? Math.Max(Edge, r - corner - Math.Sqrt(reach * reach - rise * rise)) : Edge;
        return new SpecialTabLook
        {
            IconLeft = Edge + step,
            Peek = step - Gap,
            Badge = (Edge, (height - badge) / 2, badge),
            Mask = (maskLeft - MaskField * MaskLeft, height / 2 - MaskField * (MaskTop + MaskHeight / 2), MaskField),
            Bar = (inset, height - under - bar, Math.Max(0, width - 2 * inset), bar),
        };
    }

    /// <summary>Whether to highlight a tab in this window: in an incognito window and in another profile's window its own tabs are ordinary (there are no others there, <see cref="TabMoves"/>).</summary>
    public static bool IsSpecial(PageOwnerKind tab, PageOwnerKind window) => tab != PageOwnerKind.OpenProfile && tab != window;
}
