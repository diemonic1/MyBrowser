using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyBrowser.UnitTests;

/// <summary>"Ask Google Lens": the selected area, its shot, links of the answer and the panel on the right.</summary>
public class AreaShotTests
{
    [Theory]
    [InlineData(100, 50, 300, 250)]
    [InlineData(300, 250, 100, 50)]
    [InlineData(300, 50, 100, 250)]
    public void Area_is_the_same_whichever_corner_it_starts_from(double x0, double y0, double x1, double y1) =>
        Assert.Equal(new PageArea(0.1, 0.1, 0.2, 0.4), PageArea.Between(x0, y0, x1, y1, 1000, 500));

    [Fact]
    public void Area_does_not_leave_the_page() =>
        Assert.Equal(new PageArea(0, 0, 1, 1), PageArea.Between(-50, -10, 5000, 900, 1000, 500));

    [Theory]
    [InlineData(100, 100, 100, 100)] // a click
    [InlineData(100, 100, 400, 105)] // a slip along one side
    [InlineData(1200, 100, 1500, 300)] // wholly outside the page
    public void Too_small_is_not_an_area(double x0, double y0, double x1, double y1) => Assert.Null(PageArea.Between(x0, y0, x1, y1, 1000, 500));

    [Fact]
    public void Page_without_a_size_has_no_area() => Assert.Null(PageArea.Between(0, 0, 100, 100, 0, 0));

    [Fact]
    public void Pixels_follow_the_screen_scale()
    {
        var area = PageArea.Between(100, 50, 300, 250, 1000, 500)!.Value;
        Assert.Equal((100, 50, 200, 200), area.Pixels(1000, 500));
        Assert.Equal((150, 75, 300, 300), area.Pixels(1500, 750));
    }

    [Fact]
    public void Pixels_are_never_empty_or_outside()
    {
        Assert.Equal((99, 99, 1, 1), new PageArea(1, 1, 0, 0).Pixels(100, 100));
        Assert.Equal((0, 0, 1, 1), new PageArea(0, 0, 0.001, 0.001).Pixels(100, 100));
    }

    [Fact]
    public async Task Shot_holds_exactly_the_selected_part()
    {
        // The left half is red, the right one is blue: the area is taken from the right.
        var (png, width, height) = await AreaShot.CropAsync(await HalvesAsync(400, 200), new PageArea(0.5, 0.25, 0.5, 0.5));
        Assert.Equal((200, 100), (width, height));
        var (w, h, pixels) = await PixelsAsync(png);
        Assert.Equal((200, 100), (w, h));
        for (var i = 0; i < pixels.Length; i += 4) Assert.True(pixels[i] == 255 && pixels[i + 2] == 0, $"pixel {i / 4} is not blue");
    }

    [Fact]
    public async Task Large_shot_is_scaled_down_with_its_proportions()
    {
        var (png, width, height) = await AreaShot.CropAsync(await HalvesAsync(800, 400), new PageArea(0, 0, 1, 0.5), maxSide: 200);
        Assert.Equal((200, 50), (width, height));
        var (w, h, _) = await PixelsAsync(png);
        Assert.Equal((200, 50), (w, h));
    }

    [Fact]
    public async Task Visible_part_of_the_page_is_shot_without_clip()
    {
        var shot = await HalvesAsync(400, 200);
        var calls = new List<(string Method, string Json)>();
        var (_, width, height) = await AreaShot.TakeAsync((method, json) =>
        {
            calls.Add((method, json));
            return Task.FromResult(JsonSerializer.Serialize(new { data = Convert.ToBase64String(shot) }));
        }, new PageArea(0, 0, 0.5, 0.5));
        Assert.Equal((200, 100), (width, height));
        var (called, parameters) = Assert.Single(calls);
        Assert.Equal("Page.captureScreenshot", called);
        Assert.DoesNotContain("clip", parameters); // it makes the page jump
    }

    [Theory]
    [InlineData("https://www.google.com/search?vsrid=1", "https://example.com/a", true)]
    [InlineData("https://www.google.com.tr/search?vsrid=1", "https://notgoogle.com/", true)]
    [InlineData("https://www.google.com/search?vsrid=1", "https://google.com.example.org/", true)]
    [InlineData("https://www.google.com/search?vsrid=1", "https://www.google.com/search?q=2", false)]
    [InlineData("https://www.google.com/search?vsrid=1", "https://lens.google.com/v3/upload", false)] // the next picture
    [InlineData("https://www.google.com/search?vsrid=1", "https://translate.google.de/", false)]
    [InlineData("https://www.google.com/search?vsrid=1", "https://accounts.google.com/signin", false)]
    [InlineData("https://www.google.com/search?vsrid=1", "https://accounts.youtube.com/accounts/SetSID", false)] // the end of a sign-in
    [InlineData("https://accounts.google.com/signin", "https://login.example.com/saml", false)] // a work account
    [InlineData("https://login.example.com/saml", "https://login.example.com/code", false)]
    [InlineData("https://www.google.com/search?vsrid=1", "about:blank", false)]
    [InlineData("about:blank", "https://lens.google.com/v3/upload", false)]
    [InlineData(null, null, false)]
    public void Found_sites_leave_the_Lens_panel_and_a_sign_in_stays(string? from, string? to, bool leaves) => Assert.Equal(leaves, ImageSearch.LeavesLens(from, to));

    [Theory]
    [InlineData(400, 1600, 400)]
    [InlineData(100, 1600, SidePanelLayout.MinWidth)]
    [InlineData(5000, 1600, 1600 - SidePanelLayout.MinPageWidth - SidePanelLayout.Gap)]
    [InlineData(400, 300, SidePanelLayout.MinWidth)] // a tiny window
    [InlineData(double.NaN, 1600, SidePanelLayout.MinWidth)]
    public void Side_panel_leaves_room_for_the_page(double wanted, double area, double expected) => Assert.Equal(expected, SidePanelLayout.Width(wanted, area));

    [Fact]
    public void Page_gives_up_the_panel_and_the_gap() => Assert.Equal(400 + SidePanelLayout.Gap, SidePanelLayout.Taken(400));

    [Theory]
    [InlineData("\"rgb(31, 33, 37)\"", 31, 33, 37, false)]
    [InlineData("\"rgb(255, 255, 255)\"", 255, 255, 255, true)]
    public void Panel_takes_the_page_color(string answer, byte r, byte g, byte b, bool light)
    {
        Assert.Equal((r, g, b), PageBackground.Parse(answer));
        Assert.Equal(light, PageBackground.IsLight((r, g, b)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("\"\"")]
    [InlineData("\"rgba(0, 0, 0, 0.5)\"")]
    [InlineData("\"rgb(300, 0, 0)\"")]
    public void Without_a_solid_color_the_panel_keeps_its_own(string? answer) => Assert.Null(PageBackground.Parse(answer));

    private static async Task<byte[]> HalvesAsync(int width, int height)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < width * height; i++)
        {
            pixels[i * 4 + (i % width < width / 2 ? 2 : 0)] = 255; // BGRA
            pixels[i * 4 + 3] = 255;
        }
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, (uint)width, (uint)height, 96, 96, pixels);
        await encoder.FlushAsync();
        stream.Seek(0);
        var png = new byte[stream.Size];
        await stream.ReadAsync(png.AsBuffer(), (uint)png.Length, InputStreamOptions.None);
        return png;
    }

    private static async Task<(int Width, int Height, byte[] Pixels)> PixelsAsync(byte[] png)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(png.AsBuffer());
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return ((int)decoder.PixelWidth, (int)decoder.PixelHeight, data.DetachPixelData());
    }
}
