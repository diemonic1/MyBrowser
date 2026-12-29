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
/// Interface texts. They live in <c>Locales/&lt;language code&gt;.json</c> files next to the program; the code holds only keys: <c>L.T("tabs.new_tab")</c>.
/// What the chosen language lacks is taken from English, then from Russian, then the key itself is shown. A new language is a new file, with no code changes.
/// Rules and procedure: docs/LOCALIZATION.md.
///
/// The language is read by itself on first access (so texts may also be held in static readonly fields) and does not change until the program restarts.
/// </summary>
public static partial class L
{
    /// <summary>"Same as system": the setting value while no language has been chosen.</summary>
    public const string Auto = "auto";

    /// <summary>One language read from disk.</summary>
    private sealed record Texts(string Code, Dictionary<string, Entry> Items);

    /// <summary>A translation: plain text or plural forms.</summary>
    private readonly record struct Entry(string? Text, Dictionary<string, string>? Forms);

    private sealed class State(string folder, string code, IReadOnlyList<string> available, CultureInfo culture)
    {
        public readonly string Folder = folder, Code = code;
        public readonly IReadOnlyList<string> Available = available;
        public readonly CultureInfo Culture = culture;
        /// <summary>In order: chosen, English, Russian. Fallbacks are read only when needed.</summary>
        public readonly Lazy<Texts>[] Chain = new[] { code, Languages.Default, Languages.Source }
            .Select(c => Languages.Find(available, c)).OfType<string>().Distinct()
            .Select(c => new Lazy<Texts>(() => Read(folder, c))).ToArray();
    }

    private static Lazy<State> _state = new(() => Load(Path.Combine(AppContext.BaseDirectory, "Locales"), Setting, SystemLanguages()));

    /// <summary>Code of the language the interface is in now.</summary>
    public static string Code => _state.Value.Code;

    /// <summary>Interface language for requests to external services: "ru", "pt", "zh-CN".</summary>
    public static string Web => Languages.Web(Code);

    /// <summary>Dates and numbers follow the interface language. If it matches the system language, the system settings are taken, including what the person changed in them.</summary>
    public static CultureInfo Culture => _state.Value.Culture;

    // ───────────────────────────── language choice ─────────────────────────────

    /// <summary>
    /// The choice is kept in a separate file, not in config.json: it is needed before the settings (the message that they could not be read) and concerns only
    /// this device, so it does not go into sync.
    /// </summary>
    private static string SettingPath => Path.Combine(Store.Dir, "language.txt");

    /// <summary>What is chosen in settings: <see cref="Auto"/> or a language code (whose file may no longer exist, then it works as "auto").</summary>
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

    /// <summary>Which language this setting value will give: a code to compare with <see cref="Code"/>.</summary>
    public static string Resolve(string setting) => Choose(setting, SystemLanguages(), _state.Value.Available);

