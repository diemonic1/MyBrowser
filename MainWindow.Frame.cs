using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Рамка окна (под боковой и верхней панелями) — один общий фон, как в Яндекс Браузере: на стартовой странице это её картинка,
// растянутая на всё окно, размытая и затемнённая; на любой другой вкладке — сплошной цвет из настроек («Цвет боковой и верхней
// панелей»). Сила окрашивания — настройка «Окрашивание» (SidebarTint). Порт ApplyTint/SampleTintAsync WPF-версии.
public sealed partial class MainWindow
{
    private const string FrameCacheFile = "frame.png";

    private Grid _frameBg = null!;
    private Image _frameA = null!, _frameB = null!;
    private Border _frameShade = null!, _frameSolid = null!;
    private ImageSource? _frameImage;
    private bool _frameLight, _frameLocked, _frameFrontA, _sampling;
    private bool? _lastLightReading;
    private byte[]? _framePixels;
    private DateTime? _startLoadedAt;
    private int _tintGeneration;
    private double? _shadeTarget, _solidTarget;

    /// <summary>Слой рамки на самом дне окна (первым ребёнком Root). Зовётся до остальной разметки.</summary>
    private void BuildFrame()
    {
        // Прозрачность — только через Motion (композиция): Opacity разметки с ней перемножается, и Fade не проявит картинку.
        _frameA = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        _frameB = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        Motion.SetOpacity(_frameA, 0);
        Motion.SetOpacity(_frameB, 0);
        _frameShade = new Border { Background = new SolidColorBrush(Look.Bar), IsHitTestVisible = false };
        _frameSolid = new Border { Background = new SolidColorBrush(Look.Bar), IsHitTestVisible = false };
        _frameBg = new Grid { IsHitTestVisible = false };
        Grid.SetRowSpan(_frameBg, 4);
        Grid.SetColumnSpan(_frameBg, 2);
        foreach (var e in new UIElement[] { _frameA, _frameB, _frameShade, _frameSolid }) _frameBg.Children.Add(e);
        Root.Children.Insert(0, _frameBg);
    }

    /// <summary>
    /// Сила окрашивания: затемнение поверх картинки. В полную силу — на стартовой странице; светлые страницы не окрашивают совсем.
    /// Анимацию запускаем, только если цель другая: ApplyTint зовут часто, а каждая новая анимация перерисовывает весь фон.
    /// </summary>
    private void ApplyTint()
    {
        if (_frameBg == null) return;
        var k = Math.Clamp(_ui.SidebarTint, 0, 1);
        var visible = _frameImage != null && !_frameLight && k > 0.001;
        var show = visible ? Math.Clamp(0.12 + k * 1.05, 0, 1) : 0;
        var onStart = _active == null;
        var time = TimeSpan.FromMilliseconds(220);
        var shade = 1 - show;
        if (_shadeTarget is not { } st || Math.Abs(st - shade) > 0.001)
        {
            _shadeTarget = shade;
            Motion.Fade(_frameShade, (float)shade, time);
        }
        var color = ColorText.Parse(_ui.FrameColor, Look.Bar);
        if (_frameSolid.Background is SolidColorBrush b && b.Color != color) b.Color = color;
        var solid = onStart ? 0.0 : 1.0;
        if (_solidTarget != solid)
        {
            _solidTarget = solid;
            Motion.Fade(_frameSolid, (float)solid, time);
        }
    }

    /// <summary>Новая картинка рамки плавно проявляется поверх старой.</summary>
    private void ShowFrameImage(ImageSource image)
    {
        var (front, back) = _frameFrontA ? (_frameA, _frameB) : (_frameB, _frameA);
        // Новая — выше старой в стопке; старая остаётся непрозрачной, пока новая не проявилась.
        _frameBg.Children.Remove(back);
        _frameBg.Children.Insert(2, back);
        back.Source = image;
        Motion.SetOpacity(front, 1);
        Motion.SetOpacity(back, 0);
        Motion.Fade(back, 1, TimeSpan.FromMilliseconds(280), () => { if (back.Source == image) Motion.SetOpacity(front, 0); });
        _frameFrontA = !_frameFrontA;
    }

