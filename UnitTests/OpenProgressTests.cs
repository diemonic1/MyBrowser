namespace MyBrowser.UnitTests;

/// <summary>Progress of opening a profile and incognito: only completed steps, no jumping back.</summary>
public class OpenProgressTests
{
    [Fact]
    public void Normal_profile_step_by_step()
    {
        var p = new OpenProgress();
        Assert.Equal((0, "Подготавливаю профиль…"), (p.Value, p.Text));
        p.Done(OpenStage.Data);
        var data = p.Value;
        Assert.Equal("Запускаю браузерный движок…", p.Text);
        p.Done(OpenStage.Engine);
        Assert.InRange(p.Value, data + 0.1, 0.9);
        Assert.Equal("Открываю страницу…", p.Text);
        p.Done(OpenStage.Page);
        Assert.Equal(1, p.Value, 6);
    }

    [Theory]
    [InlineData(OpenStage.Engine, OpenStage.Extensions, "Запускаю расширения…")]
    [InlineData(OpenStage.Extensions, OpenStage.Engine, "Запускаю браузерный движок…")]
    public void Incognito_engine_and_extensions_get_ready_in_any_order(OpenStage first, OpenStage second, string between)
    {
        var p = new OpenProgress(incognito: true, extensions: true);
        Assert.Equal("Подготавливаю инкогнито…", p.Text);
        p.Done(OpenStage.Data);
        p.Done(first);
        Assert.Equal((0.5, between), (Math.Round(p.Value, 6), p.Text));
        p.Done(second);
        Assert.Equal((0.75, "Открываю страницу…"), (Math.Round(p.Value, 6), p.Text));
        p.Done(OpenStage.Page);
        Assert.Equal(1, p.Value, 6);
    }

    [Fact]
    public void Unpacking_moves_the_bar_by_files_and_it_does_not_go_back()
    {
        var unpack = new UnpackProgress();
        var p = new OpenProgress(unpack: unpack);
        Assert.Equal((0, "Открываю данные сайтов…"), (p.Value, p.Text));
        unpack.Start(100);
        unpack.Take(0);
        unpack.ReadTo(50);
        unpack.FileDone();
        var half = p.Value;
        Assert.InRange(half, 0.39, 0.41);
        unpack.Take(1000);
        Assert.True(p.Value >= half);
        unpack.Finish();
        Assert.Equal(0.8, p.Value, 6);
        p.Done(OpenStage.Data);
        Assert.Equal(0.8, p.Value, 6);
        p.Done(OpenStage.Engine);
        p.Done(OpenStage.Page);
        Assert.Equal(1, p.Value, 6);
    }
}
