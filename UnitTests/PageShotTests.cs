namespace MyBrowser.UnitTests;

/// <summary>Scrolling screenshot: file name and splitting the page into pieces.</summary>
public class PageShotTests
{
    [Fact]
    public void File_name_by_the_capture_date() =>
        Assert.Equal("05.12.2026 - 03h21m09s.png", new PageShot([], 1, 1, new DateTime(2026, 12, 5, 3, 21, 9), false).FileName);

    [Fact]
    public void Short_page_in_one_piece()
    {
        var plan = ShotPlan.Of(1400, 900, 1.5);
        Assert.Equal((0d, 900d), Assert.Single(plan.Tiles));
        Assert.Equal(1, plan.Scale);
        Assert.False(plan.Cut);
    }

    [Theory]
    [InlineData(1400, 20955, 1)]
    [InlineData(1900, 30000, 1.5)]
    [InlineData(3840, 49000, 2)]
    [InlineData(1400, 400000, 1.25)]
    public void Pieces_cover_the_page_without_gaps_and_within_bounds(double width, double height, double ratio)
    {
        var plan = ShotPlan.Of(width, height, ratio);
        double y = 0;
        foreach (var (top, h) in plan.Tiles)
        {
            Assert.Equal(y, top, 3);
            Assert.InRange(h * ratio * plan.Scale, 0, PageShooter.TilePixels + 0.01);
            y += h;
        }
        Assert.Equal(Math.Min(height, PageShooter.MaxPageHeight), y, 3);
        Assert.Equal(height > PageShooter.MaxPageHeight, plan.Cut);
        Assert.InRange(y * ratio * plan.Scale, 0, PageShooter.MaxImageHeight + 1);
        Assert.InRange(plan.Width * y * Math.Pow(ratio * plan.Scale, 2), 0, PageShooter.MaxPixels * 1.001);
    }
}
