using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// Search by image (plan stage 5; in the WPF version — MainWindow.ImageSearch.cs).
///
/// 1. Ctrl+V with an image in the clipboard on the start page is not given to the page but opens an image search in a new
///    tab. Yandex Images accepts a paste itself — the image is pasted there; Google does not accept a paste on the page without
///    pressing a button, so the image is sent to Google Lens the way Chrome does it in "Search with Google"
///    (a form with a file), and the tab opens the results at once. Enabled by the "Search by image from clipboard" setting
///    (<see cref="UiSettings.PasteImageSearch"/>), the site is <see cref="UiSettings.ImageSearchEngine"/>.
///    The paste is "caught" by a script in the page itself: a WinUI page has no "key pressed before the engine" event, unlike WPF.
///    An image file dropped on the start page from File Explorer is searched the same way (<see cref="SearchDroppedImage"/>).
/// 2. Right-click menu of an image on any page and in apps: "Open image in new tab" and
///    "Search by image with …" — above the engine's image items.
/// 3. Same place, for a link: "Open in Incognito window" and "Open in Incognito tab".
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Large images are scaled down to this side: Lens looks at a reduced one anyway, and sending is faster.</summary>
    private const int GoogleLensMaxSide = 1600;
    private const string PasteMessage = "mb:paste-image";

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" };

    private static readonly HttpClient ImageClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    // ───────────────────────────── pasting an image on the start page ─────────────────────────────

    /// <summary>
    /// Script for the start page: a paste whose clipboard holds an image (copied, or an image file from File Explorer)
    /// is not given to the page — the program gets a message. Plain text pastes as usual.
    /// </summary>
    private const string PasteScript = """
        (function () {
          if (window.__mbPasteOn) return;
          window.__mbPasteOn = 1;
          document.addEventListener('paste', function (e) {
            var d = e.clipboardData, has = false;
            if (!d || window.__mbPasteOff) return; // search is off in settings — the image pastes into the page as usual
            if (d.files) for (var i = 0; i < d.files.length; i++) if (/^image\//.test(d.files[i].type)) has = true;
            if (!has) return;
            e.preventDefault();
            e.stopImmediatePropagation();
            window.chrome.webview.postMessage('mb:paste-image');
          }, true);
        })();
        """;

    /// <summary>Start page: watch for an image paste.</summary>
    private void AttachPasteImageSearch(CoreWebView2 cw, TabContext context)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(PasteScript);
        cw.DOMContentLoaded += (_, _) => ApplyPasteImageSearch(cw);
        cw.WebMessageReceived += (sender, e) =>
        {
            string? message;
            try { message = e.TryGetWebMessageAsString(); }
            catch { return; }
            if (message != PasteMessage || !_ui.PasteImageSearch) return;
            DispatcherQueue.TryEnqueue(() => _ = SearchImageFromClipboardAsync(context));
        };
    }

    /// <summary>The paste script knows whether image search is on (otherwise it would eat the paste with the setting off too).</summary>
    private void ApplyPasteImageSearch(CoreWebView2? cw = null)
    {
        cw ??= _home?.CoreWebView2;
        if (cw == null) return;
        try { _ = cw.ExecuteScriptAsync("window.__mbPasteOff = " + (_ui.PasteImageSearch ? "false" : "true") + ";"); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>An image dropped on the start page is searched instead of opening in its place. A site in place of the start page that accepts files itself gets it.</summary>
    private void SearchDroppedImage(PageView page, Func<MainWindow> owner) => page.Files.Unwanted = files =>
        _ui.PasteImageSearch && UrlUtil.IsStartPage(page.CoreWebView2?.Source ?? "", _ui.StartUrl)
        && files.FirstOrDefault(f => ImageExtensions.Contains(Path.GetExtension(f))) is { } image
            ? (L.T("page_menu.find_by_picture"), () => _ = owner().SearchImageFileAsync(image, page.Context))
            : null;

    private async Task SearchImageFileAsync(string path, TabContext context)
    {
        try
        {
            if (_ui.ImageSearchEngine == ImageSearchEngine.Google)
            {
                using var stream = new InMemoryRandomAccessStream();
                await stream.WriteAsync((await File.ReadAllBytesAsync(path)).AsBuffer());
                stream.Seek(0);
                if (await ScaledPngAsync(stream) is { } image) await SearchImageGoogleAsync(image, context);
            }
            // The program drops the file onto the site itself: the clipboard stays as it was.
            else if (await OpenYandexImagesAsync(context) is { View: PageView page }) await page.Files.GiveAsync(path);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private async Task SearchImageFromClipboardAsync(TabContext context)
    {
        try
        {
            if (_ui.ImageSearchEngine == ImageSearchEngine.Google)
            {
                if (await ClipboardImagePngAsync() is { } image) await SearchImageGoogleAsync(image, context);
            }
            else await SearchImageYandexPasteAsync(context);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Yandex Images: open the site in a new tab and paste the image from the clipboard with a real engine paste.</summary>
    private async Task SearchImageYandexPasteAsync(TabContext context)
    {
        if (await OpenYandexImagesAsync(context) is not { } tab || tab.View.CoreWebView2 is not { } cw) return;
        // A real engine paste (the paste command), as from Ctrl+V: the page gets the image from the system clipboard.
        const string key = "\"modifiers\":2,\"key\":\"v\",\"code\":\"KeyV\",\"windowsVirtualKeyCode\":86,\"nativeVirtualKeyCode\":86";
        await cw.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"rawKeyDown\"," + key + ",\"commands\":[\"paste\"]}");
        await cw.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"keyUp\"," + key + "}");
    }

    /// <summary>A new tab with Yandex Images ready to accept an image; null — did not load or was closed.</summary>
    private async Task<BrowserTab?> OpenYandexImagesAsync(TabContext context)
    {
        if (context.IsClosed) return null; // the profile changed while the image was being read
        var tab = OpenTab(ImageSearch.YandexPage, context, activate: true, after: _active);
        if (tab.Loaded != null) await tab.Loaded;
        if (tab.Removed || tab.View.CoreWebView2 is not { } cw) return null;

        // While the site loads: wait until the page is ready and has had time to attach its paste handler.
        var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded(object? s, CoreWebView2NavigationCompletedEventArgs a) { if (a.IsSuccess) loaded.TrySetResult(true); }
        cw.NavigationCompleted += OnLoaded;
        try
        {
            if (await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(20))) != loaded.Task) return null;
        }
        finally { cw.NavigationCompleted -= OnLoaded; }

        for (var i = 0; i < 50; i++)
        {
            if (tab.Removed || tab.View.CoreWebView2 == null) return null; // the tab is already closed
            if (await cw.ExecuteScriptAsync("document.readyState") == "\"complete\"") break;
            await Task.Delay(200);
        }
        await Task.Delay(600);
        if (tab.Removed || tab.View.CoreWebView2 == null) return null;

        if (_active == tab) tab.View.Focus(FocusState.Programmatic);
        return tab;
    }

    /// <summary>The image is sent to Google Lens with a form (like "Search with Google" in Chrome), a new tab opens the results.</summary>
    private async Task SearchImageGoogleAsync((byte[] Png, int Width, int Height) image, TabContext context)
    {
        if (context.IsClosed) return;
        var tab = OpenTab(null, context, activate: true, after: _active);
        if (tab.Loaded != null) await tab.Loaded;
        if (tab.Removed || tab.View.CoreWebView2 is not { } cw) return;

        var form = ImageSearch.GoogleUpload(image.Png, image.Width, image.Height);
        using var body = new InMemoryRandomAccessStream();
        await body.WriteAsync(form.Body.AsBuffer());
        body.Seek(0);

        var env = await context.Engine.Env;
        var request = env.CreateWebResourceRequest(form.Url, "POST", body, "Content-Type: " + form.ContentType);
        if (_active == tab) tab.View.Focus(FocusState.Programmatic);
        cw.NavigateWithWebResourceRequest(request);
    }

    // ───────────────────────────── images: clipboard and PNG ─────────────────────────────

    /// <summary>Image from the clipboard (a bitmap or an image file) as PNG, large ones scaled down.</summary>
    private static async Task<(byte[] Png, int Width, int Height)?> ClipboardImagePngAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            // An image file copied in File Explorer.
            if (content.Contains(StandardDataFormats.StorageItems))
            {
                var items = await content.GetStorageItemsAsync();
                if (items.Count == 1 && items[0] is StorageFile file && ImageExtensions.Contains(Path.GetExtension(file.Path)))
                {
                    using var stream = await file.OpenReadAsync();
                    if (await ScaledPngAsync(stream) is { } fromFile) return fromFile;
                }
            }
            if (content.Contains(StandardDataFormats.Bitmap))
            {
                var reference = await content.GetBitmapAsync();
                using var stream = await reference.OpenReadAsync();
                return await ScaledPngAsync(stream);
            }
        }
        catch (Exception ex) { Journal.Log(ex); } // the clipboard is held by another program or the image is unreadable
        return null;
    }

    /// <summary>The image as PNG for search; large ones scaled down to <see cref="GoogleLensMaxSide"/>.</summary>
    private static async Task<(byte[] Png, int Width, int Height)?> ScaledPngAsync(IRandomAccessStream source)
    {
        var decoder = await BitmapDecoder.CreateAsync(source);
        uint width = decoder.OrientedPixelWidth, height = decoder.OrientedPixelHeight;
        var side = Math.Max(width, height);
        var transform = new BitmapTransform();
        if (side > GoogleLensMaxSide)
        {
            var k = (double)GoogleLensMaxSide / side;
            width = Math.Max(1, (uint)Math.Round(width * k));
            height = Math.Max(1, (uint)Math.Round(height * k));
            transform.ScaledWidth = width;
            transform.ScaledHeight = height;
            transform.InterpolationMode = BitmapInterpolationMode.Fant;
        }
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, width, height, 96, 96, pixels.DetachPixelData());
        await encoder.FlushAsync();
        var png = new byte[output.Size];
        output.Seek(0);
        await output.ReadAsync(png.AsBuffer(), (uint)png.Length, InputStreamOptions.None);
        return (png, (int)width, (int)height);
    }

    // ───────────────────────────── image items of the page menu ─────────────────────────────

    /// <summary>
    /// Adds items to the menu of page <paramref name="cw"/>. <paramref name="open"/> — how to open an address "in a new
    /// tab" (from a tab — next to it, and the browser switches to it at once); <paramref name="fromApp"/> — the page is in an app:
    /// the browser is brought up and the address opens at once.
    /// </summary>
    /// <remarks>Before this and the extension items — <see cref="PageMenu.Attach"/>.</remarks>
    /// <param name="context">Whose page: everything searched and opened from it belongs to the same owner.</param>
    /// <param name="window">Browser window where to open a link from the menu: asked on press (the tab may have been moved, the window closed).</param>
    /// <param name="tab">The page's tab: the menu is built by the window where it is now (the tab may have been moved to another window).</param>
    /// <param name="view">The page element: the program menu opens at it (<see cref="PageMenu"/>).</param>
    private void AttachImageMenu(CoreWebView2 cw, TabContext context, Func<FrameworkElement?> view, Action<string> open, Func<MainWindow> window, bool fromApp, BrowserTab? tab = null)
    {
        void openUrl(string url) { if (!context.IsClosed) open(url); }
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(ContextImageScript);
        TrackFrames(cw);
        ImageDrag.Attach(cw, view);
        cw.ContextMenuRequested += (sender, e) =>
        {
            if (!fromApp && Host(tab).TryShowTabloMenu(cw, e, view())) return;
            try { AddLinkItems(cw, e, context, window, fromApp, tab); }
            catch (Exception ex) { Journal.Log(ex); }
            try { AddSearchItem(cw, e, openUrl); }
            catch (Exception ex) { Journal.Log(ex); }
            try { if (tab != null) AddTranslateItems(cw, e, tab); }
            catch (Exception ex) { Journal.Log(ex); }
            try { if (tab != null) AddScreenshotItem(cw, e, tab); }
            catch (Exception ex) { Journal.Log(ex); }
            var images = Task.CompletedTask;
            try { images = Host(tab).AddImageItemsAsync(cw, e, context, openUrl, fromApp); }
            catch (Exception ex) { Journal.Log(ex); }
            _ = PageMenu.ShowAsync(cw, e, view(), images, openUrl, text => CopyText(text, context.IsIncognito));
        };
    }

    /// <summary>
    /// A link — "Open in Incognito window" and "Open in Incognito tab", right after the engine item "Open link in new window".
    /// The third is "Open in another profile" with a submenu, if there are several profiles.
    /// </summary>
    private void AddLinkItems(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, TabContext context, Func<MainWindow> window, bool fromApp, BrowserTab? tab)
    {
        var target = e.ContextMenuTarget;
        if (!target.HasLinkUri) return;
        var url = ExtensionMenus.Safe(() => target.LinkUri);
        if (url == null || !LinkMenu.CanOpen(url, ExtensionMenus.Safe(() => target.PageUri))) return;
        var items = e.MenuItems;
        var at = 0;
        for (var i = 0; i < items.Count; i++)
            if (items[i].Name == "openLinkInNewWindow") at = i + 1;

        void Add(string label, Action<MainWindow> open)
        {
            var item = PageMenu.Item(cw, label, CoreWebView2ContextMenuItemKind.Command);
            item.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() =>
            {
                try { open(window()); }
                catch (Exception ex) { Journal.Log(ex); }
            });
            items.Insert(at++, item);
        }

        var first = at == 0;
        Add(L.T("common.open_in_incognito_window"), w => w.OpenInIncognitoWindow(url));
        Add(L.T("common.open_in_incognito_tab"), w =>
        {
            if (fromApp) w.BringToFront(); // from an app or separate window — bring up the browser
            w.OpenInIncognitoTab(url, after: tab is { Removed: false } && tab.Owner == w ? tab : null);
        });
        if (OtherProfilesItem(cw, context, p =>
        {
            var w = window();
            if (fromApp) w.BringToFront();
            w.OpenInOtherProfile(url, p, after: tab);
        }) is { } others) items.Insert(at++, others);
        if (first) items.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
    }

    /// <summary>Text is selected — on top of the menu "Search Google/Yandex for “…”" (as in the WPF version): the search opens in a new tab.</summary>
    private void AddSearchItem(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, Action<string> openUrl)
    {
        var target = e.ContextMenuTarget;
        if (!target.HasSelection) return;
        var text = System.Text.RegularExpressions.Regex.Replace(ExtensionMenus.Safe(() => target.SelectionText) ?? "", @"\s+", " ").Trim();
        if (text.Length == 0) return;
        var shown = text.Length > 32 ? text[..32].TrimEnd() + "…" : text;
        shown = shown.Replace("&", "&&");
        var item = PageMenu.Item(cw, _ui.SearchEngine == SearchEngine.Yandex ? L.T("page_menu.search_yandex", ("text", shown)) : L.T("page_menu.search_google", ("text", shown)), CoreWebView2ContextMenuItemKind.Command);
        var url = UrlUtil.SearchUrl(_ui.SearchEngine, text);
        item.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() => openUrl(url));
        e.MenuItems.Insert(0, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
        e.MenuItems.Insert(0, item);
    }

    /// <summary>
    /// Right-click menu of an image: "Open image in new tab" and "Search by image with …". An image is recognised both by the menu
    /// target kind and by the engine items "Save/Copy image": for an image inside a link (and in a frame from another
    /// site) the target kind is sometimes not "image". Image search is always there, even if search from the clipboard on the start page is off;
    /// the site is the one chosen for it in settings (Yandex Images or Google).
    /// </summary>
    private async Task AddImageItemsAsync(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, TabContext context, Action<string> openUrl, bool fromApp)
    {
        var target = e.ContextMenuTarget;
        var at = ImageItemsIndex(e.MenuItems);
        if (target.Kind != CoreWebView2ContextMenuTargetKind.Image && at < 0) return;
        var src = target.HasSourceUri ? ExtensionMenus.Safe(() => target.SourceUri) ?? "" : "";
        if (UsableImageSrc(src))
        {
            InsertImageItems(cw, e, context, src, openUrl, fromApp);
            return;
        }
        // The engine often gives an image without an address (VK, russianfood): take the address from the page itself — the script
        // ContextImageScript remembered which image was clicked. The menu (PageMenu) waits for the answer, a few milliseconds.
        try
        {
            var found = await ContextImageSrcAsync(cw);
            if (UsableImageSrc(found)) InsertImageItems(cw, e, context, found, openUrl, fromApp);
            else Journal.Log(new Exception($"Image menu without an address: kind {target.Kind}"));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static int ImageItemsIndex(IList<CoreWebView2ContextMenuItem> items)
    {
        for (var i = 0; i < items.Count; i++)
            if (items[i].Name is "saveImageAs" or "copyImage" or "copyImageLocation") return i;
        return -1;
    }

    /// <summary>An image address that can be opened or searched by: http(s) or embedded (data:image).</summary>
    private static bool UsableImageSrc(string? src) =>
        !string.IsNullOrEmpty(src)
        && (Uri.TryCreate(src, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
            || src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Remembers in the page (and in frames from other sites) the address of the image under the cursor on right click — with the time,
    /// to take the freshest. Finds the image under transparent layers on top of it too (as on VK).
    /// </summary>
    private const string ContextImageScript = """
        (function () {
          if (window.__mbCtxImgOn) return;
          window.__mbCtxImgOn = 1;
          function srcOf(el) {
            if (!el || el.nodeType !== 1) return '';
            var tag = el.tagName.toLowerCase();
            if (tag === 'img') return el.currentSrc || el.src || '';
            if (tag === 'image') return (el.href && el.href.baseVal) || el.getAttribute('href') || el.getAttribute('xlink:href') || '';
            if (tag === 'video') return el.poster || '';
            if (tag === 'picture') { var i = el.querySelector('img'); return i ? (i.currentSrc || i.src) : ''; }
            return '';
          }
          window.addEventListener('contextmenu', function (e) {
            var src = '';
            var path = e.composedPath ? e.composedPath() : [e.target];
            for (var n = 0; n < path.length && !src; n++) src = srcOf(path[n]);
            if (!src && document.elementsFromPoint) {
              var list = document.elementsFromPoint(e.clientX, e.clientY);
              for (var k = 0; k < list.length && !src; k++) src = srcOf(list[k]);
            }
            try { src = src ? new URL(src, location.href).href : ''; } catch (x) { src = ''; }
            window.__mbCtxImg = JSON.stringify({ s: src, t: Date.now() });
          }, true);
        })();
        """;

    /// <summary>Page frames (iframe): the image address in a frame from another site is asked from the frame itself.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, List<CoreWebView2Frame>> Frames = new();

    private static void TrackFrames(CoreWebView2 cw)
    {
        var list = Frames.GetOrCreateValue(cw);
        cw.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            list.Add(frame);
            frame.Destroyed += (_, _) => list.Remove(frame);
            // In case the page script did not get into the frame: running again does nothing.
            frame.DOMContentLoaded += async (_, _) =>
            {
                try { await frame.ExecuteScriptAsync(ContextImageScript); } catch { /* the frame is closed */ }
            };
        };
    }

    /// <summary>Image address of the last right click — from the page or from the frame clicked latest.</summary>
    private static async Task<string> ContextImageSrcAsync(CoreWebView2 cw)
    {
        const string read = "window.__mbCtxImg || ''";
        var answers = new List<Task<string>> { cw.ExecuteScriptAsync(read).AsTask() };
        if (Frames.TryGetValue(cw, out var frames))
            foreach (var f in frames.ToList())
            {
                try { answers.Add(f.ExecuteScriptAsync(read).AsTask()); } catch { /* the frame is already closed */ }
            }
        var best = ""; long bestTime = 0;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        foreach (var answer in answers)
        {
            try
            {
                var json = System.Text.Json.JsonSerializer.Deserialize<string>(await answer);
                if (string.IsNullOrEmpty(json)) continue;
                using var doc = System.Text.Json.JsonDocument.Parse(json);
                var src = doc.RootElement.GetProperty("s").GetString() ?? "";
                var time = (long)doc.RootElement.GetProperty("t").GetDouble();
                if (src.Length > 0 && time > bestTime && Math.Abs(now - time) < 5000) { best = src; bestTime = time; }
            }
            catch { /* the frame did not answer */ }
        }
        return best;
    }

    private void InsertImageItems(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, TabContext context, string src, Action<string> openUrl, bool fromApp)
    {
        var target = e.ContextMenuTarget;
        var items = e.MenuItems;
        var at = ImageItemsIndex(items);
        var web = !src.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
        if (at < 0) at = 0;
        var page = ExtensionMenus.Safe(() => target.PageUri) ?? "";

        if (web)
        {
            var open = PageMenu.Item(cw, L.T("page_menu.open_picture_new_tab"), CoreWebView2ContextMenuItemKind.Command);
            open.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() => openUrl(src));
            items.Insert(at++, open);
        }

        var search = PageMenu.Item(cw, _ui.ImageSearchEngine == ImageSearchEngine.Google ? L.T("page_menu.find_by_picture_google") : L.T("page_menu.find_by_picture_yandex"), CoreWebView2ContextMenuItemKind.Command);
        search.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() =>
        {
            if (fromApp) BringToFront();
            _ = SearchImageFromPageAsync(src, page, context);
        });
        items.Insert(at++, search);
        items.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
    }

    /// <summary>
    /// Image search from a page. Google — as from the start tab: the image itself is sent to Google Lens
    /// (if it cannot be downloaded, Lens searches by its address). Yandex — search by image address (Yandex fetches it itself);
    /// an image embedded in the page (data:) — as from the start page: through the clipboard and a paste into Yandex Images.
    /// </summary>
    private async Task SearchImageFromPageAsync(string src, string page, TabContext context)
    {
        try
        {
            var web = !src.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
            if (_ui.ImageSearchEngine == ImageSearchEngine.Yandex && web)
            {
                OpenTab(ImageSearch.YandexByAddress(src), context, activate: true, after: _active);
                return;
            }
            byte[]? bytes = null;
            if (!web)
            {
                var comma = src.IndexOf(',');
                if (comma > 0 && src[..comma].EndsWith(";base64", StringComparison.OrdinalIgnoreCase))
                    bytes = Convert.FromBase64String(src[(comma + 1)..]);
            }
            else
            {
                // The very image you picked in the menu (with the page address, as the browser would request it).
                using var request = new HttpRequestMessage(HttpMethod.Get, src);
                request.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36");
                request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/png,image/*;q=0.8,*/*;q=0.5");
                if (Uri.TryCreate(page, UriKind.Absolute, out var referer)) request.Headers.Referrer = referer;
                try
                {
                    using var response = await ImageClient.SendAsync(request);
                    if (response.IsSuccessStatusCode && response.Content.Headers.ContentLength is null or < 30_000_000)
                        bytes = await response.Content.ReadAsByteArrayAsync();
                }
                catch { /* not downloaded — search by address */ }
            }
            (byte[] Png, int Width, int Height)? png = null;
            if (bytes != null)
            {
                try
                {
                    using var stream = new InMemoryRandomAccessStream();
                    await stream.WriteAsync(bytes.AsBuffer());
                    stream.Seek(0);
                    png = await ScaledPngAsync(stream);
                }
                catch { /* a format Windows cannot read (e.g. SVG) */ }
            }

            if (_ui.ImageSearchEngine == ImageSearchEngine.Google)
            {
                if (png is { } image) await SearchImageGoogleAsync(image, context);
                else if (web && !context.IsClosed) OpenTab(ImageSearch.GoogleByAddress(src), context, activate: true, after: _active);
                return;
            }
            // Yandex and an image embedded in the page: as from the start page — by pasting from the clipboard.
            if (png is not { } yandex) return;
            using var clip = new InMemoryRandomAccessStream();
            await clip.WriteAsync(yandex.Png.AsBuffer());
            clip.Seek(0);
            var package = new DataPackage();
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(clip));
            CopyBuffer.Set(package, context.IsIncognito);
            await SearchImageYandexPasteAsync(context);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
