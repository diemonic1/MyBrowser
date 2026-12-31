using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.System;
using Path = Microsoft.UI.Xaml.Shapes.Path;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

namespace MyBrowser.Next;

/// <summary>
/// Selecting an area of the page with the mouse: the page is dimmed, the selected part is light with an accent frame. Drawn by the program
/// over the page, so it does not get into the page shot. Esc, the right button, a tab switch or a change of the page size cancel.
/// </summary>
internal sealed partial class AreaPicker : CursorGrid
{
    private readonly TaskCompletionSource<PageArea?> _done = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly RectangleGeometry _all = new(), _hole = new();
    private readonly Rectangle _frame = new()
    {
        Stroke = new SolidColorBrush(Look.Accent), StrokeThickness = 2, RadiusX = 3, RadiusY = 3, Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
    };
    private readonly Border _hint;
    private readonly FrameworkElement _view;
    private Point? _from;

    private AreaPicker(FrameworkElement view) : base(Microsoft.UI.Input.InputSystemCursorShape.Cross)
    {
        _view = view;
        IsTabStop = true; // Esc comes here
        UseSystemFocusVisuals = false;
        var dim = new GeometryGroup { FillRule = FillRule.EvenOdd };
        dim.Children.Add(_all);
        dim.Children.Add(_hole);
        Children.Add(new Path { Data = dim, Fill = new SolidColorBrush(Colors.Black) { Opacity = 0.45 }, IsHitTestVisible = false });
        Children.Add(_frame);
        Children.Add(_hint = new Border
        {
            Background = new SolidColorBrush(Look.ContentBg), BorderBrush = new SolidColorBrush(Look.Line2), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 8, 14, 9), Margin = new Thickness(12, 20, 12, 0),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, IsHitTestVisible = false,
            Child = new TextBlock
            {
                Text = L.T("lens.pick_hint"), FontSize = 13, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.Text),
                TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center,
            },
        });

        PointerPressed += OnPressed;
        PointerMoved += (_, e) => { if (_from is { } from) Draw(from, e.GetCurrentPoint(this).Position); };
        PointerReleased += OnReleased;
        PointerCaptureLost += (_, _) => Reset(); // the system took the mouse away: select again
        PointerWheelChanged += (_, e) => e.Handled = true;
        KeyDown += (_, e) =>
        {
            if (e.Key != VirtualKey.Escape) return;
            e.Handled = true;
            Cancel();
        };
    }

    /// <summary>Puts the layer over the page; <paramref name="shown"/> gets it to cancel from outside. Null: cancelled.</summary>
    public static async Task<PageArea?> PickAsync(FrameworkElement view, Action<AreaPicker> shown)
    {
        if (view.Parent is not Panel host || view.ActualWidth < 1 || view.ActualHeight < 1) return null;
        var picker = new AreaPicker(view);
        Canvas.SetZIndex(picker, 999); // above the page, below the link URL label
        SizeChangedEventHandler resized = (_, _) => picker.Cancel();
        picker._all.Rect = new Rect(0, 0, view.ActualWidth, view.ActualHeight);
        host.Children.Add(picker);
        view.SizeChanged += resized;
        try
        {
            shown(picker);
            Motion.SetOpacity(picker, 0);
            Motion.Fade(picker, 1, Motion.Show);
            picker.Focus(FocusState.Programmatic);
            return await picker._done.Task;
        }
        finally
        {
            view.SizeChanged -= resized;
            host.Children.Remove(picker);
        }
    }

    public void Cancel() => _done.TrySetResult(null);

    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        var point = e.GetCurrentPoint(this);
        if (point.Properties.IsRightButtonPressed) { Cancel(); return; }
        if (!point.Properties.IsLeftButtonPressed || !CapturePointer(e.Pointer)) return;
        _from = point.Position;
        _hint.Visibility = Visibility.Collapsed;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        if (_from is not { } from) return;
        var to = e.GetCurrentPoint(this).Position;
        var area = PageArea.Between(from.X, from.Y, to.X, to.Y, _view.ActualWidth, _view.ActualHeight);
        Reset(); // a click without an area: select again
        ReleasePointerCaptures();
        if (area != null) _done.TrySetResult(area);
    }

    private void Reset()
    {
        _from = null;
        _hole.Rect = new Rect(0, 0, 0, 0);
        _frame.Visibility = Visibility.Collapsed;
        _hint.Visibility = Visibility.Visible;
    }

    private void Draw(Point a, Point b)
    {
        double w = _view.ActualWidth, h = _view.ActualHeight;
        double left = Math.Clamp(Math.Min(a.X, b.X), 0, w), right = Math.Clamp(Math.Max(a.X, b.X), 0, w);
        double top = Math.Clamp(Math.Min(a.Y, b.Y), 0, h), bottom = Math.Clamp(Math.Max(a.Y, b.Y), 0, h);
        _hole.Rect = new Rect(left, top, right - left, bottom - top);
        _frame.Margin = new Thickness(left, top, 0, 0);
        _frame.Width = right - left;
        _frame.Height = bottom - top;
        _frame.Visibility = Visibility.Visible;
    }
}
