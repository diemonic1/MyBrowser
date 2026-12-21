using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using ZXingCpp;

namespace MyBrowser;

/// <summary>
/// QR-код, найденный на снимке страницы. <paramref name="Corners"/> — углы кода (по кругу от левого верхнего) в долях
/// ширины и высоты снимка: место на странице не зависит от масштаба экрана.
/// </summary>
public sealed record QrCode(string Text, (double X, double Y)[] Corners)
{
    /// <summary>Адрес, если в коде ссылка на сайт (http, https или «www.…»); иначе null — такие данные копируют.</summary>
    public string? Url { get; } = LinkOf(Text);

    /// <summary>Подпись в меню: одна строка, длинное обрезано в конце (домен всегда виден).</summary>
    public string Label
    {
        get
        {
            var line = string.Join(" ", Text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length > 70 ? line[..70].TrimEnd() + "…" : line;
        }
    }

    public static string? LinkOf(string text)
    {
        var s = text.Trim();
        if (s.Length == 0 || s.Any(char.IsWhiteSpace)) return null;
        if (s.StartsWith("www.", StringComparison.OrdinalIgnoreCase)) s = "https://" + s;
        return Uri.TryCreate(s, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" ? s : null;
    }
}

/// <summary>Поиск QR-кодов на картинке — на этом компьютере (библиотека zxing-cpp), никуда ничего не отправляется.</summary>
public static class QrReader
{
    /// <summary>Больше этого числа точек снимок не увеличиваем: он и так подробный, а поиск стал бы долгим.</summary>
    private const long MaxEnlarge = 9_000_000;

    /// <summary>
    /// Все коды на картинке, сверху вниз. Второй проход — по картинке, увеличенной вдвое: мелкие коды (2–3 точки на
    /// клетку) в исходном размере не читаются.
    /// </summary>
    public static async Task<List<QrCode>> ReadAsync(IRandomAccessStream image)
    {
        var decoder = await BitmapDecoder.CreateAsync(image);
        uint w = decoder.PixelWidth, h = decoder.PixelHeight;
        var found = new List<QrCode>();
        await PassAsync(decoder, w, h, found);
        if ((long)w * h <= MaxEnlarge) await PassAsync(decoder, w * 2, h * 2, found);
        return found.OrderBy(c => c.Corners.Min(p => p.Y)).ThenBy(c => c.Corners.Min(p => p.X)).ToList();
    }

    private static async Task PassAsync(BitmapDecoder decoder, uint w, uint h, List<QrCode> found)
    {
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
            new BitmapTransform { ScaledWidth = w, ScaledHeight = h, InterpolationMode = BitmapInterpolationMode.Cubic },
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        var px = data.DetachPixelData();
        foreach (var code in await Task.Run(() => Decode(px, (int)w, (int)h)))
            if (!found.Any(f => Same(f, code))) found.Add(code);
    }

    private static List<QrCode> Decode(byte[] px, int w, int h)
    {
        using var reader = new BarcodeReader
        {
            Formats = new BarcodeFormats(new[] { BarcodeFormat.QRCode }),
            TryHarder = true, TryRotate = true, TryInvert = true, TryDownscale = true,
        };
        var result = new List<QrCode>();
        foreach (var b in reader.Read(px, w, h, ImageFormat.BGRA, w * 4, 4))
            using (b)
            {
                if (!b.IsValid) continue;
                var text = TextOf(b);
                if (string.IsNullOrWhiteSpace(text)) continue;
                var p = b.Position;
                result.Add(new QrCode(text, new[] { p.TopLeft, p.TopRight, p.BottomRight, p.BottomLeft }
                    .Select(c => ((double)c.X / w, (double)c.Y / h)).ToArray()));
            }
        return result;
    }

    /// <summary>
    /// Текст кода. Кодировку в QR-кодах обычно не указывают, а пишут в UTF-8 — библиотека на коротком русском тексте
    /// ошибается, поэтому, если байты — правильный UTF-8, читаем их сами.
    /// </summary>
    private static string TextOf(Barcode b)
    {
        if (b.HasECI) return b.Text;
        try { return StrictUtf8.GetString(b.Bytes); }
        catch (System.Text.DecoderFallbackException) { return b.Text; }
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>Тот же код, найденный вторым проходом (одинаковые коды в разных местах — разные).</summary>
    private static bool Same(QrCode a, QrCode b)
    {
        if (a.Text != b.Text) return false;
        double ax = a.Corners.Average(p => p.X), ay = a.Corners.Average(p => p.Y);
        return b.Corners.Min(p => p.X) <= ax && ax <= b.Corners.Max(p => p.X)
            && b.Corners.Min(p => p.Y) <= ay && ay <= b.Corners.Max(p => p.Y);
    }
}
