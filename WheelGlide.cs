using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace MyBrowser.Next;

/// <summary>
/// Smooth wheel scrolling (settings, "Scrolling" section, docs/ARCHITECTURE.md, item 55). The wheel notch does not reach the engine:
/// instead the program sends small steps of the same wheel on every screen frame. Most of a notch goes at once,
/// the rest into deceleration. The steps pass through the engine's own smoothing, which removes the jitter.
/// <para>Page scripts do not delay scrolling. Where the page takes the wheel for itself (maps, editors), notches go as usual.</para>
/// </summary>
internal sealed class WheelGlide
{
    private const string Message = "mb:wheel:";

    // Whether the page took the wheel is seen only after its handlers. Places are remembered: over them the program knows the answer before a notch.
    internal const string Script = """
        (function () {
          if (window.__mbWheelOn) return;
          window.__mbWheelOn = 1;
          var last = '', known = new WeakMap(), wv = window.chrome && window.chrome.webview;
          if (!wv) return;
          function tell(s) { if (s !== last) { last = s; wv.postMessage('mb:wheel:' + s); } }
          window.addEventListener('wheel', function (e) {
            if (!e.isTrusted || e.ctrlKey) return;
            var t = e.composedPath()[0];
            setTimeout(function () {
              var s = e.defaultPrevented ? 'own' : 'free'; // a non-cancelable event: the page does not take it
              if (t && typeof t === 'object') known.set(t, s);
              tell(s);
            }, 0);
          }, { capture: true, passive: true });
          window.addEventListener('mouseover', function (e) {
            if (!e.relatedTarget) last = '';
            var p = e.composedPath();
            for (var i = 0; i < p.length; i++) { var s = known.get(p[i]); if (s) { tell(s); return; } }
          }, { capture: true, passive: true });
        })();
        """;

    private readonly WebView2 _view;
    private readonly object _gate = new();
    /// <summary>Notch remainders: how many wheel units are left to give and how much time passed.</summary>
    private readonly List<(double Units, double Length, double Time)> _rest = [];
    /// <summary>Own steps not yet returned to us as events: they arrive in order but may merge with each other and with a real notch.</summary>
    private readonly List<(int Units, long At)> _sent = [];
    /// <summary>Notches during the last <see cref="SpinMs"/>: they show that the wheel was spun.</summary>
    private readonly List<(int Count, long At)> _recent = [];
    /// <summary>A spun wheel (no detents): 6 notches in 0.2 s, that is 30 per second. A finger with detents cannot sustain that.</summary>
    private const int SpinMs = 200, SpinNotches = 6;
    private bool _running, _pageOwns, _spin;
    private double _ready, _boost = 1;
    private int _direction;
    private long _lastNotch;
    private VirtualKeyModifiers _keys;

    public WheelGlide(WebView2 view)
    {
        _view = view;
        view.PointerWheelChanged += (_, e) => OnWheel(e); // before the engine's handlers: they subscribe at attach
        view.PointerExited += (_, _) => Stop(); // the remainder must not go to a neighboring window
        view.Unloaded += (_, _) => Stop();
    }

