using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Масштаб страницы — полупрозрачная плашка справа вверху над ней: проценты, слайдер и «Сбросить». Видна, пока масштаб не 100 %.
/// Сам масштаб меняет движок (Ctrl и колесо, Ctrl+плюс, минус и 0), плашка его только показывает (<see cref="PageView.Zoom"/>),
/// а слайдер и кнопка нажимают те же сочетания: другого пути WebView2 из WinUI не даёт (docs/ARCHITECTURE.md, п. 59).
/// </summary>
internal sealed class ZoomPopup
{
    /// <summary>Ступени масштаба движка, в процентах.</summary>
    private static readonly int[] Steps = [25, 33, 50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200, 250, 300, 400, 500];

    private static readonly ConditionalWeakTable<Panel, ZoomPopup> Hosts = new();

    private readonly Panel _pages;
    private readonly Border _card;
    private readonly TextBlock _text;
    private readonly Slider _slider;
    private bool _shown, _dragging, _syncing, _working;
    private int _goal = 100;

    /// <param name="pages">Где стоят страницы.</param>
    /// <param name="over">Куда поставить плашку: сам контейнер страниц или то, что над ним.</param>
    public static void Attach(Panel pages, Panel over) => Hosts.Add(pages, new ZoomPopup(pages, over));

    /// <summary>Плашка окна, в котором сейчас страница.</summary>
    public static ZoomPopup? Of(PageView view) => view.Parent is Panel p && Hosts.TryGetValue(p, out var popup) ? popup : null;

