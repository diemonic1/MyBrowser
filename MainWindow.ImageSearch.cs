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
        try
        {
            if (ClipboardImagePng() is not { } image) return;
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
        catch (Exception ex) { App.Log(ex); return null; } // буфер занят или картинка не читается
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
