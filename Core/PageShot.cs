using System.Globalization;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyBrowser;

/// <summary>Снимок всей страницы: PNG, размер в точках и время съёмки. <paramref name="Cut"/> — страница длиннее предела, снято только её начало.</summary>
public sealed record PageShot(byte[] Png, int Width, int Height, DateTime Taken, bool Cut)
{
    /// <summary>Имя файла — по дате съёмки: «25.12.2026 - 23h21m10s.png».</summary>
    public string FileName => Taken.ToString("dd.MM.yyyy' - 'HH'h'mm'm'ss's'", CultureInfo.InvariantCulture) + ".png";
}

/// <summary>
/// Скриншот всей страницы: снимает всё, что загружено, от верха до низа, не прокручивая её. Со страницей говорит только командами DevTools (<c>cdp</c>: метод, параметры → ответ),
/// поэтому от WebView2 не зависит. Как устроено и почему — docs/ARCHITECTURE.md, п. 58.
/// </summary>
public sealed class PageShooter(Func<string, string, Task<string>> cdp)
{
    /// <summary>Предел длины страницы (CSS-пиксели): длиннее — снимается только начало.</summary>
    public const double MaxPageHeight = 50_000;
    /// <summary>Предел точек на снимке (в памяти — по 4 байта на точку): снимок больше делается мельче.</summary>
    public const double MaxPixels = 100_000_000;
    /// <summary>Предел высоты снимка в точках: картинки выше многие программы не открывают.</summary>
    public const double MaxImageHeight = 65_000;
    /// <summary>Высота одного куска в точках: больше 16384 видеокарта за раз не рисует, остаток был бы пустым.</summary>
    public const double TilePixels = 8_000;

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(20);

    // Что прокручивается: сам документ или, если он не длиннее окна, самый крупный прокручиваемый блок (почта, чаты).
    private const string Script = """
        (() => {
          const doc = document.scrollingElement || document.documentElement;
          let box = doc;
          if (doc.scrollHeight <= innerHeight + 40) {
            let best = innerWidth * innerHeight * 0.3;
            for (const x of document.querySelectorAll('body *')) {
              if (x.scrollHeight <= x.clientHeight + 40 || !x.clientHeight) continue;
              const area = x.clientWidth * x.clientHeight;
              if (area > best && /auto|scroll|overlay/.test(getComputedStyle(x).overflowY)) { best = area; box = x; }
            }
          }
          const left = box.scrollLeft, top = box.scrollTop, inner = box !== doc, moved = [];
          globalThis.shot = {
            info: () => ({ inner, full: box.scrollHeight, seen: inner ? box.clientHeight : innerHeight, window: innerHeight }),
            // Страницу не прокручиваем, поэтому прилипшее и закреплённое оказалось бы посреди снимка: прилипшее ставится на своё место,
            // закреплённое — к верху или к низу страницы.
            flat: () => {
              const rest = document.documentElement.scrollHeight - scrollY - innerHeight, set = [];
              for (const x of document.querySelectorAll('body *')) {
                const position = getComputedStyle(x).position;
                if (position === 'sticky') set.push([x, { position: 'relative', inset: 'auto' }]);
                else if (position === 'fixed' && !set.some(([y, css]) => css.translate && y.contains(x))) {
                  const at = x.getBoundingClientRect();
                  if (at.width && at.height) set.push([x, { transition: 'none', translate: '0 ' + (at.top + at.bottom > innerHeight * 1.2 ? rest : -scrollY) + 'px' }]);
                }
              }
              for (const [x, css] of set) {
                moved.push([x, x.getAttribute('style')]);
                for (const name in css) x.style.setProperty(name, css[name], 'important');
              }
            },
            back: () => {
              for (const [x, style] of moved.splice(0)) style === null ? x.removeAttribute('style') : x.setAttribute('style', style);
              if (box.scrollTop !== top || box.scrollLeft !== left) box.scrollTo({ left, top, behavior: 'instant' });
            },
            painted: () => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(() => done(true)))),
          };
        })()
        """;

    private int _world;

