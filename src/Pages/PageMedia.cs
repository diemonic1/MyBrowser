using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Audio and video of a page for its right-click menu: listens to the engine's answers (<see cref="MediaFinder"/>) and asks the page only when
/// the menu opens. Nothing is added to the page and its players are not touched.
/// </summary>
internal static class PageMedia
{
    private sealed class Watch
    {
        public readonly MediaFinder Finder = new();
        public int Answers, Failed, Playlists, Unread;
        public string Trouble = "";
        public readonly List<CoreWebView2Frame> Frames = []; // keep references: otherwise the garbage collector removes the frame together with the handler
    }

    private static readonly ConditionalWeakTable<CoreWebView2, Watch> Pages = new();

    public static void Attach(CoreWebView2 cw, TabContext context)
    {
        var watch = Pages.GetOrCreateValue(cw);
        cw.ContentLoading += (_, _) =>
        {
            watch.Finder.Clear();
            (watch.Answers, watch.Failed, watch.Playlists, watch.Unread, watch.Trouble) = (0, 0, 0, 0, "");
        };
        cw.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            watch.Frames.Add(frame);
            frame.Destroyed += (_, _) => watch.Frames.Remove(frame);
        };
        var server = new MediaDownloads(cw, context);
        Windows.Foundation.TypedEventHandler<CoreWebView2, CoreWebView2WebResourceResponseReceivedEventArgs> onAnswer = (_, e) => OnAnswer(watch, server, e);
        cw.WebResourceResponseReceived += onAnswer;
        // A page opened by a link gets its contents after we have subscribed (NewWindow), and the engine forgets this subscription for good: without an error,
        // the event just never comes. Subscribing again when a navigation starts brings it back.
        cw.NavigationStarting += (_, _) =>
        {
            cw.WebResourceResponseReceived -= onAnswer;
            cw.WebResourceResponseReceived += onAnswer;
        };
    }

    private static async void OnAnswer(Watch watch, MediaDownloads server, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        var finder = watch.Finder;
        watch.Answers++;
        try
        {
            var (request, response) = (e.Request, e.Response);
            if (MediaAnswer.Read(request.Uri, response.StatusCode, name => request.Headers.Contains(name) ? request.Headers.GetHeader(name) : null,
                    name => response.Headers.Contains(name) ? response.Headers.GetHeader(name) : null) is not { } answer) return;
            if (answer.Kind != MediaKind.Playlist) { finder.Add(answer); return; }
            if (!finder.WantsPlaylist(answer.Url)) return;
            watch.Playlists++;
            var text = await TextAsync(watch, response);
            if (string.IsNullOrEmpty(text))
            {
                watch.Unread++;
                if (await server.TextAsync(answer.Url, answer.Referer) is { } own) (text, answer) = (own.Text, answer with { Url = own.Url });
            }
            if (!string.IsNullOrEmpty(text)) finder.AddPlaylist(answer, text);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException or InvalidOperationException or IOException or ArgumentException)
        {
            watch.Failed++; // the page is gone; or not, then it gets into the log together with the miss
            watch.Trouble = Short(ex);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static string Short(Exception ex) => $"{ex.GetType().Name} 0x{ex.HResult:X8}";

    /// <summary>Null: the engine did not keep the answer.</summary>
    private static async Task<string?> TextAsync(Watch watch, CoreWebView2WebResourceResponseView response)
    {
        try
        {
            using var content = await response.GetContentAsync();
            if (content == null || content.Size is 0 or > 1 << 20) return null;
            using var reader = new StreamReader(content.AsStreamForRead());
            return await reader.ReadToEndAsync();
        }
        catch (Exception ex)
        {
            watch.Trouble = Short(ex);
            return null;
        }
    }

    /// <summary>The menu is already open: a server that is silent for longer is not waited for, its file is shown without a size.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2.5);

    /// <summary>A frame answers in a few milliseconds or, if it is stuck (blocked advertising), never: the menu does not wait for it.</summary>
    private static readonly TimeSpan FramePatience = TimeSpan.FromSeconds(0.5);

    /// <summary>What can be downloaded from the page now.</summary>
    public static async Task<List<MediaItem>> FindAsync(CoreWebView2 cw, TabContext context)
    {
        if (!Pages.TryGetValue(cw, out var watch)) return [];
        var asked = new List<Task<MediaFrame?>> { AskAsync(() => cw.ExecuteScriptAsync(MediaFinder.Script).AsTask()) };
        asked.AddRange(watch.Frames.ToList().Select(f => AskAsync(() => f.ExecuteScriptAsync(MediaFinder.Script).AsTask())));
        var (finder, frames) = (watch.Finder, (await Task.WhenAll(asked)).OfType<MediaFrame>().ToList());
        var server = new MediaDownloads(cw, context);
        var missed = finder.Missed(frames);
        var came = await ReadMissedAsync(finder, server, missed, finder.Items(frames).Count > 0 ? Patience : 3 * Patience); // nothing else to show: the row may appear later
        // A sound, and none of the players in the page makes it: the player is outside (new Audio()), only the engine can find it.
        if (frames.Count > 0 && !frames.Any(x => x.Heard) && finder.Items(frames).Count == 0 && IsSounding(cw))
            frames[0] = frames[0] with { Players = [.. frames[0].Players, .. await OutsideAsync(cw)] };
        if (finder.Unknown(frames) is { Count: > 0 } unknown)
        {
            await Task.WhenAll(unknown.Select(async x =>
            {
                if (await server.AskAsync(x, Patience) is (true, var answer)) finder.Learn(x.Url, answer);
            }));
        }
        var items = finder.Items(frames);
        // The page sounds, but there is no row for it: without a record in the log such a miss cannot be told from a silent page. No addresses here.
        if (items.Count == 0 && IsSounding(cw))
            Journal.Log(new InvalidOperationException($"The page sounds, but no media is found: {finder.Describe()}, answers {watch.Answers} (failed {watch.Failed}), loaded by the page {frames.Sum(x => x.Loaded.Count)} (asked {missed.Count}, came {came}), playlists {watch.Playlists} (not given by the engine {watch.Unread} {watch.Trouble}), " +
                                                      $"frames answered {frames.Count} of {asked.Count}, players {frames.Sum(x => x.Players.Count)}, picture {frames.Any(x => x.Picture)}"));
        return items;
    }

    /// <summary>Playlists the engine did not tell about, in the order of loading: the list of qualities goes before them.</summary>
    /// <returns>How many the server gave.</returns>
    private static async Task<int> ReadMissedAsync(MediaFinder finder, MediaDownloads server, List<(string Url, string Referer)> missed, TimeSpan patience)
    {
        var texts = await Task.WhenAll(missed.Select(x => server.TextAsync(x.Url, x.Referer, patience)));
        var came = 0;
        foreach (var ((url, page), answer) in missed.Zip(texts))
        {
            if (answer is not { Text.Length: > 0 } list) continue;
            came++;
            MediaAnswer Of(string address) => new(MediaKind.Playlist, address, Referer: page.Length > 0 ? page : null);
            // By the address from our own list: the server refuses the one given to the page, it is for another listener.
            if (finder.AddPlaylist(Of(list.Url), list.Text, asked: url) is { } quality && finder.WantsPlaylist(quality) && await server.TextAsync(quality, page, patience) is { Text.Length: > 0 } inner)
                finder.AddPlaylist(Of(quality), inner.Text);
        }
        return came;
    }

    /// <summary>
    /// Players that sound but are not in the page. The engine looks through the page's memory, which takes time on a big page: only when there is a sound
    /// and nothing else explains it. Nothing is changed in the page.
    /// </summary>
    private static async Task<List<MediaPlayer>> OutsideAsync(CoreWebView2 cw)
    {
        async Task<JsonElement> CallAsync(string method, object parameters)
        {
            using var doc = JsonDocument.Parse(await cw.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters)).AsTask().WaitAsync(Patience));
            return doc.RootElement.Clone();
        }
        const string group = "mybrowser-media";
        try
        {
            var kind = await CallAsync("Runtime.evaluate", new { expression = "HTMLMediaElement.prototype", objectGroup = group });
            var all = await CallAsync("Runtime.queryObjects", new { prototypeObjectId = kind.GetProperty("result").GetProperty("objectId").GetString(), objectGroup = group });
            var told = await CallAsync("Runtime.callFunctionOn", new
            {
                objectId = all.GetProperty("objects").GetProperty("objectId").GetString(), returnByValue = true, functionDeclaration = MediaFinder.OutsideScript,
            });
            return MediaFinder.ReadPlayers(told.GetProperty("result").GetProperty("value").GetString());
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or TimeoutException or JsonException or KeyNotFoundException or InvalidOperationException) { return []; }
        finally
        {
            try { _ = cw.CallDevToolsProtocolMethodAsync("Runtime.releaseObjectGroup", JsonSerializer.Serialize(new { objectGroup = group })); }
            catch { /* the page is closed */ }
        }
    }

    private static bool IsSounding(CoreWebView2 cw)
    {
        try { return cw.IsDocumentPlayingAudio; }
        catch { return false; } // the page is closed
    }

    private static async Task<MediaFrame?> AskAsync(Func<Task<string>> ask)
    {
        try { return MediaFinder.ReadFrame(await ask().WaitAsync(FramePatience)); }
        catch { return null; } // the frame is closed or busy: the network still tells its part
    }
}
