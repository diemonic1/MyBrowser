using System.Text.RegularExpressions;

namespace MyBrowser;

/// <summary>Names and captions of media found on a page.</summary>
public static class MediaNames
{
    private const int MaxName = 120;

    private static readonly Dictionary<string, string> ByType = new()
    {
        ["audio/mpeg"] = ".mp3", ["audio/mp3"] = ".mp3", ["audio/mp4"] = ".m4a", ["audio/x-m4a"] = ".m4a", ["audio/m4a"] = ".m4a", ["audio/aac"] = ".aac", ["audio/aacp"] = ".aac",
        ["audio/ogg"] = ".ogg", ["application/ogg"] = ".ogg", ["audio/opus"] = ".opus", ["audio/wav"] = ".wav", ["audio/x-wav"] = ".wav", ["audio/wave"] = ".wav",
        ["audio/flac"] = ".flac", ["audio/x-flac"] = ".flac", ["audio/webm"] = ".weba",
        ["video/mp4"] = ".mp4", ["video/webm"] = ".webm", ["video/ogg"] = ".ogv", ["video/quicktime"] = ".mov", ["video/x-matroska"] = ".mkv", ["video/x-m4v"] = ".m4v",
    };

    private static readonly HashSet<string> Known = new(ByType.Values.Concat([".oga", ".mka", ".mpg", ".mpeg", ".avi", ".3gp"]), StringComparer.OrdinalIgnoreCase);

    // Words that name nothing.
    private static readonly HashSet<string> Empty = new(StringComparer.OrdinalIgnoreCase)
    {
        "video", "audio", "media", "index", "stream", "file", "play", "playlist", "master", "default", "source", "track", "download", "listen", "get", "output", "original", "sound",
    };

    /// <summary>Extension from the path of an address, with the dot; empty if there is none.</summary>
    public static string Extension(string url)
    {
        var path = PathOf(url);
        var dot = path.LastIndexOf('.');
        return dot > path.LastIndexOf('/') && path.Length - dot is > 1 and <= 6 ? path[dot..].ToLowerInvariant() : "";
    }

    /// <summary>The address itself says it is a media file.</summary>
    public static bool IsMedia(string url) => Known.Contains(Extension(url));

    /// <summary>Only media extensions: whatever the server calls its file, nothing that can be run is saved.</summary>
    public static string FileExtension(string url, string type, bool isVideo) =>
        Extension(url) is var own && Known.Contains(own) ? own : ByType.GetValueOrDefault(type) ?? (isVideo ? ".mp4" : ".mp3");

    /// <summary>File name made of a title, without what Windows does not allow.</summary>
    public static string FileName(string title, string extension)
    {
        var bad = Path.GetInvalidFileNameChars();
        var name = Regex.Replace(string.Concat(title.Select(c => bad.Contains(c) ? ' ' : c)), @"\s+", " ").Trim(' ', '.');
        if (name.EndsWith(extension, StringComparison.OrdinalIgnoreCase)) name = name[..^extension.Length].TrimEnd(' ', '.');
        if (name.Length > MaxName)
        {
            var cut = char.IsHighSurrogate(name[MaxName - 1]) ? MaxName - 1 : MaxName;
            name = name[..cut].TrimEnd(' ', '.');
        }
        if (name.Length == 0) name = "media";
        if (Regex.IsMatch(name, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase)) name = "_" + name; // names of Windows devices
        return name + extension;
    }

    /// <summary>A title from the file name; null if it is a number, a code or a word like "video".</summary>
    public static string? FromAddress(string url)
    {
        var name = PathOf(url).TrimEnd('/');
        name = name[(name.LastIndexOf('/') + 1)..];
        var extension = Extension(url);
        if (Known.Contains(extension)) name = name[..^extension.Length];
        try { name = Uri.UnescapeDataString(name); } catch (UriFormatException) { /* as is */ }
        name = Regex.Replace(name, @"[_+\s]+", " ").Trim();
        var letters = name.Count(char.IsLetter);
        if (letters < 3 || name.Count(char.IsDigit) > letters || Empty.Contains(name)) return null;
        return Regex.IsMatch(name, @"^[0-9a-fA-F-]{12,}$") || name.Length > 24 && !name.Any(c => c is ' ' or '-' or '.') ? null : name;
    }

    /// <summary>"3:45", "1:02:05"; empty if unknown.</summary>
    public static string Duration(double seconds)
    {
        if (!double.IsFinite(seconds) || seconds < 0.5 || seconds > 360_000) return "";
        var s = (long)Math.Round(seconds);
        return s >= 3600 ? $"{s / 3600}:{s / 60 % 60:00}:{s % 60:00}" : $"{s / 60}:{s % 60:00}";
    }

    private static string PathOf(string url)
    {
        var end = url.IndexOfAny(['?', '#']);
        var path = end < 0 ? url : url[..end];
        var host = path.IndexOf("://", StringComparison.Ordinal);
        if (host < 0) return path;
        var slash = path.IndexOf('/', host + 3);
        return slash < 0 ? "" : path[slash..];
    }
}
