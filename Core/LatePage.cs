namespace MyBrowser;

/// <summary>A page that is no longer waited for: the engine may still answer later, when an error or emptiness is already in its place.</summary>
public static class LatePage
{
    /// <summary>
    /// Waits for a late page without limit. true: it connected and is still needed; false: it was closed earlier, or stopped being needed while we waited.
    /// The wait holds nothing: neither the engine folder nor the engine itself.
    /// </summary>
    /// <param name="stillNeeded">Asked once, when the page has connected; not asked about a closed one.</param>
    public static async Task<bool> ArrivedAsync(Task connected, Task gone, Func<bool> stillNeeded)
    {
        await Task.WhenAny(connected, gone);
        return connected.IsCompletedSuccessfully && !gone.IsCompleted && stillNeeded();
    }
}
