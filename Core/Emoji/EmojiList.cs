namespace MyBrowser;

/// <summary>
/// Смайлики системы (шрифт Segoe UI Emoji) для реакций на вкладках: разделы, поиск по русским и английским словам, порядок «последние — первыми».
/// Список — <c>Locales/emoji/ru.txt</c>, у другого языка интерфейса может быть свой файл рядом: «# Раздел», затем строки «смайлик, табуляция, слова». Флагов стран нет: Windows рисует вместо них буквы.
/// </summary>
public static class EmojiList
{
    public sealed record Entry(string Text, string[] Words);
    public sealed record Section(string Title, IReadOnlyList<Entry> Items);

    /// <summary>Что показывать в меню вкладки, пока своих ещё не выбирали (и чем дополнять, пока их мало).</summary>
    private static readonly string[] Defaults =
        ["👍", "❤️", "😀", "🔥", "😂", "⭐", "✅", "👀", "🤔", "🎉", "😍", "😎", "😢", "😡", "⚠️", "📌", "💡", "👎"];

    /// <summary>Сколько последних помнить.</summary>
    public const int MaxRecent = 36;

    private static readonly Lazy<List<Section>> Loaded = new(Load);
    public static IReadOnlyList<Section> Sections => Loaded.Value;

    private static List<Section> Load()
    {
        var sections = new List<Section>();
        if (L.FileFor("emoji", ".txt") is not { } file) return sections;
        using var reader = new StreamReader(file);
        List<Entry> items = [];
        while (reader.ReadLine() is { } line)
        {
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                items = [];
                sections.Add(new Section(line[2..], items));
            }
            else if (line.IndexOf('\t') is > 0 and var tab)
                items.Add(new Entry(line[..tab], line[(tab + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries)));
        }
        return sections;
    }

    /// <summary>Строка меню: последние выбранные (новые левее), затем стандартные.</summary>
    public static List<string> Quick(IEnumerable<string> recent, int count) => recent.Concat(Defaults).Distinct().Take(count).ToList();

    /// <summary>Смайлик выбрали: он становится первым, остальные сдвигаются вправо.</summary>
    public static void Use(List<string> recent, string emoji)
    {
        recent.Remove(emoji);
        recent.Insert(0, emoji);
        if (recent.Count > MaxRecent) recent.RemoveRange(MaxRecent, recent.Count - MaxRecent);
    }

    /// <summary>
    /// Поиск: каждое слово запроса — начало какого-нибудь слова смайлика; слово целиком — выше. Ничего не нашлось —
    /// то же, как если бы набирали в другой раскладке.
    /// </summary>
    public static List<string> Search(string query)
    {
        var found = Find(query);
        if (found.Count == 0) found = Find(KeyboardLayout.ToRussian(query));
        if (found.Count == 0) found = Find(KeyboardLayout.ToEnglish(query));
        return found;
    }

    private static List<string> Find(string query)
    {
        var text = query.Trim();
        var words = text.ToLowerInvariant().Replace('ё', 'е').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return [];
        return Sections.SelectMany(s => s.Items)
            .Where(e => e.Text == text || words.All(w => e.Words.Any(x => x.StartsWith(w, StringComparison.Ordinal))))
            .OrderByDescending(e => words.Count(w => e.Words.Contains(w))) // порядок списка внутри равных сохраняется
            .Select(e => e.Text).ToList();
    }
}
