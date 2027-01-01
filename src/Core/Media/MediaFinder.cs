using System.Text.Json;

namespace MyBrowser;

/// <summary>A row of the "Download audio and video" menu.</summary>
public sealed record MediaItem(string Url, bool IsVideo, bool IsLive, string Title)
{
    /// <summary>Seconds; 0: unknown.</summary>
    public double Duration { get; init; }
    /// <summary>Bytes; 0: unknown.</summary>
    public long Size { get; init; }
    public string Type { get; init; } = "";
    public string? Referer { get; init; }
    /// <summary>Address of a picture or the picture itself (data:); null: none.</summary>
    public string? Cover { get; init; }
    /// <summary>Where the video is on the visible page, if there is no other picture: a frame can be cut out of a page shot.</summary>
    public PageArea? Place { get; init; }
}

/// <summary>What <see cref="MediaFinder.Script"/> tells about one frame of a page.</summary>
public sealed record MediaFrame
{
    public string Title { get; init; } = "";
    public string Image { get; init; } = "";
    public string Address { get; init; } = "";
    /// <summary>What the site tells the system about what is playing (Media Session).</summary>
    public string Track { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Art { get; init; } = "";
    /// <summary>A player here shows a stream with a picture, or it is not clear yet.</summary>
    public bool Picture { get; init; }
    /// <summary>A player that is in the page sounds.</summary>
    public bool Heard { get; init; }
    /// <summary>What the page itself remembers as loaded: playlists and what its players asked for (Resource Timing).</summary>
    public List<MediaLoaded> Loaded { get; init; } = [];
    public List<MediaPlayer> Players { get; init; } = [];
}

public sealed record MediaLoaded
{
    public string Url { get; init; } = "";
    public bool Video { get; init; }
}

/// <summary>A &lt;video&gt; or &lt;audio&gt; element. <see cref="Duration"/>: 0 is unknown, -1 is endless.</summary>
public sealed record MediaPlayer
{
    public string Url { get; init; } = "";
    public bool Video { get; init; }
    public bool Playing { get; init; }
    public double Duration { get; init; }
    public string Title { get; init; } = "";
    public string Poster { get; init; } = "";
    public string Shot { get; init; } = "";
    /// <summary>Left, top, right, bottom in fractions of the window; empty: not visible.</summary>
    public double[] Place { get; init; } = [];
}

/// <summary>
/// Audio and video of one page: remembers the answers its players got (<see cref="Add"/>) and, when the menu opens, joins them with what the page shows.
/// Only whole files and radio; streams in pieces (YouTube, HLS, DASH) are deliberately not supported, so there is nothing tied to a site here.
/// </summary>
public sealed class MediaFinder
{
    private const int MaxAnswers = 60, MaxItems = 30;
    /// <summary>Seconds: a sound of this length is not an interface one, however small the file is.</summary>
    private const double LongEnough = 10;

    private readonly List<MediaAnswer> _answers = []; // the latest is last
    private readonly Dictionary<string, string> _sentFrom = []; // where a player was sent → where it was going
    private readonly Dictionary<string, (string Main, bool? IsSound)> _lists = []; // a quality of a broadcast → its main playlist
    private readonly HashSet<string> _read = []; // playlists whose text is known, whatever they turned out to be
    private readonly Dictionary<string, MediaAnswer> _broadcasts = []; // live, but whether there is a picture only the player knows

    private readonly Dictionary<string, MediaAnswer?> _told = []; // what a server said when we asked it ourselves; null: this is not media

    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Another page was opened.</summary>
    public void Clear()
    {
        _answers.Clear();
        _sentFrom.Clear();
        _lists.Clear();
        _read.Clear();
        _broadcasts.Clear();
        _told.Clear();
    }

    /// <summary>
    /// Rows that may turn out to be interface sounds: neither the size nor the length is known. The engine gives an answer from its cache without headers,
    /// so on a second visit even a sound of 6 KB comes here. The server has to be asked before they are shown (<see cref="Learn"/>).
    /// </summary>
    public List<MediaItem> Unknown(IReadOnlyList<MediaFrame> frames) => Items(frames).Where(x => !x.IsLive && x.Size == 0 && x.Duration < LongEnough && !_told.ContainsKey(x.Url)).ToList();

    /// <param name="answer">Null: the server gave something that is not media.</param>
    public void Learn(string url, MediaAnswer? answer) => _told[url] = answer;

    public void Add(MediaAnswer answer)
    {
        if (answer.Kind == MediaKind.Redirect)
        {
            if (_sentFrom.Count < 200 && answer.Location is { } to && to != answer.Url) _sentFrom[to] = answer.Url;
            return;
        }
        if (answer.Kind is not (MediaKind.File or MediaKind.Live)) return;
        var i = _answers.FindIndex(x => x.Url == answer.Url);
        if (i >= 0)
        {
            if (answer.Size == 0) answer = answer with { Size = _answers[i].Size }; // not every part tells the size of the whole
            _answers.RemoveAt(i);
        }
        _answers.Add(answer);
        if (_answers.Count > MaxAnswers) _answers.RemoveAt(0);
    }

