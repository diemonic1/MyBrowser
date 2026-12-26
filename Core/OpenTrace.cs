using System.Diagnostics;
using System.IO;
using System.Text;

namespace MyBrowser;

/// <summary>
/// Журнал шагов открытия: %APPDATA%\MyBrowser\open-trace.log — запуск программы и смена профиля, сколько миллисекунд прошло
/// от начала до каждого шага, и каждая смена вида рамки окна с причиной (docs/incognito/PLAN.md, этап 1).
/// В журнал идут только названия шагов и числа: ни имён и id профилей, ни адресов, ни заголовков, ни даты и времени —
/// по нему не должно быть видно, когда пользовались профилем с паролем. По той же причине у самого файла время всегда одно и то же
/// (<see cref="Stamp"/>). В экспорт файл не входит (DataTransfer.SkipFiles).
/// </summary>
public static class OpenTrace
{
    public const string FileName = "open-trace.log";
    /// <summary>Журнал ограничен: вырос больше — остаётся последняя половина.</summary>
    private const int MaxBytes = 500_000;
    /// <summary>Открытие давно закончилось: дальше рамка меняется от обычной работы (переключение вкладок), это не пишем.</summary>
    internal static TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>Время файла: настоящее выдавало бы, когда в последний раз открывали профиль, в том числе с паролем.</summary>
    internal static readonly DateTime Stamp = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly object Lock = new();
    private static readonly object FileLock = new();
    private static readonly StringBuilder Buffer = new();
    private static readonly HashSet<string> Seen = new();
    private static readonly Timer Writer = new(_ => Flush());
    private static long _start;
    private static bool _running;

    /// <summary>Новое открытие. <paramref name="since"/> — от какого момента считать (Stopwatch.GetTimestamp), null — от этого.</summary>
    public static void Begin(string what, long? since = null)
    {
        lock (Lock)
        {
            _start = since ?? Stopwatch.GetTimestamp();
            _running = true;
            Seen.Clear();
            Buffer.Append('\n').Append("=== ").Append(what).Append('\n');
            Writer.Change(1000, Timeout.Infinite);
        }
    }

    /// <summary>Шаг сделан (из любого потока). Писать только названия шагов и числа.</summary>
    public static void Step(string text)
    {
        lock (Lock)
        {
            if (!_running) return;
            var passed = Stopwatch.GetElapsedTime(_start);
            if (passed > Limit) { _running = false; return; }
            Buffer.Append(((long)passed.TotalMilliseconds).ToString().PadLeft(7)).Append("  ").Append(text).Append('\n');
            Writer.Change(1000, Timeout.Infinite); // на диск — в фоне и одним разом: сам журнал не должен замедлять открытие
        }
    }

    /// <summary>Шаг, который за одно открытие случается много раз, а важен первый (первая страница).</summary>
    public static void Once(string text)
    {
        lock (Lock)
            if (_running && Seen.Add(text)) Step(text);
    }

    public static void Flush()
    {
        try
        {
            lock (FileLock)
            {
                string text;
                lock (Lock)
                {
                    text = Buffer.ToString();
                    Buffer.Clear();
                }
                if (text.Length == 0) return;
                Directory.CreateDirectory(Store.Dir);
                var file = Path.Combine(Store.Dir, FileName);
                if (File.Exists(file) && new FileInfo(file).Length > MaxBytes)
                {
                    var old = File.ReadAllText(file);
                    File.WriteAllText(file, old[(old.Length / 2)..]);
                }
                try { File.AppendAllText(file, text); }
                finally { HideTime(file); }
            }
        }
        catch { /* журнал не критичен */ }
    }

    private static void HideTime(string file)
    {
        if (!File.Exists(file)) return;
        File.SetCreationTimeUtc(file, Stamp);
        File.SetLastAccessTimeUtc(file, Stamp);
        File.SetLastWriteTimeUtc(file, Stamp);
    }
}