    /// <summary>Languages that have a file: code and own name. Ordered by name.</summary>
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
        if (texts.Items.Count == 0) return null; // the file cannot be read
        try { return CultureInfo.GetCultureInfo(code).NativeName; } catch (CultureNotFoundException) { return code; }
    }

    /// <summary>System languages in order of preference: the language of Windows itself, then the list from its settings.</summary>
    private static IEnumerable<string> SystemLanguages()
    {
        yield return CultureInfo.CurrentUICulture.Name;
        IReadOnlyList<string> rest = [];
        try { rest = Windows.System.UserProfile.GlobalizationPreferences.Languages; }
        catch (Exception ex) { Journal.Log(ex); }
        foreach (var tag in rest) yield return tag;
    }

    /// <summary>Call at program start: numbers and dates in all threads follow the interface language.</summary>
    public static void Start()
    {
        if (Culture.Equals(CultureInfo.CurrentCulture)) return;
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.CurrentCulture = Culture;
    }

    /// <summary>For tests only: language and folder are set explicitly.</summary>
    internal static void Use(string setting, string? folder = null, params string[] system)
    {
        var state = Load(folder ?? Path.Combine(AppContext.BaseDirectory, "Locales"), setting, system);
        _state = new(() => state);
    }

    private static string Choose(string setting, IEnumerable<string> system, IReadOnlyList<string> available) =>
        (setting == Auto ? null : Languages.Find(available, setting))
        ?? Languages.Match(system, available)
        ?? Languages.Find(available, Languages.Default) ?? Languages.Source;

    // ───────────────────────────── files ─────────────────────────────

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

    /// <summary>A language file. Unreadable or corrupt: a log entry and an empty language; a line with an unintelligible value is skipped.</summary>
    private static Texts Read(string folder, string code)
    {
        var items = new Dictionary<string, Entry>(StringComparer.Ordinal);
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, code + ".json")), // ReadAllText removes the BOM itself
                new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var wrong = new List<string>();
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) items[p.Name] = new(p.Value.GetString(), null);
                else if (Forms(p.Value) is { Count: > 0 } forms) items[p.Name] = new(null, forms);
                else wrong.Add(p.Name);
            }
            if (wrong.Count > 0) Journal.Log(new InvalidDataException($"Locales/{code}.json: entries of the wrong kind were skipped: {string.Join(", ", wrong)}"));
        }
        catch (Exception ex)
        {
            Journal.Log(new InvalidDataException($"Locales/{code}.json could not be read: {ex.Message}"));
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

    // ───────────────────────────── texts ─────────────────────────────

    /// <summary>Keys that are in no file: logged once each.</summary>
    private static readonly ConcurrentDictionary<string, bool> Missing = new();

    /// <summary>
    /// Text by key. Values are substituted by name: <c>L.T("tabs.closed", ("title", tab.Title))</c>. If the key has plural forms,
    /// the form is chosen by the integer <c>count</c>.
    /// </summary>
    public static string T(string key, params (string Name, object? Value)[] args)
    {
        if (!Lookup(key, out var entry, out var language))
        {
            if (Missing.TryAdd(key, true)) Journal.Log(new KeyNotFoundException("No text for key " + key));
            return key;
        }
        return Fill(entry.Text ?? Form(entry.Forms!, language, args), args);
    }

    /// <summary>Text with an interface element inside it (a link, a highlighted name): the parts before and after the <paramref name="name"/> place.</summary>
    public static (string Before, string After) Split(string key, string name)
    {
        var text = T(key);
        var mark = "{" + name + "}";
        var at = text.IndexOf(mark, StringComparison.Ordinal);
        return at < 0 ? (text, "") : (text[..at], text[(at + mark.Length)..]);
    }

    /// <summary>A name in the quotes customary for the language: for enumerations like "Home", "Work".</summary>
    public static string Quoted(string text) => T("common.quoted", ("text", text));

    private static string Form(Dictionary<string, string> forms, string language, (string Name, object? Value)[] args)
    {
        var category = "other";
        foreach (var (name, value) in args)
            if (name == "count" && (value is Grouped g ? g.Value : value) is (int or long or uint or short or byte) and var number)
                category = PluralRules.Category(language, Convert.ToInt64(number, CultureInfo.InvariantCulture));
        return forms.TryGetValue(category, out var text) || forms.TryGetValue("other", out text) ? text : forms.Values.First();
    }

    /// <summary>A large number for <c>count</c>: shown with thousands separators, while the number itself chooses the word form.</summary>
    public static object Grouping(long value) => new Grouped(value);

    private readonly record struct Grouped(long Value) : IFormattable
    {
        public string ToString(string? format, IFormatProvider? provider) => Value.ToString("#,0", provider);
    }

    /// <summary>Substitution in one pass: braces inside the values themselves (a page title "{title}") are not expanded.</summary>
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
                result.Append(text, i, open + 1 - i); // someone else's brace, as is
                i = open + 1;
                continue;
            }
            result.Append(text, i, open - i);
            result.Append(args[known].Value is IFormattable f ? f.ToString(null, Culture) : args[known].Value?.ToString());
            i = close + 1;
        }
        return result.ToString();
    }

    // ───────────────────────────── dates ─────────────────────────────

    /// <summary>
    /// Date or time by the rules of the interface language. <paramref name="russian"/> is the form for Russian; other languages use their customary one
    /// with the same content (abbreviated date, time and so on).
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
    /// 24-hour time. In Russian always, in other languages as in <see cref="Culture"/>, that is, as in <see cref="Date"/>. For pages:
    /// the engine does not know the Windows settings.
    /// </summary>
    public static bool Is24Hour => Languages.Base(Code) == "ru" || Culture.DateTimeFormat.ShortTimePattern.Contains('H');

    // ───────────────────────────── built-in pages and scripts ─────────────────────────────

    private static readonly JsonSerializerOptions ForPage = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    /// <summary>A quoted string for insertion into a script or HTML: quotes, angle brackets and line breaks are escaped.</summary>
    public static string Quote(string text) => JsonSerializer.Serialize(text, ForPage);

    /// <summary>
    /// Texts for a built-in page: all keys starting with <paramref name="prefix"/>, as a JSON object (inserted both into script and into HTML).
    /// For a key with plural forms the value is an object with the forms and the language <c>@</c>: the form is chosen by the page's Intl.PluralRules.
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

    /// <summary>A description for a page (panel.js): strings like <c>"@key"</c> become texts.</summary>
    public static string InScript(string script) => ScriptKey().Replace(script, m => Quote(T(m.Groups[1].Value)));

    /// <summary>Markup of a built-in page: <c>@{key}</c> is a text, <c>@{lang}</c> is the language (with region, for dates).</summary>
    public static string InHtml(string html) => HtmlKey().Replace(html, m => WebUtility.HtmlEncode(m.Groups[1].Value == "lang" ? Culture.Name : T(m.Groups[1].Value)));

    [GeneratedRegex("\"@([a-z0-9_.]+)\"")]
    private static partial Regex ScriptKey();

    [GeneratedRegex(@"@\{([a-z0-9_.]+)\}")]
    private static partial Regex HtmlKey();

    /// <summary>A file that each language has its own version of (for example words for emoji search): in the Locales folder, by the same language order. null: there is none.</summary>
    public static string? FileFor(string folder, string extension)
    {
        var state = _state.Value;
        return new[] { state.Code, Languages.Default, Languages.Source }.Select(c => Path.Combine(state.Folder, folder, c + extension)).FirstOrDefault(File.Exists);
    }

    /// <summary>The flag picture of a language, <c>Locales/flags/&lt;code&gt;.png</c>. null: there is none, another language's flag is not shown instead.</summary>
    public static string? Flag(string code) =>
        Path.Combine(_state.Value.Folder, "flags", code + ".png") is var file && File.Exists(file) ? file : null;
}
