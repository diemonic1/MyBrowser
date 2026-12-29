using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

public enum TranslateState
{
    /// <summary>The page is in the system language, the language is unknown or there is nothing to translate: no button.</summary>
    None,
    Offered,
    Working,
    Translated,
    Failed,
}

/// <summary>
/// Translation of one tab's page. The language is detected on the computer (<see cref="PageLanguage"/>); text goes to the translator
/// only after "Translate" is pressed, and only what is shown on screen or nearby (the rest as you scroll).
/// The script (Core/Translation/page-translate.js) runs in a separate "world" of the page via DevTools: the site does not see it,
/// its restrictions (CSP) do not interfere, and the program itself sends the requests to the translator.
/// </summary>
public sealed class PageTranslation
{
    private static readonly IPageTranslator Translator = new GoogleTranslator();
    private static readonly string Script = LoadScript();

    /// <summary>Languages in the button's list (the program puts the system language first).</summary>
    public static readonly IReadOnlyList<(string Code, string Name)> Languages =
    [
        ("ru", L.T("languages.ru")), ("en", L.T("languages.en")), ("uk", L.T("languages.uk")), ("be", L.T("languages.be")), ("kk", L.T("languages.kk")), ("de", L.T("languages.de")),
        ("fr", L.T("languages.fr")), ("es", L.T("languages.es")), ("it", L.T("languages.it")), ("pt", L.T("languages.pt")), ("pl", L.T("languages.pl")),
        ("tr", L.T("languages.tr")), ("zh", L.T("languages.zh")), ("ja", L.T("languages.ja")), ("ko", L.T("languages.ko")),
    ];

    /// <summary>Language name; for one not in the list, from Windows.</summary>
    public static string NameOf(string code)
    {
        if (code.Length == 0) return L.T("translate.page_language");
        foreach (var l in Languages) if (l.Code == code) return l.Name;
        try { return new System.Globalization.CultureInfo(code).NativeName; } catch { return code; }
    }

    private readonly CoreWebView2 _cw;
    private readonly Dictionary<string, string[]> _cache = new();
    private CancellationTokenSource? _run;
    private int _page; // grows with each new page: replies for the previous one are dropped

    public TranslateState State { get; private set; }
    /// <summary>Page language.</summary>
    public string From { get; private set; } = "";
    public string To { get; private set; } = PageLanguage.Own;
    /// <summary>There is translated text on the page now (also when continuing the translation failed).</summary>
    public bool HasTranslated { get; private set; }

    /// <summary>The state changed: update the button.</summary>
    public event Action? Changed;

    public PageTranslation(CoreWebView2 cw)
    {
        _cw = cw;
        cw.ContentLoading += (_, _) => Reset();
        cw.SourceChanged += (_, e) =>
        {
            if (e.IsNewDocument) Reset();
            else DetectLater(1200); // a single-page site opened another section without loading
        };
        cw.DOMContentLoaded += (_, _) => DetectLater(0);
        // Many sites draw text by script after loading.
        cw.NavigationCompleted += (_, e) => { if (e.IsSuccess) { DetectLater(300); DetectLater(2500); } };
    }

    private void Reset()
    {
        _page++;
        _run?.Cancel();
        _run = null;
        _cache.Clear();
        From = "";
        To = PageLanguage.Own;
        HasTranslated = false;
        Set(TranslateState.None);
    }

    private void Set(TranslateState state)
    {
        State = state;
        Changed?.Invoke();
    }

    // ───────────────────────────── page language ─────────────────────────────

