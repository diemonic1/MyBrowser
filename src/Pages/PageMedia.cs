using System.IO;
using System.Runtime.CompilerServices;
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
        public readonly List<CoreWebView2Frame> Frames = []; // keep references: otherwise the garbage collector removes the frame together with the handler
    }

    private static readonly ConditionalWeakTable<CoreWebView2, Watch> Pages = new();

    public static void Attach(CoreWebView2 cw)
    {
        var watch = Pages.GetOrCreateValue(cw);
        cw.ContentLoading += (_, _) => watch.Finder.Clear();
        cw.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            watch.Frames.Add(frame);
            frame.Destroyed += (_, _) => watch.Frames.Remove(frame);
        };
        cw.WebResourceResponseReceived += (_, e) => OnAnswer(watch.Finder, e);
    }

    private static async void OnAnswer(MediaFinder finder, CoreWebView2WebResourceResponseReceivedEventArgs e)
    {
        try
        {
            var (request, response) = (e.Request, e.Response);
            if (MediaAnswer.Read(request.Uri, response.StatusCode, name => request.Headers.Contains(name) ? request.Headers.GetHeader(name) : null,
                    name => response.Headers.Contains(name) ? response.Headers.GetHeader(name) : null) is not { } answer) return;
            if (answer.Kind != MediaKind.Playlist) { finder.Add(answer); return; }
            if (!finder.WantsPlaylist(answer.Url)) return;
            using var content = await response.GetContentAsync();
            if (content == null || content.Size is 0 or > 1 << 20) return;
            using var reader = new StreamReader(content.AsStreamForRead());
            finder.AddPlaylist(answer, await reader.ReadToEndAsync());
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ObjectDisposedException or InvalidOperationException or IOException or ArgumentException) { /* the page is gone or did not keep the answer */ }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>The menu is already open: a server that is silent for longer is not waited for, its file is shown without a size.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(2.5);

    /// <summary>What can be downloaded from the page now.</summary>
    public static async Task<List<MediaItem>> FindAsync(CoreWebView2 cw, TabContext context)
    {
        if (!Pages.TryGetValue(cw, out var watch)) return [];
        var asked = new List<Task<MediaFrame?>> { AskAsync(() => cw.ExecuteScriptAsync(MediaFinder.Script).AsTask()) };
        asked.AddRange(watch.Frames.ToList().Select(f => AskAsync(() => f.ExecuteScriptAsync(MediaFinder.Script).AsTask())));
        var (finder, frames) = (watch.Finder, (await Task.WhenAll(asked)).OfType<MediaFrame>().ToList());
        if (finder.Unknown(frames) is { Count: > 0 } unknown)
        {
            var server = new MediaDownloads(cw, context);
            await Task.WhenAll(unknown.Select(async x =>
            {
                if (await server.AskAsync(x, Patience) is (true, var answer)) finder.Learn(x.Url, answer);
            }));
        }
        return finder.Items(frames);
    }

    private static async Task<MediaFrame?> AskAsync(Func<Task<string>> ask)
    {
        try { return MediaFinder.ReadFrame(await ask().WaitAsync(TimeSpan.FromSeconds(2))); }
        catch { return null; } // the frame is closed or busy: the network still tells its part
    }
}
