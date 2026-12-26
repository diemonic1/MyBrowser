using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// Картинка рамки окна (MainWindow.Frame.cs): маленький размытый снимок стартовой страницы. Последняя хранится в frame.png в файлах профиля,
/// вместе с точками — чтобы сравнить с новым снимком и не менять рамку, если стартовая прежняя.
/// </summary>
public sealed record FramePicture(byte[] Px, int W, int H)
{
    /// <summary>Картинка развёрнутого окна (раньше — единственная) и окна обычного размера.</summary>
    public const string File = "frame.png", WindowFile = "frame-window.png";

    /// <summary>Сохранённая картинка профиля; null — её нет или она не читается. Не из потока интерфейса.</summary>
    public static async Task<FramePicture?> ReadAsync(ProfileFiles files, string name = File)
    {
        try
        {
            if (files.Read(name) is not { Length: > 0 } bytes) return null;
            using var stream = await StreamAsync(bytes);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            int w = (int)decoder.PixelWidth, h = (int)decoder.PixelHeight;
            if (w is < 1 or > 512 || h is < 1 or > 512) return null;
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, new BitmapTransform(),
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            var px = data.DetachPixelData();
            return px.Length < w * h * 4 ? null : new(px, w, h);
        }
        catch (Exception ex)
        {
            PrivateJournal.LogGeneral("Картинка рамки не прочиталась", ex);
            return null;
        }
    }

    /// <summary>Снимок страницы → маленькая размытая картинка. Light — края страницы светлые: такая рамку не окрашивает.</summary>
    public static async Task<(FramePicture Picture, bool Light)?> FromShotAsync(byte[] jpeg)
    {
        using var stream = await StreamAsync(jpeg);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        const int w = 48;
        var h = Math.Max(4, (int)Math.Round(decoder.PixelHeight * (double)w / Math.Max(1, decoder.PixelWidth)));
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = w, ScaledHeight = (uint)h, InterpolationMode = BitmapInterpolationMode.Fant },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var px = data.DetachPixelData();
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
        return (new(px, w, h), light);
    }

    public async Task<byte[]> ToPngAsync()
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)W, (uint)H, 96, 96, Px);
        await encoder.FlushAsync();
        var bytes = new byte[stream.Size];
        stream.Seek(0);
        await stream.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
        return bytes;
    }

    /// <summary>Готова к показу сразу, без ожиданий (поток интерфейса).</summary>
    public WriteableBitmap ToBitmap()
    {
        var bitmap = new WriteableBitmap(W, H);
        using (var buffer = bitmap.PixelBuffer.AsStream()) buffer.Write(Px, 0, W * H * 4);
        bitmap.Invalidate();
        return bitmap;
    }

    /// <summary>
    /// Насколько картинки различаются там, где рамку видно: слева и сверху (остальное закрыто страницей). Среднее и наибольшее, из 255.
    /// Размер может быть разный (окно стало другим) — сравниваются одинаковые места.
    /// </summary>
    public (double Mean, int Max) Difference(FramePicture other)
    {
        long sum = 0;
        int max = 0, n = 0;
        for (var y = 0; y < H; y++)
            for (var x = 0; x < W; x++)
            {
                if (x >= W / 6 && y >= H / 4) continue;
                var a = (y * W + x) * 4;
                var b = ((int)((y + 0.5) * other.H / H) * other.W + (int)((x + 0.5) * other.W / W)) * 4;
                for (var c = 0; c < 3; c++)
                {
                    var d = Math.Abs(Px[a + c] - other.Px[b + c]);
                    sum += d;
                    if (d > max) max = d;
                    n++;
                }
            }
        return (n == 0 ? 0 : (double)sum / n, max);
    }

    /// <summary>На глаз та же: снимки одной страницы отличаются шумом сжатия и мелочами вроде часов.</summary>
    public bool Same(FramePicture other) => Difference(other) is { Mean: <= 4, Max: <= 32 };

    private static async Task<InMemoryRandomAccessStream> StreamAsync(byte[] bytes)
    {
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        return stream;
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
}

/// <summary>
/// Сохранённые картинки рамки профиля. Стартовая в развёрнутом окне и в окне обычного размера выглядит по-разному (обои обрезаются по
/// пропорциям окна, плитки стоят иначе), поэтому у каждого вида окна своя: с одной на всех рамка менялась на глазах каждый раз, когда
/// профиль открывали окном другого вида (docs/ARCHITECTURE.md, п. 62).
/// </summary>
public sealed record SavedFrames(FramePicture? Maximized, FramePicture? Window)
{
    public static readonly SavedFrames None = new(null, null);

    public static async Task<SavedFrames> ReadAsync(ProfileFiles files) =>
        new(await FramePicture.ReadAsync(files), await FramePicture.ReadAsync(files, FramePicture.WindowFile));

    /// <summary>Снятая в окне такого же вида.</summary>
    public FramePicture? Own(bool maximized) => maximized ? Maximized : Window;

    /// <summary>Чем окрасить окно до снимка: своей, а пока её нет — той, что есть.</summary>
    public FramePicture? For(bool maximized) => Own(maximized) ?? Own(!maximized);

    public SavedFrames With(bool maximized, FramePicture picture) => maximized ? this with { Maximized = picture } : this with { Window = picture };
}
