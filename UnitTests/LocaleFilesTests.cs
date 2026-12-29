using System.Text.RegularExpressions;

namespace MyBrowser.UnitTests;

/// <summary>
/// Код и русский файл переводов соответствуют друг другу (docs/LOCALIZATION.md). Проверяется только язык, на котором программа пишется:
/// неполный или устаревший перевод на другой язык сборку не останавливает.
/// </summary>
public class LocaleFilesTests
{
    private static readonly JsonObject Russian = JsonNode.Parse(File.ReadAllText(Path.Combine(CodeTexts.Root, "Locales", "ru.json")))!.AsObject();
    private static readonly HashSet<string> Keys = Russian.Select(p => p.Key).Where(k => !k.StartsWith('@')).ToHashSet();

    /// <summary>Ключи, которые собираются на ходу: начала из комментариев «l10n-keys: начало.*».</summary>
    private static readonly List<string> Prefixes = CodeTexts.Sources().Concat(CodeTexts.Scripts())
        .SelectMany(f => Regex.Matches(f.Text, @"l10n-keys:([^\r\n]*)")).SelectMany(m => Regex.Matches(m.Groups[1].Value, @"([a-z0-9_.]+\.)\*")).Select(m => m.Groups[1].Value).ToList();

    private static readonly Regex ScriptKey = new(@"\b(?:T|parts)\([""']([a-z0-9_]+\.[a-z0-9_.]*[a-z0-9_])[""']|""@([a-z0-9_.]+)""|@\{([a-z0-9_.]+\.[a-z0-9_.]+)\}", RegexOptions.Compiled);

    private static List<CodeTexts.Literal> AllLiterals() => CodeTexts.Sources().SelectMany(f => CodeTexts.Literals(f.Name, f.Text)).ToList();

    private static IEnumerable<string> ScriptKeys(string file, string text) =>
        ScriptKey.Matches(CodeTexts.NoComments(text)).Select(m => m.Groups.Values.Skip(1).First(g => g.Success).Value)
            .Select(k => file.EndsWith("error-page.js") ? "error_page." + k : k);

    [Fact]
    public void Каждый_ключ_из_кода_есть_в_русском_файле()
    {
        var used = AllLiterals().Where(l => Regex.IsMatch(l.Before, @"\bL\.(T|Split)\(\s*$")).Where(l => !Prefixes.Contains(l.Text)).Select(l => (Key: l.Text, l.File))
            .Concat(CodeTexts.Scripts().SelectMany(f => ScriptKeys(f.Name, f.Text).Select(k => (Key: k, File: f.Name)))).ToList();
        Assert.True(used.Count > 1500);
        Assert.Empty(used.Where(u => !Keys.Contains(u.Key)).Select(u => $"{u.File}: {u.Key}").Distinct());
    }

    [Fact]
    public void Ключ_из_переменной_описан_комментарием()
    {
        var wrong = CodeTexts.Sources().Where(f => Regex.IsMatch(f.Text, @"\bL\.T\((?!\s*"")") && !f.Text.Contains("l10n-keys:")).Select(f => f.Name);
        Assert.Empty(wrong);
        Assert.All(Prefixes, p => Assert.Contains(Keys, k => k.StartsWith(p, StringComparison.Ordinal)));
    }

    [Fact]
    public void Лишних_ключей_нет()
    {
        var used = AllLiterals().Select(l => l.Text).Concat(CodeTexts.Scripts().SelectMany(f => ScriptKeys(f.Name, f.Text))).ToHashSet();
        Assert.Empty(Keys.Where(k => !used.Contains(k) && !Prefixes.Any(p => k.StartsWith(p, StringComparison.Ordinal))));
    }

