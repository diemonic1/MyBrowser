using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>
/// A piece of a phrase is one text node of the page. <see cref="Bare"/>: the text lies directly in the paragraph (not in a link or emphasis),
/// <see cref="Keep"/>: code and the like: the translator sees it for meaning, but on the page it does not change.
/// </summary>
public sealed record TextPart(string Text, bool Bare, bool Keep);

/// <summary>A phrase translator. There is one now, Google without a key; another (Azure, local) is plugged in here too.</summary>
public interface IPageTranslator
{
    /// <summary>Translates phrases; each in the answer has as many pieces as it had. A network error or refusal is an exception.</summary>
    Task<IReadOnlyList<string[]>> TranslateAsync(IReadOnlyList<TextPart[]> phrases, string from, string to, CancellationToken cancel);
}

/// <summary>
/// Google Translate without a key (the same address as translator extensions use). Unofficial: Google may limit or
/// close it. A phrase goes whole, with marks around the pieces ("&lt;a i=0&gt;…&lt;/a&gt;"), so links stay on their words.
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
                if (html.Count != phrases.Count) throw new InvalidDataException("The translator returned a different number of phrases than there were");
                return phrases.Select((p, i) => Decode(p, html[i])).ToList();
            }
            catch (Exception ex) when (attempt < 2 && !cancel.IsCancellationRequested && Temporary(ex))
            {
                await Task.Delay(400 * (attempt + 1), cancel).ConfigureAwait(false);
            }
        }
    }

    /// <summary>A connection or server failure is worth retrying; a refusal (429, 403) is not.</summary>
    private static bool Temporary(Exception ex) =>
        ex is TaskCanceledException || ex is HttpRequestException { StatusCode: null or >= HttpStatusCode.InternalServerError };

    private static string Code(string lang) => lang switch { "" => "auto", "zh" => "zh-CN", "he" => "iw", _ => lang };

    /// <summary>The answer is an array of strings, and with sl=auto an array of pairs [translation, language].</summary>
    private static List<string> Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .Select(e => (e.ValueKind == JsonValueKind.Array ? e[0].GetString() : e.GetString()) ?? "").ToList();
    }

    // ───────────────────────────── marks ─────────────────────────────

    [GeneratedRegex(@"<a i=""?(\d+)""?>|</a>|<br ?/?>|<[^>]*>")]
    private static partial Regex Tag();

    internal static string Encode(TextPart[] parts)
    {
        if (parts.Length == 1) return Escape(parts[0].Text.Trim());
        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++) sb.Append("<a i=").Append(i).Append('>').Append(Escape(parts[i].Text)).Append("</a>");
        return sb.ToString();
    }

    /// <summary>A line break (it matters only where the page shows it, the script removes the others) as a br tag.</summary>
    private static string Escape(string s) =>
        s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;").Replace("\n", "<br>");

    /// <summary>
    /// Lays the translation out over the pieces. The translator reorders words ("John's &lt;a&gt;red car&lt;/a&gt;" → in Russian "&lt;a&gt;red car&lt;/a&gt; of John"),
    /// while the page nodes stay in place, so ordinary text is put into the node that is on the needed side of the link.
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
        var at = -1; // the last piece staying in place (a link, emphasis)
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
                // The space goes into ordinary text, not into the link: the underline does not stick out past the word.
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

    /// <summary>Whether a space is needed between neighboring pieces: the translator always puts one at the marks, even before a comma.</summary>
    private static bool Spaced(TextPart[] parts, (int Node, string Text, int Source) a, (int Node, string Text, int Source) b)
    {
        if (a.Text[^1] is '\n' or '(' or '[' or '«' or '“' or '„' || b.Text[0] is '\n' or ',' or '.' or ';' or ':' or '!' or '?' or ')' or ']' or '»' or '”' or '…' or '%') return false;
        // In the original the pieces were joined ("1<sup>st</sup>"), so they stay joined.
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
