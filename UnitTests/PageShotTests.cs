namespace MyBrowser.UnitTests;

/// <summary>Скриншот с прокруткой: имя файла и деление страницы на куски.</summary>
public class PageShotTests
{
    [Fact]
    public void Имя_файла_по_дате_съёмки() =>
        Assert.Equal("05.12.2026 - 03h21m09s.png", new PageShot([], 1, 1, new DateTime(2026, 12, 5, 3, 21, 9), false).FileName);

    [Fact]
    public void Короткая_страница_одним_куском()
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
    public void Куски_покрывают_страницу_без_дыр_и_в_пределах(double width, double height, double ratio)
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
