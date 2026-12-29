namespace MyBrowser;

/// <summary>
/// Text typed in the wrong keyboard layout, read as if the keys had been pressed in the other one.
/// The keys are the standard Russian (JCUKEN) and English (QWERTY) ones. The result is in lower case.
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

    /// <summary>What was typed in the English layout, as if typed in the Russian one.</summary>
    public static string ToRussian(string text) => Convert(text, EnToRu);

    /// <summary>What was typed in the Russian layout, as if typed in the English one.</summary>
    public static string ToEnglish(string text) => Convert(text, RuToEn);

    private static string Convert(string text, Dictionary<char, char> map)
    {
        var chars = text.ToLowerInvariant().ToCharArray();
        for (var i = 0; i < chars.Length; i++)
            if (map.TryGetValue(chars[i], out var c)) chars[i] = c;
        return new string(chars);
    }
}
