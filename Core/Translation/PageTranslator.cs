using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>
/// Кусок фразы — один текстовый узел страницы. <see cref="Bare"/> — текст лежит прямо в абзаце (не в ссылке и не в выделении),
/// <see cref="Keep"/> — код и подобное: переводчик видит его для смысла, но на странице он не меняется.
/// </summary>
public sealed record TextPart(string Text, bool Bare, bool Keep);

/// <summary>Переводчик фраз. Сейчас один — Google без ключа; другой (Azure, локальный) подключается здесь же.</summary>
public interface IPageTranslator
{
    /// <summary>Переводит фразы; в ответе у каждой столько же кусков, сколько было. Ошибка сети или отказ — исключение.</summary>
    Task<IReadOnlyList<string[]>> TranslateAsync(IReadOnlyList<TextPart[]> phrases, string from, string to, CancellationToken cancel);
}

/// <summary>
/// Google Переводчик без ключа (тот же адрес, что у расширений-переводчиков). Неофициальный: Google может ограничить или
/// закрыть его. Фраза уходит целиком с метками вокруг кусков («&lt;a i=0&gt;…&lt;/a&gt;») — так ссылки остаются на своих словах.
/// </summary>
public sealed partial class GoogleTranslator : IPageTranslator
{
    private const string Address = "https://translate.googleapis.com/translate_a/t?client=gtx&format=html";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var c = new HttpClient(new SocketsHttpHandler
        {
            UseCookies = false, AutomaticDecompression = DecompressionMethods.All, PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        }) { Timeout = TimeSpan.FromSeconds(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/140.0.0.0 Safari/537.36");
        return c;
    }

    public async Task<IReadOnlyList<string[]>> TranslateAsync(IReadOnlyList<TextPart[]> phrases, string from, string to, CancellationToken cancel)
    {
        if (phrases.Count == 0) return [];
        var form = phrases.Select(p => new KeyValuePair<string, string>("q", Encode(p)));
        var url = $"{Address}&sl={Uri.EscapeDataString(Code(from))}&tl={Uri.EscapeDataString(Code(to))}";
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                using var content = new FormUrlEncodedContent(form);
                using var answer = await Http.PostAsync(url, content, cancel).ConfigureAwait(false);
                answer.EnsureSuccessStatusCode();
                var html = Parse(await answer.Content.ReadAsStringAsync(cancel).ConfigureAwait(false));
                if (html.Count != phrases.Count) throw new InvalidDataException("Переводчик вернул не столько фраз, сколько было");
                return phrases.Select((p, i) => Decode(p, html[i])).ToList();
            }
            catch (Exception ex) when (attempt < 2 && !cancel.IsCancellationRequested && Temporary(ex))
            {
                await Task.Delay(400 * (attempt + 1), cancel).ConfigureAwait(false);
            }
        }
    }

    /// <summary>Сбой связи или сервера — стоит повторить; отказ (429, 403) — нет.</summary>
    private static bool Temporary(Exception ex) =>
        ex is TaskCanceledException || ex is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError };

    private static string Code(string lang) => lang switch { "" => "auto", "zh" => "zh-CN", "he" => "iw", _ => lang };

    /// <summary>Ответ — массив строк, а при sl=auto — массив пар [перевод, язык].</summary>
    private static List<string> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(e => (e.ValueKind == JsonValueKind.Array ? e[0].GetString() : e.GetString()) ?? "").ToList();
    }

    // ───────────────────────────── метки ─────────────────────────────

    [GeneratedRegex(@"<a i=""?(\d+)""?>|</a>|<br ?/?>|<[^>]*>")]
    private static partial Regex Tag();

    internal static string Encode(TextPart[] parts)
    {
        if (parts.Length == 1) return Escape(parts[0].Text.Trim());
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++) sb.Append("<a i=").Append(i).Append('>').Append(Escape(parts[i].Text)).Append("</a>");
        return sb.ToString();
    }

    /// <summary>Перенос строки (он значим только там, где страница его показывает — скрипт остальные убирает) — тегом br.</summary>
    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\n", "<br>");

    /// <summary>
    /// Раскладывает перевод по кускам. Переводчик меняет слова местами («John's &lt;a&gt;red car&lt;/a&gt;» → «&lt;a&gt;Красная машина&lt;/a&gt; Джона»),
    /// а узлы страницы стоят на месте, поэтому обычный текст кладётся в тот узел, который стоит с нужной стороны от ссылки.
    /// </summary>
    internal static string[] Decode(TextPart[] parts, string html)
    {
        var pieces = Pieces(html);
        var result = new string[parts.Length];
        Array.Fill(result, "");
        var last = parts.Length - 1;
        if (parts.Length == 1)
        {
            result[0] = Edges(parts[0].Text, string.Concat(pieces.Select(p => p.Text)).Trim(), parts[0].Text);
            return result;
        }

        var fixedOrder = pieces.Where(p => p.Index >= 0 && p.Index < parts.Length && !parts[p.Index].Bare).Select(p => p.Index).ToList();
        var monotonic = fixedOrder.Zip(fixedOrder.Skip(1)).All(p => p.First <= p.Second);
        var placed = new List<(int Node, string Text, int Source)>();
        var at = -1; // последний стоящий на месте кусок (ссылка, выделение)
        for (var k = 0; k < pieces.Count; k++)
        {
            var (index, text) = pieces[k];
            text = text.Trim(' ');
            if (text.Length == 0) continue;
            int node;
            if (index >= 0 && index < parts.Length && (!monotonic || !parts[index].Bare)) node = index;
            else
            {
                var next = parts.Length;
                for (var j = k + 1; j < pieces.Count; j++)
                    if (pieces[j].Index is var n && n >= 0 && n < parts.Length && !parts[n].Bare) { next = n; break; }
                if (!monotonic) next = parts.Length;
                node = index > at && index < next ? index : -1;
                if (node < 0)
                    for (var j = at + 1; j < next; j++) if (parts[j].Bare) node = j;
                if (node < 0) node = at >= 0 ? at : Math.Min(next, last);
            }
            if (index >= 0 && index < parts.Length && !parts[index].Bare) at = index;
            placed.Add((node, text, index));
        }

        if (!monotonic) placed = placed.OrderBy(p => p.Node).ToList();
        for (var k = 0; k < placed.Count; k++)
        {
            var (node, text, source) = placed[k];
            if (k > 0 && Spaced(parts, placed[k - 1], placed[k]))
            {
                var before = placed[k - 1].Node;
                // Пробел — в обычный текст, а не в ссылку: подчёркивание не вылезает за слово.
                var between = Enumerable.Range(before + 1, Math.Max(0, node - before - 1)).FirstOrDefault(n => parts[n].Bare, -1);
                if (between >= 0 && result[between].Length == 0) result[between] = " ";
                else if (node == before || parts[node].Bare && !parts[before].Bare || parts[before].Keep) result[node] += " ";
                else result[before] += " ";
            }
            result[node] += text;
        }
        for (var i = 0; i < parts.Length; i++) if (parts[i].Keep) result[i] = parts[i].Text;
        var first = Lead(parts[0].Text);
        var tail = Trail(parts[last].Text);
        if (!parts[0].Keep) result[0] = first + result[0].TrimStart(' ');
        if (!parts[last].Keep) result[last] = result[last].TrimEnd(' ') + tail;
        return result;
    }

    /// <summary>Нужен ли пробел между соседними кусками: переводчик ставит его у меток всегда, даже перед запятой.</summary>
    private static bool Spaced(TextPart[] parts, (int Node, string Text, int Source) a, (int Node, string Text, int Source) b)
    {
        if (a.Text[^1] is '\n' or '(' or '[' or '«' or '“' or '„' || b.Text[0] is '\n' or ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '»' or '”' or '…' or '%') return false;
        // В оригинале куски были слитно («1<sup>st</sup>») — слитно и остаются.
        if (a.Source >= 0 && b.Source == a.Source + 1 && b.Source < parts.Length)
            return Trail(parts[a.Source].Text).Length > 0 || Lead(parts[b.Source].Text).Length > 0;
        return true;
    }

    private static List<(int Index, string Text)> Pieces(string html)
    {
        var list = new List<(int, string)>();
        var sb = new StringBuilder();
        int index = -1, pos = 0;
        void Flush()
        {
            if (sb.Length > 0) list.Add((index, WebUtility.HtmlDecode(sb.ToString()).Replace("\n ", "\n").Replace(" \n", "\n")));
            sb.Clear();
        }
        foreach (Match m in Tag().Matches(html))
        {
            sb.Append(html, pos, m.Index - pos);
            pos = m.Index + m.Length;
            if (m.Groups[1].Success) { Flush(); index = int.TryParse(m.Groups[1].Value, out var n) ? n : -1; }
            else if (m.Value == "</a>") { Flush(); index = -1; }
            else if (m.Value.StartsWith("<br", StringComparison.Ordinal)) sb.Append('\n');
        }
        sb.Append(html, pos, html.Length - pos);
        Flush();
        return list;
    }

    private static string Lead(string s) => s[..(s.Length - s.TrimStart().Length)];
    private static string Trail(string s) => s[s.TrimEnd().Length..];
    private static string Edges(string lead, string text, string trail) => Lead(lead) + text + (lead.Trim().Length > 0 ? Trail(trail) : "");
}
