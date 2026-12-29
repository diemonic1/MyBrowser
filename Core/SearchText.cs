namespace MyBrowser;

/// <summary>Search in what the user sees: case, "ё" and the kind of apostrophe do not matter: texts use the typographic one (’), while the keyboard types the straight one (').
/// The rules are the same in every interface language: by the Turkish ones "I" is not a capital "i", and "instagram" would not find "Instagram". So all four Turkish letters i are one here.</summary>
public static class SearchText
{
    /// <summary>The length does not change: a place in the folded text is the same place in the original.</summary>
    public static string Fold(string s) => s.ToLowerInvariant().Replace('\u0130', 'i').Replace('\u0131', 'i').Replace('ё', 'е').Replace('’', '\'').Replace('‘', '\'').Replace('ʼ', '\'').Replace('`', '\'');

    /// <summary>Query words for <see cref="Matches"/>.</summary>
    public static string[] Words(string query) => Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The text has all words, whole or in part.</summary>
    public static bool Matches(string text, string[] words)
    {
        var t = Fold(text);
        return words.All(t.Contains);
    }

    public static bool Contains(string text, string part) => Fold(text).Contains(Fold(part), StringComparison.Ordinal);

    public static bool StartsWith(string text, string start) => Fold(text).StartsWith(Fold(start), StringComparison.Ordinal);
}
