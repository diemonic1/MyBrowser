using System.Text.RegularExpressions;

namespace MyBrowser.UnitTests;

/// <summary>
/// Code and the Russian translation file match each other (docs/LOCALIZATION.md). Only the language the program is written in is checked:
/// an incomplete or outdated translation into another language does not stop the build.
/// </summary>
public class LocaleFilesTests
{
    private static readonly JsonObject Russian = JsonNode.Parse(File.ReadAllText(Path.Combine(CodeTexts.Root, "src", "Locales", "ru.json")))!.AsObject();
    private static readonly HashSet<string> Keys = Russian.Select(p => p.Key).Where(k => !k.StartsWith('@')).ToHashSet();

    /// <summary>Keys built on the fly: prefixes from the "l10n-keys: prefix.*" comments.</summary>
    private static readonly List<string> Prefixes = CodeTexts.Sources().Concat(CodeTexts.Scripts())
        .SelectMany(f => Regex.Matches(f.Text, @"l10n-keys:([^\r\n]*)")).SelectMany(m => Regex.Matches(m.Groups[1].Value, @"([a-z0-9_.]+\.)\*")).Select(m => m.Groups[1].Value).ToList();

    private static readonly Regex ScriptKey = new(@"\b(?:T|parts)\([""']([a-z0-9_]+\.[a-z0-9_.]*[a-z0-9_])[""']|""@([a-z0-9_.]+)""|@\{([a-z0-9_.]+\.[a-z0-9_.]+)\}", RegexOptions.Compiled);

    private static List<CodeTexts.Literal> AllLiterals() => CodeTexts.Sources().SelectMany(f => CodeTexts.Literals(f.Name, f.Text)).ToList();

    private static IEnumerable<string> ScriptKeys(string file, string text) =>
        ScriptKey.Matches(CodeTexts.NoComments(text)).Select(m => m.Groups.Values.Skip(1).First(g => g.Success).Value)
            .Select(k => file.EndsWith("error-page.js") ? "error_page." + k : k);

    [Fact]
    public void Every_key_from_the_code_is_in_the_Russian_file()
    {
        var used = AllLiterals().Where(l => Regex.IsMatch(l.Before, @"\bL\.(T|Split)\(\s*$")).Where(l => !Prefixes.Contains(l.Text)).Select(l => (Key: l.Text, l.File))
            .Concat(CodeTexts.Scripts().SelectMany(f => ScriptKeys(f.Name, f.Text).Select(k => (Key: k, File: f.Name)))).ToList();
        Assert.True(used.Count > 1500);
        Assert.Empty(used.Where(u => !Keys.Contains(u.Key)).Select(u => $"{u.File}: {u.Key}").Distinct());
    }

    [Fact]
    public void Key_from_a_variable_is_described_by_a_comment()
    {
        var wrong = CodeTexts.Sources().Where(f => Regex.IsMatch(f.Text, @"\bL\.T\((?!\s*"")") && !f.Text.Contains("l10n-keys:")).Select(f => f.Name);
        Assert.Empty(wrong);
        Assert.All(Prefixes, p => Assert.Contains(Keys, k => k.StartsWith(p, StringComparison.Ordinal)));
    }

    [Fact]
    public void There_are_no_extra_keys()
    {
        var used = AllLiterals().Select(l => l.Text).Concat(CodeTexts.Scripts().SelectMany(f => ScriptKeys(f.Name, f.Text))).ToHashSet();
        Assert.Empty(Keys.Where(k => !used.Contains(k) && !Prefixes.Any(p => k.StartsWith(p, StringComparison.Ordinal))));
    }

