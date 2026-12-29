namespace MyBrowser;

/// <summary>
/// How much engine data of a password-protected profile is already unpacked: the bar in place of the page. Unpacking only adds numbers, and whoever
/// asks does the counting and drawing, so it does not slow unpacking down.
/// The total number of bytes inside the archive is unknown until reading ends. So the fraction is "how much of the archive is read" × "how much of what is read
/// is already written": reading runs tens of megabytes ahead of writing, and one without the other would lie.
/// </summary>
public sealed class UnpackProgress
{
    /// <summary>Creating a file in an EFS folder takes long at any size (docs/ARCHITECTURE.md, item 60): a small file weighs more than its bytes.</summary>
    private const long FileCost = 256 * 1024;

    private readonly object _lock = new();
    private long _taken, _written, _end;
    private double _read, _shown;

    /// <summary>From 0 to 1, never goes back; null: unpacking has not started yet (waiting for the previous session to be sealed).</summary>
    public double? Value
    {
        get
        {
            lock (_lock)
            {
                if (_end == 0) return null;
                if (_taken > 0) _shown = Math.Max(_shown, Math.Min(1, _read * _written / _taken));
                return _shown;
            }
        }
    }

    /// <param name="end">Where the data ends in the archive file: after it is the random tail, which is not read.</param>
    internal void Start(long end)
    {
        lock (_lock) _end = Math.Max(1, end);
    }

    /// <summary>The archive is read up to this point.</summary>
    internal void ReadTo(long position)
    {
        lock (_lock) _read = Math.Max(_read, Math.Min(1, (double)position / _end));
    }

    /// <summary>A file went into work.</summary>
    internal void Take(long length)
    {
        lock (_lock) _taken += length + FileCost;
    }

    internal void Wrote(long bytes)
    {
        lock (_lock) _written += bytes;
    }

    /// <summary>A file is closed and on disk.</summary>
    internal void FileDone() => Wrote(FileCost);

    /// <summary>Everything is written.</summary>
    internal void Finish()
    {
        lock (_lock) (_end, _shown) = (Math.Max(1, _end), 1);
    }
}