    private async void DetectLater(int delay)
    {
        var page = _page;
        try
        {
            if (delay > 0) await Task.Delay(delay);
            if (!Idle(page) || !_cw.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
            var world = await PrepareAsync();
            if (!Idle(page)) return; // "Translate" was already pressed, leave the page alone
            using var doc = JsonDocument.Parse(await EvalAsync(world, "__mbTranslate.sample()"));
            var root = doc.RootElement;
            string? lang = null;
            if (!root.GetProperty("no").GetBoolean())
            {
                var chunks = root.GetProperty("chunks").EnumerateArray().Select(c => c.GetString() ?? "").ToList();
                var declared = root.GetProperty("lang").GetString();
                lang = await Task.Run(() => PageLanguage.Foreign(chunks, declared, PageLanguage.Own));
            }
            if (!Idle(page)) return;
            From = lang ?? "";
            Set(lang != null ? TranslateState.Offered : TranslateState.None);
        }
        catch { /* the page is gone or closed */ }
    }

    private bool Idle(int page) => page == _page && State is (TranslateState.None or TranslateState.Offered);

    // ───────────────────────────── translation ─────────────────────────────

    /// <summary>Translates the page and keeps watching it: scrolling, lazy loading, new messages.</summary>
    public async void Translate(string to)
    {
        _run?.Cancel();
        var run = _run = new CancellationTokenSource();
        To = to;
        HasTranslated = false;
        Set(TranslateState.Working);
        try
        {
            var world = await PrepareAsync();
            if (run.IsCancellationRequested) return;
            await EvalAsync(world, "__mbTranslate.start()");
            using var slots = new SemaphoreSlim(3); // at most three requests at once
            while (!run.IsCancellationRequested)
            {
                await slots.WaitAsync(run.Token);
                var json = await EvalAsync(world, "__mbTranslate.next()");
                if (json.Length == 0 || run.IsCancellationRequested) return;
                _ = BatchAsync(world, json, run, slots);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(run, ex); }
    }

    private async Task BatchAsync(int world, string json, CancellationTokenSource run, SemaphoreSlim slots)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var id = doc.RootElement.GetProperty("id").GetInt32();
            var phrases = doc.RootElement.GetProperty("phrases").EnumerateArray().Select(p => p.EnumerateArray().Select(x =>
                new TextPart(x.GetProperty("t").GetString() ?? "", x.GetProperty("b").GetBoolean(), x.GetProperty("k").GetBoolean())).ToArray()).ToList();

            var keys = phrases.Select(p => To + "\u0001" + string.Join('\u0002', p.Select(x => (x.Bare ? "b" : "t") + x.Text))).ToList();
            var texts = keys.Select(k => _cache.GetValueOrDefault(k)).ToArray();
            var missing = Enumerable.Range(0, texts.Length).Where(i => texts[i] == null).ToList();
            if (missing.Count > 0)
            {
                var answer = await Translator.TranslateAsync(missing.Select(i => phrases[i]).ToList(), From, To, run.Token);
                if (run.IsCancellationRequested) return;
                if (_cache.Count > 20000) _cache.Clear();
                for (var i = 0; i < missing.Count; i++) texts[missing[i]] = _cache[keys[missing[i]]] = answer[i];
            }
            await EvalAsync(world, $"__mbTranslate.apply({id}, {JsonSerializer.Serialize(texts)})");
            if (run.IsCancellationRequested) return;
            HasTranslated = true;
            if (State == TranslateState.Working) Set(TranslateState.Translated);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { Fail(run, ex); }
        finally { try { slots.Release(); } catch (ObjectDisposedException) { /* translation already finished */ } }
    }

    /// <summary>The translator refused: no new requests, what is translated stays, the button shows "Retry".</summary>
    private async void Fail(CancellationTokenSource run, Exception ex)
    {
        // The page was left: its "world" is gone and the engine replies "the parameter is incorrect" before it reports the new page (Reset).
        // Wait for that news: if it comes, the translation is simply cancelled; if not, it is a real error.
        if (ex is ArgumentException) await Task.Delay(1000);
        if (run.IsCancellationRequested || run != _run) return; // the page changed or the original was shown
        run.Cancel();
        Journal.Log(ex);
        Set(TranslateState.Failed);
    }

    /// <summary>Gives the page its text back.</summary>
    public async void ShowOriginal()
    {
        _run?.Cancel();
        _run = null;
        To = PageLanguage.Own;
        HasTranslated = false;
        // Language unknown (translation started from the page menu): nothing to offer with the button.
        Set(From.Length > 0 ? TranslateState.Offered : TranslateState.None);
        try { await EvalAsync(await PrepareAsync(), "__mbTranslate.restore()"); }
        catch (ArgumentException) { /* the page whose text was being restored is gone */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── script in a separate page "world" ─────────────────────────────

    /// <summary>Creates the "world" (again: the same one while the page is the same) and puts the script in it; returns its id.</summary>
    private async Task<int> PrepareAsync()
    {
        using var tree = JsonDocument.Parse(await _cw.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}"));
        var frame = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString();
        using var made = JsonDocument.Parse(await _cw.CallDevToolsProtocolMethodAsync("Page.createIsolatedWorld",
            JsonSerializer.Serialize(new { frameId = frame, worldName = "mybrowser-translate" })));
        var world = made.RootElement.GetProperty("executionContextId").GetInt32();
        await EvalAsync(world, Script);
        return world;
    }

    /// <summary>Evaluates an expression and awaits its promise; the reply is a string (empty if a non-string was returned).</summary>
    private async Task<string> EvalAsync(int world, string expression)
    {
        using var doc = JsonDocument.Parse(await _cw.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression, contextId = world, awaitPromise = true, returnByValue = true })));
        if (doc.RootElement.TryGetProperty("exceptionDetails", out var error)) throw new InvalidOperationException("Translation script: " + error);
        return doc.RootElement.GetProperty("result").TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static string LoadScript()
    {
        using var stream = typeof(PageLanguage).Assembly.GetManifestResourceStream("page-translate.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