    /// <summary>For the log: what is known, without addresses.</summary>
    public string Describe() => $"files {_answers.Count(x => x.Kind == MediaKind.File)}, radios {_answers.Count(x => x.Kind == MediaKind.Live)}, broadcasts of an unknown kind {_broadcasts.Count}, qualities {_lists.Count}";

    /// <summary>The text of a playlist is worth reading: a live one is requested again every few seconds.</summary>
    public bool WantsPlaylist(string url) => !(ListOf(url) is { } of && (of.IsSound == false || Knows(of.Main))) && !Knows(url);

    /// <summary>The main playlist of a quality. A server adds a number of the listener to the addresses, and when we ask it ourselves, the number is another one.</summary>
    private (string Main, bool? IsSound)? ListOf(string url)
    {
        if (_lists.TryGetValue(url, out var exact)) return exact;
        var path = PathOf(url);
        foreach (var (variant, list) in _lists)
            if (PathOf(variant) == path) return list;
        return null;
    }

    private static string PathOf(string url) => url.Split('?', 2)[0];

    /// <summary>
    /// Playlists the page has loaded but the engine did not tell about. The event about an answer is not reliable
    /// (docs/ARCHITECTURE.md, item 87), so the page's own list is the second source. The text has to be asked from the server.
    /// </summary>
    public List<(string Url, string Referer)> Missed(IReadOnlyList<MediaFrame> frames) =>
        frames.SelectMany(f => f.Loaded.Select(x => (x.Url, Referer: MediaRequest.RefererFor(f.Address, x.Url) ?? "")))
            .Where(x => IsList(x.Url) && !_read.Contains(x.Url) && ListOf(x.Url) == null && !MediaAnswer.IsAd(x.Url)).DistinctBy(x => x.Url).Take(6).ToList();

    private static bool IsList(string url) => MediaNames.Extension(url).Equals(".m3u8", StringComparison.OrdinalIgnoreCase);

    private bool Knows(string url) => _broadcasts.ContainsKey(url) || _answers.Any(x => x.Url == url);

    /// <returns>A quality whose text has to be read too: only there it is seen whether the broadcast is live. Null: nothing more is needed.</returns>
    /// <param name="asked">The address before redirects, if it was another one.</param>
    public string? AddPlaylist(MediaAnswer answer, string text, string? asked = null)
    {
        _read.Add(answer.Url);
        if (asked != null) _read.Add(asked);
        if (LivePlaylist.Read(answer.Url, text) is not { } list) return null;
        if (list.Variants.Count > 0)
        {
            foreach (var x in list.Variants) _lists[x] = (answer.Url, list.IsSound);
            return list.IsSound == false ? null : list.Variants[0];
        }
        var (main, sound) = ListOf(answer.Url) ?? (answer.Url, null);
        if (!list.IsLive || sound == false) return null;
        answer = answer with { Kind = MediaKind.Live, Url = main };
        if (sound == true || list.IsSound == true) Add(answer);
        else _broadcasts[main] = answer;
        return null;
    }

    /// <summary>The answer of <see cref="Script"/>; null: the frame did not give one.</summary>
    public static MediaFrame? ReadFrame(string? json)
    {
        try { return string.IsNullOrEmpty(json) || json == "null" ? null : JsonSerializer.Deserialize<MediaFrame>(json, Json); }
        catch (JsonException) { return null; }
    }

    /// <summary>The answer of <see cref="OutsideScript"/>.</summary>
    public static List<MediaPlayer> ReadPlayers(string? json)
    {
        try { return string.IsNullOrEmpty(json) ? [] : JsonSerializer.Deserialize<List<MediaPlayer>>(json, Json) ?? []; }
        catch (JsonException) { return []; }
    }

    private sealed record Found(MediaAnswer Answer, string Url, MediaFrame? Frame, MediaPlayer? Player);

