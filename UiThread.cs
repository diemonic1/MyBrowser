using Microsoft.UI.Dispatching;

namespace MyBrowser.Next;

/// <summary>Posting an action to the UI thread from background tasks (remembers the queue of the thread where Init was called).</summary>
public static class UiThread
{
    private static DispatcherQueue? _queue;

    public static void Init() => _queue = DispatcherQueue.GetForCurrentThread();

    public static void Post(Action action)
    {
        if (_queue == null) { action(); return; }
        _queue.TryEnqueue(() => action());
    }
}
