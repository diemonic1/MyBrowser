using System.Diagnostics;
using System.IO;
using System.Text;

namespace MyBrowser;

/// <summary>
/// Log of opening steps: %APPDATA%\MyBrowser\open-trace.log. Program start and profile switch, how many milliseconds passed
/// from the beginning to each step, and every change of the window frame look with the reason.
/// Only step names and numbers go into the log: no profile names or ids, no addresses, titles, date or time:
/// it must not reveal when a password-protected profile was used. For the same reason the file itself always has the same time
/// (<see cref="Stamp"/>). The file is not included in export (DataTransfer.SkipFiles).
/// </summary>
public static class OpenTrace
{
    public const string FileName = "open-trace.log";
    /// <summary>The log is limited: when it grows larger, the last half remains.</summary>
    private const int MaxBytes = 500_000;
    /// <summary>The opening ended long ago: from then on the frame changes through ordinary work (tab switching), this is not written.</summary>
    internal static TimeSpan Limit { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>File time: the real one would reveal when a profile was last opened, including one with a password.</summary>
    internal static readonly DateTime Stamp = new(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private static readonly object Lock = new();
    private static readonly object FileLock = new();
    private static readonly StringBuilder Buffer = new();
    private static readonly HashSet<string> Seen = new();
    private static readonly Timer Writer = new(_ => Flush());
    private static long _start;
    private static bool _running;

    /// <summary>A new opening. <paramref name="since"/>: the moment to count from (Stopwatch.GetTimestamp), null: from now.</summary>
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

    /// <summary>A step is done (from any thread). Write only step names and numbers.</summary>
    public static void Step(string text)
    {
        lock (Lock)
        {
            if (!_running) return;
            var passed = Stopwatch.GetElapsedTime(_start);
            if (passed > Limit) { _running = false; return; }
            Buffer.Append(((long)passed.TotalMilliseconds).ToString().PadLeft(7)).Append("  ").Append(text).Append('\n');
            Writer.Change(1000, Timeout.Infinite); // to disk in the background and in one go: the log itself must not slow opening down
        }
    }

    /// <summary>A step that happens many times per opening, while the first one matters (first page).</summary>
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
        catch { /* the log is not critical */ }
    }

    private static void HideTime(string file)
    {
        if (!File.Exists(file)) return;
        File.SetCreationTimeUtc(file, Stamp);
        File.SetLastAccessTimeUtc(file, Stamp);
        File.SetLastWriteTimeUtc(file, Stamp);
    }
}
