namespace MyBrowser.Next;

/// <summary>
/// ВРЕМЕННО: замер тормозов при перетаскивании файлов над страницами (debug-input.log, строки «DRAG»).
/// Показывает, занят ли поток интерфейса (UI stall) и как часто страница получает события перетаскивания.
/// Убрать, когда причина найдена.
/// </summary>
public static class DragTrace
{
    private static Microsoft.UI.Dispatching.DispatcherQueue? _ui;
    private static long _lastEvent;
    private static int _events;

    /// <summary>Запускает сторожа потока интерфейса (зовётся из потока интерфейса).</summary>
    public static void Start()
    {
        if (_ui != null) return;
        _ui = Microsoft.UI.Dispatching.DispatcherQueue.GetForCurrentThread();
        new Thread(Watch) { IsBackground = true, Name = "drag-trace" }.Start();
    }

    private static void Watch()
    {
        var wasDragging = false;
        while (true)
        {
            Thread.Sleep(50);
            var dragging = Native.DragInProgress() || Environment.TickCount64 - _lastEvent < 1000;
            if (dragging != wasDragging) DebugLog.Write($"DRAG {(dragging ? "started" : "ended")} events={_events}");
            wasDragging = dragging;
            if (!dragging || _ui == null) continue;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            using var done = new ManualResetEventSlim();
            if (!_ui.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.High, () => done.Set())) continue;
            if (!done.Wait(15000)) DebugLog.Write("DRAG UI stall >15000ms");
            else if (sw.ElapsedMilliseconds > 80) DebugLog.Write($"DRAG UI stall {sw.ElapsedMilliseconds}ms");
        }
    }

    /// <summary>Страница передала событие перетаскивания движку: сколько это заняло.</summary>
    public static void Forward(string kind, long ms, string where)
    {
        _lastEvent = Environment.TickCount64;
        _events++;
        if (kind != "over" || ms > 20 || _events % 20 == 0) DebugLog.Write($"DRAG page {kind} {ms}ms n={_events} at {where}");
    }

    /// <summary>Долгий такт опроса мыши во время перетаскивания.</summary>
    public static void Tick(long ms)
    {
        if (ms > 15) DebugLog.Write($"DRAG edge tick {ms}ms");
    }
}