    private ZoomPopup(Panel pages, Panel over)
    {
        _pages = pages;
        _text = new TextBlock
        {
            Width = 46, FontSize = 14, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontFamily = Look.UiFont,
            Foreground = Look.Brush(Look.Text), VerticalAlignment = VerticalAlignment.Center,
        };
        _slider = new Slider
        {
            Width = 150, Minimum = 0, Maximum = Steps.Length - 1, StepFrequency = 1, SnapsTo = SliderSnapsTo.StepValues, Value = NearestStep(100),
            IsThumbToolTipEnabled = false, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 10, 0),
            IsTabStop = false, AllowFocusOnInteraction = false, // клавиатура остаётся у страницы: ей и нажимаем сочетания
        };
        foreach (var state in (string[])["", "PointerOver", "Pressed"])
        {
            _slider.Resources["SliderTrackValueFill" + state] = Look.Brush(Look.Accent);
            _slider.Resources["SliderThumbBackground" + state] = Look.Brush(Look.Accent);
            _slider.Resources["SliderTrackFill" + state] = Look.Brush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        }
        var reset = Look.Button(new TextBlock
        {
            Text = "Сбросить", FontSize = 12.5, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Text),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        }, 76, 28, "Вернуть 100 %", () => Go(100), Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));

        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_text);
        row.Children.Add(_slider);
        row.Children.Add(reset);
        _card = new Border
        {
            Child = row, Padding = new Thickness(14, 5, 6, 5), CornerRadius = new CornerRadius(12), RequestedTheme = ElementTheme.Dark,
            Background = Look.Brush(Color.FromArgb(0xC8, 0x1E, 0x1E, 0x1E)), BorderThickness = new Thickness(1),
            BorderBrush = Look.Brush(Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF)),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Margin = new Thickness(0, 12, 24, 0), // правее — полоса прокрутки страницы
            Visibility = Visibility.Collapsed,
        };
        Canvas.SetZIndex(_card, 1001); // страницы переставляются наверх — плашка всё равно над ними
        over.Children.Add(_card);

        _slider.ValueChanged += (_, e) => { if (!_syncing) Go(Steps[(int)Math.Round(e.NewValue)]); };
        _slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _dragging = true), true);
        PointerEventHandler released = (_, _) => { _dragging = false; Sync(); };
        _slider.AddHandler(UIElement.PointerReleasedEvent, released, true);
        _slider.AddHandler(UIElement.PointerCaptureLostEvent, released, true);
        _slider.AddHandler(UIElement.PointerCanceledEvent, released, true);
        // Ctrl и колесо над самой плашкой — как над страницей.
        _card.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            e.Handled = true;
            if (!e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) || Current is not { } view) return;
            var step = NearestStep(_working ? _goal : view.Zoom) + Math.Sign(e.GetCurrentPoint(_card).Properties.MouseWheelDelta);
            Go(Steps[Math.Clamp(step, 0, Steps.Length - 1)]);
        }), true);
    }

    /// <summary>Страница на экране; null — открыто что-то другое (настройки).</summary>
    private PageView? Current => _pages.Children.OfType<PageView>().LastOrDefault(v => v.Visibility == Visibility.Visible);

    private static int NearestStep(int percent)
    {
        var best = 0;
        for (var i = 1; i < Steps.Length; i++)
            if (Math.Abs(Steps[i] - percent) < Math.Abs(Steps[best] - percent)) best = i;
        return best;
    }

    /// <summary>Показывает масштаб открытой страницы или прячет плашку.</summary>
    public void Sync()
    {
        var view = Current;
        // Пока тянут слайдер, плашка не уходит из-под курсора и на 100 %.
        var busy = _dragging || (_working && _goal != 100);
        var show = view is { FullScreenElement: false } && (view.Zoom != 100 || busy);
        if (show)
        {
            var percent = busy ? _goal : view!.Zoom;
            _text.Text = percent + "%";
            _syncing = true;
            if (!_dragging) _slider.Value = NearestStep(percent);
            _syncing = false;
        }
        if (show == _shown) return;
        _shown = show;
        _card.IsHitTestVisible = show;
        if (show)
        {
            if (_card.Visibility == Visibility.Collapsed)
            {
                _card.Visibility = Visibility.Visible;
                Motion.SetOpacity(_card, 0);
                Motion.SetTranslation(_card, new Vector3(0, -12, 0));
                Motion.SetScale(_card, 0.94f);
            }
            Motion.Fade(_card, 1, Motion.Show);
            Motion.Translate(_card, Vector3.Zero, Motion.Show);
            Motion.Scale(_card, 1, Motion.Show);
        }
        else
        {
            Motion.Translate(_card, new Vector3(0, -8, 0), Motion.Hide);
            Motion.Scale(_card, 0.96f, Motion.Hide);
            Motion.Fade(_card, 0, Motion.Hide, () => { if (!_shown) _card.Visibility = Visibility.Collapsed; });
        }
    }

    // ───────────────────────────── слайдер и сброс ─────────────────────────────

    private async void Go(int percent)
    {
        _goal = percent;
        if (_working) { Sync(); return; } // уже идёт к прежней цели — свернёт к новой
        if (Current is not { } view) return;
        _working = true;
        Sync();
        try
        {
            // По одной ступени и только после ответа движка: цель меняется на ходу, а страница может забрать клавиши себе.
            for (var left = 60; left > 0 && Current == view && view.Zoom != _goal; left--)
            {
                var way = NearestStep(_goal) - NearestStep(view.Zoom);
                if (way == 0 && _goal != 100) break;
                if (!ReferenceEquals(FocusManager.GetFocusedElement(view.XamlRoot), view))
                {
                    view.Focus(FocusState.Programmatic);
                    await Task.Delay(40); // клавиатура переходит в окно движка не сразу
                }
                // Нажатие получает то окно, что впереди: не наше — не нажимаем.
                if (Native.GetForegroundWindow() != PageHost.WindowOf(view)) break;
                var before = view.Zoom;
                Press(_goal == 100 ? '0' : way > 0 ? 0x6B /* VK_ADD */ : 0x6D /* VK_SUBTRACT */);
                for (var wait = 0; wait < 25 && view.Zoom == before; wait++)
                {
                    await Task.Delay(16);
                    await view.RefreshZoomAsync();
                }
                if (view.Zoom == before) break;
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally
        {
            _working = false;
            if (_dragging) _goal = view.Zoom; // показываем то, что есть на самом деле
            Sync();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyInput { public int Type, Pad; public ushort Key, Scan; public uint Flags, Time; public nint Extra; public long Rest; }

    [DllImport("user32.dll")] private static extern uint SendInput(uint count, [In] KeyInput[] input, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern uint MapVirtualKeyW(uint code, uint type);

    /// <summary>Ctrl и клавиша. Если Ctrl держит сам пользователь, его не трогаем: отпускание сбило бы ему колесо.</summary>
    private static void Press(int key)
    {
        const int control = 0x11;
        static KeyInput Of(int k, bool up) => new() { Type = 1, Key = (ushort)k, Scan = (ushort)MapVirtualKeyW((uint)k, 0), Flags = up ? 2u : 0 };
        KeyInput[] keys = GetAsyncKeyState(control) < 0
            ? [Of(key, false), Of(key, true)]
            : [Of(control, false), Of(key, false), Of(key, true), Of(control, true)];
        SendInput((uint)keys.Length, keys, Marshal.SizeOf<KeyInput>());
    }
}
