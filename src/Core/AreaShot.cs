using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyBrowser;

/// <summary>A selected part of the visible page, in fractions of its size: does not depend on the screen scale or the page zoom.</summary>
public readonly record struct PageArea(double X, double Y, double Width, double Height)
{
    /// <summary>A smaller selection (in program pixels) is a click or a slip of the hand, not an area.</summary>
    public const double MinSide = 8;

    /// <summary>The area between two points of the page, in any direction; what is outside the page is cut off. Null: too small.</summary>
    public static PageArea? Between(double x0, double y0, double x1, double y1, double width, double height)
    {
        if (!(width > 0) || !(height > 0)) return null;
        double left = Math.Clamp(Math.Min(x0, x1), 0, width), right = Math.Clamp(Math.Max(x0, x1), 0, width);
        double top = Math.Clamp(Math.Min(y0, y1), 0, height), bottom = Math.Clamp(Math.Max(y0, y1), 0, height);
        if (right - left < MinSide || bottom - top < MinSide) return null;
        return new PageArea(left / width, top / height, (right - left) / width, (bottom - top) / height);
    }

    /// <summary>The same area in the pixels of a page shot, never empty and never outside it.</summary>
    public (int X, int Y, int Width, int Height) Pixels(int width, int height)
    {
        int left = Math.Clamp((int)Math.Round(X * width), 0, width - 1), top = Math.Clamp((int)Math.Round(Y * height), 0, height - 1);
        int right = Math.Clamp((int)Math.Round((X + Width) * width), left + 1, width), bottom = Math.Clamp((int)Math.Round((Y + Height) * height), top + 1, height);
        return (left, top, right - left, bottom - top);
    }
}

/// <summary>A shot of a selected area of the page for Google Lens (docs/ARCHITECTURE.md, item 86).</summary>
public static class AreaShot
{
    /// <summary>Lens looks at a reduced picture anyway, and a smaller one is sent faster.</summary>
    public const int MaxSide = 1600;

    private static readonly TimeSpan CallTimeout = TimeSpan.FromSeconds(10);

    /// <summary>Shoots what is visible now and cuts the area out. <paramref name="cdp"/> is a DevTools command: method, parameters → answer.</summary>
    public static async Task<(byte[] Png, int Width, int Height)> TakeAsync(Func<string, string, Task<string>> cdp, PageArea area)
    {
        // Without clip: with it the engine resizes the page for a moment (item 50).
        using var answer = JsonDocument.Parse(await cdp("Page.captureScreenshot", """{"format":"png"}""").WaitAsync(CallTimeout));
        return await CropAsync(answer.RootElement.GetProperty("data").GetBytesFromBase64(), area);
    }

    /// <summary>The area of a shot as PNG; a large one is scaled down to <paramref name="maxSide"/>.</summary>
    public static async Task<(byte[] Png, int Width, int Height)> CropAsync(byte[] shot, PageArea area, int maxSide = MaxSide)
    {
        using var source = new InMemoryRandomAccessStream();
        await source.WriteAsync(shot.AsBuffer());
        source.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(source);
        int fullWidth = (int)decoder.PixelWidth, fullHeight = (int)decoder.PixelHeight;
        var (_, _, w, h) = area.Pixels(fullWidth, fullHeight);
        var scale = Math.Min(1, (double)maxSide / Math.Max(w, h));
        if (scale < 1)
        {
            fullWidth = Math.Max(1, (int)Math.Round(fullWidth * scale));
            fullHeight = Math.Max(1, (int)Math.Round(fullHeight * scale));
        }
        // The decoder scales the whole picture first, then cuts: the bounds are in the scaled pixels.
        var (x, y, width, height) = area.Pixels(fullWidth, fullHeight);
        width = Math.Min(width, maxSide); // rounding may add a pixel
        height = Math.Min(height, maxSide);
        var transform = new BitmapTransform
        {
            ScaledWidth = (uint)fullWidth, ScaledHeight = (uint)fullHeight, InterpolationMode = BitmapInterpolationMode.Fant,
            Bounds = new BitmapBounds { X = (uint)x, Y = (uint)y, Width = (uint)width, Height = (uint)height },
        };
        var pixels = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, transform,
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        using var output = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels.DetachPixelData());
        await encoder.FlushAsync();
        output.Seek(0);
        var png = new byte[output.Size];
        await output.ReadAsync(png.AsBuffer(), (uint)png.Length, InputStreamOptions.None);
        return (png, width, height);
    }
}
