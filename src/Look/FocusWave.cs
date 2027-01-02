using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// A barely visible light wave that slowly runs along a field while the cursor is in it (the address bar). It lies on an empty backing under
/// the text and runs in composition, so typing and page loading do not make it stutter. Nothing is animated while it is off.
/// </summary>
public sealed class FocusWave
{
    /// <summary>The brightest point of the wave: white of this opacity (of 255) over the field.</summary>
    private const byte Peak = 0x14;
    /// <summary>Wave length as a fraction of the field.</summary>
    private const float Length = 0.5f;
    /// <summary>One run and the rest after it.</summary>
    private static readonly TimeSpan Cycle = TimeSpan.FromSeconds(5.5);
    private const float RunPart = 0.85f;
    private static readonly TimeSpan FadeIn = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan FadeOut = TimeSpan.FromMilliseconds(200);

    private static readonly Windows.UI.ViewManagement.UISettings WindowsUi = new();

    private readonly FrameworkElement _host;
    private readonly SpriteVisual _wave;
    private bool _on, _running;

    /// <param name="host">An empty element the size of the field, under its content.</param>
    /// <param name="radius">Corner radius of the field.</param>
    public FocusWave(FrameworkElement host, double radius)
    {
        _host = host;
        host.IsHitTestVisible = false;
        var c = Motion.VisualOf(host).Compositor;
        var brush = c.CreateLinearGradientBrush(); // left to right by default
        // A bell, not a triangle: neither the edges nor the crest are visible as lines.
        const int steps = 12;
        for (var i = 0; i <= steps; i++)
        {
            var x = (float)i / steps;
            var light = (1 - Math.Cos(2 * Math.PI * x)) / 2;
            brush.ColorStops.Add(c.CreateColorGradientStop(x, Color.FromArgb((byte)Math.Round(Peak * light), 0xFF, 0xFF, 0xFF)));
        }
        _wave = c.CreateSpriteVisual();
        _wave.Brush = brush;
        // Sizes are fractions of the field: resizing the window does not restart the run.
        _wave.RelativeSizeAdjustment = new Vector2(Length, 1);
        _wave.RelativeOffsetAdjustment = new Vector3(-Length, 0, 0);

        var shape = c.CreateRoundedRectangleGeometry();
        shape.CornerRadius = new Vector2((float)radius);
        var field = c.CreateContainerVisual();
        field.Clip = c.CreateGeometricClip(shape);
        field.Children.InsertAtTop(_wave);
        ElementCompositionPreview.SetElementChildVisual(host, field);
        host.SizeChanged += (_, e) => field.Size = shape.Size = new Vector2((float)e.NewSize.Width, (float)e.NewSize.Height);
        Motion.SetOpacity(host, 0);
    }

    /// <summary>Starts or softly removes the wave. With "Animation effects" off in Windows or in the power saving mode it never starts.</summary>
    public void Set(bool on)
    {
        if (on && (EcoMode.IsOn || !WindowsUi.AnimationsEnabled)) on = false;
        if (on == _on) return;
        _on = on;
        if (on)
        {
            if (!_running) Run();
            Motion.Fade(_host, 1, FadeIn);
        }
        else Motion.Fade(_host, 0, FadeOut, () =>
        {
            if (_on) return; // the cursor came back while it was fading
            _wave.StopAnimation("RelativeOffsetAdjustment");
            _running = false;
        });
    }

    private void Run()
    {
        _running = true;
        var c = _wave.Compositor;
        var soft = c.CreateCubicBezierEasingFunction(new Vector2(0.4f, 0), new Vector2(0.6f, 1));
        var a = c.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(0, new Vector3(-Length, 0, 0));
        a.InsertKeyFrame(RunPart, new Vector3(1, 0, 0), soft);
        a.InsertKeyFrame(1, new Vector3(1, 0, 0));
        a.Duration = Cycle;
        a.IterationBehavior = AnimationIterationBehavior.Forever;
        _wave.StartAnimation("RelativeOffsetAdjustment", a);
    }
}
