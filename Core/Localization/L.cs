using System.Collections.Concurrent;
using System.Globalization;
using System.IO;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Text.Unicode;

namespace MyBrowser;

/// <summary>
/// Тексты интерфейса. Лежат в файлах <c>Locales/&lt;код языка&gt;.json</c> рядом с программой; в коде — только ключи: <c>L.T("tabs.new_tab")</c>.
/// Чего нет в выбранном языке, берётся из английского, затем из русского, затем показывается сам ключ. Новый язык — новый файл, без правок кода.
/// Правила и порядок работы — docs/LOCALIZATION.md.
///
/// Язык читается сам при первом обращении (поэтому тексты можно держать и в static readonly полях) и до перезапуска программы не меняется.
/// </summary>
public static partial class L
{
    /// <summary>«Как в системе» — значение настройки, пока язык не выбрали.</summary>
    public const string Auto = "auto";

    /// <summary>Один язык, прочитанный с диска.</summary>
    private sealed record Texts(string Code, Dictionary<string, Entry> Items);

    /// <summary>Перевод: просто текст или формы для чисел.</summary>
    private readonly record struct Entry(string? Text, Dictionary<string, string>? Forms);

    private sealed class State(string folder, string code, IReadOnlyList<string> available, CultureInfo culture)
    {
        public readonly string Folder = folder, Code = code;
        public readonly IReadOnlyList<string> Available = available;
        public readonly CultureInfo Culture = culture;
        /// <summary>По очереди: выбранный, английский, русский. Запасные читаются, только когда понадобились.</summary>
        public readonly Lazy<Texts>[] Chain = new[] { code, Languages.Default, Languages.Source }
            .Select(c => Languages.Find(available, c)).OfType<string>().Distinct()
            .Select(c => new Lazy<Texts>(() => Read(folder, c))).ToArray();
    }

    private static Lazy<State> _state = new(() => Load(Path.Combine(AppContext.BaseDirectory, "Locales"), Setting, SystemLanguages()));

    /// <summary>Код языка, на котором сейчас интерфейс.</summary>
    public static string Code => _state.Value.Code;

    /// <summary>Язык интерфейса для запросов к внешним сервисам: «ru», «pt», «zh-CN».</summary>
    public static string Web => Languages.Web(Code);

    /// <summary>Даты и числа — по языку интерфейса. Совпадает с языком системы — берутся её настройки, вместе с тем, что в них поменял человек.</summary>
    public static CultureInfo Culture => _state.Value.Culture;

    // ───────────────────────────── выбор языка ─────────────────────────────

    /// <summary>
    /// Выбор хранится отдельным файлом, а не в config.json: он нужен раньше настроек (сообщение, что они не прочитались) и относится только
    /// к этому устройству — в синхронизацию не попадает.
    /// </summary>
    private static string SettingPath => Path.Combine(Store.Dir, "language.txt");

    /// <summary>Что выбрано в настройках: <see cref="Auto"/> или код языка (файла которого может уже и не быть — тогда работает как «авто»).</summary>
    public static string Setting
    {
        get
        {
            try { return File.Exists(SettingPath) && File.ReadAllText(SettingPath).Trim() is { Length: > 0 } s ? s : Auto; }
            catch (Exception ex) { Journal.Log(ex); return Auto; }
        }
        set
        {
            Directory.CreateDirectory(Store.Dir);
            File.WriteAllText(SettingPath, value);
        }
    }

    /// <summary>Какой язык даст это значение настройки: код для сравнения с <see cref="Code"/>.</summary>
    public static string Resolve(string setting) => Choose(setting, SystemLanguages(), _state.Value.Available);

    /// <summary>Языки, для которых есть файл: код и собственное название. По алфавиту названий.</summary>
    public static IReadOnlyList<(string Code, string Name)> All()
    {
        var state = _state.Value;
        return Scan(state.Folder).Select(code => (code, Name: NameOf(state.Folder, code)))
            .Where(x => x.Name != null).Select(x => (x.code, x.Name!)).OrderBy(x => x.Item2, StringComparer.InvariantCultureIgnoreCase).ToList();
    }

    private static string? NameOf(string folder, string code)
    {
        var texts = Read(folder, code);
        if (texts.Items.TryGetValue("@language", out var own) && !string.IsNullOrWhiteSpace(own.Text)) return own.Text;
        if (texts.Items.Count == 0) return null; // файл не читается
        try { return CultureInfo.GetCultureInfo(code).NativeName; } catch (CultureNotFoundException) { return code; }
    }

    /// <summary>Языки системы по порядку предпочтения: язык самой Windows, затем список из её параметров.</summary>
    private static IEnumerable<string> SystemLanguages()
    {
        yield return CultureInfo.CurrentUICulture.Name;
        IReadOnlyList<string> rest = [];
        try { rest = Windows.System.UserProfile.GlobalizationPreferences.Languages; }
        catch (Exception ex) { Journal.Log(ex); }
        foreach (var tag in rest) yield return tag;
    }

    /// <summary>Вызвать в начале программы: числа и даты во всех потоках — по языку интерфейса.</summary>
    public static void Start()
    {
        if (Culture.Equals(CultureInfo.CurrentCulture)) return;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = Culture;
    }

