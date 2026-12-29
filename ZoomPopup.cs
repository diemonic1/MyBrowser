using System.Numerics;
using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Page zoom: a translucent label at the top right above the page with percent, a slider and "Reset". Visible while zoom is not 100%.
/// The engine holds the zoom: the label shows it (<see cref="PageView.Zoom"/>), the slider and button set it (<see cref="PageView.SetZoom"/>;
/// docs/ARCHITECTURE.md, item 59).
/// </summary>
internal sealed class ZoomPopup
{
    /// <summary>Engine zoom steps, in percent.</summary>
    private static readonly int[] Steps = [25, 33, 50, 67, 75, 80, 90, 100, 110, 125, 150, 175, 200, 250, 300, 400, 500];

    private static readonly ConditionalWeakTable<Panel, ZoomPopup> Hosts = new();

    private readonly Panel _pages;
    private readonly Border _card;
    private readonly TextBlock _text;
    private readonly Slider _slider;
    private bool _shown, _dragging, _syncing;

    /// <param name="pages">Where the pages are.</param>
    /// <param name="over">Where to put the label: the page container itself or what is above it.</param>
    public static void Attach(Panel pages, Panel over) => Hosts.Add(pages, new ZoomPopup(pages, over));

    /// <summary>The label of the window the page is in now.</summary>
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
            IsTabStop = false, AllowFocusOnInteraction = false, // the keyboard stays with the page
        };
        foreach (var state in (string[])["", "PointerOver", "Pressed"])
        {
            _slider.Resources["SliderTrackValueFill" + state] = Look.Brush(Look.Accent);
            _slider.Resources["SliderThumbBackground" + state] = Look.Brush(Look.Accent);
            _slider.Resources["SliderTrackFill" + state] = Look.Brush(Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF));
        }
        var reset = Look.Button(new TextBlock
        {
            Text = L.T("common.reset"), FontSize = 12.5, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Text),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        }, 76, 28, L.T("zoom.reset_tip"), () => Current?.SetZoom(100), Color.FromArgb(0x30, 0xFF, 0xFF, 0xFF));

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
            Margin = new Thickness(0, 12, 24, 0), // to the right is the page scrollbar
            Visibility = Visibility.Collapsed,
        };
        Canvas.SetZIndex(_card, 1001); // pages are moved to the top, the label still stays above them
        over.Children.Add(_card);

        _slider.ValueChanged += (_, e) => { if (!_syncing) Current?.SetZoom(Steps[(int)Math.Round(e.NewValue)]); };
        _slider.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => _dragging = true), true);
        PointerEventHandler released = (_, _) => { _dragging = false; Sync(); };
        _slider.AddHandler(UIElement.PointerReleasedEvent, released, true);
        _slider.AddHandler(UIElement.PointerCaptureLostEvent, released, true);
        _slider.AddHandler(UIElement.PointerCanceledEvent, released, true);
        // Ctrl and wheel over the label itself work as over the page.
        _card.AddHandler(UIElement.PointerWheelChangedEvent, new PointerEventHandler((_, e) =>
        {
            e.Handled = true;
            if (!e.KeyModifiers.HasFlag(VirtualKeyModifiers.Control) || Current is not { } view) return;
            var step = NearestStep(view.Zoom) + Math.Sign(e.GetCurrentPoint(_card).Properties.MouseWheelDelta);
            view.SetZoom(Steps[Math.Clamp(step, 0, Steps.Length - 1)]);
        }), true);
    }

    /// <summary>The page on screen; null: something else is open (settings).</summary>
    private PageView? Current => _pages.Children.OfType<PageView>().LastOrDefault(v => v.Visibility == Visibility.Visible);

    private static int NearestStep(int percent)
    {
        var best = 0;
        for (var i = 1; i < Steps.Length; i++)
            if (Math.Abs(Steps[i] - percent) < Math.Abs(Steps[best] - percent)) best = i;
        return best;
    }

    /// <summary>Shows the zoom of the open page or hides the label.</summary>
    public void Sync()
    {
        var view = Current;
        // While the slider is dragged the label does not leave from under the cursor even at 100%.
        var show = view is { FullScreenElement: false } && (view.Zoom != 100 || _dragging);
        if (show)
        {
            _text.Text = view!.Zoom + "%";
            _syncing = true;
            if (!_dragging) _slider.Value = NearestStep(view.Zoom);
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
}
