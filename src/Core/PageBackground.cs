using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>The page's own background color: the strip above the page in the Lens panel is painted with it, so they look like one surface.</summary>
public static class PageBackground
{
    public const string Script = """
        (() => {
          for (const x of [document.body, document.documentElement]) {
            const color = x && getComputedStyle(x).backgroundColor;
            if (color && !/^rgba\(.*,\s*0\)$/.test(color)) return color;
          }
          return '';
        })()
        """;

    private static readonly Regex Rgb = new(@"^rgb\((\d{1,3}), ?(\d{1,3}), ?(\d{1,3})\)$", RegexOptions.CultureInvariant);

    /// <summary>The script's answer (a JSON string) as a color. Null: no background or a see-through one.</summary>
    public static (byte R, byte G, byte B)? Parse(string? json)
    {
        string? text;
        try { text = json == null ? null : JsonSerializer.Deserialize<string>(json); }
        catch (JsonException) { return null; }
        if (text == null || Rgb.Match(text) is not { Success: true } m) return null;
        return byte.TryParse(m.Groups[1].Value, out var r) && byte.TryParse(m.Groups[2].Value, out var g) && byte.TryParse(m.Groups[3].Value, out var b) ? (r, g, b) : null;
    }

    /// <summary>Icons on this color must be dark.</summary>
    public static bool IsLight((byte R, byte G, byte B) c) => c.R * 0.3 + c.G * 0.59 + c.B * 0.11 > 150;
}
