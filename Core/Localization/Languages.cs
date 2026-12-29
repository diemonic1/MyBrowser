using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>Language codes (BCP 47: ru, pt-BR, zh-Hans) and the choice of interface language from the system languages.</summary>
public static partial class Languages
{
    /// <summary>Default language: used for what the chosen one lacks, and also when no system language fits.</summary>
    public const string Default = "en";

    /// <summary>The language the program is written in: its file is always complete, so it is last in line.</summary>
    public const string Source = "ru";

    /// <summary>A file name looks like a language code (notes.json does not).</summary>
    public static bool IsCode(string name) => CodeShape().IsMatch(name);

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex CodeShape();

    /// <summary>"pt-BR" → "pt"; old codes to new ones: "iw" → "he", "in" → "id", "nb" and "nn" → "no".</summary>
    public static string Base(string code)
    {
        var cut = code.IndexOfAny(['-', '_']);
        var s = (cut < 0 ? code : code[..cut]).ToLowerInvariant();
        return s switch { "iw" => "he", "in" => "id", "nb" or "nn" => "no", _ => s };
    }

    /// <summary>
    /// The first of the system languages (in order of preference) that has a file: exact match, then without qualifiers
    /// (pt-BR → pt; for Chinese by script: zh-TW → zh-Hant), then any file with the same language. null: none for any.
    /// </summary>
    public static string? Match(IEnumerable<string> preferred, IReadOnlyCollection<string> available)
    {
        foreach (var tag in preferred)
        {
            if (string.IsNullOrWhiteSpace(tag)) continue;
            foreach (var candidate in Candidates(tag.Trim().Replace('_', '-')))
                if (Find(available, candidate) is { } found) return found;
            var same = Base(tag.Trim());
            if (available.Where(a => Base(a) == same).Order(StringComparer.OrdinalIgnoreCase).FirstOrDefault() is { } close) return close;
        }
        return null;
    }

    /// <summary>The code as Google and other services understand it: without region, only Chinese by script.</summary>
    public static string Web(string code) => Base(code) != "zh" ? Base(code)
        : Candidates(code).Any(c => c.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)) ? "zh-TW" : "zh-CN";

    /// <summary>The file with this code, as it is named on disk; letter case does not matter.</summary>
    public static string? Find(IEnumerable<string> available, string code) =>
        available.FirstOrDefault(a => a.Equals(code, StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<string> Candidates(string tag)
    {
        yield return tag;
        var parts = tag.Split('-');
        if (Base(tag) == "zh" && !parts.Any(p => p.Length == 4))
            yield return parts.Any(p => p.ToUpperInvariant() is "TW" or "HK" or "MO") ? "zh-Hant" : "zh-Hans";
        for (var n = parts.Length - 1; n > 0; n--) yield return string.Join('-', parts[..n]);
        yield return Base(tag);
    }
}