    /// <summary>
    /// Окрашивание после переключения или загрузки стартовой: несколько замеров подряд, потому что страница дорисовывается
    /// не сразу. Новый вызов отменяет старую серию.
    /// </summary>
    private void QueueTint()
    {
        var generation = ++_tintGeneration;
        ApplyTint();
        if (_ui.SidebarTint <= 0.001 || _frameLocked) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            foreach (var delay in new[] { 60, 350, 900, 2000, 1000 })
            {
                await Task.Delay(delay);
                if (generation != _tintGeneration) return;
                await SampleTintAsync();
            }
        });
    }

    private async Task SampleTintAsync()
    {
        // Фон рамки берётся только со стартовой страницы и один раз: когда она загрузилась и дорисовалась, снимок фиксируется.
        // Последний снимок хранится в frame.png в файлах профиля — с ним рамка окрашена сразу при запуске.
        if (_frameLocked || _ui.SidebarTint <= 0.001 || _sampling || !AppWindow.IsVisible
            || _presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized) return;
        if (_active != null || _startLoadedAt == null || _home?.CoreWebView2 is not { } cw) return;
        var settled = DateTime.UtcNow - _startLoadedAt.Value > TimeSpan.FromSeconds(2.5);
        _sampling = true;
        try
        {
            byte[] jpeg;
            using (var stream = new InMemoryRandomAccessStream())
            {
                await cw.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream);
                if (stream.Size == 0) return;
                jpeg = new byte[stream.Size];
                stream.Seek(0);
                await stream.ReadAsync(jpeg.AsBuffer(), (uint)jpeg.Length, InputStreamOptions.None);
            }
            var shot = await DecodeFrameAsync(jpeg);
            if (shot is not { } frame || _frameLocked || _active != null) return;
            var (px, w, h, light) = frame;

            // Светлая страница или нет — меняем, только когда страница дорисовалась или два замера подряд сказали одно и то же:
            // иначе пока страница грузится (сначала белая, потом с обоями) рамка то пропадает, то появляется — мигает.
            if (settled || light == _lastLightReading) _frameLight = light;
            _lastLightReading = light;
            if (settled) _frameLocked = true;
            // Страница не изменилась (снимки отличаются только шумом сжатия) — картинку не трогаем.
            if (_framePixels != null && _framePixels.Length == px.Length && Difference(_framePixels, px) < 10)
            {
                ApplyTint();
                return;
            }
            _framePixels = px;
            var bitmap = new WriteableBitmap(w, h);
            using (var buffer = bitmap.PixelBuffer.AsStream()) buffer.Write(px, 0, px.Length);
            bitmap.Invalidate();
            _frameImage = bitmap;
            ShowFrameImage(bitmap);
            ApplyTint();
            if (settled) await SaveFrameCacheAsync(px, w, h);
        }
        catch { /* страница ещё не готова — попробуем позже */ }
        finally { _sampling = false; }
    }

    /// <summary>Снимок страницы → маленькая размытая картинка рамки. light — края страницы светлые.</summary>
    private static async Task<(byte[] Px, int W, int H, bool Light)?> DecodeFrameAsync(byte[] jpeg)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(jpeg.AsBuffer());
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        const int width = 48;
        var height = Math.Max(4, (int)Math.Round(decoder.PixelHeight * (double)width / Math.Max(1, decoder.PixelWidth)));
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = width, ScaledHeight = (uint)height, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var px = data.DetachPixelData();
        int w = width, h = height;
        if (px.Length < w * h * 4) return null;

        // Белая (светлая) страница рамку не окрашивает: проверяем края, которые и видны в рамке.
        double lum = 0;
        var n = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                if (x > 2 && y > 2) continue;
                var o = (y * w + x) * 4;
                lum += (0.0722 * px[o] + 0.7152 * px[o + 1] + 0.2126 * px[o + 2]) / 255;
                n++;
            }
        var light = n > 0 && lum / n > 0.6;
        await Task.Run(() => { BoxBlur(px, w, h, 1); BoxBlur(px, w, h, 1); });
        return (px, w, h, light);
    }

    private static int Difference(byte[] a, byte[] b)
    {
        var max = 0;
        for (var i = 0; i < a.Length; i++)
        {
            if ((i & 3) == 3) continue;
            var d = Math.Abs(a[i] - b[i]);
            if (d > max) max = d;
        }
        return max;
    }

    /// <summary>Размытие маленькой картинки: при растяжении на окно получаются мягкие градиенты без ступенек.</summary>
    private static void BoxBlur(byte[] px, int w, int h, int r)
    {
        var tmp = new byte[px.Length];
        for (var pass = 0; pass < 2; pass++)
        {
            var from = pass == 0 ? px : tmp;
            var to = pass == 0 ? tmp : px;
            for (var y = 0; y < h; y++)
                for (var x = 0; x < w; x++)
                {
                    int b = 0, g = 0, rr = 0, c = 0;
                    for (var d = -r; d <= r; d++)
                    {
                        var xx = pass == 0 ? Math.Clamp(x + d, 0, w - 1) : x;
                        var yy = pass == 0 ? y : Math.Clamp(y + d, 0, h - 1);
                        var o = (yy * w + xx) * 4;
                        b += from[o]; g += from[o + 1]; rr += from[o + 2]; c++;
                    }
                    var t = (y * w + x) * 4;
                    to[t] = (byte)(b / c); to[t + 1] = (byte)(g / c); to[t + 2] = (byte)(rr / c); to[t + 3] = 255;
                }
        }
    }

    private async Task SaveFrameCacheAsync(byte[] px, int w, int h)
    {
        try
        {
            var files = Session.Files;
            if (files == null) return;
            if (_frameLight) { files.Delete(FrameCacheFile); return; }
            using var stream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
            encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)w, (uint)h, 96, 96, px);
            await encoder.FlushAsync();
            var bytes = new byte[stream.Size];
            stream.Seek(0);
            await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
            files.Write(FrameCacheFile, bytes);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Профиль открыт: последний снимок рамки из файлов профиля — рамка окрашена сразу.</summary>
    private async Task LoadFrameCacheAsync()
    {
        try
        {
            if (Session.Files?.Read(FrameCacheFile) is not { } bytes) { ApplyTint(); return; }
            var image = await TabIcons.DecodeAsync(bytes);
            _frameImage = image;
            _frameLight = false;
            _lastLightReading = null;
            ShowFrameImage(image);
            ApplyTint();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Профиль закрывается: снимок прежнего профиля больше не нужен.</summary>
    private void ResetFrame()
    {
        _frameImage = null;
        _framePixels = null;
        _frameLocked = false;
        _frameLight = false;
        _lastLightReading = null;
        _startLoadedAt = null;
        _tintGeneration++;
        if (_frameBg == null) return;
        _frameA.Source = null;
        _frameB.Source = null;
        Motion.SetOpacity(_frameA, 0);
        Motion.SetOpacity(_frameB, 0);
        ApplyTint();
    }
}
