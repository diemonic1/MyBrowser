namespace MyBrowser.UnitTests;

/// <summary>A page that answered later than it was expected: whether to open it or not any more (<see cref="LatePage"/>).</summary>
public class LatePageTests
{
    private readonly TaskCompletionSource _connected = new(), _gone = new();
    private bool _needed = true;
    private int _asked;

    private Task<bool> Wait() => LatePage.ArrivedAsync(_connected.Task, _gone.Task, () => { _asked++; return _needed; });

    [Fact]
    public async Task Answered_and_needed_one_is_opened_once()
    {
        var wait = Wait();
        Assert.False(wait.IsCompleted);
        _connected.SetResult();
        Assert.True(await wait);
        _gone.SetResult(); // closed only afterwards
        Assert.Equal(1, _asked);
    }

    [Fact]
    public async Task Answered_before_anyone_started_waiting_for_it()
    {
        _connected.SetResult();
        Assert.True(await Wait());
    }

    [Fact]
    public async Task Closed_one_is_not_waited_for_and_not_asked_about()
    {
        var wait = Wait();
        _gone.SetResult();
        Assert.False(await wait);
        _connected.SetResult(); // the engine answered a closed page
        Assert.Equal(0, _asked);
    }

    [Fact]
    public async Task Closed_at_the_very_moment_it_answered()
    {
        _gone.SetResult();
        _connected.SetResult();
        Assert.False(await Wait());
        Assert.Equal(0, _asked);
    }

    [Fact]
    public async Task Became_unneeded_while_waiting()
    {
        var wait = Wait();
        _needed = false;
        _connected.SetResult();
        Assert.False(await wait);
    }
}
