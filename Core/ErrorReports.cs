using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>
/// Анонимные отчёты об ошибках в BugSnag (Error Reporting API, версия данных 5) — только с согласия пользователя
/// (<see cref="AppConfig.ErrorReports"/>). Уходит лишь то, что собрано здесь: тип, очищенный текст и место ошибки, версии программы,
/// Windows и .NET. Готового пакета BugSnag нет намеренно: он сам добавляет имя компьютера и сам решает, что отправлять.
/// Отчёт сначала ложится в папку и удаляется после отправки: ошибка перед закрытием или без сети уйдёт при следующем запуске.
/// </summary>
public static class ErrorReports
{
    private const int MaxPerRun = 20, MaxQueued = 20, MaxFrames = 100, MaxText = 500;

    internal static string Endpoint = "https://notify.bugsnag.com/";
    internal static string ApiKey = ErrorReportsKey.Value;

    private static readonly object Lock = new();
    private static readonly HashSet<string> Seen = new();
    private static readonly SemaphoreSlim Sending = new(1, 1);
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static volatile bool _allowed, _paused;
    private static string _version = "";

    private static string Folder => Path.Combine(Store.WebDataDir, "ErrorReports");
    /// <summary>До какого времени журнал Windows уже просмотрен.</summary>
    private static string CheckedFile => Path.Combine(Folder, "checked.txt");
    /// <summary>Лежит, пока открыт профиль с паролем или инкогнито: падение в это время не отправляется.</summary>
    private static string PrivateFile => Path.Combine(Folder, "private.txt");

    /// <summary>Согласие получено (при запуске или только что): отправить накопленное и посмотреть, не упала ли программа в прошлый раз.</summary>
    public static void Allow(string version)
    {
        if (ApiKey.Length == 0) return;
        _version = version;
        try { Directory.CreateDirectory(Folder); }
        catch (Exception ex) { Journal.Log(ex); return; }
        _allowed = true;
        // Метку прошлого запуска прочитать сразу: дальше её меняет открытие профилей этого.
        var wasPrivate = File.Exists(PrivateFile);
        MarkPrivate();
        _ = Task.Run(async () =>
        {
            FindCrashes(wasPrivate);
            await SendQueuedAsync();
        });
    }