    [Fact]
    public void Русский_файл_записан_по_правилам()
    {
        var text = File.ReadAllText(Path.Combine(CodeTexts.Root, "Locales", "ru.json"));
        Assert.Equal("Русский", Russian["@language"]!.ToString());
        Assert.NotEqual(0xEF, File.ReadAllBytes(Path.Combine(CodeTexts.Root, "Locales", "ru.json"))[0]);
        Assert.DoesNotContain("\\u04", text);
        var written = Regex.Matches(text, @"^  ""([^""]+)"": ", RegexOptions.Multiline).Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(Russian.Count, written.Count); // по ключу на строку, без повторов
        Assert.Empty(Keys.Where(k => !Regex.IsMatch(k, @"^[a-z0-9_]+(\.[a-z0-9_]+)+$")));
        foreach (var (key, value) in Russian)
            if (value is JsonObject forms) Assert.True(new[] { "one", "few", "many", "other" }.All(c => forms[c]?.ToString().Length > 0), key + ": нужны one, few, many, other");
            else Assert.True(value?.GetValueKind() == JsonValueKind.String && value.ToString().Length > 0, key);
    }

    [Fact]
    public void Пояснения_для_переводчиков_относятся_к_настоящим_ключам()
    {
        var notes = JsonNode.Parse(File.ReadAllText(Path.Combine(CodeTexts.Root, "Locales", "notes.json")))!.AsObject();
        Assert.Empty(notes.Select(n => n.Key).Where(k => !Keys.Contains(k) && !(k.EndsWith(".*") && Keys.Any(x => x.StartsWith(k[..^1], StringComparison.Ordinal)))));
    }

    // ───────────────────────────── русский текст в коде ─────────────────────────────

    /// <summary>Записи для разработчика: журнал ошибок, хронология запуска, имена потоков — интерфейс их не показывает.</summary>
    private static readonly Regex ForDeveloper = new(
        @"\b(OpenTrace\.\w+|PrivateJournal\.\w+|Trace\w*|LogOnce|Doubt)\(|Journal\.\w+\(|Checkpoint\?\.Invoke\(|new Thread\(", RegexOptions.Compiled);

