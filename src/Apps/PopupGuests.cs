namespace MyBrowser.Next;

/// <summary>
/// Windows of other programs that appear while an app popup is open (ShareX screenshot editor and the like). The popup is topmost,
/// so such a window would open under it. While it is active, the popup sits right below it: not topmost, but above
/// the other windows. When something else becomes active, the popup is topmost again. Foreign windows are not touched.
/// Windows that were already on screen when the popup opened do not count: a click on them closes the popup as usual.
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

    /// <param name="lower">Put the popup right below this window.</param>
    /// <param name="raise">Make the popup topmost again.</param>
    public PopupGuests(nint popup, Action<nint> lower, Action raise)
    {
        _popup = popup;
        _lower = lower;
        _raise = raise;
        _watcher = new Native.ForegroundWatcher(OnForeground);
    }

    /// <summary>The popup is opening: windows already on screen are remembered.</summary>
    public void Start()
    {
        _before = Native.VisibleWindows();
        _programs.Clear();
        _active = true;
        _lowered = false;
    }

    /// <summary>The popup is closing. true: it sat below a foreign window (it rises by itself on the next opening).</summary>
    public bool Stop()
    {
        var lowered = _lowered;
        _active = _lowered = false;
        return lowered;
    }

    /// <summary>A window of the program that opened over the popup (the window, its menus and dialogs): a click on it is not a "miss".</summary>
    public bool Contains(nint root) =>
        _active && root != 0 && !_before.Contains(root) && _programs.Contains(Native.ProcessId(root));

    private void OnForeground()
    {
        if (!_active) return;
        var window = Native.GetForegroundWindow();
        if (window == 0) return; // focus is moving between windows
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
        // Parts of Windows itself: desktop, taskbar, Start, Alt+Tab.
        if (Native.ClassName(window) is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
            or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow" or "ForegroundStaging") return false;
        return Native.ProcessName(window) != "msedgewebview2"; // page engine windows
    }

    public void Dispose() => _watcher.Dispose();
}
