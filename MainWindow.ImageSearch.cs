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
/// Поиск по картинке (этап 5 плана; в WPF-версии — MainWindow.ImageSearch.cs).
///
/// 1. Ctrl+V с картинкой в буфере обмена на стартовой странице не отдаётся странице, а открывает поиск по картинке в новой
///    вкладке. Яндекс Картинки сами принимают вставку — туда картинка вставляется; Google вставку на странице без нажатия
///    кнопки не принимает, поэтому картинка отправляется в Google Lens так же, как это делает Chrome в «Найти через Google»
///    (форма с файлом), и вкладка сразу открывает результаты. Включается настройкой «Поиск по картинке из буфера»
///    (<see cref="UiSettings.PasteImageSearch"/>), сайт — <see cref="UiSettings.ImageSearchEngine"/>.
///    Вставку «ловит» скрипт в самой странице: у страницы в WinUI нет события «нажата клавиша до движка», как в WPF.
///    Файл-картинка, брошенный на стартовую из Проводника, ищется так же (<see cref="SearchDroppedImage"/>).
/// 2. Меню правой кнопки у картинки на любой странице и в приложениях: «Открыть картинку в новой вкладке» и
///    «Найти по картинке в …» — над пунктами движка про изображение.
/// 3. Там же, у ссылки: «Открыть в окне инкогнито» и «Открыть во вкладке инкогнито».
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>Крупные картинки уменьшаются до этой стороны: Lens всё равно смотрит на уменьшенную, а отправка быстрее.</summary>
    private const int GoogleLensMaxSide = 1600;
    private const string PasteMessage = "mb:paste-image";

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" };

    private static readonly HttpClient ImageClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    // ───────────────────────────── вставка картинки на стартовой ─────────────────────────────

    /// <summary>
    /// Скрипт для стартовой страницы: вставка, в буфере которой картинка (скопированная или файл-картинка из Проводника),
    /// странице не отдаётся — программе приходит сообщение. Обычный текст вставляется как всегда.
    /// </summary>
    private const string PasteScript = """
        (function () {
          if (window.__mbPasteOn) return;
          window.__mbPasteOn = 1;
          document.addEventListener('paste', function (e) {
            var d = e.clipboardData, has = false;
            if (!d || window.__mbPasteOff) return; // поиск выключен в настройках — картинка вставляется в страницу как обычно
            if (d.files) for (var i = 0; i < d.files.length; i++) if (/^image\//.test(d.files[i].type)) has = true;
            if (!has) return;
            e.preventDefault();
            e.stopImmediatePropagation();
            window.chrome.webview.postMessage('mb:paste-image');
          }, true);
        })();
        """;

    /// <summary>Стартовая страница: следим за вставкой картинки.</summary>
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

    /// <summary>Скрипт вставки знает, включён ли поиск по картинке (иначе он съедал бы вставку и при выключенной настройке).</summary>
    private void ApplyPasteImageSearch(CoreWebView2? cw = null)
    {
        cw ??= _home?.CoreWebView2;
        if (cw == null) return;
        try { _ = cw.ExecuteScriptAsync("window.__mbPasteOff = " + (_ui.PasteImageSearch ? "false" : "true") + ";"); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Картинка, брошенная на стартовую страницу, не открывается вместо неё, а ищется. Сайт на месте стартовой, который сам принимает файлы, получает её себе.</summary>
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
            // Файл бросает на сайт сама программа: буфер обмена остаётся каким был.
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

    /// <summary>Яндекс Картинки: открываем сайт в новой вкладке и вставляем картинку из буфера настоящей вставкой движка.</summary>
    private async Task SearchImageYandexPasteAsync(TabContext context)
    {
        if (await OpenYandexImagesAsync(context) is not { } tab || tab.View.CoreWebView2 is not { } cw) return;
        // Настоящая вставка движка (команда paste), как от Ctrl+V: страница получает картинку из системного буфера.
        const string key = "\"modifiers\":2,\"key\":\"v\",\"code\":\"KeyV\",\"windowsVirtualKeyCode\":86,\"nativeVirtualKeyCode\":86";
        await cw.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"rawKeyDown\"," + key + ",\"commands\":[\"paste\"]}");
        await cw.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"keyUp\"," + key + "}");
    }

    /// <summary>Новая вкладка с Яндекс Картинками, готовая принять картинку; null — не загрузилась или её закрыли.</summary>
    private async Task<BrowserTab?> OpenYandexImagesAsync(TabContext context)
    {
        if (context.IsClosed) return null; // пока читали картинку, профиль сменили
        var tab = OpenTab(ImageSearch.YandexPage, context, activate: true, after: _active);
        if (tab.Loaded != null) await tab.Loaded;
        if (tab.Removed || tab.View.CoreWebView2 is not { } cw) return null;

        // Пока сайт грузится: ждём, пока страница готова и успеет подключить обработчик вставки.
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
            if (tab.Removed || tab.View.CoreWebView2 == null) return null; // вкладку уже закрыли
            if (await cw.ExecuteScriptAsync("document.readyState") == "\"complete\"") break;
            await Task.Delay(200);
        }
        await Task.Delay(600);
        if (tab.Removed || tab.View.CoreWebView2 == null) return null;

        if (_active == tab) tab.View.Focus(FocusState.Programmatic);
        return tab;
    }

    /// <summary>Картинка отправляется в Google Lens формой (как «Найти через Google» в Chrome), новая вкладка открывает результаты.</summary>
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

    // ───────────────────────────── картинки: буфер обмена и PNG ─────────────────────────────

    /// <summary>Картинка из буфера обмена (изображение или файл-картинка) в PNG, крупная — уменьшенная.</summary>
    private static async Task<(byte[] Png, int Width, int Height)?> ClipboardImagePngAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            // Файл-картинка, скопированный в Проводнике.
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
        catch (Exception ex) { Journal.Log(ex); } // буфер занят другой программой или картинка не читается
        return null;
    }

    /// <summary>Картинка в PNG для поиска; крупная — уменьшенная до <see cref="GoogleLensMaxSide"/>.</summary>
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

    // ───────────────────────────── пункты меню картинки на странице ─────────────────────────────

    /// <summary>
    /// Подключает пункты к меню страницы <paramref name="cw"/>. <paramref name="open"/> — как открыть адрес «в новой
    /// вкладке» (из вкладки — рядом с ней, и браузер сразу переключается на неё); <paramref name="fromApp"/> — страница в приложении:
    /// браузер показывается сам, а адрес открывается сразу.
    /// </summary>
    /// <remarks>До этого и до пунктов расширений — <see cref="PageMenu.Attach"/>.</remarks>
    /// <param name="context">Чья страница: всё, что из неё ищут и открывают, — того же владельца.</param>
    /// <param name="window">Окно браузера, где открыть ссылку из меню: спрашивается при нажатии (вкладку могли перенести, окно — закрыть).</param>
    /// <param name="tab">Вкладка страницы: меню строит окно, где она сейчас (вкладку могли перенести в другое окно).</param>
    /// <param name="view">Элемент страницы: у него открывается меню программы (<see cref="PageMenu"/>).</param>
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
    /// Ссылка — «Открыть в окне инкогнито» и «Открыть во вкладке инкогнито», сразу после пункта движка «Открыть ссылку в новом окне».
    /// Третий — «Открыть в другом профиле» с подменю, если профилей несколько.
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
            if (fromApp) w.BringToFront(); // из приложения или отдельного окна — показать браузер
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

    /// <summary>Выделен текст — сверху меню «Искать «…» в Google/Яндексе» (как в WPF-версии): поиск открывается новой вкладкой.</summary>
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
    /// Меню правой кнопки у картинки: «Открыть картинку в новой вкладке» и «Найти по картинке в …». Картинку узнаём и по виду
    /// цели меню, и по пунктам движка «Сохранить/копировать изображение»: у картинки внутри ссылки (и в рамке с другого
    /// сайта) вид цели бывает не «картинка». Поиск по картинке есть всегда, даже если поиск из буфера на стартовой выключен;
    /// сайт — тот же, что выбран для него в настройках (Яндекс Картинки или Google).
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
        // Движок часто отдаёт картинку без адреса (VK, russianfood): адрес берём у самой страницы — скрипт
        // ContextImageScript запомнил, по какой картинке щёлкнули. Меню (PageMenu) ждёт ответа, это миллисекунды.
        try
        {
            var found = await ContextImageSrcAsync(cw);
            if (UsableImageSrc(found)) InsertImageItems(cw, e, context, found, openUrl, fromApp);
            else Journal.Log(new Exception($"Меню картинки без адреса: вид {target.Kind}"));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static int ImageItemsIndex(IList<CoreWebView2ContextMenuItem> items)
    {
        for (var i = 0; i < items.Count; i++)
            if (items[i].Name is "saveImageAs" or "copyImage" or "copyImageLocation") return i;
        return -1;
    }

    /// <summary>Адрес картинки, который можно открыть или по которому искать: http(s) или встроенная (data:image).</summary>
    private static bool UsableImageSrc(string? src) =>
        !string.IsNullOrEmpty(src)
        && (Uri.TryCreate(src, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"
            || src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Запоминает в странице (и в рамках с других сайтов) адрес картинки под курсором при правом щелчке — с временем,
    /// чтобы взять самый свежий. Картинку ищет и под прозрачными слоями поверх неё (как у VK).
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

    /// <summary>Рамки страниц (iframe): адрес картинки в рамке с другого сайта спрашиваем у самой рамки.</summary>
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<CoreWebView2, List<CoreWebView2Frame>> Frames = new();

    private static void TrackFrames(CoreWebView2 cw)
    {
        var list = Frames.GetOrCreateValue(cw);
        cw.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            list.Add(frame);
            frame.Destroyed += (_, _) => list.Remove(frame);
            // На случай, если скрипт страницы в рамку не попал: повторно он ничего не делает.
            frame.DOMContentLoaded += async (_, _) =>
            {
                try { await frame.ExecuteScriptAsync(ContextImageScript); } catch { /* рамка закрыта */ }
            };
        };
    }

    /// <summary>Адрес картинки последнего правого щелчка — из страницы или из рамки, где щёлкнули позже всего.</summary>
    private static async Task<string> ContextImageSrcAsync(CoreWebView2 cw)
    {
        const string read = "window.__mbCtxImg || ''";
        var answers = new List<Task<string>> { cw.ExecuteScriptAsync(read).AsTask() };
        if (Frames.TryGetValue(cw, out var frames))
            foreach (var f in frames.ToList())
            {
                try { answers.Add(f.ExecuteScriptAsync(read).AsTask()); } catch { /* рамка уже закрыта */ }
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
            catch { /* рамка не ответила */ }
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
    /// Поиск по картинке со страницы. Google — так же, как со стартовой вкладки: сама картинка отправляется в Google Lens
    /// (если её не скачать — Lens ищет по её адресу). Яндекс — поиск по адресу картинки (Яндекс сам её берёт);
    /// картинку, встроенную в страницу (data:), — как со стартовой: через буфер обмена и вставку в Яндекс Картинки.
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
                // Сама картинка, которую вы выбрали в меню (с адресом страницы, как её запросил бы браузер).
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
                catch { /* не скачалась — ищем по адресу */ }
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
                catch { /* формат, который Windows не читает (например, SVG) */ }
            }

            if (_ui.ImageSearchEngine == ImageSearchEngine.Google)
            {
                if (png is { } image) await SearchImageGoogleAsync(image, context);
                else if (web && !context.IsClosed) OpenTab(ImageSearch.GoogleByAddress(src), context, activate: true, after: _active);
                return;
            }
            // Яндекс и картинка, встроенная в страницу: как со стартовой — вставкой из буфера.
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
