using System.IO;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser;

/// <summary>
/// Поиск по картинке со стартовой страницы: Ctrl+V с картинкой в буфере обмена не отдаётся стартовой странице,
/// а открывает поиск по картинке в новой вкладке. Яндекс Картинки сами принимают вставку — туда картинка вставляется;
/// Google вставку на странице без нажатия кнопки не принимает, поэтому картинка отправляется в Google Lens
/// так же, как это делает Chrome в «Найти через Google» (форма с файлом), и вкладка сразу открывает результаты.
/// Включается настройкой «Поиск по картинке из буфера» (<see cref="UiSettings.PasteImageSearch"/>),
/// сайт — <see cref="UiSettings.ImageSearchEngine"/>.
/// </summary>
public partial class MainWindow
{
    private const string ImageSearchUrl = "https://yandex.ru/images/";
    private const string GoogleLensUploadUrl = "https://lens.google.com/v3/upload?ep=ccm&re=dcsp&s=4&hl=ru&st=";
    /// <summary>Крупные картинки уменьшаются до этой стороны: Lens всё равно смотрит на уменьшенную, а отправка быстрее.</summary>
    private const int GoogleLensMaxSide = 1600;

    private static readonly HashSet<string> ImageExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".png", ".jpg", ".jpeg", ".gif", ".bmp", ".webp" };

    /// <summary>
    /// Ctrl+V на стартовой вкладке (нажатие из страницы приходит сюда от WebView2 до того, как его обработает движок).
    /// true — вставку забрали себе, странице её не отдавать.
    /// </summary>
    private bool TryImageSearchPaste(KeyEventArgs e)
    {
        if (!_ui.PasteImageSearch || e.Key != Key.V || Keyboard.Modifiers != ModifierKeys.Control) return false;
        if (_active is not BrowserTab { IsNewTab: true }) return false;
        // В строке адреса и других полях программы Ctrl+V — обычная вставка.
        if (Keyboard.FocusedElement is TextBoxBase) return false;
        if (!ClipboardHasImage()) return false;
        // Пока идёт обработка клавиши, движок браузера ждёт: вкладку открываем уже после.
        if (_ui.ImageSearchEngine == ImageSearchEngine.Google) Dispatcher.BeginInvoke(() => _ = SearchImageGoogleAsync());
        else Dispatcher.BeginInvoke(() => _ = SearchImageAsync());
        return true;
    }

    /// <summary>В буфере картинка: скопированное изображение или один файл-картинка из Проводника.</summary>
    private static bool ClipboardHasImage()
    {
        try
        {
            if (Clipboard.ContainsImage()) return true;
            if (!Clipboard.ContainsFileDropList()) return false;
            var files = Clipboard.GetFileDropList();
            return files.Count == 1 && files[0] is { } f && ImageExtensions.Contains(Path.GetExtension(f));
        }
        catch { return false; } // буфер занят другой программой
    }

    private async Task SearchImageAsync()
    {
        try
        {
            var tab = CreateTab(insertAfter: _active as BrowserTab);
            Activate(tab);

            var loaded = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded(object? s, CoreWebView2NavigationCompletedEventArgs a) { if (a.IsSuccess) loaded.TrySetResult(true); }
            // Navigate вызывается внутри InitAsync, а событие о загрузке придёт позже — подписка успевает.
            await InitAsync(tab, ImageSearchUrl);
            var cw = tab.View.CoreWebView2;
            if (cw == null) return;
            cw.NavigationCompleted += OnLoaded;
            try
            {
                if (await Task.WhenAny(loaded.Task, Task.Delay(TimeSpan.FromSeconds(20))) != loaded.Task) return;
            }
            finally { cw.NavigationCompleted -= OnLoaded; }

            // Сайт дописывает свои скрипты после загрузки: ждём, пока страница готова и успеет подключить обработчик вставки.
            for (var i = 0; i < 50; i++)
            {
                if (tab.View.CoreWebView2 == null) return; // вкладку уже закрыли
                if (await cw.ExecuteScriptAsync("document.readyState") == "\"complete\"") break;
                await Task.Delay(200);
            }
            await Task.Delay(600);
            if (tab.View.CoreWebView2 == null) return;

            if (WindowOf(tab) is { } w && w._active == tab) tab.View.Focus();
            // Настоящая вставка движка (команда paste), как от Ctrl+V: страница получает картинку из системного буфера.
            const string key = "\"modifiers\":2,\"key\":\"v\",\"code\":\"KeyV\",\"windowsVirtualKeyCode\":86,\"nativeVirtualKeyCode\":86";
            await cw.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"rawKeyDown\"," + key + ",\"commands\":[\"paste\"]}");
            await cw.CallDevToolsProtocolMethodAsync("Input.dispatchKeyEvent", "{\"type\":\"keyUp\"," + key + "}");
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Google: картинка из буфера отправляется в Google Lens формой, вкладка открывает результаты поиска.</summary>
    private async Task SearchImageGoogleAsync()
    {
        if (ClipboardImagePng() is not { } image) return;
        await SearchImageGoogleAsync(image);
    }

    /// <summary>Картинка отправляется в Google Lens формой (как «Найти через Google» в Chrome), новая вкладка открывает результаты.</summary>
    private async Task SearchImageGoogleAsync((byte[] Png, int Width, int Height) image)
    {
        try
        {
            var tab = CreateTab(insertAfter: _active as BrowserTab);
            Activate(tab);
            await InitAsync(tab, null);
            var cw = tab.View.CoreWebView2;
            if (cw == null) return;

            var boundary = "----MyBrowser" + Guid.NewGuid().ToString("N");
            var body = new MemoryStream();
            void Text(string s) { var b = System.Text.Encoding.UTF8.GetBytes(s); body.Write(b, 0, b.Length); }
            Text($"--{boundary}\r\nContent-Disposition: form-data; name=\"encoded_image\"; filename=\"image.png\"\r\nContent-Type: image/png\r\n\r\n");
            body.Write(image.Png, 0, image.Png.Length);
            Text($"\r\n--{boundary}\r\nContent-Disposition: form-data; name=\"processed_image_dimensions\"\r\n\r\n{image.Width},{image.Height}");
            Text($"\r\n--{boundary}--\r\n");
            body.Position = 0;

            var url = GoogleLensUploadUrl + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var request = _env!.CreateWebResourceRequest(url, "POST", body, $"Content-Type: multipart/form-data; boundary={boundary}");
            if (WindowOf(tab) is { } w && w._active == tab) tab.View.Focus();
            cw.NavigateWithWebResourceRequest(request);
        }
        catch (Exception ex) { App.Log(ex); }
    }

    /// <summary>Картинка из буфера обмена (изображение или файл-картинка) в PNG, крупная — уменьшенная.</summary>
    private static (byte[] Png, int Width, int Height)? ClipboardImagePng()
    {
        try
        {
            BitmapSource? source = null;
            if (Clipboard.ContainsFileDropList())
            {
                var files = Clipboard.GetFileDropList();
                if (files.Count == 1 && files[0] is { } f && ImageExtensions.Contains(Path.GetExtension(f)) && File.Exists(f))
                    source = Decode(File.ReadAllBytes(f));
            }
            // Формат «PNG» сохраняет прозрачность (его кладут браузеры и «Ножницы»); иначе — обычное изображение буфера.
            if (source == null && Clipboard.GetData("PNG") is MemoryStream png) source = Decode(png.ToArray());
            source ??= Clipboard.ContainsImage() ? Clipboard.GetImage() : null;
            if (source == null) return null;
            return ScaledPng(source);
        }
        catch (Exception ex) { App.Log(ex); return null; } // буфер занят или картинка не читается
    }

    /// <summary>Картинка в PNG для поиска; крупная — уменьшенная до <see cref="GoogleLensMaxSide"/>.</summary>
    private static (byte[] Png, int Width, int Height) ScaledPng(BitmapSource source)
    {
        var side = Math.Max(source.PixelWidth, source.PixelHeight);
        if (side > GoogleLensMaxSide)
        {
            var k = (double)GoogleLensMaxSide / side;
            source = new TransformedBitmap(source, new System.Windows.Media.ScaleTransform(k, k));
        }
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return (ms.ToArray(), source.PixelWidth, source.PixelHeight);
    }

    // ───────────── пункты меню картинки на странице ─────────────

    /// <summary>
    /// Меню правой кнопки у картинки: «Открыть картинку в новой вкладке» и «Найти по картинке в …» — над пунктами
    /// движка про изображение. Картинку узнаём и по виду цели меню, и по пунктам движка «Сохранить/копировать
    /// изображение»: у картинки внутри ссылки (и в рамке с другого сайта) вид цели бывает не «картинка».
    /// Поиск по картинке есть всегда, даже если поиск из буфера на стартовой вкладке выключен; сайт — тот же,
    /// что выбран для него в настройках (Яндекс Картинки или Google).
    /// </summary>
    private void AddImageItems(PageHost host, CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e)
    {
        var target = e.ContextMenuTarget;
        var items = e.MenuItems;
        var at = -1;
        for (var i = 0; i < items.Count; i++)
            if (items[i].Name is "saveImageAs" or "copyImage" or "copyImageLocation") { at = i; break; }
        if (target.Kind != CoreWebView2ContextMenuTargetKind.Image && at < 0) return;
        var src = target.HasSourceUri ? target.SourceUri : "";
        var web = Uri.TryCreate(src, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";
        var data = src.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase);
        if (!web && !data)
        {
            // Адреса картинки нет или он одноразовый (blob:) — открыть и искать нечего. Пишем в журнал, чтобы было видно, что за картинка.
            App.Log(new Exception($"Меню картинки без адреса: вид {target.Kind}, адрес «{(src.Length > 60 ? src[..60] : src)}», страница {target.PageUri}"));
            return;
        }
        if (at < 0) at = 0;
        var page = target.PageUri;
        var w = WindowOf(host) ?? this;

        if (web)
        {
            var open = cw.Environment.CreateContextMenuItem("Открыть картинку в новой вкладке", null, CoreWebView2ContextMenuItemKind.Command);
            // Из вкладки — в фоне рядом с ней (как в Chrome), из приложения — в браузере, сразу.
            open.CustomItemSelected += (_, _) => w.Dispatcher.BeginInvoke(() =>
            {
                if (host is BrowserTab) w.OpenUrlInBackground(src);
                else
                {
                    w.OpenUrlInNewTab(src);
                    w.ShowThisWindow();
                }
            });
            items.Insert(at++, open);
        }

        var engine = _ui.ImageSearchEngine == ImageSearchEngine.Google ? "Google" : "Яндекс Картинках";
        var search = cw.Environment.CreateContextMenuItem($"Найти по картинке в {engine}", null, CoreWebView2ContextMenuItemKind.Command);
        search.CustomItemSelected += (_, _) => w.Dispatcher.BeginInvoke(() =>
        {
            if (host is not BrowserTab) w.ShowThisWindow();
            _ = w.SearchImageFromPageAsync(src, page);
        });
        items.Insert(at++, search);
        items.Insert(at, cw.Environment.CreateContextMenuItem("", null, CoreWebView2ContextMenuItemKind.Separator));
    }

    private static readonly System.Net.Http.HttpClient ImageClient = new() { Timeout = TimeSpan.FromSeconds(15) };

    /// <summary>
    /// Поиск по картинке со страницы. Google — так же, как со стартовой вкладки: сама картинка отправляется в Google Lens
    /// (если её не скачать — Lens ищет по её адресу). Яндекс — поиск по адресу картинки (Яндекс сам её берёт);
    /// картинку, встроенную в страницу (data:), — как со стартовой: через буфер обмена и вставку в Яндекс Картинки.
    /// </summary>
    private async Task SearchImageFromPageAsync(string src, string page)
    {
        try
        {
            var web = !src.StartsWith("data:", StringComparison.OrdinalIgnoreCase);
            if (_ui.ImageSearchEngine == ImageSearchEngine.Yandex && web)
            {
                OpenUrlInNewTab("https://yandex.ru/images/search?rpt=imageview&url=" + Uri.EscapeDataString(src));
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
                using var request = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, src);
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
                try { png = ScaledPng(Decode(bytes)); }
                catch { /* формат, который Windows не читает (например, SVG) */ }
            }

            if (_ui.ImageSearchEngine == ImageSearchEngine.Google)
            {
                if (png is { } image) await SearchImageGoogleAsync(image);
                else if (web) OpenUrlInNewTab("https://lens.google.com/uploadbyurl?url=" + Uri.EscapeDataString(src));
                return;
            }
            // Яндекс и картинка, встроенная в страницу: как со стартовой — вставкой из буфера.
            if (png is not { } yandex) return;
            var dataObject = new DataObject();
            dataObject.SetData("PNG", new MemoryStream(yandex.Png));
            dataObject.SetImage(Decode(yandex.Png));
            Clipboard.SetDataObject(dataObject, true);
            await SearchImageAsync();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    private static BitmapSource Decode(byte[] bytes)
    {
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(bytes);
        image.EndInit();
        image.Freeze();
        return image;
    }
}
