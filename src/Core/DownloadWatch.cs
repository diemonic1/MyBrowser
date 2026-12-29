namespace MyBrowser;

/// <summary>
/// What to think of a download the engine fell silent about, judging by its file. The engine stops reporting when the page that started the download
/// closes (the file is still downloaded to the end), and sometimes never says "completed" although all bytes have arrived.
/// </summary>
public static class DownloadWatch
{
    /// <summary>Silence after which the file itself is looked at.</summary>
    public static readonly TimeSpan Silence = TimeSpan.FromSeconds(3);
    /// <summary>Silence after which a whole media file without the engine's mark counts as downloaded.</summary>
    public static readonly TimeSpan LongSilence = TimeSpan.FromSeconds(8);

    public enum Verdict
    {
        /// <summary>Still going, or nothing is known.</summary>
        Wait,
        /// <summary>Whole, and the engine finished with it: it has put the "from the internet" mark.</summary>
        Done,
        /// <summary>Whole, but the engine never finished with it: it still considers the file its own and would delete it.</summary>
        Stuck,
    }

    // Only what cannot run: for the rest the silence may be a security check that must not be skipped.
    private static readonly HashSet<string> Media = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".m4v", ".mov", ".webm", ".mkv", ".avi", ".mp3", ".m4a", ".aac", ".ogg", ".opus", ".flac", ".wav",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".bmp",
    };

    /// <param name="path">Where the engine saves the file.</param>
    /// <param name="total">Size the server promised; 0 means unknown.</param>
    /// <param name="silent">How long the engine has reported nothing.</param>
    /// <returns>The verdict and the size of the file on disk (0: no file). Not from the UI thread.</returns>
    public static (Verdict Verdict, long Size) Look(string path, long total, TimeSpan silent)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return (Verdict.Wait, 0);
            var size = file.Length;
            if (total > 0 && size != total) return (Verdict.Wait, size);
            if (File.Exists(path + ":Zone.Identifier")) return (Verdict.Done, size);
            return (total > 0 && silent >= LongSilence && Media.Contains(file.Extension) ? Verdict.Stuck : Verdict.Wait, size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return (Verdict.Wait, 0); }
    }
}
