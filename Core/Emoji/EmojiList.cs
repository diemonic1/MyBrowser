namespace MyBrowser;

/// <summary>
/// System emoji (Segoe UI Emoji font) for tab reactions: sections, search by Russian and English words, "recent first" order.
/// The list is <c>Locales/emoji/ru.txt</c>, another interface language may have its own file next to it: "# Section", then lines "emoji, tab, words". There are no country flags: Windows draws letters instead.
/// </summary>
public static class EmojiList
{
    public sealed record Entry(string Text, string[] Words);
    public sealed record Section(string Title, IReadOnlyList<Entry> Items);

    /// <summary>What to show in the tab menu while the user has not picked any yet (and to pad with while there are few).</summary>
    private static readonly string[] Defaults =
        ["👍", "❤️", "😀", "🔥", "😂", "⭐", "✅", "👀", "🤔", "🎉", "😍", "😎", "😢", "😡", "⚠️", "📌", "💡", "👎"];

    /// <summary>How many recent ones to remember.</summary>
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

    /// <summary>Menu row: the recently picked ones (newer to the left), then the standard ones.</summary>
    public static List<string> Quick(IEnumerable<string> recent, int count) => recent.Concat(Defaults).Distinct().Take(count).ToList();

    /// <summary>An emoji was picked: it becomes the first, the rest shift right.</summary>
    public static void Use(List<string> recent, string emoji)
    {
        recent.Remove(emoji);
        recent.Insert(0, emoji);
        if (recent.Count > MaxRecent) recent.RemoveRange(MaxRecent, recent.Count - MaxRecent);
    }

    /// <summary>
    /// Search: each query word is the start of some emoji word; a whole word ranks higher. Nothing found:
    /// the same as if it had been typed in another keyboard layout.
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
            .OrderByDescending(e => words.Count(w => e.Words.Contains(w))) // list order is kept among equals
            .Select(e => e.Text).ToList();
    }
}
