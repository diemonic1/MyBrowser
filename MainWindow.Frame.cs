using System.Runtime.CompilerServices;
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
    private bool _frameLight, _frameLocked, _frameFrontA;
    /// <summary>Идущий замер; null — замера нет. Смена профиля его забывает: снимок закрытой страницы может не вернуться никогда.</summary>
    private object? _sampling;
    /// <summary>Номер последней показанной картинки: проявление прежней, оборванное новой, ничего больше не прячет.</summary>
    private int _frameShow;
    private bool? _lastLightReading;
    private byte[]? _framePixels;
    private DateTime? _startLoadedAt;
    // Когда стартовая стала видна (переключились на неё) и когда показали окно (из трея, из свёрнутого): спрятанная страница
    // не рисуется, и первые снимки после показа — пустые или старые. Считать страницу «дорисованной» можно только от позднего из трёх.
    private DateTime _homeShownAt, _windowShownAt;
    private bool _tintErrorLogged;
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

        // Окно показали (запуск в трее, из свёрнутого): пока оно было скрыто, замеры пропускались — начать серию заново.
        AppWindow.Changed += (_, e) =>
        {
            if (!e.DidVisibilityChange && !e.DidPresenterChange) return;
            if (!WindowShowing()) return;
            _windowShownAt = DateTime.UtcNow;
            if (_active == null) QueueTint();
        };
    }

    private bool WindowShowing()
    {
        try { return AppWindow is { IsVisible: true } && _presenter?.State != Microsoft.UI.Windowing.OverlappedPresenterState.Minimized; }
        catch { return false; } // окно уже закрыто
    }

    /// <summary>Смена вида рамки — в журнал открытия (OpenTrace): что изменилось и кто это вызвал.</summary>
    private void TraceFrameChange(string what, string why) => OpenTrace.Step($"рамка окна {_vw}: {what} — {why}");

    /// <summary>
    /// Журнал открытия: сделанное сейчас дошло до экрана. Rendering приходит перед кадром, поэтому считается второй: первый кадр уже отдан.
    /// </summary>
    internal static void TraceFrame(string step)
    {
        var frames = 0;
        void Next(object? sender, object e)
        {
            if (++frames < 2) return;
            CompositionTarget.Rendering -= Next;
            OpenTrace.Step(step);
        }
        CompositionTarget.Rendering += Next;
    }

    /// <summary>Прозрачность слоя рамки: в видимом окне — плавно, в скрытом — сразу (анимация там может не дойти до конца).</summary>
    private void FrameFade(UIElement e, float to, int ms, Action? done = null)
    {
        if (WindowShowing()) { Motion.Fade(e, to, TimeSpan.FromMilliseconds(ms), done); return; }
        Motion.SetOpacity(e, to);
        done?.Invoke();
    }

    /// <summary>
    /// Сила окрашивания: затемнение поверх картинки. В полную силу — на стартовой странице; светлые страницы не окрашивают совсем.
    /// Анимацию запускаем, только если цель другая: ApplyTint зовут часто, а каждая новая анимация перерисовывает весь фон.
    /// </summary>
    private void ApplyTint([CallerMemberName] string why = "")
    {
        if (_frameBg == null) return;
        var k = Math.Clamp(_ui.SidebarTint, 0, 1);
        var visible = _frameImage != null && !_frameLight && k > 0.001;
        var show = visible ? Math.Clamp(0.12 + k * 1.05, 0, 1) : 0;
        var onStart = _active == null;
        var shade = 1 - show;
        if (_shadeTarget is not { } st || Math.Abs(st - shade) > 0.001)
        {
            _shadeTarget = shade;
            TraceFrameChange($"затемнение картинки -> {shade:0.00}", why);
            FrameFade(_frameShade, (float)shade, 220);
        }
        var color = ColorText.Parse(_ui.FrameColor, Look.Bar);
        if (_frameSolid.Background is SolidColorBrush b && b.Color != color)
        {
            b.Color = color;
            TraceFrameChange($"цвет -> {color}", why);
        }
        var solid = onStart ? 0.0 : 1.0;
        if (_solidTarget != solid)
        {
            _solidTarget = solid;
            TraceFrameChange($"сплошной цвет -> {solid:0}", why);
            FrameFade(_frameSolid, (float)solid, 220);
        }
    }

    /// <summary>Новая картинка рамки плавно проявляется поверх старой.</summary>
    private void ShowFrameImage(ImageSource image, string why)
    {
        TraceFrameChange("новая картинка, проявление 280 мс", why);
        var (front, back) = _frameFrontA ? (_frameA, _frameB) : (_frameB, _frameA);
        // Новая — выше старой в стопке; старая остаётся непрозрачной, пока новая не проявилась.
        _frameBg.Children.Remove(back);
        _frameBg.Children.Insert(2, back);
        back.Source = image;
        // Картинки сменились чаще, чем за 280 мс: SetOpacity обрывает прежнее проявление, и его «готово» прятало бы новую картинку,
        // а «готово» новой — прежнюю: рамка оставалась совсем без картинки.
        var show = ++_frameShow;
        Motion.SetOpacity(front, 1);
        Motion.SetOpacity(back, 0);
        FrameFade(back, 1, 280, () => { if (show == _frameShow) Motion.SetOpacity(front, 0); });
        _frameFrontA = !_frameFrontA;
    }

    /// <summary>
    /// Окрашивание после переключения или загрузки стартовой, показа окна: замеры, пока снимок не зафиксирован — сначала часто
    /// (страница дорисовывается не сразу), потом раз в 1,5 с, как таймер WPF-версии. Раньше серия была одна, на 4 с: если окно
    /// в это время было скрыто (запуск в трее) или стартовая ещё грузила обои, рамка так и оставалась неокрашенной.
    /// Новый вызов отменяет старую серию; серия кончается, когда снимок зафиксирован или открыта вкладка.
    /// </summary>
    private void QueueTint()
    {
        var generation = ++_tintGeneration;
        if (_active == null) _homeShownAt = _homeShownAt == default || _wasOnTab ? DateTime.UtcNow : _homeShownAt;
        _wasOnTab = _active != null;
        ApplyTint();
        if (_ui.SidebarTint <= 0.001 || _frameLocked || _active != null) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            var started = DateTime.UtcNow;
            foreach (var delay in new[] { 60, 350, 900 }.Concat(Enumerable.Repeat(1500, int.MaxValue)))
            {
                await Task.Delay(delay);
                if (generation != _tintGeneration || _frameLocked || _active != null || _ui.SidebarTint <= 0.001) return;
                // Окно скрыто долго — ждём его показа (AppWindow.Changed начнёт серию заново), а не крутимся впустую.
                if (!WindowShowing() && DateTime.UtcNow - started > TimeSpan.FromSeconds(10)) return;
                await SampleTintAsync();
            }
        });
    }

    private bool _wasOnTab = true;

    /// <summary>Обои стартовой загрузились: снимок, сделанный раньше (на медленном запуске — пустой фон), больше не годится.</summary>
    private void RetakeFrame()
    {
        _frameLocked = false;
        _lastLightReading = null;
        _startLoadedAt = DateTime.UtcNow;
        QueueTint();
    }

    private async Task SampleTintAsync()
    {
        // Фон рамки берётся только со стартовой страницы и один раз: когда она загрузилась, дорисовалась и перестала меняться,
        // снимок фиксируется. Последний снимок хранится в frame.png в файлах профиля — с ним рамка окрашена сразу при запуске.
        if (_frameLocked || _ui.SidebarTint <= 0.001 || _sampling != null || !WindowShowing()) return;
        if (_active != null || _startLoadedAt is not { } loaded || _home is not { } home || home.CoreWebView2 is not { } cw) return;
        var now = DateTime.UtcNow;
        // От позднего из трёх: загрузилась, стала видна, показали окно. До этого страница могла не рисоваться.
        var since = new[] { loaded, _homeShownAt, _windowShownAt }.Max();
        var settled = now - since > TimeSpan.FromSeconds(2.5);
        // Страница всё ещё меняется (часы, догружаются обои) — дольше этого не ждём: фиксируем, что есть.
        var final = now - since > TimeSpan.FromSeconds(12);
        var sampling = _sampling = new object();
        var generation = _tintGeneration;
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
            if (shot is not { } frame || _frameLocked || _active != null || _home != home) return;
            var (px, w, h, light) = frame;

            // Светлая страница или нет — меняем, только когда страница дорисовалась или два замера подряд сказали одно и то же:
            // иначе пока страница грузится (сначала белая, потом с обоями) рамка то пропадает, то появляется — мигает.
            if (settled || light == _lastLightReading) _frameLight = light;
            _lastLightReading = light;
            // Страница не изменилась с прошлого замера (снимки отличаются только шумом сжатия).
            var same = _framePixels != null && _framePixels.Length == px.Length && Difference(_framePixels, px) < 10;
            // Фиксируем, только когда страница перестала меняться: раньше снимок фиксировался через 2,5 с после загрузки,
            // даже если обои стартовой ещё не пришли — и рамка до следующего запуска оставалась неокрашенной.
            // Пока снимали, серию начали заново (обои пришли) — этот снимок устарел, его не фиксируем.
            if (settled && (same || final) && generation == _tintGeneration) _frameLocked = true;
            if (same)
            {
                ApplyTint();
                if (_frameLocked) await SaveFrameCacheAsync(px, w, h);
                return;
            }
            var change = _framePixels == null ? "первый снимок стартовой"
                : $"снимок стартовой изменился на {(_framePixels.Length == px.Length ? Difference(_framePixels, px) : 255)} из 255";
            _framePixels = px;
            var bitmap = new WriteableBitmap(w, h);
            using (var buffer = bitmap.PixelBuffer.AsStream()) buffer.Write(px, 0, px.Length);
            bitmap.Invalidate();
            _frameImage = bitmap;
            ShowFrameImage(bitmap, $"{change}, дорисована — {(settled ? "да" : "нет")}, светлая — {(light ? "да" : "нет")}");
            ApplyTint();
            if (_frameLocked) await SaveFrameCacheAsync(px, w, h);
        }
        catch (Exception ex)
        {
            // Страница ещё не готова — попробуем при следующем замере. В журнал — только первый сбой за сеанс профиля.
            if (!_tintErrorLogged) { _tintErrorLogged = true; Journal.Log(ex); }
        }
        finally { if (_sampling == sampling) _sampling = null; }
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
            var files = Session.Files;
            if (files?.Read(FrameCacheFile) is not { } bytes) { ApplyTint(); return; }
            var image = await TabIcons.DecodeAsync(bytes);
            if (Session.Files != files || _framePixels != null) return; // профиль уже сменили или страницу успели снять — снимок свежее
            _frameImage = image;
            _frameLight = false;
            _lastLightReading = null;
            ShowFrameImage(image, "сохранённая картинка (frame.png)");
            ApplyTint();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Профиль закрывается: снимок прежнего профиля больше не нужен.</summary>
    private void ResetFrame([CallerMemberName] string why = "")
    {
        _frameImage = null;
        _framePixels = null;
        _frameLocked = false;
        _frameLight = false;
        _lastLightReading = null;
        _startLoadedAt = null;
        _tintErrorLogged = false;
        _tintGeneration++;
        _sampling = null;
        _frameShow++;
        if (_frameBg == null) return;
        TraceFrameChange("картинка убрана сразу", why);
        _frameA.Source = null;
        _frameB.Source = null;
        Motion.SetOpacity(_frameA, 0);
        Motion.SetOpacity(_frameB, 0);
        ApplyTint();
    }

    /// <summary>Сменили адрес стартовой: открыть новую и снять с неё рамку заново.</summary>
    private void ReloadStartPage()
    {
        _frameLocked = false;
        _framePixels = null;
        _lastLightReading = null;
        _startLoadedAt = null;
        _homeReady = false;
        try { _home?.CoreWebView2?.Navigate(UrlUtil.TryNormalizeSite(_ui.StartUrl) ?? UiSettings.DefaultStartUrl); }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