    /// <param name="frames">The page itself first, then its frames.</param>
    public List<MediaItem> Items(IReadOnlyList<MediaFrame> frames)
    {
        var players = new Dictionary<string, (MediaFrame Frame, MediaPlayer Player)>();
        foreach (var frame in frames)
            foreach (var p in frame.Players)
                if (Clean(p.Url) is { } url && (!players.TryGetValue(url, out var was) || p.Playing && !was.Player.Playing)) players[url] = (frame, p);

        var found = new List<Found>();
        // The page has no player with a picture, so a broadcast of an unknown kind is a radio.
        var radios = frames.Count > 0 && !frames.Any(x => x.Picture) ? _broadcasts.Values : Enumerable.Empty<MediaAnswer>();
        foreach (var a in Enumerable.Reverse(_answers).Concat(radios))
        {
            // The address the site itself uses: the final one is often issued for a short time.
            var url = Start(a.Url);
            var (frame, player) = players.TryGetValue(url, out var at) || players.TryGetValue(a.Url, out at) ? at : default;
            found.Add(new(a, url, frame, player));
        }
        // Loaded before we started to watch or taken from the cache: the page alone knows about them.
        foreach (var (url, (frame, p)) in players)
        {
            if (found.Any(x => x.Player == p)) continue;
            if (p.Duration < 0 ? p.Video : p.Duration == 0 && !p.Playing && !MediaNames.IsMedia(url) || IsList(url)) continue;
            found.Add(new(new(p.Duration < 0 ? MediaKind.Live : MediaKind.File, url, p.Video, Referer: MediaRequest.RefererFor(frame.Address, url)), url, frame, p));
        }
        foreach (var frame in frames)
            foreach (var x in frame.Loaded)
                if (Clean(x.Url) is { } url && !IsList(url) && found.All(y => y.Url != url && y.Answer.Url != url))
                    found.Add(new(new(MediaKind.File, url, x.Video, Referer: MediaRequest.RefererFor(frame.Address, url)), url, null, null));
        found = found.Where(x => !MediaAnswer.IsAd(x.Url) && !MediaAnswer.IsAd(x.Answer.Url)).Select(WithTold).OfType<Found>().Where(IsWorthy).ToList();
        // The same file by a newly signed address.
        found = found.DistinctBy(x => x.Url).DistinctBy(x => x.Answer.Size > 0 && Uri.TryCreate(x.Url, UriKind.Absolute, out var u) ? u.AbsolutePath + "|" + x.Answer.Size : x.Url).ToList();

        var top = frames.Count > 0 ? frames[0] : new MediaFrame();
        // A player outside the page (new Audio()) is not visible: what the site says is playing is the sound loaded last.
        var heard = found.Any(x => x.Player is { Playing: true }) ? null : found.FirstOrDefault(x => x.Player == null && !x.Answer.IsVideo);
        var session = frames.FirstOrDefault(x => x.Track.Length > 0);
        var alone = found.Count == 1;
        return found.OrderByDescending(x => x.Player?.Playing == true).Take(MaxItems).Select(x => Item(x, top, x == heard ? session : null, alone)).ToList();
    }

    private Found? WithTold(Found x)
    {
        var a = x.Answer;
        if (_told.TryGetValue(x.Url, out var told))
        {
            if (told == null) return null;
            a = a with { Kind = told.Kind == MediaKind.Live ? MediaKind.Live : a.Kind, Size = a.Size > 0 ? a.Size : told.Size, Type = a.Type.Length > 0 ? a.Type : told.Type, Station = a.Station ?? told.Station, IsStation = a.IsStation || told.IsStation };
        }
        // The player has found the end: an ordinary file whose size the server did not tell.
        if (a is { Kind: MediaKind.Live, IsStation: false } && x.Player is { Duration: > 0 }) a = a with { Kind = MediaKind.File };
        return x with { Answer = a };
    }

