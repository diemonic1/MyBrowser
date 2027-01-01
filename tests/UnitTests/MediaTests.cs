namespace MyBrowser.UnitTests;

/// <summary>Audio and video in the page menu: what counts as a file, what as a radio, and what the rows show.</summary>
public class MediaTests
{
    private static MediaAnswer? Read(string url, int status, string dest, params (string Name, string Value)[] headers) =>
        MediaAnswer.Read(url, status, n => n == "Sec-Fetch-Dest" ? dest : n == "Referer" ? "https://site.test/" : null,
            n => headers.Where(h => h.Name.Equals(n, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).FirstOrDefault());

    private static MediaAnswer File(string url, long size = 5_000_000, bool video = false) => new(MediaKind.File, url, video, size, video ? "video/mp4" : "audio/mpeg");

    // ───────────────────────────── answers ─────────────────────────────

    [Fact]
    public void A_file_asked_by_a_player_in_parts_has_the_size_of_the_whole()
    {
        var a = Read("https://cdn.test/a.mp4", 206, "video", ("Content-Type", "video/mp4"), ("Content-Range", "bytes 100-199/7000000"), ("Content-Length", "100"))!;
        Assert.Equal((MediaKind.File, true, 7_000_000L, "https://site.test/"), (a.Kind, a.IsVideo, a.Size, a.Referer));
    }

    [Fact]
    public void Pieces_fetched_by_a_script_are_not_files()
    {
        Assert.Null(Read("https://x.googlevideo.com/videoplayback?itag=137", 200, "empty", ("Content-Type", "video/mp4"), ("Content-Length", "900000")));
        Assert.Null(Read("https://cdn.test/seg1.m4a", 200, "empty", ("Content-Type", "audio/mp4"), ("Content-Length", "900000")));
        Assert.Null(Read("https://cdn.test/a.mp3", 206, "empty", ("Content-Type", "audio/mpeg"), ("Content-Range", "bytes 0-999/9000000")));
    }

    [Fact]
    public void A_whole_sound_fetched_by_a_script_is_a_file_unless_it_is_small()
    {
        Assert.Equal(MediaKind.File, Read("https://cdn.test/song.mp3?x=1", 200, "empty", ("Content-Type", "audio/mpeg"), ("Content-Length", "4000000"))?.Kind);
        Assert.Null(Read("https://cdn.test/click.mp3", 200, "empty", ("Content-Type", "audio/mpeg"), ("Content-Length", "9000")));
    }

    [Fact]
    public void An_endless_sound_is_a_radio()
    {
        Assert.Equal(MediaKind.Live, Read("https://r.test/live", 200, "audio", ("Content-Type", "audio/aacp"))?.Kind);
        Assert.Equal("Радио", Read("https://r.test/live.mp3", 200, "empty", ("Content-Type", "audio/mpeg"), ("icy-name", "Ð\u00A0Ð°Ð´Ð¸Ð¾"))?.Station);
        var huge = Read("https://r.test/live", 200, "audio", ("Content-Type", "audio/mpeg"), ("Content-Length", "54000000000"))!;
        Assert.Equal((MediaKind.Live, 0L), (huge.Kind, huge.Size));
        var pretends = Read("https://r.test/live", 206, "audio", ("Content-Type", "audio/mpeg"), ("Content-Range", "bytes 0-0/1073741823"), ("icy-name", "R"))!; // Radio Paradise
        Assert.Equal((MediaKind.Live, 0L), (pretends.Kind, pretends.Size));
    }

    [Fact]
    public void A_sound_without_a_size_that_can_be_rewound_is_a_file() =>
        Assert.Equal(MediaKind.File, Read("https://cdn.test/a", 200, "audio", ("Content-Type", "audio/mpeg"), ("Accept-Ranges", "bytes"))?.Kind);

    [Fact]
    public void Ordinary_answers_errors_and_advertising_are_skipped()
    {
        Assert.Null(Read("https://site.test/", 200, "document", ("Content-Type", "text/html")));
        Assert.Null(Read("https://cdn.test/a.mp3", 404, "audio", ("Content-Type", "audio/mpeg")));
        Assert.Null(Read("https://cdn.test/app.bin", 200, "empty", ("Content-Type", "application/octet-stream"), ("Content-Length", "9000000")));
        Assert.Null(Read("https://ads.adfox.ru/a.mp4", 200, "video", ("Content-Type", "video/mp4"), ("Content-Length", "9000000")));
    }

    // ───────────────────────────── playlists ─────────────────────────────

    [Fact]
    public void Only_a_live_playlist_without_a_picture_is_a_radio()
    {
        const string live = "#EXTM3U\n#EXTINF:6,\na1.aac?t=1\n#EXTINF:6,\na2.aac\n";
        Assert.True(LivePlaylist.Read("https://r.test/l.m3u8", live) is { IsLive: true, IsSound: true });
        Assert.False(LivePlaylist.Read("https://r.test/l.m3u8", live + "#EXT-X-ENDLIST\n")!.IsLive);
        Assert.Null(LivePlaylist.Read("https://r.test/l.m3u8", "#EXTM3U\n#EXTINF:6,\na1.ts\n")!.IsSound);
        Assert.Null(LivePlaylist.Read("https://r.test/l.m3u8", "<html>"));
    }

    [Fact]
    public void The_link_of_a_radio_with_several_qualities_is_the_main_one()
    {
        var finder = new MediaFinder();
        void List(string url, string text) => finder.AddPlaylist(new(MediaKind.Playlist, url), text);
        List("https://r.test/main.m3u8", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=128000,CODECS=\"mp4a.40.2\"\nhi/list.m3u8\n");
        List("https://r.test/hi/list.m3u8", "#EXTM3U\n#EXTINF:6,\n1.ts\n");
        List("https://v.test/main.m3u8", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=1,CODECS=\"avc1.64,mp4a.40.2\",RESOLUTION=1x1\nv.m3u8\n");
        List("https://v.test/v.m3u8", "#EXTM3U\n#EXTINF:6,\n1.ts\n");
        var item = Assert.Single(finder.Items([]));
        Assert.Equal(("https://r.test/main.m3u8", true), (item.Url, item.IsLive));
        Assert.False(finder.WantsPlaylist("https://r.test/hi/list.m3u8"));
    }

    [Theory]
    [InlineData("#EXTM3U\n#EXTINF:6,\n1.ts\n", null)] // no list of qualities
    [InlineData("#EXTM3U\n#EXTINF:6,\n1.ts\n", "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=64000\nlist.m3u8\n")] // the codecs are not named
    public void A_broadcast_that_does_not_say_whether_it_has_a_picture_is_a_radio_if_the_page_shows_none(string list, string? main)
    {
        var finder = new MediaFinder();
        if (main != null) finder.AddPlaylist(new(MediaKind.Playlist, "https://r.test/main.m3u8"), main);
        finder.AddPlaylist(new(MediaKind.Playlist, "https://r.test/list.m3u8"), list);
        var radio = Assert.Single(finder.Items([new MediaFrame { Title = "FM" }]));
        Assert.Equal((main == null ? "https://r.test/list.m3u8" : "https://r.test/main.m3u8", true), (radio.Url, radio.IsLive));
        Assert.False(finder.WantsPlaylist("https://r.test/list.m3u8"));
        Assert.Empty(finder.Items([new MediaFrame(), new MediaFrame { Picture = true }])); // a live video
        Assert.Empty(finder.Items([])); // the page said nothing
    }

    [Fact]
    public void A_playlist_is_known_by_its_address_if_the_server_or_the_cache_does_not_name_the_type()
    {
        foreach (var type in new[] { "text/plain", "application/octet-stream", "", "application/x-mpegURL" })
            Assert.Equal(MediaKind.Playlist, Read("https://r.test/live.m3u8?a=1", 200, "empty", ("Content-Type", type))?.Kind);
        Assert.Null(Read("https://r.test/readme.txt", 200, "empty", ("Content-Type", "text/plain")));
        Assert.Empty(new MediaFinder().Items([new MediaFrame { Players = [new() { Url = "https://r.test/film.m3u8", Video = true, Duration = 5000 }] }])); // a recording is not a file
    }

    [Fact]
    public void A_radio_the_engine_kept_silent_about_is_found_by_what_the_page_has_loaded()
    {
        var finder = new MediaFinder();
        MediaLoaded[] loaded = [new() { Url = "https://r.test/fm/main.m3u8" }, new() { Url = "https://r.test/fm/128/list.m3u8?listener=1" }];
        MediaFrame[] frames = [new() { Title = "Like FM", Address = "https://site.test/like", Loaded = [.. loaded] }];
        Assert.Empty(finder.Items(frames)); // a playlist is not a file
        Assert.Equal([("https://r.test/fm/main.m3u8", "https://site.test/"), (loaded[1].Url, "https://site.test/")], finder.Missed(frames));

        // Asked by us, the server gives another listener number.
        var quality = finder.AddPlaylist(new(MediaKind.Playlist, loaded[0].Url), "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=128000,CODECS=\"mp4a.40.2\"\n128/list.m3u8?listener=2\n");
        Assert.Equal("https://r.test/fm/128/list.m3u8?listener=2", quality);
        finder.AddPlaylist(new(MediaKind.Playlist, quality!), "#EXTM3U\n#EXTINF:6,\n1.aac\n");
        var radio = Assert.Single(finder.Items(frames));
        Assert.Equal(("https://r.test/fm/main.m3u8", true, "Like FM"), (radio.Url, radio.IsLive, radio.Title));
        Assert.Empty(finder.Missed(frames)); // not asked again
    }

    [Fact]
    public void A_playlist_the_server_has_moved_is_read_from_its_new_place_and_not_asked_again()
    {
        var finder = new MediaFinder();
        MediaFrame[] frames = [new() { Title = "Record", Address = "https://site.test/record", Loaded = [new() { Url = "https://r.test/record/96/list.m3u8" }] }];
        var quality = finder.AddPlaylist(new(MediaKind.Playlist, "https://r.test/record/list.m3u8"), "#EXTM3U\n#EXT-X-STREAM-INF:BANDWIDTH=128000,CODECS=\"mp4a.40.2\"\n112/list.m3u8\n", asked: "https://r.test/record/96/list.m3u8");
        Assert.Equal("https://r.test/record/112/list.m3u8", quality); // not .../96/112/...
        finder.AddPlaylist(new(MediaKind.Playlist, quality!), "#EXTM3U\n#EXTINF:6,\n1.aac\n");
        Assert.Equal("https://r.test/record/list.m3u8", Assert.Single(finder.Items(frames)).Url);
        Assert.Empty(finder.Missed(frames));
    }

    [Fact]
    public void A_player_outside_the_page_and_a_file_it_has_loaded_are_found_without_the_engine()
    {
        var finder = new MediaFinder();
        var players = MediaFinder.ReadPlayers("""[{"url":"https://r.test/live","video":false,"playing":true,"duration":-1}]""");
        MediaFrame[] frames = [new() { Title = "FM", Players = players, Loaded = [new() { Url = "https://cdn.test/song.mp3" }, new() { Url = "https://r.test/live" }] }];
        Assert.Equal([("https://r.test/live", true), ("https://cdn.test/song.mp3", false)], finder.Items(frames).Select(x => (x.Url, x.IsLive)));
        Assert.Equal("https://cdn.test/song.mp3", Assert.Single(finder.Unknown(frames)).Url); // may be an interface sound
        Assert.Empty(MediaFinder.ReadPlayers("nonsense"));
    }

    // ───────────────────────────── rows ─────────────────────────────

    [Fact]
    public void The_page_adds_the_length_the_name_and_the_cover()
    {
        var finder = new MediaFinder();
        finder.Add(File("https://cdn.test/1.mp3"));
        var frame = MediaFinder.ReadFrame("""
            {"title":"Page","image":"https://s.test/og.jpg","track":"Song","artist":"Band","art":"https://s.test/art.jpg",
             "players":[{"url":"https://cdn.test/1.mp3#t=5","video":false,"playing":true,"duration":225.4}]}
            """)!;
        var item = Assert.Single(finder.Items([frame]));
        Assert.Equal(("Band — Song", 225.4, 5_000_000L, "https://s.test/art.jpg"), (item.Title, item.Duration, item.Size, item.Cover));
    }

    [Fact]
    public void A_player_outside_the_page_gets_what_the_site_says_is_playing()
    {
        var finder = new MediaFinder();
        finder.Add(File("https://cdn.test/old-song.mp3"));
        finder.Add(File("https://cdn.test/2.mp3"));
        var items = finder.Items([new MediaFrame { Title = "Page", Track = "Don&#039;t" }]); // sites forget to decode
        Assert.Equal(["Don't", "old-song"], items.Select(x => x.Title));
    }

    [Fact]
    public void After_a_redirect_it_is_one_row_with_the_address_of_the_site()
    {
        var finder = new MediaFinder();
        finder.Add(new(MediaKind.Redirect, "https://r.test/go", Location: "https://edge7.test/live?token=1"));
        finder.Add(new(MediaKind.Live, "https://edge7.test/live?token=1"));
        var item = Assert.Single(finder.Items([new MediaFrame { Title = "Radio", Players = [new() { Url = "https://r.test/go", Duration = -1, Playing = true }] }]));
        Assert.Equal(("https://r.test/go", true, "Radio"), (item.Url, item.IsLive, item.Title));
    }

    [Fact]
    public void An_endless_redirect_does_not_hang()
    {
        var finder = new MediaFinder();
        finder.Add(new(MediaKind.Redirect, "https://r.test/a", Location: "https://r.test/b"));
        finder.Add(new(MediaKind.Redirect, "https://r.test/b", Location: "https://r.test/a"));
        finder.Add(File("https://r.test/a"));
        Assert.Single(finder.Items([]));
    }

    [Fact]
    public void A_file_from_the_cache_is_known_only_to_the_page()
    {
        var items = new MediaFinder().Items([new MediaFrame { Players = [
            new() { Url = "https://cdn.test/a.mp4", Video = true, Duration = 60 }, new() { Url = "https://cdn.test/podcast.mp3" },
            new() { Url = "https://cdn.test/player" }, new() { Url = "blob:https://cdn.test/1", Video = true, Duration = 60 }] }]);
        Assert.Equal(["https://cdn.test/a.mp4", "https://cdn.test/podcast.mp3"], items.Select(x => x.Url));
    }

    [Fact]
    public void Interface_sounds_and_live_video_are_left_out_and_the_playing_goes_first()
    {
        var finder = new MediaFinder();
        finder.Add(File("https://cdn.test/long-story.mp3"));
        finder.Add(File("https://cdn.test/beep.mp3", 20_000));
        finder.Add(File("https://cdn.test/camera", 0, video: true));
        finder.Add(File("https://cdn.test/other-story.mp3", 6_000_000));
        var items = finder.Items([new MediaFrame { Players = [new() { Url = "https://cdn.test/long-story.mp3", Playing = true, Duration = 100 }, new() { Url = "https://cdn.test/camera", Video = true, Duration = -1 }] }]);
        Assert.Equal(["long-story", "other-story"], items.Select(x => x.Title));
    }

    [Fact]
    public void What_came_from_the_cache_without_headers_is_shown_after_the_server_is_asked()
    {
        var finder = new MediaFinder();
        foreach (var name in new[] { "real-song", "station", "script", "silent", "open" }) finder.Add(Read($"https://cdn.test/{name}.mp3", 200, "audio")! with { Kind = MediaKind.File }); // YouTube: open, failure…
        MediaFrame[] frames = [new() { Track = "Now", Players = [new() { Url = "https://cdn.test/podcast.mp3", Duration = 600 }] }];
        Assert.Equal(["open", "silent", "script", "station", "real-song"], finder.Unknown(frames).Select(x => MediaNames.FromAddress(x.Url)!.Replace(' ', '-'))); // the length of the podcast is enough

        finder.Learn("https://cdn.test/open.mp3", File("https://cdn.test/open.mp3", 6167));
        finder.Learn("https://cdn.test/script.mp3", null);
        finder.Learn("https://cdn.test/real-song.mp3", File("https://cdn.test/real-song.mp3"));
        finder.Learn("https://cdn.test/station.mp3", new(MediaKind.Live, "https://cdn.test/station.mp3", Station: "FM") { IsStation = true });
        Assert.Equal([("silent", false, 0L), ("station", true, 0L), ("real-song", false, 5_000_000L), ("podcast", false, 0L)],
            finder.Items(frames).Select(x => (MediaNames.FromAddress(x.Url)!.Replace(' ', '-'), x.IsLive, x.Size)));
        Assert.Equal("Now", finder.Items(frames)[0].Title); // not given to the interface sound
        Assert.Equal("https://cdn.test/silent.mp3", Assert.Single(finder.Unknown(frames)).Url); // the others are not asked again
    }

    [Fact]
    public void Advertising_is_left_out_even_if_only_the_page_knows_about_it()
    {
        var finder = new MediaFinder();
        finder.Add(new(MediaKind.Redirect, "https://an.yandex.ru/go", Location: "https://cdn.test/ad.mp4"));
        finder.Add(File("https://cdn.test/ad.mp4", video: true));
        finder.Add(new(MediaKind.Live, "https://r.test/live") { IsStation = true });
        var items = finder.Items([new MediaFrame { Players = [
            new() { Url = "https://banners.adfox.ru/1/a.mp3", Playing = true, Duration = 31 }, new() { Url = "https://strm.yandex.ru/vh-canvas-converted/vod-content/1/VP9.webm", Video = true, Duration = 15 }] }]);
        Assert.Equal("https://r.test/live", Assert.Single(items).Url);
    }

    [Fact]
    public void A_newly_signed_address_of_the_same_file_is_one_row_and_another_page_starts_empty()
    {
        var finder = new MediaFinder();
        finder.Add(File("https://cdn.test/a.mp3?sign=1"));
        finder.Add(File("https://cdn.test/a.mp3?sign=2"));
        Assert.Equal("https://cdn.test/a.mp3?sign=2", Assert.Single(finder.Items([])).Url);
        finder.Clear();
        Assert.Empty(finder.Items([]));
    }

    [Fact]
    public void A_video_without_a_picture_is_cut_out_of_the_page_shot()
    {
        var player = new MediaPlayer { Url = "https://cdn.test/a.mp4", Video = true, Duration = 60, Place = [0.1, 0.2, 0.6, 0.7] };
        Assert.Equal(0.5, Assert.Single(new MediaFinder().Items([new MediaFrame { Players = [player] }])).Place!.Value.Width, 3);
        Assert.Null(Assert.Single(new MediaFinder().Items([new MediaFrame(), new MediaFrame { Players = [player] }])).Place); // where a frame is is not known
    }

    [Fact]
    public void A_sound_without_a_size_is_a_file_if_the_player_has_found_its_end_but_a_station_stays_a_radio()
    {
        var finder = new MediaFinder();
        finder.Add(new(MediaKind.Live, "https://cdn.test/one-story"));
        finder.Add(new(MediaKind.Live, "https://r.test/live") { IsStation = true });
        var items = finder.Items([new MediaFrame { Players = [new() { Url = "https://cdn.test/one-story", Duration = 200 }, new() { Url = "https://r.test/live", Duration = 67108 }] }]);
        Assert.Equal([("https://r.test/live", true, 0d), ("https://cdn.test/one-story", false, 200d)], items.Select(x => (x.Url, x.IsLive, x.Duration)));
    }

    // ───────────────────────────── names ─────────────────────────────

    [Theory]
    [InlineData("https://a.test/My_first%20song.mp3?x=1", "My first song")]
    [InlineData("https://a.test/0193ab77c2d1ffee.mp3", null)]
    [InlineData("https://a.test/video.mp4", null)]
    [InlineData("https://a.test/", null)]
    public void A_title_from_an_address(string url, string? title) => Assert.Equal(title, MediaNames.FromAddress(url));

    [Theory]
    [InlineData("AC/DC: Live?", ".mp3", "AC DC Live.mp3")]
    [InlineData("song.mp3", ".mp3", "song.mp3")]
    [InlineData("...", ".mp4", "media.mp4")]
    [InlineData("con", ".mp4", "_con.mp4")]
    public void A_file_name_windows_accepts(string title, string extension, string name) => Assert.Equal(name, MediaNames.FileName(title, extension));

    [Fact]
    public void Only_media_extensions_are_saved()
    {
        Assert.Equal(".mp3", MediaNames.FileExtension("https://a.test/run.exe", "audio/mpeg", false));
        Assert.Equal(".webm", MediaNames.FileExtension("https://a.test/get?f=1", "video/webm", true));
        Assert.True(MediaNames.FileName(new string('я', 500), ".mp3").Length <= 130);
    }

    [Theory]
    [InlineData(225.4, "3:45")]
    [InlineData(3725, "1:02:05")]
    [InlineData(0, "")]
    [InlineData(double.PositiveInfinity, "")]
    public void Length_in_words(double seconds, string text) => Assert.Equal(text, MediaNames.Duration(seconds));
}
