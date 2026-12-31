namespace MyBrowser;

/// <summary>The panel on the right of the page (Google Lens, an extension): it takes room from the page instead of covering it.</summary>
public static class SidePanelLayout
{
    public const double MinWidth = 260;
    /// <summary>The page is not squeezed narrower than this while the window has room.</summary>
    public const double MinPageWidth = 320;
    /// <summary>Gap between the page and the panel, and between the panel and the window edge.</summary>
    public const double Gap = 8;

    /// <summary>Panel width: the wanted one, as far as <paramref name="area"/> (page and panel together) allows.</summary>
    public static double Width(double wanted, double area) =>
        Math.Clamp(double.IsFinite(wanted) ? wanted : MinWidth, MinWidth, Math.Max(MinWidth, area - MinPageWidth - 2 * Gap));

    /// <summary>How much the page gives up on the right.</summary>
    public static double Taken(double width) => width + 2 * Gap;
}
