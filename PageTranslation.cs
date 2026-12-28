using System.IO;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

public enum TranslateState
{
    /// <summary>Страница на языке системы, язык не определён или переводить нечего — кнопки нет.</summary>
    None,
    Offered,
    Working,
    Translated,
    Failed,
}

/// <summary>
/// Перевод страницы одной вкладки. Язык определяется на компьютере (<see cref="PageLanguage"/>); в переводчик текст уходит
/// только после нажатия «Перевести» и только тот, что показан на экране или рядом (остальное — по мере прокрутки).
/// Скрипт (Core/Translation/page-translate.js) работает в отдельном «мире» страницы через DevTools: сайт его не видит,
/// его запреты (CSP) не мешают, а запросы к переводчику шлёт сама программа.
/// </summary>
public sealed class PageTranslation
{
    private static readonly IPageTranslator Translator = new GoogleTranslator();
    private static readonly string Script = LoadScript();

    /// <summary>Языки в списке кнопки (язык системы программа ставит первым).</summary>
    public static readonly IReadOnlyList<(string Code, string Name)> Languages =
    [
        ("ru", L.T("languages.ru")), ("en", L.T("languages.en")), ("uk", L.T("languages.uk")), ("be", L.T("languages.be")), ("kk", L.T("languages.kk")), ("de", L.T("languages.de")),
        ("fr", L.T("languages.fr")), ("es", L.T("languages.es")), ("it", L.T("languages.it")), ("pt", L.T("languages.pt")), ("pl", L.T("languages.pl")),
        ("tr", L.T("languages.tr")), ("zh", L.T("languages.zh")), ("ja", L.T("languages.ja")), ("ko", L.T("languages.ko")),
    ];

    /// <summary>Название языка по-русски; которого нет в списке — от Windows.</summary>
    public static string NameOf(string code)
    {
        if (code.Length == 0) return L.T("translate.page_language");
        foreach (var l in Languages) if (l.Code == code) return l.Name;
        try { return new System.Globalization.CultureInfo(code).NativeName; } catch { return code; }
    }

    private readonly CoreWebView2 _cw;
    private readonly Dictionary<string, string[]> _cache = new();
    private CancellationTokenSource? _run;
    private int _page; // растёт с каждой новой страницей: ответы для прежней выбрасываются

    public TranslateState State { get; private set; }
    /// <summary>Язык страницы.</summary>
    public string From { get; private set; } = "";
    public string To { get; private set; } = PageLanguage.Own;
    /// <summary>На странице сейчас есть переведённый текст (и тогда, когда продолжить перевод не удалось).</summary>
    public bool HasTranslated { get; private set; }

    /// <summary>Сменилось состояние — обновить кнопку.</summary>
    public event Action? Changed;

    public PageTranslation(CoreWebView2 cw)
    {
        _cw = cw;
        cw.ContentLoading += (_, _) => Reset();
        cw.SourceChanged += (_, e) =>
        {
            if (e.IsNewDocument) Reset();
            else DetectLater(1200); // одностраничный сайт открыл другой раздел без загрузки
        };
        cw.DOMContentLoaded += (_, _) => DetectLater(0);
        // Многие сайты рисуют текст скриптом уже после загрузки.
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

    // ───────────────────────────── язык страницы ─────────────────────────────

    private async void DetectLater(int delay)
    {
        var page = _page;
        try
        {
            if (delay > 0) await Task.Delay(delay);
            if (!Idle(page) || !_cw.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return;
            var world = await PrepareAsync();
            if (!Idle(page)) return; // уже нажали «Перевести» — страницу не трогать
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
        catch { /* страница ушла или закрыта */ }
    }

    private bool Idle(int page) => page == _page && State is (TranslateState.None or TranslateState.Offered);

    // ───────────────────────────── перевод ─────────────────────────────

    /// <summary>Переводит страницу и дальше следит за ней: прокрутка, подгрузка, новые сообщения.</summary>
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
            using var slots = new SemaphoreSlim(3); // не больше трёх запросов сразу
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
        finally { try { slots.Release(); } catch (ObjectDisposedException) { /* перевод уже закончен */ } }
    }

    /// <summary>Переводчик отказал: новых запросов нет, переведённое остаётся, на кнопке — «Повторить».</summary>
    private async void Fail(CancellationTokenSource run, Exception ex)
    {
        // Со страницы ушли — её «мира» больше нет, и движок отвечает «параметр задан неверно» раньше, чем говорит о новой странице (Reset).
        // Подождать эту весть: придёт — перевод просто отменён, нет — это настоящая ошибка.
        if (ex is ArgumentException) await Task.Delay(1000);
        if (run.IsCancellationRequested || run != _run) return; // страница сменилась или показали оригинал
        run.Cancel();
        Journal.Log(ex);
        Set(TranslateState.Failed);
    }

    /// <summary>Возвращает странице её текст.</summary>
    public async void ShowOriginal()
    {
        _run?.Cancel();
        _run = null;
        To = PageLanguage.Own;
        HasTranslated = false;
        // Язык не определён (перевод начали из меню страницы) — предлагать кнопкой нечего.
        Set(From.Length > 0 ? TranslateState.Offered : TranslateState.None);
        try { await EvalAsync(await PrepareAsync(), "__mbTranslate.restore()"); }
        catch (ArgumentException) { /* страницы, которой возвращали текст, уже нет */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── скрипт в отдельном «мире» страницы ─────────────────────────────

    /// <summary>Создаёт «мир» (повторно — тот же самый, пока страница та же) и ставит в него скрипт; возвращает его номер.</summary>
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

    /// <summary>Выполняет выражение и ждёт его обещание; ответ — строка (пустая, если вернулось не строковое).</summary>
    private async Task<string> EvalAsync(int world, string expression)
    {
        using var doc = JsonDocument.Parse(await _cw.CallDevToolsProtocolMethodAsync("Runtime.evaluate",
            JsonSerializer.Serialize(new { expression, contextId = world, awaitPromise = true, returnByValue = true })));
        if (doc.RootElement.TryGetProperty("exceptionDetails", out var error)) throw new InvalidOperationException("Скрипт перевода: " + error);
        return doc.RootElement.GetProperty("result").TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
    }

    private static string LoadScript()
    {
        using var stream = typeof(PageLanguage).Assembly.GetManifestResourceStream("page-translate.js")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
