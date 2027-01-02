namespace MyBrowser;

/// <summary>What to do with a page nobody looks at.</summary>
public enum TabRest { Awake, Sleep, Unload }

/// <summary>
/// When a hidden page falls asleep and when it is unloaded in the power saving mode. Falling asleep: its scripts stop, the page stays in memory and
/// opens at once. Unloading: only the address stays, the page loads again when opened. Only rules; the work itself is in MainWindow.Sleep.cs.
/// </summary>
public static class TabSleep
{
    /// <summary>Long enough to go to a neighboring tab and come back.</summary>
    public static readonly TimeSpan SleepAfter = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan UnloadAfter = TimeSpan.FromMinutes(30);
    /// <summary>The computer is short of memory: as soon as the page has fallen asleep.</summary>
    public static readonly TimeSpan UnloadWhenShort = TimeSpan.FromMinutes(6);
    /// <summary>Percent of the memory in use from which it is short.</summary>
    public const int ShortMemoryLoad = 88;

    /// <param name="hidden">How long the page has not been on screen.</param>
    /// <param name="busy">It plays, loads, may notify, is in the exceptions…: must not be touched.</param>
    /// <param name="asleep">The engine has agreed to put it to sleep: it refuses for calls, recording and the like, and such a page is not unloaded either.</param>
    /// <param name="losesWork">Unloading would lose something: typed text, the link with the page that opened it…</param>
    /// <param name="memoryLoad">Percent of the computer's memory in use.</param>
    public static TabRest Decide(TimeSpan hidden, bool busy, bool asleep, bool losesWork, int memoryLoad)
    {
        if (busy || hidden < SleepAfter) return TabRest.Awake;
        var unload = hidden >= (memoryLoad >= ShortMemoryLoad ? UnloadWhenShort : UnloadAfter);
        return asleep && !losesWork && unload ? TabRest.Unload : TabRest.Sleep;
    }
}