    public void Attach(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(Script);
        cw.WebMessageReceived += (_, e) => OnMessage(e);
        cw.ContentLoading += (_, _) => { _pageOwns = false; Stop(); };
        var frames = new HashSet<CoreWebView2Frame>(); // keep references: otherwise the GC removes the frame with its handler
        cw.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            frames.Add(frame);
            frame.Destroyed += (_, _) => frames.Remove(frame);
            frame.WebMessageReceived += (_, m) => OnMessage(m);
        };
    }

    private void OnMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? m = null;
        try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
        if (m == null || !m.StartsWith(Message, StringComparison.Ordinal)) return;
        _pageOwns = m.EndsWith("own", StringComparison.Ordinal);
        if (_pageOwns) Stop();
    }

    private void OnWheel(PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_view).Properties;
        if (p.IsHorizontalMouseWheel) return;
        var notches = Split(p.MouseWheelDelta, out var own);
        if (notches == 0) return; // own step, touchpad or smooth-step wheel: the engine handles it
        var s = Session.Ui;
        var keys = e.KeyModifiers;
        var allowed = keys == VirtualKeyModifiers.None || (keys == VirtualKeyModifiers.Shift && s.WheelGlideHorizontal);
        if (!s.WheelGlide || !allowed || _pageOwns || Excluded(s.WheelGlideExcept, _view.CoreWebView2?.Source))
        {
            Stop();
            return;
        }
        e.Handled = true; // does not reach the engine
        lock (_gate)
        {
            if (keys != _keys) Clear();
            _keys = keys;
            _ready += own; // an own step came with the real notch: give it back
            Add(notches, s);
            if (_running) return;
            _running = true;
        }
        new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Scrolling" }.Start();
    }

    private void Add(double units, UiSettings s)
    {
        var now = Environment.TickCount64;
        var gap = now - _lastNotch;
        var direction = Math.Sign(units);
        if (direction != _direction) { Clear(); _recent.Clear(); _boost = 1; }
        else if (gap < 90) _boost += 0.25;
        else _boost = gap < 200 ? _boost - 0.3 : 1;
        _boost = Math.Clamp(_boost, 1, Math.Clamp(s.WheelGlideAccel, 1, 5));
        _direction = direction;
        _lastNotch = now;
        _recent.RemoveAll(n => now - n.At > SpinMs);
        _recent.Add(((int)Math.Abs(units) / 120, now));
        _spin = _recent.Sum(n => n.Count) >= SpinNotches;
        units *= Math.Clamp(s.WheelGlideStep, 0.3, 5) * _boost;
        if (_spin)
        {
            // Very fast spinning: no own deceleration, everything to the engine at once; the page follows the wheel and stops with it.
            foreach (var r in _rest) _ready += r.Units * (1 - Path(r.Time / r.Length));
            _rest.Clear();
            _ready += units;
            return;
        }
        var length = Math.Clamp(s.WheelGlideMs, 30, 400);
        var first = FirstPart(length);
        _ready += units * first;
        _rest.Add((units * (1 - first), length, 0));
    }

    /// <summary>Share of a notch that goes at once. Chosen by eye with the user: 100 ms is 0.73; the softer, the smaller.</summary>
    internal static double FirstPart(double ms)
    {
        ReadOnlySpan<(double Ms, double Part)> points = [(30, 0.9), (70, 0.8), (100, 0.73), (135, 0.65), (200, 0.5), (250, 0.42), (400, 0.25)];
        for (var i = 1; i < points.Length; i++)
            if (ms <= points[i].Ms)
            {
                var (a, b) = (points[i - 1], points[i]);
                return a.Part + (b.Part - a.Part) * Math.Max(0, ms - a.Ms) / (b.Ms - a.Ms);
            }
        return points[^1].Part;
    }

    internal static bool Excluded(string? sites, string? url)
    {
        if (string.IsNullOrWhiteSpace(sites) || !Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        foreach (var site in sites.Split([',', ' ', ';'], StringSplitOptions.RemoveEmptyEntries))
            if (uri.Host.Equals(site, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + site, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void Stop() { lock (_gate) Clear(); }

    private void Clear() { _rest.Clear(); _ready = 0; }

    // ───────────────────────────── steps per frame ─────────────────────────────

    private void Run()
    {
        var period = 1000.0 / 60;
        var first = true;
        var last = Stopwatch.GetTimestamp();
        try
        {
            while (true)
            {
                WaitFrame();
                var now = Stopwatch.GetTimestamp();
                var passed = (now - last) * 1000.0 / Stopwatch.Frequency;
                if (passed < 1) { Thread.Sleep(1); continue; }
                last = now;
                // Time is counted in whole frames, not by thread wakeups: those are uneven and the steps would come out ragged.
                if (passed is > 3 and < 20) { period = first ? passed : period + (passed - period) * 0.05; first = false; }
                var step = Math.Min(40, Math.Max(1, Math.Round(passed / period)) * period);
                int units;
                lock (_gate)
                {
                    if (KeysNow() != _keys) Clear(); // Ctrl pressed mid-scroll: the remainder would become zoom
                    for (var i = _rest.Count - 1; i >= 0; i--)
                    {
                        var (total, length, time) = _rest[i];
                        var next = Math.Min(length, time + step);
                        _ready += total * (Path(next / length) - Path(time / length));
                        if (next >= length) _rest.RemoveAt(i); else _rest[i] = (total, length, next);
                    }
                    // An ordinary notch is spread over several frames. But the queue must not pile up, or the page lags behind the wheel
                    // and keeps going after it has stopped.
                    var cap = _spin ? 20_000 : Math.Clamp(Math.Max(6 * step, Math.Abs(_ready) / 4), 37, 113);
                    units = Recognizable((int)Math.Clamp(Math.Round(_ready), -cap, cap));
                    _ready -= units;
                    if (units != 0) _sent.Add((units, Environment.TickCount64));
                    else if (_rest.Count == 0) { _ready = 0; _running = false; return; }
                }
                if (units != 0) Send(units);
            }
        }
        catch (Exception ex)
        {
            lock (_gate) { Clear(); _running = false; }
            Journal.Log(ex);
        }
    }

    /// <summary>Deceleration path: speed falls evenly to zero, without a long one-pixel tail.</summary>
    private static double Path(double t) => t * (2 - t);

    /// <summary>
    /// A step not confusable with a real notch (those are multiples of 120): for large ones the remainder mod 120 is from 1 to 37, so even three
    /// merged in a row do not make a multiple. What was cut off goes with the next frame.
    /// </summary>
    private static int Recognizable(int units)
    {
        var size = Math.Abs(units);
        if (size < 120) return units;
        var left = size % 120;
        if (left == 0) size -= 83;
        else if (left > 37) size -= left - 37;
        return Math.Sign(units) * size;
    }

    /// <summary>
    /// How many real wheel notches the event holds (0: none), the rest (<paramref name="own"/>) is own steps.
    /// Doubtful ones count as own: the engine just scrolls them as is. The reverse is not allowed: own steps taken for notches would spin scrolling forever.
    /// </summary>
    private int Split(int delta, out int own)
    {
        own = 0;
        lock (_gate)
        {
            var now = Environment.TickCount64;
            _sent.RemoveAll(s => now - s.At > 300);
            int sum = 0, size = Math.Abs(delta), waiting = 0;
            var large = false;
            for (var i = 0; i < _sent.Count; i++)
            {
                sum += _sent[i].Units;
                if (sum == delta) { _sent.RemoveRange(0, i + 1); return 0; }
                waiting += Math.Abs(_sent[i].Units);
                large |= Math.Abs(_sent[i].Units) >= 120;
            }
            if (delta % 120 == 0) return size <= 120 * 30 ? delta : 0;
            if (_sent.Count == 0) return 0;
            for (var left = size; _sent.Count > 0 && left > 0; _sent.RemoveAt(0)) left -= Math.Abs(_sent[0].Units);
            if (size < 120 || size <= waiting || large) return 0;
            // A small own step merged with a real notch (the page hiccuped).
            own = delta % 120;
            return delta - own;
        }
    }

    // ───────────────────────────── Windows ─────────────────────────────

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput { public int Type; public int Pad; public int X, Y, Data, Flags, Time; public nint Extra; }

    [DllImport("user32.dll")] private static extern uint SendInput(uint count, [In] MouseInput[] input, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("dcomp.dll")] private static extern uint DCompositionWaitForCompositorClock(uint count, nint handles, uint ms);
    [DllImport("dwmapi.dll")] private static extern int DwmFlush();

    private static void Send(int units) => SendInput(1, [new MouseInput { Data = units, Flags = 0x0800 /* MOUSEEVENTF_WHEEL */ }], Marshal.SizeOf<MouseInput>());

    private static bool _noClock;

    /// <summary>Waits for the next screen frame. Windows 10 has no compositor clock; there DwmFlush waits for a frame (of the primary monitor).</summary>
    private static void WaitFrame()
    {
        if (!_noClock)
        {
            try { DCompositionWaitForCompositorClock(0, 0, 50); return; }
            catch (EntryPointNotFoundException) { _noClock = true; }
        }
        if (DwmFlush() != 0) Thread.Sleep(8);
    }

    private static VirtualKeyModifiers KeysNow()
    {
        var keys = VirtualKeyModifiers.None;
        if (GetAsyncKeyState(0x10) < 0) keys |= VirtualKeyModifiers.Shift;
        if (GetAsyncKeyState(0x11) < 0) keys |= VirtualKeyModifiers.Control;
        if (GetAsyncKeyState(0x12) < 0) keys |= VirtualKeyModifiers.Menu;
        if (GetAsyncKeyState(0x5B) < 0 || GetAsyncKeyState(0x5C) < 0) keys |= VirtualKeyModifiers.Windows;
        return keys;
    }
}
