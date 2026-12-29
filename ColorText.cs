using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>Colors from settings.</summary>
public static class ColorText
{
    /// <summary>Color from a "#RRGGBB" / "#AARRGGBB" string.</summary>
    public static Color Parse(string? text, Color fallback)
    {
        var s = (text ?? "").Trim().TrimStart('#');
        try
        {
            if (s.Length == 6) return Color.FromArgb(255, Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16), Convert.ToByte(s[4..6], 16));
            if (s.Length == 8) return Color.FromArgb(Convert.ToByte(s[..2], 16), Convert.ToByte(s[2..4], 16), Convert.ToByte(s[4..6], 16), Convert.ToByte(s[6..8], 16));
        }
        catch { /* not a color */ }
        return fallback;
    }

    public static Color Lighten(Color c, int d) => Color.FromArgb(255,
        (byte)Math.Min(255, c.R + d), (byte)Math.Min(255, c.G + d), (byte)Math.Min(255, c.B + d));

    private static readonly Color[] Brand =
    [
        Color.FromArgb(255, 0x5B, 0x8D, 0xEF), Color.FromArgb(255, 0xE0, 0x6C, 0x75), Color.FromArgb(255, 0x56, 0xB6, 0x8B),
        Color.FromArgb(255, 0xD1, 0x9A, 0x66), Color.FromArgb(255, 0xA0, 0x7A, 0xE0), Color.FromArgb(255, 0x4F, 0xB3, 0xC9),
    ];

    /// <summary>Color of the letter circle by app name (like BrandBrush in the WPF version).</summary>
    public static Color ForName(string name)
    {
        var h = 0;
        foreach (var c in name) h = unchecked(h * 31 + c);
        return Brand[Math.Abs(h % Brand.Length)];
    }
}
