using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// A picture on a page can be grabbed with the left button and dropped into another program: it is transferred as a file, like from Explorer.
/// WebView2 from WinUI drags nothing outside by itself. So a script in the page cancels the engine's drag and sends the picture
/// address, the program takes it from the engine (without a new request), puts it as a file into a temporary folder and starts a Windows drag.
/// If a site drags the picture its own way, we do not interfere.
/// </summary>
internal static class ImageDrag
{
    private const string Message = "mb:drag-image:";
    private const int MaxBytes = 50_000_000, PreviewSide = 160;

    private const string Script = """
        (function () {
          if (window.__mbDragImgOn) return;
          window.__mbDragImgOn = 1;
          var skipClick = false; // after the transfer the button is "released" over the page: that is not a click on a link
          window.addEventListener('pointerdown', function () { skipClick = false; }, true);
          window.addEventListener('click', function (e) {
            if (!skipClick) return;
            skipClick = false;
            e.preventDefault();
            e.stopImmediatePropagation();
          }, true);
          function send(src) { window.chrome.webview.postMessage('mb:drag-image:' + src); }
          function drawn(img) {
            var c = document.createElement('canvas');
            c.width = img.naturalWidth; c.height = img.naturalHeight;
            c.getContext('2d').drawImage(img, 0, 0);
            return c.toDataURL('image/png');
          }
          window.addEventListener('dragstart', function (e) {
            if (!e.isTrusted || e.defaultPrevented || !window.chrome || !window.chrome.webview) return;
            var img = e.composedPath()[0], d = e.dataTransfer;
            if (!img || img.tagName !== 'IMG' || img.getAttribute('draggable') === 'true') return;
            if (!d || d.effectAllowed !== 'uninitialized') return; // the site transfers it itself
            for (var i = 0; i < d.types.length; i++) if (!/^(text\/(html|plain|uri-list)|Files)$/.test(d.types[i])) return;
            var sel = window.getSelection();
            if (sel && !sel.isCollapsed && sel.containsNode(img, true)) return; // selected text is being dragged
            var src = img.currentSrc || img.src;
            if (!/^(https?:|blob:|data:image\/)/i.test(src)) return;
            e.preventDefault();
            skipClick = true;
            if (!/^blob:/i.test(src)) { send(src); return; }
            fetch(src).then(function (r) { return r.blob(); }).then(function (b) {
              var r = new FileReader();
              r.onload = function () { send(r.result); };
              r.readAsDataURL(b);
            }).catch(function () { try { send(drawn(img)); } catch (x) { } });
          });
        })();
        """;

    private static readonly HttpClient Client = new() { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = MaxBytes };
    private static bool _busy;
    private static readonly List<Action> Later = [];

    /// <summary>A picture is being dragged now: the app panels slide out and open apps, as for files from Explorer.</summary>
    public static bool Active { get; private set; }

    /// <summary>At once, or if a picture is being dragged from this page now, when it is dropped: the page that started the transfer is not hidden until the end.</summary>
    public static void WhenFree(object page, Action action)
    {
        if (Active && ReferenceEquals(PageView.DragSource, page)) Later.Add(action);
        else action();
    }

    /// <summary>The last position of the pressed left button over the page: Windows starts the transfer from it.</summary>
    private sealed class Press { public PointerPoint? Point; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, Press> Presses = new();

