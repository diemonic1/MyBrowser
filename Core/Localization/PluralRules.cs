namespace MyBrowser;

/// <summary>
/// Which word form is needed with a number (CLDR categories: zero, one, two, few, many, other), for integers only.
/// If the language is not in the table, the rule is as in English: 1 is one, the rest other.
/// </summary>
public static class PluralRules
{
    public static string Category(string language, long count)
    {
        var n = count == long.MinValue ? long.MaxValue : Math.Abs(count);
        long n10 = n % 10, n100 = n % 100;
        return Languages.Base(language) switch
        {
            "ru" or "uk" or "be" => n10 == 1 && n100 != 11 ? "one" : n10 is >= 2 and <= 4 && n100 is < 12 or > 14 ? "few" : "many",
            "pl" => n == 1 ? "one" : n10 is >= 2 and <= 4 && n100 is < 12 or > 14 ? "few" : "many",
            "cs" or "sk" => n == 1 ? "one" : n is >= 2 and <= 4 ? "few" : "other",
            "lt" => n10 == 1 && n100 is < 11 or > 19 ? "one" : n10 is >= 2 and <= 9 && n100 is < 11 or > 19 ? "few" : "other",
            "lv" => n10 == 0 || n100 is >= 11 and <= 19 ? "zero" : n10 == 1 ? "one" : "other",
            "ro" or "mo" => n == 1 ? "one" : n == 0 || n100 is >= 1 and <= 19 ? "few" : "other",
            "sr" or "hr" or "bs" or "sh" => n10 == 1 && n100 != 11 ? "one" : n10 is >= 2 and <= 4 && n100 is < 12 or > 14 ? "few" : "other",
            "sl" => n100 switch { 1 => "one", 2 => "two", 3 or 4 => "few", _ => "other" },
            "ar" => n switch { 0 => "zero", 1 => "one", 2 => "two", _ => n100 is >= 3 and <= 10 ? "few" : n100 >= 11 ? "many" : "other" },
            "he" => n switch { 1 => "one", 2 => "two", _ => "other" },
            "fr" or "pt" => n <= 1 ? "one" : "other",
            "ja" or "zh" or "ko" or "vi" or "th" or "id" or "ms" => "other",
            _ => n == 1 ? "one" : "other",
        };
    }
}