    [Fact]
    public void Russian_file_is_written_by_the_rules()
    {
        var text = File.ReadAllText(Path.Combine(CodeTexts.Root, "src", "Locales", "ru.json"));
        Assert.Equal("Русский", Russian["@language"]!.ToString());
        Assert.NotEqual(0xEF, File.ReadAllBytes(Path.Combine(CodeTexts.Root, "src", "Locales", "ru.json"))[0]);
        Assert.DoesNotContain("\\u04", text);
        var written = Regex.Matches(text, @"^  ""([^""]+)"": ", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(Russian.Count, written.Count); // one key per line, no repeats
        Assert.Empty(Keys.Where(k => !Regex.IsMatch(k, @"^[a-z0-9_]+(\.[a-z0-9_]+)+$")));
        foreach (var (key, value) in Russian)
            if (value is JsonObject forms) Assert.True(new[] { "one", "few", "many", "other" }.All(c => forms[c]?.ToString().Length > 0), key + ": one, few, many, other are required");
            else Assert.True(value?.GetValueKind() == JsonValueKind.String && value.ToString().Length > 0, key);
    }

    [Fact]
    public void Notes_for_translators_refer_to_real_keys()
    {
        var notes = JsonNode.Parse(File.ReadAllText(Path.Combine(CodeTexts.Root, "src", "Locales", "notes.json")))!.AsObject();
        Assert.Empty(notes.Select(n => n.Key).Where(k => !Keys.Contains(k) && !(k.EndsWith(".*") && Keys.Any(x => x.StartsWith(k[..^1], StringComparison.Ordinal)))));
    }

    // ───────────────────────────── English only (AGENTS.md) ─────────────────────────────

    /// <summary>
    /// Russian that stays in the program: data, never text. File, part of the line ("" is any string of the file, but not its comments), why.
    /// Not for log lines, errors and comments: those are written in English.
    /// </summary>
    private static readonly (string File, string Part, string Why)[] Allowed =
    [
        ("src/System/LaunchOptions.cs", "основной", "a word in the launch argument: --monitor основной"),
        ("src/StartPage/ServiceList.cs", "", "how people type the names of services: words for the search"),
        ("src/Core/KeyboardLayout.cs", "", "letters of the Russian keyboard layout"),
        ("src/Core/SearchText.cs", "ё", "the search does not tell these two letters apart"),
        ("src/Assets/tablo/tablo.js", "a-zа-яё", "pattern of a site address"),
        ("src/Assets/tablo/tablo.js", "М.ВИДЕО", "the logo of a shop"),
        ("src/Core/Bookmarks.cs", "Яндекс Браузер", "source label in saved bookmarks"),
        ("src/MainWindow/MainWindow.Bookmarks.cs", "файл ", "the same: bookmarks from a file"),
        ("src/Core/Sync/SyncJournal.cs", "", "names of kinds in journals written before the translations appeared"),
        ("src/Core/MainName.cs", "Основной", "words the main profile was created with: a part of the sync protocol; on the screen it is profiles.default_name"),
        ("src/Core/Extensions/ExtensionListFile.cs", "ключено", "words in the extension list file"),
        ("src/Core/Translation/PageLanguage.cs", "", "letters only Belarusian and Ukrainian have"),
        ("src/Notifications/NotifyScripts.cs", "[KkКк]", "pattern: \"1,2К\" unread on a page"),
    ];

    [Fact]
    public void Everything_but_the_translation_files_is_in_English()
    {
        var russian = new Regex(@"\p{IsCyrillic}");
        var used = new HashSet<int>();
        var wrong = new List<string>();
        foreach (var (file, text) in CodeTexts.AllFiles())
        {
            if (!russian.IsMatch(text)) continue;
            var lines = text.Split('\n');
            var outside = CodeTexts.NoStrings(text).Split('\n');
            var test = file.StartsWith("tests/"); // samples in tests may be in any language
            for (var i = 0; i < lines.Length; i++)
            {
                if (!russian.IsMatch(lines[i])) continue;
                var inString = !russian.IsMatch(outside[i]);
                if (test && inString) continue;
                var at = Array.FindIndex(Allowed, a => a.File == file && (a.Part.Length == 0 ? inString : lines[i].Contains(a.Part, StringComparison.Ordinal)));
                if (at >= 0) used.Add(at);
                else wrong.Add($"{file}:{i + 1}: {lines[i].Trim()}");
            }
        }
        Assert.True(wrong.Count == 0, "Code, comments, names, logs and errors are in English only; texts for people go to src/Locales/ru.json (AGENTS.md):\n" + string.Join('\n', wrong));
        Assert.Empty(Allowed.Where((_, i) => !used.Contains(i)).Select(a => a.File + ": " + a.Part)); // the permission is not needed any more
    }
}
