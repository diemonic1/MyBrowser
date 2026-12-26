namespace MyBrowser.UnitTests;

/// <summary>Ход открытия профиля и инкогнито: только сделанные шаги, без скачков назад.</summary>
public class OpenProgressTests
{
    [Fact]
    public void Обычный_профиль_по_шагам()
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
    public void Инкогнито_движок_и_расширения_готовы_в_любом_порядке(OpenStage first, OpenStage second, string between)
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
    public void Распаковка_двигает_полоску_по_файлам_и_назад_она_не_идёт()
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
