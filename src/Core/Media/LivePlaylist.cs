namespace MyBrowser;

/// <summary>
/// What an HLS playlist is. Needed only to recognize a radio broadcast this way: live and without a picture. Recordings and video are not downloaded.
/// </summary>
/// <param name="IsLive">New pieces keep being added.</param>
/// <param name="IsSound">True: there is certainly no picture; false: there certainly is; null: the text does not tell, only the player knows.</param>
/// <param name="Variants">Addresses of the same broadcast in other qualities, if this is the list of them.</param>
public sealed record LivePlaylist(bool IsLive, bool? IsSound, IReadOnlyList<string> Variants)
{
    private static readonly string[] Pictures = ["avc", "hvc", "hev", "vp8", "vp09", "vp9", "av01", "dvh", "mp4v"];
    private static readonly string[] Sounds = [".aac", ".mp3", ".m4a", ".ac3", ".ogg", ".opus"];

    public static LivePlaylist? Read(string url, string text)
    {
        if (!text.TrimStart('\uFEFF', ' ', '\r', '\n').StartsWith("#EXTM3U", StringComparison.Ordinal)) return null;
        var lines = text.Split('\n').Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
        var addresses = lines.Where(x => x[0] != '#').ToList();
        var streams = lines.Where(x => x.StartsWith("#EXT-X-STREAM-INF", StringComparison.Ordinal)).ToList();
        if (streams.Count > 0)
        {
            bool? sound = streams.Any(x => x.Contains("RESOLUTION=", StringComparison.Ordinal) || Pictures.Any(p => x.Contains(p, StringComparison.OrdinalIgnoreCase))) ? false
                : streams.All(x => x.Contains("CODECS=", StringComparison.Ordinal)) ? true : null;
            var origin = new Uri(url);
            return new(false, sound, addresses.Select(x => Uri.TryCreate(origin, x, out var u) ? u.AbsoluteUri : "").Where(x => x.Length > 0).ToList());
        }
        if (addresses.Count == 0) return null;
        var live = !lines.Any(x => x.StartsWith("#EXT-X-ENDLIST", StringComparison.Ordinal) || x.StartsWith("#EXT-X-PLAYLIST-TYPE", StringComparison.Ordinal));
        return new(live, addresses.All(x => Sounds.Contains(MediaNames.Extension(x), StringComparer.OrdinalIgnoreCase)) ? true : null, []);
    }
}
