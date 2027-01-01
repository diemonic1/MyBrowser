using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

/// <summary>
/// Downloads of audio and video from the page menu. The engine downloads, as for any link: a hidden page of the same owner opens the file, and the answer
/// is marked "save, do not show" on the way (docs/ARCHITECTURE.md, item 87). The site's page is not touched.
/// </summary>
/// <param name="cw">The page: its cookies are used.</param>
internal sealed class MediaDownloads(CoreWebView2 cw, TabContext context)
{
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(30);

    private readonly CoreWebView2CookieManager _cookies = cw.CookieManager;

    private Task<string> CookiesAsync(string url)
    {
        var done = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        UiThread.Post(async () =>
        {
            try { done.TrySetResult(string.Join("; ", (await _cookies.GetCookiesAsync(url)).Select(c => c.Name + "=" + c.Value))); }
            catch { done.TrySetResult(""); } // the page is closed
        });
        return done.Task;
    }

    /// <summary>Asks the server about a file whose size is not known; it may turn out to be a radio. The same item if there is no answer.</summary>
    public async Task<MediaItem> LookAsync(MediaItem item) => Told(item, (await AskAsync(item, TimeSpan.FromSeconds(6))).Answer);

    /// <summary>What the server says about the file. Came without an answer: this is not media. Did not come: the server is silent or refused, nothing is known.</summary>
    public async Task<(bool Came, MediaAnswer? Answer)> AskAsync(MediaItem item, TimeSpan patience)
    {
        try
        {
            using var limit = new CancellationTokenSource(patience);
            using var answer = await new MediaRequest(item.Url, item.Referer, CookiesAsync).OpenAsync(onlyStart: true, limit.Token);
            return (true, Read(item, (int)answer.StatusCode, name => MediaRequest.Header(answer, name)));
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException) { return (false, null); }
    }

    /// <summary>The text of a playlist the engine did not give, and the address it came from after redirects: addresses inside are counted from it. Null: no answer.</summary>
    public async Task<(string Text, string Url)?> TextAsync(string url, string? referer, TimeSpan? patience = null)
    {
        try
        {
            using var limit = new CancellationTokenSource(patience ?? TimeSpan.FromSeconds(6));
            using var answer = await new MediaRequest(url, referer, CookiesAsync).OpenAsync(onlyStart: false, limit.Token);
            if (answer.Content.Headers.ContentLength > 1 << 20) return null;
            return (await answer.Content.ReadAsStringAsync(limit.Token), answer.RequestMessage?.RequestUri?.AbsoluteUri ?? url);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or InvalidOperationException) { return null; }
    }

    private static MediaAnswer? Read(MediaItem item, int status, Func<string, string?> header) =>
        MediaAnswer.Read(item.Url, status, name => name == "Sec-Fetch-Dest" ? item.IsVideo ? "video" : "audio" : null, header);

    private static MediaItem Told(MediaItem item, MediaAnswer? answer)
    {
        return answer == null ? item
            : item with { IsLive = answer.Kind == MediaKind.Live && (answer.IsStation || item.Duration <= 0), Size = answer.Size, Type = answer.Type, Title = answer is { Kind: MediaKind.Live, Station: { } name } ? name : item.Title };
    }

