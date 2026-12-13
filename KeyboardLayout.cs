namespace MyBrowser;

/// <summary>
/// Текст, набранный не в той раскладке: «ghbdtn» → «привет», «куьфлу» → «remake».
/// Клавиши — стандартные русская (ЙЦУКЕН) и английская (QWERTY). Результат в нижнем регистре.
/// </summary>
public static class KeyboardLayout
{
    private const string En = "`qwertyuiop[]asdfghjkl;'zxcvbnm,./~{}:\"<>?";
    private const string Ru = "ёйцукенгшщзхъфывапролджэячсмитьбю.ёхъжэбю,";

    private static readonly Dictionary<char, char> EnToRu = Build(En, Ru);
    private static readonly Dictionary<char, char> RuToEn = Build(Ru, En);

    private static Dictionary<char, char> Build(string from, string to)
    {
        var map = new Dictionary<char, char>();
        for (var i = 0; i < from.Length; i++) map.TryAdd(from[i], to[i]);
        return map;
    }

    /// <summary>Набранное в английской раскладке — как если бы набрали в русской.</summary>
    public static string ToRussian(string text) => Convert(text, EnToRu);

    /// <summary>Набранное в русской раскладке — как если бы набрали в английской.</summary>
    public static string ToEnglish(string text) => Convert(text, RuToEn);

    private static string Convert(string text, Dictionary<char, char> map)
    {
        var chars = text.ToLowerInvariant().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (map.TryGetValue(chars[i], out var c)) chars[i] = c;
        return new string(chars);
    }
}
