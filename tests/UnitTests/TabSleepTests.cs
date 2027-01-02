namespace MyBrowser.UnitTests;

public class TabSleepTests
{
    private static TabRest After(double minutes, bool busy = false, bool asleep = false, bool losesWork = false, int memory = 50) =>
        TabSleep.Decide(TimeSpan.FromMinutes(minutes), busy, asleep, losesWork, memory);

    [Fact]
    public void Tab_left_recently_stays_awake() => Assert.Equal(TabRest.Awake, After(4.9));

    [Fact]
    public void Forgotten_tab_sleeps_and_is_unloaded_later()
    {
        Assert.Equal(TabRest.Sleep, After(5));
        Assert.Equal(TabRest.Sleep, After(29, asleep: true));
        Assert.Equal(TabRest.Unload, After(30, asleep: true));
    }

    [Fact]
    public void Busy_tab_is_never_touched() => Assert.Equal(TabRest.Awake, After(600, busy: true, asleep: true, memory: 99));

    [Fact]
    public void Tab_the_engine_did_not_put_to_sleep_is_not_unloaded() => Assert.Equal(TabRest.Sleep, After(600, memory: 99));

    [Fact]
    public void Typed_text_keeps_the_tab_in_memory() => Assert.Equal(TabRest.Sleep, After(600, asleep: true, losesWork: true, memory: 99));

    [Fact]
    public void Short_memory_unloads_sooner()
    {
        Assert.Equal(TabRest.Sleep, After(5, asleep: true, memory: 95));
        Assert.Equal(TabRest.Unload, After(6, asleep: true, memory: 95));
    }
}