    /// <summary>A cover or a poster. Not through the system cache, where incognito would leave a trace.</summary>
    public async Task<byte[]?> PictureAsync(string url, string? referer)
    {
        const int limit = 8 << 20;
        try
        {
            if (url.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
                return url.IndexOf(";base64,", StringComparison.OrdinalIgnoreCase) is var at and > 0 ? Convert.FromBase64String(Uri.UnescapeDataString(url[(at + 8)..])) : null;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")) return null;
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var answer = await new MediaRequest(url, referer, CookiesAsync).OpenAsync(onlyStart: false, stop.Token);
            if (answer.Content.Headers.ContentLength > limit) return null;
            await using var input = await answer.Content.ReadAsStreamAsync(stop.Token);
            using var memory = new MemoryStream();
            var buffer = new byte[64 * 1024];
            for (int n; (n = await input.ReadAsync(buffer, stop.Token)) > 0;)
            {
                memory.Write(buffer, 0, n);
                if (memory.Length > limit) return null;
            }
            return memory.ToArray();
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or FormatException) { return null; }
    }

    /// <summary>
    /// Starts a download. No record: with <see cref="MediaItem.IsLive"/> this is a radio, it has no end; otherwise the person changed their mind.
    /// Throws if the file is not given.
    /// </summary>
    /// <param name="window">The window where "Save as" opens.</param>
    public async Task<(DownloadRecord? Record, MediaItem Item)> StartAsync(MediaItem item, nint window)
    {
        if (context.IsClosed || MainWindow.Primary?.WindowHandle is not { } parent) return (null, item);
        // A page per download: after an endless answer the same one opens nothing more (probe).
        var controller = await context.Engine.CreatePageAsync(parent);
        var closed = false;
        void Close()
        {
            if (closed) return;
            closed = true;
            UiThread.Post(() => { try { controller.Close(); } catch (Exception ex) { Journal.Log(ex); } }); // not from inside its own event
        }

        DownloadRecord? record = null;
        try
        {
            controller.IsVisible = false;
            var page = controller.CoreWebView2;
            page.IsMuted = true;
            page.NewWindowRequested += (_, e) => e.Handled = true;
            page.LaunchingExternalUriScheme += (_, e) => e.Cancel = true;
            page.BasicAuthenticationRequested += (_, e) => e.Cancel = true;

            var told = new TaskCompletionSource<MediaItem>(TaskCreationOptions.RunContinuationsAsynchronously); // the server has answered
            var settled = new TaskCompletionSource<DownloadRecord?>(TaskCreationOptions.RunContinuationsAsynchronously); // the place for the file is chosen
            Downloads.Attach(page, context, () => false, () => { }, () => window, started => settled.TrySetResult(started));
            page.NavigationCompleted += (_, e) =>
            {
                // Turning into a download also ends the navigation with an "error", but by then the answer is known.
                if (!e.IsSuccess) told.TrySetException(new HttpRequestException("The file did not open: " + e.WebErrorStatus));
            };
            page.GetDevToolsProtocolEventReceiver("Fetch.requestPaused").DevToolsProtocolEventReceived += async (_, e) =>
            {
                try { await AnswerAsync(page, item, e.ParameterObjectAsJson, told); }
                catch (Exception ex)
                {
                    if (!told.TrySetException(ex)) settled.TrySetException(ex); // the file did not turn into a download: do not wait for it
                }
            };
            await page.CallDevToolsProtocolMethodAsync("Fetch.enable", """{"patterns":[{"urlPattern":"*","requestStage":"Response"}]}""");
            _ = NavigateAsync(page, item, told);
            item = await told.Task.WaitAsync(AnswerLimit);
            if (item.IsLive) return (null, item);

            record = await settled.Task;
            if (record == null) return (null, item);
            record.Release = Close;
            record.Restart = () => _ = RestartAsync(item, window);
            if (!record.IsActive) Close(); // a small file is already here
            return (record, item);
        }
        finally { if (record == null) Close(); }
    }

    private static async Task NavigateAsync(CoreWebView2 page, MediaItem item, TaskCompletionSource<MediaItem> told)
    {
        try
        {
            var to = item.Referer is { Length: > 0 } referer
                ? JsonSerializer.Serialize(new { url = item.Url, referrer = referer, referrerPolicy = "unsafeUrl" }) // the value is already what the page sent
                : JsonSerializer.Serialize(new { url = item.Url });
            await page.CallDevToolsProtocolMethodAsync("Page.navigate", to);
        }
        catch (Exception ex) { told.TrySetException(ex); } // after the answer it means nothing
    }

    /// <summary>The server has answered: a file becomes a download with our name, everything else stops here.</summary>
    private static async Task AnswerAsync(CoreWebView2 page, MediaItem item, string json, TaskCompletionSource<MediaItem> told)
    {
        using var doc = JsonDocument.Parse(json);
        var paused = doc.RootElement;
        var requestId = paused.GetProperty("requestId").GetString();
        Task Call(string method, object parameters) => page.CallDevToolsProtocolMethodAsync(method, JsonSerializer.Serialize(parameters)).AsTask();
        async Task StopAsync() => await Call("Fetch.failRequest", new { requestId, errorReason = "Aborted" });

        var status = paused.TryGetProperty("responseStatusCode", out var code) ? code.GetInt32() : 0;
        if (status is 301 or 302 or 303 or 307 or 308)
        {
            await Call("Fetch.continueRequest", new { requestId });
            return;
        }
        if (told.Task.IsCompleted || status != 200)
        {
            told.TrySetException(new HttpRequestException($"The server answered {status}", null, status == 0 ? null : (HttpStatusCode)status));
            await StopAsync();
            return;
        }
        var headers = paused.GetProperty("responseHeaders").EnumerateArray().Select(h => (Name: h.GetProperty("name").GetString() ?? "", Value: h.GetProperty("value").GetString() ?? "")).ToList();
        string? Header(string name) => headers.Where(h => h.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Select(h => h.Value).FirstOrDefault();
        var type = (Header("Content-Type") ?? "").Split(';')[0].Trim().ToLowerInvariant();
        if (type.StartsWith("text/", StringComparison.Ordinal) || type.EndsWith("json", StringComparison.Ordinal) || type.Contains("mpegurl"))
        {
            told.TrySetException(new InvalidDataException("Not a file came: " + type));
            await StopAsync();
            return;
        }
        item = Told(item, Read(item, status, Header));
        if (item.IsLive)
        {
            told.TrySetResult(item);
            await StopAsync();
            return;
        }
        var name = MediaNames.FileName(item.Title, MediaNames.FileExtension(item.Url, type, item.IsVideo));
        headers.RemoveAll(h => h.Name.Equals("Content-Disposition", StringComparison.OrdinalIgnoreCase));
        headers.Add(("Content-Disposition", "attachment; filename*=UTF-8''" + Uri.EscapeDataString(name)));
        told.TrySetResult(item); // before the next step: it ends the navigation
        await Call("Fetch.continueResponse", new { requestId, responseCode = status, responseHeaders = headers.Select(h => new { name = h.Name, value = h.Value }) });
    }

    private async Task RestartAsync(MediaItem item, nint window)
    {
        try { await StartAsync(item, window); }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (context.IsClosed) return;
            // "Download again" failed at once: the row returns with the reason.
            context.Downloads.Add(new DownloadRecord
            {
                Url = item.Url, Path = Path.Combine(Downloads.Folder(), MediaNames.FileName(item.Title, MediaNames.FileExtension(item.Url, item.Type, item.IsVideo))),
                State = DownloadState.Failed, FinishedUtc = DateTime.UtcNow, Restart = () => _ = RestartAsync(item, window),
                Error = ex switch
                {
                    TimeoutException => "downloads.errors.timeout",
                    HttpRequestException { StatusCode: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden } => "downloads.errors.forbidden",
                    HttpRequestException { StatusCode: not null } or InvalidDataException => "downloads.errors.server",
                    HttpRequestException => "downloads.errors.network",
                    _ => "downloads.errors.other",
                },
            });
        }
    }
}
