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
/// Картинку со страницы можно схватить левой кнопкой и бросить в другую программу — она переносится файлом, как из Проводника.
/// Сам WebView2 из WinUI наружу ничего не перетаскивает. Поэтому скрипт в странице отменяет перетаскивание движка и присылает адрес
/// картинки, программа берёт её у движка (без нового запроса), кладёт файлом во временную папку и начинает перетаскивание Windows.
/// Если сайт перетаскивает картинку по-своему, не вмешиваемся.
/// </summary>
internal static class ImageDrag
{
    private const string Message = "mb:drag-image:";
    private const int MaxBytes = 50_000_000, PreviewSide = 160;

    private const string Script = """
        (function () {
          if (window.__mbDragImgOn) return;
          window.__mbDragImgOn = 1;
          var skipClick = false; // после переноса кнопка «отпускается» над страницей — это не щелчок по ссылке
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
            if (!d || d.effectAllowed !== 'uninitialized') return; // сайт переносит её сам
            for (var i = 0; i < d.types.length; i++) if (!/^(text\/(html|plain|uri-list)|Files)$/.test(d.types[i])) return;
            var sel = window.getSelection();
            if (sel && !sel.isCollapsed && sel.containsNode(img, true)) return; // тянут выделенный текст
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

    /// <summary>Картинку сейчас тащат: панели с приложениями выезжают и открывают приложения, как для файлов из Проводника.</summary>
    public static bool Active { get; private set; }

    /// <summary>Сразу, а если из этой страницы сейчас тащат картинку — когда бросят: страницу, начавшую перенос, до конца не прячем.</summary>
    public static void WhenFree(object page, Action action)
    {
        if (Active && ReferenceEquals(PageView.DragSource, page)) Later.Add(action);
        else action();
    }

    /// <summary>Последнее положение нажатой левой кнопки над страницей: от него Windows начинает перенос.</summary>
    private sealed class Press { public PointerPoint? Point; }
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<UIElement, Press> Presses = new();

    public static void Attach(CoreWebView2 cw, Func<FrameworkElement?> view)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(Script);
        if (view() is { } page) Watch(page);
        cw.WebMessageReceived += (_, e) => OnMessage(cw, view, e);
        var frames = new HashSet<CoreWebView2Frame>(); // держим ссылки: иначе сборщик мусора уберёт рамку вместе с обработчиком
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
        // WebView2 помечает события мыши обработанными — подписываемся и на такие.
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
        try { m = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
        if (m == null || !m.StartsWith(Message, StringComparison.Ordinal)) return;
        // Сообщение может прислать и сама страница: без нажатой над ней кнопки ничего не делаем.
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
            if (hidden && context!.IsClosed) Forget(context); // пока записывали, инкогнито или профиль закрыли
            var file = await StorageFile.GetFileFromPathAsync(path);
            var preview = await PreviewAsync(bytes);
            // Пока картинку готовили, кнопку могли отпустить.
            if (press.Point is not { } point || !Native.MouseButtonDown() || page.XamlRoot == null) return;

            void Starting(UIElement _, DragStartingEventArgs e)
            {
                e.Data.SetStorageItems([file]);
                e.Data.RequestedOperation = DataPackageOperation.Copy;
                e.AllowedOperations = DataPackageOperation.Copy;
                if (preview != null) e.DragUI.SetContentFromSoftwareBitmap(preview, new Windows.Foundation.Point(preview.PixelWidth / 2, preview.PixelHeight / 2));
                else e.DragUI.SetContentFromDataPackage(); // иначе у курсора был бы снимок всей страницы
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
                // Отпускание кнопки забрала Windows — без этого страница считала бы её нажатой до следующего щелчка.
                await cw.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", """{"type":"mouseReleased","x":0,"y":0,"button":"left","buttons":0,"clickCount":1}""");
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _busy = false; }
    }

    // ───────────────────────────── сама картинка ─────────────────────────────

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
        // Движок её уже не помнит или она в рамке с другого сайта — скачиваем.
        using var request = new HttpRequestMessage(HttpMethod.Get, uri);
        request.Headers.TryAddWithoutValidation("User-Agent", cw.Settings.UserAgent);
        request.Headers.TryAddWithoutValidation("Accept", "image/avif,image/webp,image/png,image/*;q=0.8,*/*;q=0.5");
        if (Uri.TryCreate(from, UriKind.Absolute, out var referer) && referer.Scheme is "http" or "https") request.Headers.Referrer = new Uri(referer.GetLeftPart(UriPartial.Authority));
        using var response = await Client.SendAsync(request);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsByteArrayAsync() : null;
    }

    /// <summary>Картинка, которую движок уже загрузил для страницы: та же самая, со входом на сайт и без нового запроса.</summary>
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
                    catch { /* в этой рамке её нет */ }
            }
            finally { await cw.CallDevToolsProtocolMethodAsync("Page.disable", "{}"); }
        }
        catch (Exception ex) { Journal.Log(ex); }
        return null;
    }

    /// <summary>Расширение по содержимому; null — это не картинка. Имени и типу от сайта не верим: файл уйдёт в другие программы.</summary>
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

    /// <summary>Имя файла из адреса, без расширения.</summary>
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

    /// <summary>Каждая — в своей папке. Прежние живут час: программа, куда бросили, может читать файл не сразу.</summary>
    private static string Save(byte[] bytes, string name)
    {
        CleanUp(TimeSpan.FromHours(1));
        var dir = Directory.CreateDirectory(Path.Combine(Folder, Guid.NewGuid().ToString("N"))).FullName;
        var path = Path.Combine(dir, name);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    /// <summary>Картинки со страниц инкогнито: удаляются вместе с сессией, а не через час. Только в потоке интерфейса.</summary>
    private static readonly List<(TabContext Owner, string Folder)> Hidden = new();

    /// <summary>Сессия инкогнито кончилась: её картинок на диске быть не должно. Занятые удалит следующий запуск программы.</summary>
    internal static void Forget(TabContext owner)
    {
        var folders = Hidden.Where(h => h.Owner == owner).Select(h => h.Folder).ToList();
        Hidden.RemoveAll(h => h.Owner == owner);
        if (folders.Count == 0) return;
        _ = Task.Run(() =>
        {
            foreach (var folder in folders)
                try { Directory.Delete(folder, true); } catch { /* ещё читают */ }
        });
    }

    /// <summary>Удаляет перенесённые раньше картинки; при запуске программы — все.</summary>
    public static void CleanUp(TimeSpan older)
    {
        if (!Directory.Exists(Folder)) return;
        foreach (var dir in Directory.GetDirectories(Folder))
            try { if (DateTime.UtcNow - Directory.GetCreationTimeUtc(dir) >= older) Directory.Delete(dir, true); }
            catch { /* файл ещё читают — в другой раз */ }
    }

    /// <summary>
    /// WebP и AVIF многие программы не принимают (Telegram делает из WebP стикер), а сайты отдают их вместо обычных JPEG и PNG —
    /// переносим как PNG, без потерь. null — картинка с движением или Windows её не читает: тогда остаётся как есть.
    /// </summary>
    internal static async Task<byte[]?> PngAsync(byte[] bytes)
    {
        if (bytes.Length > 20 && Encoding.Latin1.GetString(bytes, 12, 4) == "VP8X" && (bytes[20] & 2) != 0) return null; // WebP с движением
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

    /// <summary>Уменьшенная картинка у курсора; null — Windows такой формат не читает.</summary>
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
