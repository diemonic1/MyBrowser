using System.IO;

namespace MyBrowser;

// The little that the core needs from the program but that depends on the UI (WPF or WinUI).

/// <summary>Error log: errors.log in the data folder.</summary>
public static class Journal
{
    /// <summary>The log is limited: when it grows larger, the last half remains.</summary>
    private const long MaxBytes = 1_000_000;

    private static readonly object Lock = new();

    /// <summary>Where to write instead of the file (for an open password-protected profile the log is inside the encrypted data); null: errors.log.</summary>
    public static Action<string>? Sink { get; set; }

    /// <summary>
    /// Incognito is open: addresses, paths and names are removed from messages (<see cref="ErrorReports.Clean"/>), the stack stays. Which page is at fault
    /// cannot be told from an error, so from all of them.
    /// </summary>
    internal static bool HideDetails { get; set; }

    private static string Text(Exception? ex)
    {
        if (!HideDetails || ex == null) return ex?.ToString() ?? "";
        var lines = new List<string>();
        for (var x = ex; x != null && lines.Count < 20; x = x.InnerException)
        {
            lines.Add(x.GetType().FullName + ": " + ErrorReports.Clean(x.Message));
            if (x.StackTrace is { } stack) lines.Add(stack);
        }
        return string.Join("\n", lines);
    }

    public static void Log(Exception? ex)
    {
        try
        {
            var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {Text(ex)}\n\n";
            if (Sink is { } sink) sink(text);
            else WriteFile(text);
        }
        catch { /* the log is not critical */ }
    }

    /// <summary>A line into the common log whatever <see cref="Sink"/> is: about a password-protected profile without paths, names and addresses (<see cref="PrivateJournal"/>).</summary>
    internal static void LogGeneral(string text)
    {
        try { WriteFile($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}\n\n"); }
        catch { /* the log is not critical */ }
    }

    private static void WriteFile(string text)
    {
        // Written from different threads (background writes, timers): one at a time, otherwise lines get lost.
        lock (Lock)
        {
            Directory.CreateDirectory(Store.Dir);
            var file = Path.Combine(Store.Dir, "errors.log");
            if (File.Exists(file) && new FileInfo(file).Length > MaxBytes)
            {
                var old = File.ReadAllText(file);
                File.WriteAllText(file, old[^(int)(MaxBytes / 2)..]);
            }
            File.AppendAllText(file, text);
        }
    }
}

/// <summary>UI images: WPF and WinUI have different types, so the core works with them through these functions.</summary>
public static class Images
{
    /// <summary>A UI image from a data: address (null: not an image).</summary>
    public static Func<string?, object?>? FromDataUrl { get; set; }

    /// <summary>Shrinks an image to the given side and returns PNG.</summary>
    public static Func<byte[], int, byte[]?>? ShrinkToPng { get; set; }
}

/// <summary>
/// A timer that fires on the UI thread: it remembers the thread it was started on
/// (both WPF and WinUI have SynchronizationContext). Repeats until stopped, like DispatcherTimer.
/// </summary>
public sealed class UiTimer
{
    private Timer? _timer;
    private int _version;

    public TimeSpan Interval { get; set; }
    public bool IsEnabled { get; private set; }
    public event EventHandler? Tick;

    public void Start()
    {
        Stop();
        IsEnabled = true;
        var version = _version;
        var context = SynchronizationContext.Current;
        _timer = new Timer(_ =>
        {
            if (context != null) context.Post(_ => Fire(version), null);
            else Fire(version);
        }, null, Interval, Interval);
    }

    public void Stop()
    {
        _version++;
        IsEnabled = false;
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>A tick posted before a stop or restart does not count.</summary>
    private void Fire(int version)
    {
        if (IsEnabled && version == _version) Tick?.Invoke(this, EventArgs.Empty);
    }
}
