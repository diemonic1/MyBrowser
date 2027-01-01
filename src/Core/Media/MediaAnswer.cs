namespace MyBrowser;

public enum MediaKind
{
    /// <summary>Not media, or a piece of a stream a file cannot be made of.</summary>
    None,
    /// <summary>A whole file: it can be downloaded as it is.</summary>
    File,
    /// <summary>An endless sound stream (online radio): only its link is useful.</summary>
    Live,
    /// <summary>An HLS playlist: what it is can be seen only from its text (<see cref="LivePlaylist"/>).</summary>
    Playlist,
    /// <summary>A player was sent to another address (<see cref="MediaAnswer.Location"/>).</summary>
    Redirect,
}

/// <summary>
/// A server's answer with sound or video, judged only by standard HTTP headers, without knowing any site. The main sign is who asked:
/// a player asking by itself (<c>Sec-Fetch-Dest: audio / video</c>) gets a whole file or a radio, while the pieces
/// of YouTube and the like are fetched by a script (<c>empty</c>). Docs: docs/ARCHITECTURE.md, item 87.
/// </summary>
/// <param name="Size">Bytes in the whole file; 0: unknown.</param>
/// <param name="Station">Radio name from the stream itself.</param>
/// <param name="Referer">The page that asked: some servers give nothing without it.</param>
public sealed record MediaAnswer(MediaKind Kind, string Url, bool IsVideo = false, long Size = 0, string Type = "", string? Station = null, string? Referer = null, string? Location = null)
{
    /// <summary>The stream calls itself a radio (icy-* headers), so a length it may name is invented: some stations promise a gigabyte.</summary>
    public bool IsStation { get; init; }

    /// <summary>Some radios promise a file of an impossible length instead of saying nothing.</summary>
    private const long Endless = 10L << 30;
    /// <summary>A sound fetched by a script is taken only as a whole file of this size: smaller ones are interface sounds.</summary>
    public const long MinSize = 200 << 10;

    // Not .aac and .m4a: fetched by a script, they are usually pieces of a stream.
    private static readonly HashSet<string> WholeSounds = new(StringComparer.OrdinalIgnoreCase) { ".mp3", ".ogg", ".opus", ".wav", ".flac" };

    // Advertising networks that show video inserts on ordinary sites.
    private static readonly string[] Ads =
        ["doubleclick.net", "googlesyndication.com", "imasdk.googleapis.com", "adfox.ru", "an.yandex.ru", "adriver.ru", "ad.mail.ru", "ads.vk.com"];

    /// <summary>Called for every answer on a page: an ordinary one leaves after a look or two at the headers.</summary>
    /// <param name="request">Request header by name; null: absent.</param>
    /// <param name="response">Response header by name; null: absent.</param>
    /// <returns>Null: not media.</returns>
    public static MediaAnswer? Read(string url, int status, Func<string, string?> request, Func<string, string?> response)
    {
        if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return null;
        if (status is 301 or 302 or 303 or 307 or 308)
        {
            return request("Sec-Fetch-Dest") is "audio" or "video" && Uri.TryCreate(url, UriKind.Absolute, out var from) && Uri.TryCreate(from, response("Location"), out var to)
                ? new(MediaKind.Redirect, url, Location: to.AbsoluteUri) : null;
        }
        if (status is not (200 or 206)) return null;

        var type = (response("Content-Type") ?? "").Split(';')[0].Trim().ToLowerInvariant();
        // Many servers do not know the type of a playlist, and from the engine's cache an answer comes without headers at all.
        if (type.Contains("mpegurl") || (type is "" or "application/octet-stream" or "binary/octet-stream" or "text/plain") && MediaNames.Extension(url).Equals(".m3u8", StringComparison.OrdinalIgnoreCase)) return IsAd(url) ? null : new(MediaKind.Playlist, url, Type: type, Referer: request("Referer"));
        var generic = type is "" or "application/octet-stream" or "binary/octet-stream";
        var sound = type.StartsWith("audio/", StringComparison.Ordinal) || type == "application/ogg";
        if (!generic && !sound && !type.StartsWith("video/", StringComparison.Ordinal)) return null;

        var dest = request("Sec-Fetch-Dest");
        var player = dest is "audio" or "video";
        if (!player && !sound || IsAd(url)) return null;
        var isVideo = dest != "audio" && !sound;

        var size = SizeOf(status, response);
        var station = response("icy-name");
        var radio = station != null || response("icy-br") != null || response("icy-metaint") != null;
        var ranges = status == 206 || string.Equals(response("Accept-Ranges"), "bytes", StringComparison.OrdinalIgnoreCase);
        MediaAnswer Of(MediaKind kind) => new(kind, url, isVideo, kind == MediaKind.Live ? 0 : size, type, Text(station), request("Referer")) { IsStation = radio };

        if (!isVideo && (radio || size >= Endless || size == 0 && player && !ranges)) return Of(MediaKind.Live);
        if (player) return Of(MediaKind.File);
        return status == 200 && size >= MinSize && WholeSounds.Contains(MediaNames.Extension(url)) ? Of(MediaKind.File) : null;
    }

    /// <summary>Size of the whole file, not of the part in this answer; 0: the server did not say.</summary>
    public static long SizeOf(int status, Func<string, string?> response)
    {
        if (status == 206) return long.TryParse(response("Content-Range")?.Split('/')[^1], out var total) ? Math.Max(0, total) : 0;
        return long.TryParse(response("Content-Length"), out var length) ? Math.Max(0, length) : 0;
    }

    public static bool IsAd(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && (Ads.Any(a => u.Host.Equals(a, StringComparison.OrdinalIgnoreCase) || u.Host.EndsWith("." + a, StringComparison.OrdinalIgnoreCase))
            || u.AbsolutePath.StartsWith("/vh-canvas-converted/", StringComparison.Ordinal)); // banners of the Yandex network: they come from the same server as its ordinary video

    /// <summary>Headers come as Latin-1, while stations write their names in UTF-8.</summary>
    private static string? Text(string? header)
    {
        if (string.IsNullOrWhiteSpace(header)) return null;
        header = header.Trim();
        if (header.All(c => c < 128) || header.Any(c => c > 255)) return header;
        try { return new System.Text.UTF8Encoding(false, true).GetString(System.Text.Encoding.Latin1.GetBytes(header)); }
        catch (System.Text.DecoderFallbackException) { return header; }
    }
}
