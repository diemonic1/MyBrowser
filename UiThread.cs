using Microsoft.UI.Dispatching;

namespace MyBrowser.Next;

/// <summary>Отправка действия в поток интерфейса из фоновых задач (запоминает очередь потока, где позвали Init).</summary>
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
