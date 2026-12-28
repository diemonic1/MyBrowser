using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>Коды языков (BCP 47: ru, pt-BR, zh-Hans) и выбор языка интерфейса по языкам системы.</summary>
public static partial class Languages
{
    /// <summary>Язык по умолчанию: на нём то, чего нет в выбранном, и он же, если ни один язык системы не подошёл.</summary>
    public const string Default = "en";

    /// <summary>Язык, на котором пишется программа: его файл всегда полный, поэтому он — последний в очереди.</summary>
    public const string Source = "ru";

    /// <summary>Имя файла похоже на код языка (notes.json — нет).</summary>
    public static bool IsCode(string name) => CodeShape().IsMatch(name);

    [GeneratedRegex("^[A-Za-z]{2,3}(-[A-Za-z0-9]{2,8})*$")]
    private static partial Regex CodeShape();

    /// <summary>«pt-BR» → «pt»; старые коды — новыми: «iw» → «he», «in» → «id», «nb» и «nn» → «no».</summary>
    public static string Base(string code)
    {
        var cut = code.IndexOfAny(['-', '_']);
        var s = (cut < 0 ? code : code[..cut]).ToLowerInvariant();
        return s switch { "iw" => "he", "in" => "id", "nb" or "nn" => "no", _ => s };
    }

    /// <summary>
    /// Первый из языков системы (по порядку предпочтения), для которого есть файл: точное совпадение, затем без уточнений
    /// (pt-BR → pt; у китайского — по письменности: zh-TW → zh-Hant), затем любой файл с тем же языком. null — ни для одного.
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

    /// <summary>Код, как его понимают Google и другие сервисы: без региона, только китайский — по письменности.</summary>
    public static string Web(string code) => Base(code) != "zh" ? Base(code)
        : Candidates(code).Any(c => c.StartsWith("zh-Hant", StringComparison.OrdinalIgnoreCase)) ? "zh-TW" : "zh-CN";

    /// <summary>Файл с этим кодом, как он назван на диске; регистр букв не важен.</summary>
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