    /// <summary>Только для тестов: язык и папка заданы явно.</summary>
    internal static void Use(string setting, string? folder = null, params string[] system)
    {
        var state = Load(folder ?? Path.Combine(AppContext.BaseDirectory, "Locales"), setting, system);
        _state = new(() => state);
    }

    private static string Choose(string setting, IEnumerable<string> system, IReadOnlyList<string> available) =>
        (setting == Auto ? null : Languages.Find(available, setting))
        ?? Languages.Match(system, available)
        ?? Languages.Find(available, Languages.Default) ?? Languages.Source;

    // ───────────────────────────── файлы ─────────────────────────────

    private static State Load(string folder, string setting, IEnumerable<string> system)
    {
        var available = Scan(folder);
        var code = Choose(setting, system, available);
        return new State(folder, code, available, CultureOf(code));
    }

    private static List<string> Scan(string folder)
    {
        try { return Directory.GetFiles(folder, "*.json").Select(f => Path.GetFileNameWithoutExtension(f)!).Where(Languages.IsCode).Order(StringComparer.Ordinal).ToList(); }
        catch (Exception ex) { Journal.Log(ex); return []; }
    }

    private static CultureInfo CultureOf(string code)
    {
        if (Languages.Base(CultureInfo.CurrentCulture.Name) == Languages.Base(code)) return CultureInfo.CurrentCulture;
        try { return CultureInfo.CreateSpecificCulture(code); } catch (CultureNotFoundException) { return CultureInfo.CurrentCulture; }
    }

