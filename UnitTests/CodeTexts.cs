using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace MyBrowser.UnitTests;

/// <summary>Исходники программы для проверок переводов: строки из кода C# и скриптов (без комментариев).</summary>
internal static class CodeTexts
{
    /// <summary>Строка в коде: где стоит, что было до неё в том же выражении (без текста других строк) и её содержимое.</summary>
    public sealed record Literal(string File, int Line, string Before, string Text);

    public static readonly string Root = FindRoot();

    private static string FindRoot([CallerFilePath] string here = "") => Path.GetDirectoryName(Path.GetDirectoryName(here))!;

    private static string Name(string path) => Path.GetRelativePath(Root, path).Replace('\\', '/');

    /// <summary>Файлы программы: корень и Core. Кроме старой WPF-версии и тестов.</summary>
    public static IEnumerable<(string Name, string Text)> Sources() =>
        Directory.GetFiles(Root, "*.cs").Concat(Directory.GetFiles(Path.Combine(Root, "Core"), "*.cs", SearchOption.AllDirectories))
            .Select(f => (Name: Name(f), Path: f))
            .Where(f => !Regex.IsMatch(f.Name, "/(bin|obj)/")).Select(f => (f.Name, File.ReadAllText(f.Path)));

    public static IEnumerable<(string Name, string Text)> Scripts() =>
        new[] { "Assets", "Core/Extensions/Bridge", "Core/Translation" }.SelectMany(d => Directory.GetFiles(Path.Combine(Root, d), "*", SearchOption.AllDirectories))
            .Where(f => Path.GetExtension(f) is ".js" or ".html").Select(f => (Name(f), File.ReadAllText(f)));

    public static List<Literal> Literals(string file, string code)
    {
        var found = new List<Literal>();
        var i = 0;
        Scan(file, code, ref i, false, found, new StringBuilder());
        return found;
    }

    /// <summary>Код до конца файла или (в подстановке <c>{…}</c>) до её закрывающей скобки.</summary>
    private static void Scan(string file, string s, ref int i, bool hole, List<Literal> found, StringBuilder before)
    {
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (Starts(s, i, "//")) { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (Starts(s, i, "/*")) { i = s.IndexOf("*/", i, StringComparison.Ordinal) + 2; continue; }
            if (c == '\'')
            {
                for (i++; s[i] != '\''; i++) if (s[i] == '\\') i++;
                i++;
                continue;
            }
            if (c is '"' or '$' or '@' && Opening.Match(s, i) is { Success: true } open)
            {
                String(file, s, ref i, open, found, before);
                before.Append("\"\"");
                continue;
            }
            if (hole && depth == 0 && c == '}') return;
            if (c is '(' or '[' or '{') depth++;
            else if (c is ')' or ']' or '}') depth--;
            if (c is ';' or '{' or '}') before.Clear(); else before.Append(c);
            i++;
        }
    }

    private static readonly Regex Opening = new("\\G(\\$*@?\\$*)(\"+)", RegexOptions.Compiled);

    private static void String(string file, string s, ref int i, Match open, List<Literal> found, StringBuilder before)
    {
        var line = s.AsSpan(0, i).Count('\n') + 1;
        var (dollars, verbatim) = (open.Groups[1].Value.Count(c => c == '$'), open.Groups[1].Value.Contains('@'));
        var raw = !verbatim && open.Groups[2].Length >= 3;
        var quotes = raw ? open.Groups[2].Length : 1;
        i += open.Groups[1].Length + quotes;
        var text = new StringBuilder();
        while (true)
        {
            if (verbatim && Starts(s, i, "\"\"")) { text.Append('"'); i += 2; continue; }
            if (s.AsSpan(i).StartsWith(new string('"', quotes)))
            {
                i += quotes;
                while (raw && i < s.Length && s[i] == '"') i++;
                break;
            }
            if (!raw && !verbatim && s[i] == '\\') { text.Append(s, i, 2); i += 2; continue; }
            if (dollars > 0 && s[i] is '{' or '}')
            {
                var braces = 1;
                while (s[i + braces] == s[i]) braces++;
                if (s[i] == '{' && (raw ? braces >= dollars : braces % 2 == 1))
                {
                    i += braces;
                    Scan(file, s, ref i, true, found, new StringBuilder(before.ToString()));
                    i += raw ? dollars : 1;
                }
                else i += braces;
                text.Append("{}");
                continue;
            }
            text.Append(s[i++]);
        }
        found.Add(new Literal(file, line, before.ToString(), text.ToString()));
    }

    private static bool Starts(string s, int i, string what) => string.CompareOrdinal(s, i, what, 0, what.Length) == 0;

    /// <summary>Скрипт или разметка без комментариев (адреса «https://…» остаются).</summary>
    public static string NoComments(string script) =>
        Regex.Replace(script, @"/\*.*?\*/|<!--.*?-->|(?<![:""'\\\w/])//[^\n]*", m => new string('\n', m.Value.Count(c => c == '\n')), RegexOptions.Singleline);
}
