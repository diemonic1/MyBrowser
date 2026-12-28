namespace MyBrowser;

/// <summary>Поиск по тексту интерфейса: регистр, «ё» и вид апострофа не важны — в текстах он типографский (’), а с клавиатуры набирают прямой (').</summary>
public static class SearchText
{
    public static string Fold(string s) => s.ToLowerInvariant().Replace('ё', 'е').Replace('’', '\'').Replace('‘', '\'').Replace('ʼ', '\'').Replace('`', '\'');

    /// <summary>Слова запроса для <see cref="Matches"/>.</summary>
    public static string[] Words(string query) => Fold(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>В тексте есть все слова, целиком или частью.</summary>
    public static bool Matches(string text, string[] words)
    {
        var t = Fold(text);
        return words.All(t.Contains);
    }
}