    public async Task<PageShot> TakeAsync()
    {
        var taken = DateTime.Now;
        using (var tree = await CallAsync("Page.getFrameTree"))
        using (var world = await CallAsync("Page.createIsolatedWorld",
                   new { frameId = tree.RootElement.GetProperty("frameTree").GetProperty("frame").GetProperty("id").GetString(), worldName = "mybrowser-shot" }))
            _world = world.RootElement.GetProperty("executionContextId").GetInt32();

        await RunAsync(Script);
        var stretched = false;
        try
        {
            await CallAsync("Emulation.setScrollbarsHidden", new { hidden = true });
            await RunAsync("shot.painted()"); // без полос прокрутки страница стала шире
            // Снимается то, что уже загружено: высота берётся один раз и дальше не растёт, даже если лента успеет подгрузить ещё.
            var info = await InfoAsync();
            var size = await SizeAsync();
            if (info.Inner)
            {
                // Прокручивается блок внутри страницы: окно страницы на время становится таким высоким, что блок помещается целиком.
                stretched = true;
                var height = Math.Min(MaxPageHeight, info.Window + info.Full - info.Seen);
                await CallAsync("Emulation.setDeviceMetricsOverride",
                    new { width = 0, height = (int)Math.Ceiling(height * size.Zoom), deviceScaleFactor = 0, mobile = false });
                await RunAsync("shot.painted()");
                size.Height = height;
            }
            else await RunAsync("shot.flat()");
            var shot = await CaptureAsync(size);
            return shot with { Taken = taken };
        }
        finally
        {
            // Страницу могли закрыть или увести на другой адрес: каждое возвращение — само по себе.
            if (stretched) await QuietAsync(() => CallAsync("Emulation.clearDeviceMetricsOverride"));
            await QuietAsync(() => CallAsync("Emulation.setScrollbarsHidden", new { hidden = false }));
            await QuietAsync(() => RunAsync("shot.back()"));
        }
    }

    private async Task<PageShot> CaptureAsync((double Width, double Height, double Zoom, double Ratio) size)
    {
        var plan = ShotPlan.Of(size.Width, size.Height, size.Ratio);
        var tiles = new List<byte[]>();
        foreach (var (y, height) in plan.Tiles)
        {
            // Место куска — в точках без масштаба экрана, но с масштабом страницы (Ctrl и колесо).
            using var answer = await CallAsync("Page.captureScreenshot", new
            {
                format = "png", captureBeyondViewport = true, optimizeForSpeed = plan.Tiles.Count > 1,
                clip = new { x = 0, y = y * size.Zoom, width = plan.Width * size.Zoom, height = height * size.Zoom, scale = plan.Scale },
            });
            tiles.Add(answer.RootElement.GetProperty("data").GetBytesFromBase64());
        }
        return await Task.Run(() => JoinAsync(tiles, plan.Cut));
    }

