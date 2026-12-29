using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using ZXingCpp;

namespace MyBrowser;

/// <summary>
/// A QR code found in a page shot. <paramref name="Corners"/>: the code's corners (clockwise from top left) as fractions
/// of the shot width and height: the place on the page does not depend on the screen scale.
/// </summary>
public sealed record QrCode(string Text, (double X, double Y)[] Corners)
{
    /// <summary>The address if the code holds a site link (http, https or "www.…"); otherwise null, such data is copied.</summary>
    public string? Url { get; } = LinkOf(Text);

    /// <summary>Menu caption: one line, a long one is cut at the end (the domain is always visible).</summary>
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

/// <summary>Finding QR codes in an image, on this computer (the zxing-cpp library), nothing is sent anywhere.</summary>
public static class QrReader
{
    /// <summary>A shot with more pixels than this is not enlarged: it is detailed enough already, and the search would become slow.</summary>
    private const long MaxEnlarge = 9_000_000;

    /// <summary>
    /// All codes in the image, top to bottom. The second pass is over the image enlarged twice: small codes (2–3 pixels per
    /// cell) do not read at the original size.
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
    /// Code text. The encoding in QR codes is usually not specified, and UTF-8 is written: the library gets short Russian text
    /// wrong, so if the bytes are valid UTF-8, we read them ourselves.
    /// </summary>
    private static string TextOf(Barcode b)
    {
        if (b.HasECI) return b.Text;
        try { return StrictUtf8.GetString(b.Bytes); }
        catch (System.Text.DecoderFallbackException) { return b.Text; }
    }

    private static readonly System.Text.UTF8Encoding StrictUtf8 = new(false, throwOnInvalidBytes: true);

    /// <summary>The same code found by the second pass (identical codes in different places are different).</summary>
    private static bool Same(QrCode a, QrCode b)
    {
        if (a.Text != b.Text) return false;
        double ax = a.Corners.Average(p => p.X), ay = a.Corners.Average(p => p.Y);
        return b.Corners.Min(p => p.X) <= ax && ax <= b.Corners.Max(p => p.X)
            && b.Corners.Min(p => p.Y) <= ay && ay <= b.Corners.Max(p => p.Y);
    }
}
