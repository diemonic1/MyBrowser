namespace MyBrowser.Next;

/// <summary>
/// Окна других программ, появившиеся, пока открыт попап приложения (редактор снимка ShareX и т. п.). Попап — «поверх всех»,
/// и такое окно открывалось бы под ним. Пока оно активно, попап стоит сразу под ним: без признака «поверх всех», но выше
/// остальных окон. Активным стало что-то другое — попап снова поверх всех. Чужие окна программа не трогает.
/// Окна, которые уже были на экране при открытии попапа, сюда не относятся: щелчок по ним закрывает попап, как обычно.
/// </summary>
public sealed class PopupGuests : IDisposable
{
    private readonly nint _popup;
    private readonly Action<nint> _lower;
    private readonly Action _raise;
    private readonly Native.ForegroundWatcher _watcher;
    private HashSet<nint> _before = [];
    private readonly HashSet<uint> _programs = [];
    private bool _active, _lowered;

    /// <param name="lower">Поставить попап сразу под это окно.</param>
    /// <param name="raise">Вернуть попап поверх всех.</param>
    public PopupGuests(nint popup, Action<nint> lower, Action raise)
    {
        _popup = popup;
        _lower = lower;
        _raise = raise;
        _watcher = new Native.ForegroundWatcher(OnForeground);
    }

    /// <summary>Попап открывается: запоминаются окна, которые уже на экране.</summary>
    public void Start()
    {
        _before = Native.VisibleWindows();
        _programs.Clear();
        _active = true;
        _lowered = false;
    }

    /// <summary>Попап закрывается. true — он стоял под чужим окном (сам он поднимется при следующем открытии).</summary>
    public bool Stop()
    {
        var lowered = _lowered;
        _active = _lowered = false;
        return lowered;
    }

    /// <summary>Окно программы, открывшейся поверх попапа (само окно, его меню и диалоги): щелчок по нему — не «мимо».</summary>
    public bool Contains(nint root) =>
        _active && root != 0 && !_before.Contains(root) && _programs.Contains(Native.ProcessId(root));

    private void OnForeground()
    {
        if (!_active) return;
        var window = Native.GetForegroundWindow();
        if (window == 0) return; // фокус переходит между окнами
        if (IsGuest(window))
        {
            _programs.Add(Native.ProcessId(window));
            _lowered = true;
            _lower(window);
        }
        else if (_lowered)
        {
            _lowered = false;
            _raise();
        }
    }

    private bool IsGuest(nint window)
    {
        if (_before.Contains(window) || !Native.IsWindowVisible(window)) return false;
        if (Native.ProcessId(window) == Environment.ProcessId || Native.BelongsTo(window, _popup)) return false;
        // Части самой Windows: рабочий стол, панель задач, «Пуск», Alt+Tab.
        if (Native.ClassName(window) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow" or "ForegroundStaging") return false;
        return Native.ProcessName(window) != "msedgewebview2"; // окна движка страниц
    }

    public void Dispose() => _watcher.Dispose();
}
