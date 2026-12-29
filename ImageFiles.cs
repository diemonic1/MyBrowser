using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>Pictures from files: own icon (reduced to PNG in a data address) and profile avatar (a 128×128 square).</summary>
public static class ImageFiles
{
    /// <summary>A file reduced to <paramref name="max"/> pixels on the longer side, as PNG in a data address (stored in settings).</summary>
    public static async Task<string> ToDataUrlAsync(string path, int max) =>
        "data:image/png;base64," + Convert.ToBase64String(await EncodeAsync(path, max, square: false));

    /// <summary>A square from the middle of a picture, <paramref name="size"/>×<paramref name="size"/>, PNG, into a file.</summary>
    public static async Task SaveSquareAsync(string path, string target, int size)
    {
        var png = await EncodeAsync(path, size, square: true);
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        await File.WriteAllBytesAsync(target, png);
    }

    private static async Task<byte[]> EncodeAsync(string path, int max, bool square)
    {
        var file = await StorageFile.GetFileFromPathAsync(path);
        using var stream = await file.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(stream);
        double w = decoder.PixelWidth, h = decoder.PixelHeight;
        double cropW = w, cropH = h, cropX = 0, cropY = 0;
        if (square)
        {
            var side = Math.Min(w, h);
            cropW = cropH = side;
            cropX = (w - side) / 2;
            cropY = (h - side) / 2;
        }
        var scale = square ? (double)max / cropW : Math.Min(1.0, (double)max / Math.Max(cropW, cropH));
        var scaledW = (uint)Math.Max(1, Math.Round(w * scale));
        var scaledH = (uint)Math.Max(1, Math.Round(h * scale));
        var outW = (uint)Math.Min(scaledW, Math.Max(1, Math.Round(cropW * scale)));
        var outH = (uint)Math.Min(scaledH, Math.Max(1, Math.Round(cropH * scale)));
        var transform = new BitmapTransform
        {
            ScaledWidth = scaledW, ScaledHeight = scaledH, InterpolationMode = BitmapInterpolationMode.Fant,
            Bounds = new BitmapBounds
            {
                X = (uint)Math.Min(Math.Round(cropX * scale), scaledW - outW),
                Y = (uint)Math.Min(Math.Round(cropY * scale), scaledH - outH),
                Width = outW, Height = outH,
            },
        };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
            ExifOrientationMode.RespectExifOrientation, ColorManagementMode.DoNotColorManage);
        using var memory = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, memory);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, outW, outH, 96, 96, pixels.DetachPixelData());
        await encoder.FlushAsync();
        memory.Seek(0);
        var bytes = new byte[memory.Size];
        await memory.ReadAsync(bytes.AsBuffer(), (uint)memory.Size, InputStreamOptions.None);
        return bytes;
    }
}
