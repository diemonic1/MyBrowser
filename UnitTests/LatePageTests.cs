namespace MyBrowser.UnitTests;

/// <summary>Страница, ответившая позже, чем её ждали: открывать её или уже не надо (<see cref="LatePage"/>).</summary>
public class LatePageTests
{
    private readonly TaskCompletionSource _connected = new(), _gone = new();
    private bool _needed = true;
    private int _asked;

    private Task<bool> Wait() => LatePage.ArrivedAsync(_connected.Task, _gone.Task, () => { _asked++; return _needed; });

    [Fact]
    public async Task Ответила_и_нужна_открывается_один_раз()
    {
        var wait = Wait();
        Assert.False(wait.IsCompleted);
        _connected.SetResult();
        Assert.True(await wait);
        _gone.SetResult(); // закрыли уже потом
        Assert.Equal(1, _asked);
    }

    [Fact]
    public async Task Успела_ответить_до_того_как_её_начали_ждать()
    {
        _connected.SetResult();
        Assert.True(await Wait());
    }

    [Fact]
    public async Task Закрытую_не_ждут_и_о_ней_не_спрашивают()
    {
        var wait = Wait();
        _gone.SetResult();
        Assert.False(await wait);
        _connected.SetResult(); // движок ответил закрытой странице
        Assert.Equal(0, _asked);
    }

    [Fact]
    public async Task Закрыли_в_тот_же_миг_когда_ответила()
    {
        _gone.SetResult();
        _connected.SetResult();
        Assert.False(await Wait());
        Assert.Equal(0, _asked);
    }

    [Fact]
    public async Task Пока_ждали_стала_не_нужна()
    {
        var wait = Wait();
        _needed = false;
        _connected.SetResult();
        Assert.False(await wait);
    }
}