    /// <summary>Файл языка. Не читается или испорчен — запись в журнал и пустой язык; строка с непонятным значением пропускается.</summary>
    private static Texts Read(string folder, string code)
    {
        var items = new Dictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, code + ".json")), // ReadAllText сам снимает BOM
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var wrong = new List<string>();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) items[p.Name] = new(p.Value.GetString(), null);
                else if (Forms(p.Value) is { Count: > 0 } forms) items[p.Name] = new(null, forms);
                else wrong.Add(p.Name);
            }
            if (wrong.Count > 0) Journal.Log(new InvalidDataException($"Locales/{code}.json: пропущены строки не того вида: {string.Join(", ", wrong)}"));
        }
        catch (Exception ex)
        {
            Journal.Log(new InvalidDataException($"Locales/{code}.json не прочитан: {ex.Message}"));
            items.Clear();
        }
        return new Texts(code, items);
    }

    private static Dictionary<string, string>? Forms(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return null;
        var forms = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in value.EnumerateObject())
            if (f.Value.ValueKind == JsonValueKind.String) forms[f.Name] = f.Value.GetString()!;
        return forms;
    }

    private static bool Lookup(string key, out Entry entry, out string language)
    {
        foreach (var texts in _state.Value.Chain)
            if (texts.Value.Items.TryGetValue(key, out entry))
            {
                language = texts.Value.Code;
                return true;
            }
        (entry, language) = (default, "");
        return false;
    }

    // ───────────────────────────── тексты ─────────────────────────────

    /// <summary>Ключи, которых нет ни в одном файле: в журнал — по разу.</summary>
    private static readonly ConcurrentDictionary<string, bool> Missing = new();

    /// <summary>
    /// Текст по ключу. Значения подставляются по именам: <c>L.T("tabs.closed", ("title", tab.Title))</c>. Если у ключа формы для чисел,
    /// форму выбирает целое число <c>count</c>.
    /// </summary>
    public static string T(string key, params (string Name, object? Value)[] args)
    {
        if (!Lookup(key, out var entry, out var language))
        {
            if (Missing.TryAdd(key, true)) Journal.Log(new KeyNotFoundException("Нет текста с ключом " + key));
            return key;
        }
        return Fill(entry.Text ?? Form(entry.Forms!, language, args), args);
    }

    /// <summary>Текст, внутри которого стоит элемент интерфейса (ссылка, выделенное имя): части до и после места <paramref name="name"/>.</summary>
    public static (string Before, string After) Split(string key, string name)
    {
        var text = T(key);
        var mark = "{" + name + "}";
        var at = text.IndexOf(mark, StringComparison.Ordinal);
        return at < 0 ? (text, "") : (text[..at], text[(at + mark.Length)..]);
    }

    /// <summary>Название в кавычках, принятых в языке: для перечислений «Дом», «Работа».</summary>
    public static string Quoted(string text) => T("common.quoted", ("text", text));

    private static string Form(Dictionary<string, string> forms, string language, (string Name, object? Value)[] args)
    {
        var category = "other";
        foreach (var (name, value) in args)
            if (name == "count" && (value is Grouped g ? g.Value : value) is (int or long or uint or short or byte) and var number)
                category = PluralRules.Category(language, Convert.ToInt64(number, CultureInfo.InvariantCulture));
        return forms.TryGetValue(category, out var text) || forms.TryGetValue("other", out text) ? text : forms.Values.First();
    }

    /// <summary>Большое число для <c>count</c>: видно с разделителями тысяч, а форму слова выбирает само число.</summary>
    public static object Grouping(long value) => new Grouped(value);

    private readonly record struct Grouped(long Value) : IFormattable
    {
        public string ToString(string? format, IFormatProvider? provider) => Value.ToString("#,0", provider);
    }

    /// <summary>Подстановка за один проход: скобки внутри самих значений (название страницы «{title}») не раскрываются.</summary>
    private static string Fill(string text, (string Name, object? Value)[] args)
    {
        if (args.Length == 0 || !text.Contains('{')) return text;
        var result = new StringBuilder(text.Length + 32);
        for (var i = 0; i < text.Length;)
        {
            var open = text.IndexOf('{', i);
            var close = open < 0 ? -1 : text.IndexOf('}', open);
            if (close < 0) { result.Append(text, i, text.Length - i); break; }
            var name = text.AsSpan(open + 1, close - open - 1);
            var known = -1;
            for (var a = 0; a < args.Length && known < 0; a++) if (name.SequenceEqual(args[a].Name)) known = a;
            if (known < 0)
            {
                result.Append(text, i, open + 1 - i); // чужая скобка — как есть
                i = open + 1;
                continue;
            }
            result.Append(text, i, open - i);
            result.Append(args[known].Value is IFormattable f ? f.ToString(null, Culture) : args[known].Value?.ToString());
            i = close + 1;
        }
        return result.ToString();
    }

    // ───────────────────────────── даты ─────────────────────────────

    /// <summary>
    /// Дата или время по правилам языка интерфейса. <paramref name="russian"/> — вид для русского; у остальных языков — принятый у них
    /// того же содержания (сокращённая дата, время и т. п.).
    /// </summary>
    public static string Date(DateTime value, string russian) => value.ToString(Languages.Base(Code) == "ru" ? russian : russian switch
    {
        "HH:mm" => "t",
        "HH:mm:ss" => "T",
        "dd.MM.yyyy, HH:mm:ss" => "G",
        "d MMMM yyyy, HH:mm" => "f",
        "dd.MM.yyyy" => "d",
        "MMMM yyyy" => "Y",
        "d MMMM, dddd" or "d MMMM yyyy" => "D",
        _ => "g",
    }, Culture);

    /// <summary>
    /// Время 24-часовое. По-русски — всегда, у остальных языков — как в <see cref="Culture"/>, то есть как у <see cref="Date"/>. Для страниц:
    /// движок настроек Windows не знает.
    /// </summary>
    public static bool Is24Hour => Languages.Base(Code) == "ru" || Culture.DateTimeFormat.ShortTimePattern.Contains('H');

    // ───────────────────────────── встроенные страницы и скрипты ─────────────────────────────

    private static readonly JsonSerializerOptions ForPage = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    /// <summary>Строка в кавычках для вставки в скрипт или HTML: кавычки, угловые скобки и переводы строк экранированы.</summary>
    public static string Quote(string text) => JsonSerializer.Serialize(text, ForPage);

    /// <summary>
    /// Тексты для встроенной страницы — все ключи, начинающиеся с <paramref name="prefix"/>, объектом JSON (вставляется и в script, и в HTML).
    /// У ключа с формами для чисел значение — объект с формами и языком <c>@</c>: форму выбирает Intl.PluralRules страницы.
    /// </summary>
    public static string Page(string prefix)
    {
        var all = new JsonObject();
        foreach (var texts in _state.Value.Chain)
            foreach (var (key, entry) in texts.Value.Items)
            {
                if (!key.StartsWith(prefix, StringComparison.Ordinal) || all.ContainsKey(key)) continue;
                if (entry.Text != null) { all[key] = entry.Text; continue; }
                var forms = new JsonObject { ["@"] = texts.Value.Code };
                foreach (var (category, text) in entry.Forms!) forms[category] = text;
                all[key] = forms;
            }
        return all.ToJsonString(ForPage);
    }

    /// <summary>Описание для страницы (panel.js): строки вида <c>"@ключ"</c> становятся текстами.</summary>
    public static string InScript(string script) => ScriptKey().Replace(script, m => Quote(T(m.Groups[1].Value)));

    /// <summary>Разметка встроенной страницы: <c>@{ключ}</c> — текст, <c>@{lang}</c> — язык (с регионом, для дат).</summary>
    public static string InHtml(string html) => HtmlKey().Replace(html, m => WebUtility.HtmlEncode(m.Groups[1].Value == "lang" ? Culture.Name : T(m.Groups[1].Value)));

    [GeneratedRegex("\"@([a-z0-9_.]+)\"")]
    private static partial Regex ScriptKey();

    [GeneratedRegex(@"@\{([a-z0-9_.]+)\}")]
    private static partial Regex HtmlKey();

    /// <summary>Файл, который у каждого языка свой (например, слова для поиска смайликов): в папке Locales по той же очереди языков. null — нет ни одного.</summary>
    public static string? FileFor(string folder, string extension)
    {
        var state = _state.Value;
        return new[] { state.Code, Languages.Default, Languages.Source }.Select(c => Path.Combine(state.Folder, folder, c + extension)).FirstOrDefault(File.Exists);
    }
}
