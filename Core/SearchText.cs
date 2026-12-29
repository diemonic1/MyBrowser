namespace MyBrowser;

/// <summary>Search in interface text: case, "ё" and the kind of apostrophe do not matter: texts use the typographic one (’), while the keyboard types the straight one (').</summary>
public static class SearchText
{
    public static string Fold(string s) => s.ToLowerInvariant().Replace('ё', 'е').Replace('’', '\'').Replace('‘', '\'').Replace('ʼ', '\'').Replace('`', '\'');

    /// <summary>Query words for <see cref="Matches"/>.</summary>
    public static string[] Words(string query) => Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The text has all words, whole or in part.</summary>
    public static bool Matches(string text, string[] words)
    {
        var t = Fold(text);
        return words.All(t.Contains);
    }
}
