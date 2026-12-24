using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.System;

namespace MyBrowser.Next;

/// <summary>
/// Плавная прокрутка колесом (настройки — раздел «Прокрутка», docs/ARCHITECTURE.md, п. 55). Щелчок колеса до движка не доходит:
/// вместо него программа на каждый кадр экрана отправляет мелкие шаги того же колеса. Большая часть щелчка уходит сразу,
/// остаток — на торможение. Шаги проходят через собственную плавность движка — она и убирает дрожь.
/// <para>Скрипты страницы прокрутку не задерживают. Где страница забирает колесо себе (карты, редакторы), щелчки идут как обычно.</para>
/// </summary>
internal sealed class WheelGlide
{
    private const string Message = "mb:wheel:";

    // Забрала ли страница колесо, видно только после её обработчиков. Места запоминаются: над ними программа знает ответ ещё до щелчка.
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
              var s = e.defaultPrevented ? 'own' : 'free'; // неотменяемое событие — страница его не забирает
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
    /// <summary>Остатки щелчков: сколько единиц колеса ещё отдать и сколько прошло времени.</summary>
    private readonly List<(double Units, double Length, double Time)> _rest = [];
    /// <summary>Свои шаги, которые ещё не вернулись к нам событием: приходят по порядку, но могут склеиться между собой и с настоящим щелчком.</summary>
    private readonly List<(int Units, long At)> _sent = [];
    /// <summary>Щелчки за последние <see cref="SpinMs"/> — по ним видно, что колесо раскрутили.</summary>
    private readonly List<(int Count, long At)> _recent = [];
    /// <summary>Раскрученное колесо (без отсечек): 6 щелчков за 0,2 с, то есть 30 в секунду. Пальцем с отсечками столько подолгу не накрутить.</summary>
    private const int SpinMs = 200, SpinNotches = 6;
    private bool _running, _pageOwns, _spin;
    private double _ready, _boost = 1;
    private int _direction;
    private long _lastNotch;
    private VirtualKeyModifiers _keys;

    public WheelGlide(WebView2 view)
    {
        _view = view;
        view.PointerWheelChanged += (_, e) => OnWheel(e); // раньше обработчиков движка: они подписываются при подключении
        view.PointerExited += (_, _) => Stop(); // остаток не должен достаться соседнему окну
        view.Unloaded += (_, _) => Stop();
    }

    public void Attach(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(Script);
        cw.WebMessageReceived += (_, e) => OnMessage(e);
        cw.ContentLoading += (_, _) => { _pageOwns = false; Stop(); };
        var frames = new HashSet<CoreWebView2Frame>(); // держим ссылки: иначе сборщик мусора уберёт рамку вместе с обработчиком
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
        try { m = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
        if (m == null || !m.StartsWith(Message, StringComparison.Ordinal)) return;
        _pageOwns = m.EndsWith("own", StringComparison.Ordinal);
        if (_pageOwns) Stop();
    }

    private void OnWheel(PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(_view).Properties;
        if (p.IsHorizontalMouseWheel) return;
        var notches = Split(p.MouseWheelDelta, out var own);
        if (notches == 0) return; // свой шаг, тачпад или колесо с плавным шагом — это ведёт движок
        var s = Session.Ui;
        var keys = e.KeyModifiers;
        var allowed = keys == VirtualKeyModifiers.None || (keys == VirtualKeyModifiers.Shift && s.WheelGlideHorizontal);
        if (!s.WheelGlide || !allowed || _pageOwns || Excluded(s.WheelGlideExcept, _view.CoreWebView2?.Source))
        {
            Stop();
            return;
        }
        e.Handled = true; // до движка не доходит
        lock (_gate)
        {
            if (keys != _keys) Clear();
            _keys = keys;
            _ready += own; // вместе с настоящим щелчком пришёл и свой шаг — вернуть его
            Add(notches, s);
            if (_running) return;
            _running = true;
        }
        new Thread(Run) { IsBackground = true, Priority = ThreadPriority.AboveNormal, Name = "Прокрутка" }.Start();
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
            // Крутят очень быстро: без своего торможения, всё сразу движку — страница идёт за колесом и встаёт вместе с ним.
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

    /// <summary>Доля щелчка, которая уходит сразу. Подобрано на глаз вместе с пользователем: 100 мс — 0,73; чем мягче, тем меньше.</summary>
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

    // ───────────────────────────── шаги на каждый кадр ─────────────────────────────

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
                // Время считаем целыми кадрами, а не по пробуждению потока: оно неровное, и шаги выходили бы вразнобой.
                if (passed is > 3 and < 20) { period = first ? passed : period + (passed - period) * 0.05; first = false; }
                var step = Math.Min(40, Math.Max(1, Math.Round(passed / period)) * period);
                int units;
                lock (_gate)
                {
                    if (KeysNow() != _keys) Clear(); // нажали Ctrl посреди прокрутки — остаток стал бы масштабом
                    for (var i = _rest.Count - 1; i >= 0; i--)
                    {
                        var (total, length, time) = _rest[i];
                        var next = Math.Min(length, time + step);
                        _ready += total * (Path(next / length) - Path(time / length));
                        if (next >= length) _rest.RemoveAt(i); else _rest[i] = (total, length, next);
                    }
                    // Обычный щелчок раскладываем на несколько кадров. Но очередь копиться не должна: иначе страница отстаёт от колеса
                    // и едет сама, когда его уже остановили.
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

    /// <summary>Путь торможения: скорость ровно спадает до нуля, без долгого хвоста по пикселю.</summary>
    private static double Path(double t) => t * (2 - t);

    /// <summary>
    /// Шаг, который не спутать с настоящим щелчком (они кратны 120): у крупных остаток от деления на 120 — от 1 до 37, поэтому и три
    /// склеившихся подряд не дают кратного. Что срезали, уйдёт следующим кадром.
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
    /// Сколько в событии настоящих щелчков колеса (0 — ни одного), остальное (<paramref name="own"/>) — свои шаги.
    /// Сомнительное считаем своим: движок просто проедет его как есть. Наоборот нельзя — свои шаги, принятые за щелчки, раскручивали бы прокрутку без конца.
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
            // Мелкий свой шаг склеился с настоящим щелчком (страница подвисала).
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

    /// <summary>Ждёт следующий кадр экрана. Часов композитора нет в Windows 10 — там кадр ждёт DwmFlush (по основному монитору).</summary>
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