    public static void Attach(CoreWebView2 cw, Func<FrameworkElement?> view)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(Script);
        if (view() is { } page) Watch(page);
        cw.WebMessageReceived += (_, e) => OnMessage(cw, view, e);
        var frames = new HashSet<CoreWebView2Frame>(); // keep references: otherwise the garbage collector removes the frame together with the handler
        cw.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            frames.Add(frame);
            frame.Destroyed += (_, _) => frames.Remove(frame);
            frame.WebMessageReceived += (_, m) => OnMessage(cw, view, m);
        };
    }

    private static Press Watch(UIElement page)
    {
        if (Presses.TryGetValue(page, out var known)) return known;
        var press = new Press();
        Presses.Add(page, press);
        // WebView2 marks mouse events as handled: subscribe to such ones too.
        page.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            var p = e.GetCurrentPoint(page);
            press.Point = p.Properties.IsLeftButtonPressed ? p : null;
        }), true);
        page.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler((_, e) =>
        {
            if (press.Point == null) return;
            var p = e.GetCurrentPoint(page);
            press.Point = p.Properties.IsLeftButtonPressed ? p : null;
        }), true);
        page.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, _) => press.Point = null), true);
        return press;
    }

    private static void OnMessage(CoreWebView2 cw, Func<FrameworkElement?> view, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? m = null;
        try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
        if (m == null || !m.StartsWith(Message, StringComparison.Ordinal)) return;
        // The page itself can send the message too: without a button pressed over it we do nothing.
        if (_busy || view() is not { } page || Watch(page) is not { Point: not null } press) return;
        _ = StartAsync(cw, page, press, m[Message.Length..], ExtensionMenus.Safe(() => cw.Source) ?? "");
    }

    private static async Task StartAsync(CoreWebView2 cw, FrameworkElement page, Press press, string src, string from)
    {
        _busy = true;
        try
        {
            if (await BytesAsync(cw, src, from) is not { } bytes || Extension(bytes) is not { } ext) return;
            if (ext is ".webp" or ".avif" && await PngAsync(bytes) is { } png) (bytes, ext) = (png, ".png");
            var context = (page as PageView)?.Context;
            var hidden = context != null && (context.Kind == PageOwnerKind.Incognito || context.Profile?.HasPassword == true);
            var path = await Task.Run(() => Save(bytes, (hidden ? L.T("images.default_file_name") : NameOf(src)) + ext));
            if (hidden) Hidden.Add((context!, Path.GetDirectoryName(path)!));
            if (hidden && context!.IsClosed) Forget(context); // while writing, incognito or the profile was closed
            var file = await StorageFile.GetFileFromPathAsync(path);
            var preview = await PreviewAsync(bytes);
            // The button could have been released while the picture was being prepared.
            if (press.Point is not { } point || !Native.MouseButtonDown() || page.XamlRoot == null) return;

            void Starting(UIElement _, DragStartingEventArgs e)
            {
                e.Data.SetStorageItems([file]);
                e.Data.RequestedOperation = DataPackageOperation.Copy;
                e.AllowedOperations = DataPackageOperation.Copy;
                if (preview != null) e.DragUI.SetContentFromSoftwareBitmap(preview, new Windows.Foundation.Point(preview.PixelWidth / 2, preview.PixelHeight / 2));
                else e.DragUI.SetContentFromDataPackage(); // otherwise the cursor would carry a snapshot of the whole page
            }

            page.DragStarting += Starting;
            PageView.DragSource = page;
            Active = true;
            try
            {
                page.ReleasePointerCaptures();
                await page.StartDragAsync(point);
            }
            finally
            {
                Active = false;
                PageView.DragSource = null;
                var later = Later.ToList();
                Later.Clear();
                foreach (var action in later) try { action(); } catch (Exception ex) { Journal.Log(ex); }
                page.DragStarting -= Starting;
                press.Point = null;
                // Windows took the button release: without this the page would consider it pressed until the next click.
                await cw.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", """{"type":"mouseReleased","x":0,"y":0,"button":"left","buttons":0,"clickCount":1}""");
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _busy = false; }
    }

    // ───────────────────────────── the picture itself ─────────────────────────────

    private static async Task<byte[]?> BytesAsync(CoreWebView2 cw, string src, string from)
    {
        if (src.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            var comma = src.IndexOf(',');
            if (comma < 0) return null;
            var body = src[(comma + 1)..];
            return src[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase) ? Convert.FromBase64String(Uri.UnescapeDataString(body)) : Encoding.UTF8.GetBytes(Uri.UnescapeDataString(body));
        }
        if (!Uri.TryCreate(src, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) return null;
        if (await LoadedAsync(cw, src) is { } loaded) return loaded;
        // The engine no longer remembers it, or it is in a frame from another site: download.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", cw.Settings.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/png,image/*;q=0.8,*/*;q=0.5");
        if (Uri.TryCreate(from, UriKind.Absolute, out var referer) && referer.Scheme is "http" or "https") request.Headers.Referrer = new Uri(referer.GetLeftPart(UriPartial.Authority));
        using var response = await Client.SendAsync(request);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync() : null;
    }

    /// <summary>The picture the engine already loaded for the page: the same one, with the site login and without a new request.</summary>
    private static async Task<byte[]?> LoadedAsync(CoreWebView2 cw, string src)
    {
        try
        {
            await cw.CallDevToolsProtocolMethodAsync("Page.enable", "{}");
            try
            {
                using var tree = JsonDocument.Parse(await cw.CallDevToolsProtocolMethodAsync("Page.getFrameTree", "{}"));
                var frames = new List<string>();
                void Walk(JsonElement node)
                {
                    frames.Add(node.GetProperty("frame").GetProperty("id").GetString()!);
                    if (node.TryGetProperty("childFrames", out var children)) foreach (var child in children.EnumerateArray()) Walk(child);
                }
                Walk(tree.RootElement.GetProperty("frameTree"));
                foreach (var frame in frames)
                    try
                    {
                        using var answer = JsonDocument.Parse(await cw.CallDevToolsProtocolMethodAsync("Page.getResourceContent", JsonSerializer.Serialize(new { frameId = frame, url = src })));
                        var content = answer.RootElement.GetProperty("content").GetString() ?? "";
                        var bytes = answer.RootElement.GetProperty("base64Encoded").GetBoolean() ? Convert.FromBase64String(content) : Encoding.UTF8.GetBytes(content);
                        if (Extension(bytes) != null) return bytes;
                    }
                    catch { /* not in this frame */ }
            }
            finally { await cw.CallDevToolsProtocolMethodAsync("Page.disable", "{}"); }
        }
        catch (Exception ex) { Journal.Log(ex); }
        return null;
    }

    /// <summary>Extension by content; null: not a picture. The name and type from the site are not trusted: the file goes to other programs.</summary>
    internal static string? Extension(byte[] b)
    {
        bool At(int from, string text) => b.Length >= from + text.Length && Encoding.Latin1.GetString(b, from, text.Length) == text;
        if (At(0, "\u0089PNG")) return ".png";
        if (b.Length > 3 && b[0] == 0xFF && b[1] == 0xD8 && b[2] == 0xFF) return ".jpg";
        if (At(0, "GIF8")) return ".gif";
        if (At(0, "RIFF") && At(8, "WEBP")) return ".webp";
        if (At(4, "ftypavif") || At(4, "ftypavis")) return ".avif";
        if (At(0, "BM")) return ".bmp";
        if (b.Length > 6 && b[0] == 0 && b[1] == 0 && b[2] == 1 && b[3] == 0) return ".ico";
        var head = Encoding.UTF8.GetString(b, 0, Math.Min(b.Length, 1024)).TrimStart('\uFEFF', ' ', '\r', '\n', '\t');
        return Regex.IsMatch(head, @"^(<\?xml[^>]*>\s*|<!--.*?-->\s*|<!DOCTYPE svg[^>]*>\s*)*<svg[\s>]", RegexOptions.Singleline | RegexOptions.IgnoreCase) ? ".svg" : null;
    }

    /// <summary>File name from the address, without extension.</summary>
    internal static string NameOf(string src)
    {
        var name = "";
        if (Uri.TryCreate(src, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") name = Uri.UnescapeDataString(u.Segments[^1].Trim('/'));
        name = Regex.Replace(name, @"\.[A-Za-z0-9]{1,5}$", "");
        name = Regex.Replace(name, "[\\x00-\\x1f<>:\"/\\\\|?*]+", "_").Trim(' ', '.', '_');
        if (name.Length > 80) name = name[..80].TrimEnd(' ', '.');
        return name.Length < 3 || Regex.IsMatch(name, @"^(con|prn|aux|nul|com\d|lpt\d)(\.|$)", RegexOptions.IgnoreCase) ? L.T("images.default_file_name") : name;
    }

    private static string Folder => Path.Combine(Path.GetTempPath(), "MyBrowser-drag");

    /// <summary>Each in its own folder. Previous ones live for an hour: the program it was dropped into may not read the file at once.</summary>
    private static string Save(byte[] bytes, string name)
    {
        CleanUp(TimeSpan.FromHours(1));
        var dir = Directory.CreateDirectory(Path.Combine(Folder, Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Pictures from incognito pages: deleted together with the session, not after an hour. UI thread only.</summary>
    private static readonly List<(TabContext Owner, string Folder)> Hidden = new();

    /// <summary>The incognito session ended: its pictures must not be on disk. Busy ones are removed by the next program start.</summary>
    internal static void Forget(TabContext owner)
    {
        var folders = Hidden.Where(h => h.Owner == owner).Select(h => h.Folder).ToList();
        Hidden.RemoveAll(h => h.Owner == owner);
        if (folders.Count == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var folder in folders)
                try { Directory.Delete(folder, true); } catch { /* still being read */ }
        });
    }

    /// <summary>Removes previously transferred pictures; at program start, all of them.</summary>
    public static void CleanUp(TimeSpan older)
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var dir in Directory.GetDirectories(Folder))
            try { if (DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) >= older) Directory.Delete(dir, true); }
            catch { /* the file is still being read: another time */ }
    }

    /// <summary>
    /// Many programs do not accept WebP and AVIF (Telegram makes a sticker of WebP), while sites serve them instead of ordinary JPEG and PNG,
    /// so we transfer them as PNG, lossless. null: an animated picture or Windows cannot read it, then it stays as is.
    /// </summary>
    internal static async Task<byte[]?> PngAsync(byte[] bytes)
    {
        if (bytes.Length > 20 && Encoding.Latin1.GetString(bytes, 12, 4) == "VP8X" && (bytes[20] & 2) != 0) return null; // animated WebP
        if (bytes.Length > 12 && Encoding.Latin1.GetString(bytes, 4, 8) == "ftypavis") return null;
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            using var bitmap = await (await BitmapDecoder.CreateAsync(stream)).GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight);
            using var output = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
            encoder.SetSoftwareBitmap(bitmap);
            await encoder.FlushAsync();
            var png = new byte[output.Size];
            output.Seek(0);
            await output.ReadAsync(png.AsBuffer(), (uint)png.Length, InputStreamOptions.None);
            return png;
        }
        catch { return null; }
    }

    /// <summary>A reduced picture at the cursor; null: Windows cannot read this format.</summary>
    private static async Task<SoftwareBitmap?> PreviewAsync(byte[] bytes)
    {
        try
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(bytes.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var k = Math.Min(1, (double)PreviewSide / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
            var transform = new BitmapTransform
            {
                ScaledWidth = Math.Max(1, (uint)(decoder.PixelWidth * k)), ScaledHeight = Math.Max(1, (uint)(decoder.PixelHeight * k)), InterpolationMode = BitmapInterpolationMode.Fant,
            };
            return await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        }
        catch { return null; }
    }
}