    private static MediaItem Item(Found x, MediaFrame top, MediaFrame? heard, bool alone)
    {
        var (a, p) = (x.Answer, x.Player);
        var live = a.Kind == MediaKind.Live;
        var told = heard ?? (x.Frame is { Track.Length: > 0 } f && (p!.Playing || f.Players.Count == 1) ? f : null);
        var page = alone || x.Frame is not { Title.Length: > 0 } ? top.Title : x.Frame.Title;
        var track = told == null ? "" : told.Artist.Length > 0 ? told.Artist + " — " + told.Track : told.Track;
        var file = MediaNames.FromAddress(x.Url);
        string?[] names = live ? [a.Station, p?.Title, page, track] : alone ? [p?.Title, track, page, file] : [p?.Title, track, file, page];
        string?[] covers = [p?.Poster, told?.Art, p?.Shot, live || alone ? top.Image : null];
        var cover = covers.FirstOrDefault(s => !string.IsNullOrEmpty(s));
        return new MediaItem(x.Url, a.IsVideo, live, string.Join(' ', System.Net.WebUtility.HtmlDecode(names.FirstOrDefault(s => !string.IsNullOrWhiteSpace(s)) ?? UrlUtil.HostOf(x.Url)).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
        {
            Duration = live ? 0 : Math.Max(0, p?.Duration ?? 0), Size = a.Size, Type = a.Type, Referer = a.Referer, Cover = cover,
            // Only the page itself: where a frame is on it is not known.
            Place = cover == null && a.IsVideo && x.Frame == top && p!.Place is [var l, var t, var r, var b] ? PageArea.Between(l * 1000, t * 1000, r * 1000, b * 1000, 1000, 1000) : null,
        };
    }

    /// <summary>Interface sounds, tiny looped clips and live video are left out.</summary>
    private static bool IsWorthy(Found x)
    {
        var duration = x.Player?.Duration ?? 0;
        if (x.Answer.Kind == MediaKind.Live) return true;
        if (x.Answer.IsVideo && duration < 0) return false;
        return duration is <= 0 or >= 3 && (x.Answer.Size == 0 || x.Answer.Size >= MediaAnswer.MinSize || duration >= LongEnough);
    }

    private string Start(string url)
    {
        for (var i = 0; i < 10 && _sentFrom.TryGetValue(url, out var from); i++) url = from;
        return url;
    }

    private static string? Clean(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? u.GetLeftPart(UriPartial.Query) : null;

    /// <summary>Called on the list of all players the page has in memory: those that sound but are not in the page.</summary>
    public const string OutsideScript = """
        function () {
          return JSON.stringify(this.filter((x) => { try { return !x.isConnected && !x.paused && /^https?:/i.test(x.currentSrc); } catch { return false; } }).slice(0, 10)
            .map((x) => ({ url: x.currentSrc, video: x.videoWidth > 0, playing: true, duration: x.duration === Infinity ? -1 : x.duration > 0 ? x.duration : 0 })));
        }
        """;

    /// <summary>Run in every frame when the menu opens; only reads. A frame of a video from another site is not given to scripts, then there is no Shot.</summary>
    public const string Script = """
        (() => {
          const text = (s) => String(s || '').slice(0, 300);
          const link = (s) => { try { return s ? new URL(s, document.baseURI).href : ''; } catch { return ''; } };
          const meta = (n) => link(document.querySelector(`meta[property="${n}"],meta[name="${n}"]`)?.content);
          const now = navigator.mediaSession?.metadata;
          const shot = (v) => {
            try {
              if (v.poster || v.readyState < 2 || !v.videoWidth) return '';
              const c = document.createElement('canvas');
              c.width = 240; c.height = Math.max(1, Math.round(240 * v.videoHeight / v.videoWidth));
              c.getContext('2d').drawImage(v, 0, 0, c.width, c.height);
              return c.toDataURL('image/jpeg', 0.8);
            } catch { return ''; }
          };
          const place = (v) => {
            if (v.ownerDocument !== document) return [];
            const r = v.getBoundingClientRect();
            const a = [Math.max(0, r.left), Math.max(0, r.top), Math.min(innerWidth, r.right), Math.min(innerHeight, r.bottom)];
            return v.readyState >= 2 && a[2] - a[0] > 40 && a[3] - a[1] > 40 ? [a[0] / innerWidth, a[1] / innerHeight, a[2] / innerWidth, a[3] / innerHeight] : [];
          };
          // A video taken out of the page is in the document of its "picture in picture" window.
          const all = (tags) => [document, window.documentPictureInPicture?.window?.document].flatMap((d) => d ? [...d.querySelectorAll(tags)] : []);
          const players = all('video,audio').map((x) => ({ x, url: x.currentSrc || x.src || x.querySelector('source')?.src || '' }))
            .filter(({ url }) => /^https?:/i.test(url)).slice(0, 40).map(({ x, url }, i) => {
              const video = x.tagName === 'VIDEO' && !(x.readyState > 0 && !x.videoWidth);
              return {
                url, video, playing: !x.paused && !x.ended, duration: x.duration === Infinity ? -1 : x.duration > 0 ? x.duration : 0,
                title: text(x.title || x.getAttribute('aria-label')), poster: link(x.poster), shot: video && i < 10 ? shot(x) : '', place: video ? place(x) : [],
              };
            });
          const loaded = [...new Map(performance.getEntriesByType('resource')
            .filter((e) => /^https?:/i.test(e.name) && (/\.m3u8(\?|#|$)/i.test(e.name) || e.initiatorType === 'audio' || e.initiatorType === 'video' && !/\.(png|jpe?g|webp|gif|svg|avif|vtt)(\?|#|$)/i.test(e.name)))
            .map((e) => [e.name, { url: e.name, video: e.initiatorType === 'video' }])).values()].slice(0, 30);
          const heard = all('video,audio').some((x) => !x.paused && !x.muted && x.volume > 0);
          const art = now?.artwork;
          const picture = all('video').some((v) => (v.srcObject || /^blob:/i.test(v.currentSrc || v.src)) && !(v.readyState > 0 && !v.videoWidth));
          return {
            title: text(meta('og:title') ? document.querySelector('meta[property="og:title"],meta[name="og:title"]').content : document.title),
            image: meta('og:image'), address: location.href, track: text(now?.title), artist: text(now?.artist), art: art?.length ? link(art[art.length - 1].src) : '', picture, heard, loaded, players,
          };
        })()
        """;
}