    /// <summary>Что в коде остаётся по-русски: файл, часть строки («» — любая в этом файле), почему.</summary>
    private static readonly (string File, string Part, string Why)[] Allowed =
    [
        ("LaunchOptions.cs", "основной", "слово в аргументе запуска: «--monitor основной»"),
        ("ServiceList.cs", "", "как люди набирают названия сервисов — слова для поиска"),
        ("Core/KeyboardLayout.cs", "", "буквы русской раскладки"),
        ("Assets/tablo/tablo.js", "a-zа-яё", "шаблон адреса сайта"),
        ("Assets/tablo/tablo.js", "М.ВИДЕО", "логотип магазина"),
        ("Core/Bookmarks.cs", "Яндекс Браузер", "метка источника у сохранённых закладок"),
        ("MainWindow.Bookmarks.cs", "файл ", "то же: закладки из файла"),
        ("Core/Sync/SyncJournal.cs", "", "названия видов в журналах, записанных до появления переводов"),
        ("Core/MainName.cs", "Основной", "слова, с которыми создавали основной профиль: часть протокола синхронизации; на экран — profiles.default_name"),
        ("Core/Extensions/ExtensionListFile.cs", "ключено", "слова в файле списка расширений"),
        ("Core/ErrorReports.cs", "<", "чем заменяется личное в отчёте для разработчика; от языка не зависит — отчёты складываются вместе"),
        ("AudioSessions.cs", "Синхронизация громкости", "журнал ошибок"),
        ("EngineHost.cs", "Браузерный движок завершился", "журнал ошибок"),
        ("EngineWindows.cs", "", "журнал ошибок"),
        ("MainWindow.Frame.cs", "", "хронология цвета рамки (отладка)"),
        ("MainWindow.xaml.cs", "не пишется", "то же: длина заголовка окна"),
        ("MainWindow.xaml.cs", " зн.", "то же: длина заголовка окна"),
        ("Core/WorkFolder.cs", "подробности скрыты", "журнал ошибок"),
        ("Core/ProfileVault.cs", "прочее", "хронология: что лежит в папке профиля"),
        ("Core/ProfileVault.cs", " ф. ", "хронология: что лежит в папке профиля"),
        ("Core/ProfileVault.cs", "Распаковка профиля", "имя потока"),
        ("WheelGlide.cs", "Прокрутка", "имя потока"),
        ("Core/Sync/S3Client.cs", "", "подробности ответа хранилища для журнала ошибок; человеку — sync.errors.*"),
        ("Native.cs", "служебное", "невидимое окно"),
        ("NextStore.cs", "", "отметка о переносе данных из WPF-версии"),
        ("CopyBuffer.cs", "", "исключение: человеку сообщает тот, кто копирует"),
        ("DialogHost.cs", "У кнопки нет надписи", "ошибка в коде программы"),
        ("Core/PageStore.cs", "У инкогнито свой", "ошибка в коде программы"),
        ("OtherProfiles.cs", "открывают только расшифрованным", "ошибка в коде программы"),
        ("Core/Extensions/ExtensionPackage.cs", "Нет встроенного файла", "ошибка сборки программы"),
        ("Core/PageShot.cs", "", "исключение: человеку — screenshot.failed_*"),
        ("PageTranslation.cs", "Скрипт перевода", "исключение: человеку — translate.failed_tip"),
        ("Core/Translation/PageTranslator.cs", "Переводчик вернул", "исключение: человеку — translate.failed_tip"),
        ("ExtensionRuntime.cs", "", "ответы расширениям на их вызовы (chrome.runtime.lastError)"),
        ("MainWindow.Extensions.cs", "Нет открытой страницы", "то же"),
        ("Core/Extensions/Bridge/bridge.js", "", "то же"),
        ("NotifyScripts.cs", "[KkКк]", "шаблон: «1,2К» непрочитанных на странице"),
        ("Core/Extensions/Bridge/shim.js", "", "то же"),
        ("Assets/video-window.js", "report('", "журнал ошибок"),
        ("Assets/video-window.js", "var t = 'видео ", "журнал ошибок: состояние видео и окна"),
        ("Assets/video-window.js", "' элементов '", "то же"),
        ("Assets/video-window.js", "'недоступно: '", "то же"),
        ("Assets/video-window.js", "why = 'window.open вернул null'", "журнал ошибок: почему видео не вынесено"),
    ];

    [Fact]
    public void Русского_текста_в_коде_нет()
    {
        var russian = new Regex("[А-Яа-яЁё]");
        var used = new HashSet<int>();
        var wrong = new List<string>();
        void Check(string file, int line, string text)
        {
            var at = Array.FindIndex(Allowed, a => a.File == file && text.Contains(a.Part, StringComparison.Ordinal));
            if (at >= 0) used.Add(at);
            else wrong.Add($"{file}:{line}: {(text.Length > 120 ? text[..120] + "…" : text)}");
        }
        foreach (var l in AllLiterals())
        {
            var text = l.Text.Contains('\n') ? CodeTexts.NoComments(l.Text) : l.Text; // в скриптах бывают комментарии
            if (russian.IsMatch(text) && !ForDeveloper.IsMatch(l.Before)) Check(l.File, l.Line, text);
        }
        foreach (var (file, script) in CodeTexts.Scripts())
        {
            var lines = CodeTexts.NoComments(script).Split('\n');
            for (var i = 0; i < lines.Length; i++) if (russian.IsMatch(lines[i])) Check(file, i + 1, lines[i].Trim());
        }
        Assert.True(wrong.Count == 0, "Тексты для человека — только в Locales/ru.json, в коде — ключ (docs/LOCALIZATION.md):\n" + string.Join('\n', wrong));
        Assert.Empty(Allowed.Where((_, i) => !used.Contains(i)).Select(a => a.File + ": " + a.Part)); // разрешение больше не нужно
    }
}