    /// <summary>Склеивает куски (сверху вниз) в один PNG.</summary>
    internal static async Task<PageShot> JoinAsync(IReadOnlyList<byte[]> tiles, bool cut)
    {
        int width = 0, height = 0;
        var sizes = new List<(int W, int H)>();
        foreach (var tile in tiles)
        {
            using var stream = await StreamAsync(tile);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            sizes.Add(((int)decoder.PixelWidth, (int)decoder.PixelHeight));
            width = Math.Max(width, (int)decoder.PixelWidth);
            height += (int)decoder.PixelHeight;
        }
        if (width == 0 || height == 0) throw new InvalidOperationException("Снимок страницы пустой");
        if (tiles.Count == 1) return new PageShot(tiles[0], width, height, default, cut);

        var all = new byte[checked((long)width * height * 4)];
        long at = 0;
        for (var i = 0; i < tiles.Count; i++)
        {
            using var stream = await StreamAsync(tiles[i]);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var pixels = (await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage)).DetachPixelData();
            var (w, h) = sizes[i];
            for (var row = 0; row < h; row++) Array.Copy(pixels, (long)row * w * 4, all, at + (long)row * width * 4, w * 4L);
            at += (long)h * width * 4;
        }
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, all);
        await encoder.FlushAsync();
        output.Seek(0);
        var png = new byte[output.Size];
        await output.ReadAsync(png.AsBuffer(), (uint)png.Length, InputStreamOptions.None);
        return new PageShot(png, width, height, default, cut);
    }

    private static async Task<InMemoryRandomAccessStream> StreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        return stream;
    }

    // ───────────────────────────── страница ─────────────────────────────

    private async Task<(bool Inner, double Full, double Seen, double Window)> InfoAsync()
    {
        var x = await RunAsync("shot.info()");
        return (x.GetProperty("inner").GetBoolean(), x.GetProperty("full").GetDouble(), x.GetProperty("seen").GetDouble(), x.GetProperty("window").GetDouble());
    }

    /// <summary>Размер страницы в CSS-пикселях, её масштаб и сколько точек снимка в одном CSS-пикселе.</summary>
    private async Task<(double Width, double Height, double Zoom, double Ratio)> SizeAsync()
    {
        using var metrics = await CallAsync("Page.getLayoutMetrics");
        var root = metrics.RootElement;
        var content = root.GetProperty("cssContentSize");
        var view = root.GetProperty("cssVisualViewport");
        var zoom = view.TryGetProperty("zoom", out var z) && z.GetDouble() > 0 ? z.GetDouble() : 1;
        // Блок, случайно вылезший далеко вправо, не должен делать снимок огромным.
        // Место под полосой прокрутки движок не считает, а на снимке страница его занимает.
        var width = Math.Min(Math.Max(content.GetProperty("width").GetDouble(), (await RunAsync("innerWidth")).GetDouble()), view.GetProperty("clientWidth").GetDouble() * 3);
        return (width, content.GetProperty("height").GetDouble(), zoom, (await RunAsync("devicePixelRatio")).GetDouble());
    }

    private async Task<JsonElement> RunAsync(string expression)
    {
        using var answer = await CallAsync("Runtime.evaluate", new { expression, contextId = _world, returnByValue = true, awaitPromise = true });
        if (answer.RootElement.TryGetProperty("exceptionDetails", out var error)) throw new InvalidOperationException("Скриншот страницы: " + error.GetRawText());
        return answer.RootElement.GetProperty("result").TryGetProperty("value", out var value) ? value.Clone() : default;
    }

    private async Task<JsonDocument> CallAsync(string method, object? parameters = null)
    {
        var call = cdp(method, JsonSerializer.Serialize(parameters ?? new { }));
        // Спрятанная страница не рисуется, и движок не отвечает никогда.
        if (await Task.WhenAny(call, Task.Delay(CallTimeout)) != call)
        {
            _ = call.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            throw new TimeoutException("Страница не ответила: " + method);
        }
        return JsonDocument.Parse(await call);
    }

    private static async Task QuietAsync(Func<Task> run)
    {
        try { await run(); }
        catch { /* страницы уже нет */ }
    }
}

/// <summary>На какие куски делить страницу (CSS-пиксели) и во сколько раз уменьшать снимок.</summary>
internal sealed record ShotPlan(double Width, double Scale, bool Cut, IReadOnlyList<(double Y, double Height)> Tiles)
{
    public static ShotPlan Of(double width, double height, double ratio)
    {
        width = Math.Max(1, Math.Ceiling(width));
        height = Math.Max(1, Math.Ceiling(height));
        var cut = height > PageShooter.MaxPageHeight;
        if (cut) height = PageShooter.MaxPageHeight;
        var scale = Math.Min(1, Math.Min(PageShooter.MaxImageHeight / (height * ratio), Math.Sqrt(PageShooter.MaxPixels / (width * height * ratio * ratio))));
        // Граница кусков — на целой точке снимка, иначе на стыке была бы полоска.
        var pixels = ratio * scale;
        var step = Math.Floor(PageShooter.TilePixels) / pixels;
        var tiles = new List<(double, double)>();
        for (var i = 0; i * step < height - 0.01; i++) tiles.Add((i * step, Math.Min(step, height - i * step)));
        return new ShotPlan(width, scale, cut, tiles);
    }
}