    /// <summary>Отказ: больше ничего не собирать, неотправленное удалить.</summary>
    public static void Forbid()
    {
        _allowed = false;
        lock (Lock)
            try { if (Directory.Exists(Folder)) Directory.Delete(Folder, true); }
            catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Открыт профиль с паролем или инкогнито — о них не отправляется ничего.</summary>
    public static bool Paused
    {
        get => _paused;
        set
        {
            _paused = value;
            if (_allowed) MarkPrivate();
        }
    }

    private static void MarkPrivate()
    {
        try
        {
            if (_paused) File.WriteAllText(PrivateFile, "");
            else File.Delete(PrivateFile);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>
    /// Отчёт об ошибке. <paramref name="unhandled"/> — её никто не ждал; <paramref name="fatal"/> — программа сейчас закроется:
    /// отправка ждётся до 3 секунд. <paramref name="kind"/> — название вместо типа исключения (если само исключение не бросали).
    /// </summary>
    public static void Report(Exception? ex, bool unhandled = true, bool fatal = false, string? kind = null)
    {
        if (!_allowed || _paused || ex == null) return;
        try
        {
            while (ex is AggregateException { InnerExceptions.Count: 1 } a) ex = a.InnerExceptions[0];
            // Нет сети, отменили — не ошибки программы.
            if (!fatal && ex is OperationCanceledException or HttpRequestException or System.Net.Sockets.SocketException) return;
            var chain = new JsonArray();
            for (var x = ex; x != null && chain.Count < 5; x = x.InnerException)
                chain.Add(new JsonObject
                {
                    ["errorClass"] = chain.Count == 0 && kind != null ? kind : x.GetType().FullName,
                    ["message"] = Clean(x.Message),
                    ["type"] = "csharp",
                    ["stacktrace"] = Frames(x),
                });
            var e = Event(chain, _version, DateTime.UtcNow, unhandled, fatal ? "error" : "warning");
            var first = chain[0]!["stacktrace"]!.AsArray();
            if (!Enqueue(e, chain[0]!["errorClass"] + "|" + (first.Count > 0 ? first[0]!.ToJsonString() : ""))) return;
            var send = Task.Run(SendQueuedAsync);
            if (fatal) send.Wait(TimeSpan.FromSeconds(3));
        }
        catch (Exception own) { Journal.Log(own); }
    }

    private static JsonArray Frames(Exception ex)
    {
        var frames = new JsonArray();
        foreach (var f in new StackTrace(ex, true).GetFrames().Take(MaxFrames))
        {
            var method = f.GetMethod();
            var type = method?.DeclaringType?.FullName ?? "";
            frames.Add(new JsonObject
            {
                ["file"] = Path.GetFileName(f.GetFileName()) ?? method?.Module.Name ?? "?",
                ["lineNumber"] = f.GetFileLineNumber(),
                ["method"] = type + "." + (method?.Name ?? "?"),
                ["inProject"] = type.StartsWith("MyBrowser", StringComparison.Ordinal),
            });
        }
        return frames;
    }

    private static JsonObject Event(JsonArray exceptions, string version, DateTime time, bool unhandled, string severity) => new()
    {
        ["exceptions"] = exceptions,
        ["unhandled"] = unhandled,
        ["severity"] = severity,
        ["severityReason"] = new JsonObject { ["type"] = unhandled ? "unhandledException" : "handledException" },
        // Версия для Android шлёт в этот же проект «android» — по типу их различают.
        ["app"] = new JsonObject { ["type"] = "windows", ["version"] = version, ["releaseStage"] = "production" },
        ["device"] = new JsonObject
        {
            ["osName"] = "Windows", ["osVersion"] = Environment.OSVersion.Version.ToString(), ["time"] = time.ToString("yyyy-MM-ddTHH:mm:ssZ"),
            ["runtimeVersions"] = new JsonObject { ["dotnet"] = Environment.Version.ToString() },
        },
    };

    /// <summary>Кладёт отчёт в очередь; false — такой за этот запуск уже был или отчётов слишком много.</summary>
    private static bool Enqueue(JsonObject e, string key)
    {
        var payload = new JsonObject
        {
            ["payloadVersion"] = "5",
            ["notifier"] = new JsonObject { ["name"] = "MyBrowser", ["version"] = "1.0", ["url"] = "https://www.bugsnag.com" },
            ["events"] = new JsonArray(e),
        };
        lock (Lock)
        {
            if (!_allowed || Seen.Count >= MaxPerRun || !Seen.Add(key)) return false;
            if (Directory.GetFiles(Folder, "*.json").Length >= MaxQueued) return false;
            var file = Path.Combine(Folder, $"{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid():N}");
            File.WriteAllText(file + ".tmp", payload.ToJsonString());
            File.Move(file + ".tmp", file + ".json");
            return true;
        }
    }

    private static async Task SendQueuedAsync()
    {
        await Sending.WaitAsync();
        try
        {
            if (!_allowed) return;
            foreach (var file in Directory.GetFiles(Folder, "*.json").Order())
            {
                if (!_allowed) return;
                using var request = new HttpRequestMessage(HttpMethod.Post, Endpoint)
                {
                    Content = new StringContent(await File.ReadAllTextAsync(file), Encoding.UTF8, "application/json"),
                };
                request.Headers.Add("Bugsnag-Api-Key", ApiKey);
                request.Headers.Add("Bugsnag-Payload-Version", "5");
                request.Headers.Add("Bugsnag-Sent-At", DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"));
                using var answer = await Http.SendAsync(request);
                var code = (int)answer.StatusCode;
                if (code is 408 or 429 or >= 500) return; // позже
                if (!answer.IsSuccessStatusCode) Journal.Log(new Exception("BugSnag не принял отчёт об ошибке: " + code));
                File.Delete(file);
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { /* нет сети — при следующем запуске */ }
        catch (Exception ex) { if (_allowed) Journal.Log(ex); }
        finally { Sending.Release(); }
    }

    /// <summary>
    /// Падения, которые .NET поймать не может (сбой внутри Windows, WinUI, WebView2): программа пропадает мгновенно, но Windows
    /// пишет в свой журнал, в какой библиотеке и по какому смещению. Берутся записи с прошлой проверки.
    /// </summary>
    private static void FindCrashes(bool wasPrivate)
    {
        try
        {
            var now = DateTime.UtcNow;
            var known = File.Exists(CheckedFile) && long.TryParse(File.ReadAllText(CheckedFile), out var ticks) ? new DateTime(ticks, DateTimeKind.Utc) : now;
            File.WriteAllText(CheckedFile, now.Ticks.ToString());
            if (wasPrivate || known >= now) return;
            var query = new EventLogQuery("Application", PathType.LogName,
                $"*[System[Provider[@Name='Application Error'] and EventID=1000 and TimeCreated[@SystemTime>'{known:yyyy-MM-ddTHH:mm:ss.fffZ}']]]");
            using var reader = new EventLogReader(query);
            while (reader.ReadEvent() is { } record)
                using (record)
                    if (Crash(record.Properties.Select(p => p.Value?.ToString() ?? "").ToList(), record.TimeCreated?.ToUniversalTime() ?? now) is var (e, key))
                        Enqueue(e, key);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Отчёт из записи журнала Windows (имя программы, версия, время, библиотека, её версия, время, код, смещение…); null — не о нас.</summary>
    internal static (JsonObject Event, string Key)? Crash(IReadOnlyList<string> p, DateTime time)
    {
        if (p.Count < 8 || !p[0].Equals("MyBrowser.exe", StringComparison.OrdinalIgnoreCase)) return null;
        if (p[6].EndsWith("e0434352", StringComparison.OrdinalIgnoreCase)) return null; // исключение .NET — о нём уже есть отчёт с местом в коде
        var place = $"{p[3]} {p[4]} +{p[7]}";
        var chain = new JsonArray(new JsonObject
        {
            ["errorClass"] = "NativeCrash " + p[6],
            ["message"] = place,
            ["type"] = "csharp",
            ["stacktrace"] = new JsonArray(new JsonObject { ["file"] = p[3], ["lineNumber"] = 0, ["method"] = "+" + p[7], ["inProject"] = false }),
        });
        var e = Event(chain, Version.TryParse(p[1], out var v) ? v.ToString(3) : p[1], time, true, "error");
        e["groupingHash"] = p[6] + " " + place;
        return (e, p[6] + " " + place);
    }

    private static readonly (Regex Find, string Put)[] Rules =
    [
        (new(@"\b[a-z][a-z0-9+.-]*://[^\s""'«»<>]+|\b(?:data|blob|mailto|about|javascript):[^\s""'«»<>]+", RegexOptions.IgnoreCase | RegexOptions.Compiled), "<адрес>"),
        (new(@"«[^»]*»|""[^""\r\n]*""|'[^'\r\n]*'|“[^”]*”", RegexOptions.Compiled), "<…>"),
        // Путь без кавычек может быть с пробелами — убирается до конца строки.
        (new(@"(?:\b[a-z]:[\\/]|\\\\)[^\r\n]*", RegexOptions.IgnoreCase | RegexOptions.Compiled), "<путь>"),
        (new(@"[^\s@<>()]+@[^\s@<>()]+", RegexOptions.Compiled), "<почта>"),
        (new(@"\b(?:\d{1,3}\.){3}\d{1,3}\b", RegexOptions.Compiled), "<ip>"),
        // Имя сайта или файла; библиотеки Windows и программы нужны для разбора.
        (new(@"\b(?:[\p{L}\d_-]+\.)+(?!(?:dll|exe)\b)\p{Ll}{2,}(?::\d+)?(?:/[^\s]*)?(?![\p{L}\d.])", RegexOptions.Compiled), "<имя>"),
    ];

    /// <summary>Убирает из текста ошибки всё, что может быть о человеке: адреса, пути, почту, названия в кавычках, имена пользователя и компьютера.</summary>
    internal static string Clean(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length > 4000) text = text[..4000];
        foreach (var (find, put) in Rules) text = find.Replace(text, put);
        foreach (var name in new[] { Environment.UserName, Environment.MachineName })
            if (name.Length > 2) text = text.Replace(name, "<имя>", StringComparison.OrdinalIgnoreCase);
        return text.Length > MaxText ? text[..MaxText] + "…" : text;
    }
}
