using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;

namespace MyBrowser.Next;

/// <summary>
/// Interface animations. Rules (docs/ARCHITECTURE.md, "A lively and fast interface"):
/// every action has a visible response; animations are fast (nothing over 250 ms); "quick start, soft end" curve;
/// everything goes through composition on its own thread, so it does not stutter when the UI thread is busy;
/// a new animation continues from the current position, not from the start (hover and leave at once, no jerk).
/// </summary>
public static class Motion
{
    public static readonly TimeSpan HoverIn = TimeSpan.FromMilliseconds(80);
    public static readonly TimeSpan HoverOut = TimeSpan.FromMilliseconds(120);
    public static readonly TimeSpan PressIn = TimeSpan.FromMilliseconds(50);
    public static readonly TimeSpan PressOut = TimeSpan.FromMilliseconds(140);
    public static readonly TimeSpan Show = TimeSpan.FromMilliseconds(170);
    public static readonly TimeSpan Hide = TimeSpan.FromMilliseconds(110);

    public const float PressedScale = 0.92f;

    public static Visual VisualOf(UIElement e) => ElementCompositionPreview.GetElementVisual(e);

    private static CompositionEasingFunction EaseOut(Compositor c) =>
        c.CreateCubicBezierEasingFunction(new Vector2(0.16f, 0.84f), new Vector2(0.3f, 1f));

    /// <summary>The CSS "ease" curve: for movements that repeat those of the start page (tablo.css).</summary>
    public static CompositionEasingFunction EaseLikePage(UIElement e) =>
        VisualOf(e).Compositor.CreateCubicBezierEasingFunction(new Vector2(0.25f, 0.1f), new Vector2(0.25f, 1f));

    private static int _instant;

    /// <summary>No animations right now: everything is put in place at once (<see cref="Instantly"/>).</summary>
    public static bool IsInstant => _instant > 0;

    /// <summary>
    /// Until disposed, animations do not run and elements take their final look at once: a profile changes as a whole, in one frame, not tab
    /// by tab. Only for code without awaits inside.
    /// </summary>
    public static IDisposable Instantly()
    {
        _instant++;
        return new InstantScope();
    }

    private sealed class InstantScope : IDisposable
    {
        private bool _done;
        public void Dispose()
        {
            if (_done) return;
            _done = true;
            _instant--;
        }
    }

    /// <summary>Smoothly changes opacity (1 is visible).</summary>
    public static void Fade(UIElement e, float to, TimeSpan duration, Action? done = null, CompositionEasingFunction? easing = null)
    {
        if (IsInstant) { SetOpacity(e, to); done?.Invoke(); return; }
        Glass.FollowOpacity(e, to, duration);
        var v = VisualOf(e);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1f, to, easing ?? EaseOut(v.Compositor));
        a.Duration = duration;
        Run(v, "Opacity", a, done);
    }

    /// <summary>Smoothly changes scale relative to the element's center.</summary>
    public static void Scale(UIElement e, float to, TimeSpan duration, Action? done = null, CompositionEasingFunction? easing = null)
    {
        if (IsInstant) { SetScale(e, to); done?.Invoke(); return; }
        var v = VisualOf(e);
        KeepCentered(e);
        var a = v.Compositor.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(1f, new Vector3(to, to, 1f), easing ?? EaseOut(v.Compositor));
        a.Duration = duration;
        Run(v, "Scale", a, done);
    }

    /// <summary>Smoothly moves the element (offset from its place in the layout).</summary>
    public static void Translate(UIElement e, Vector3 to, TimeSpan duration, Action? done = null, CompositionEasingFunction? easing = null)
    {
        if (IsInstant) { SetTranslation(e, to); done?.Invoke(); return; }
        Glass.FollowShift(e, to, duration);
        ElementCompositionPreview.SetIsTranslationEnabled(e, true);
        var v = VisualOf(e);
        var a = v.Compositor.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(1f, to, easing ?? EaseOut(v.Compositor));
        a.Duration = duration;
        Run(v, "Translation", a, done);
    }

    /// <summary>Sets the offset at once, without animation.</summary>
    public static void SetTranslation(UIElement e, Vector3 value)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(e, true);
        var v = VisualOf(e);
        v.StopAnimation("Translation");
        v.Properties.InsertVector3("Translation", value);
        Glass.FollowShift(e, value, TimeSpan.Zero);
    }

    public static void SetOpacity(UIElement e, float value)
    {
        var v = VisualOf(e);
        v.StopAnimation("Opacity");
        v.Opacity = value;
        Glass.FollowOpacity(e, value, TimeSpan.Zero);
    }

    public static void SetScale(UIElement e, float value)
    {
        var v = VisualOf(e);
        KeepCentered(e);
        v.StopAnimation("Scale");
        v.Scale = new Vector3(value, value, 1f);
    }

    /// <summary>
    /// Press feedback: the element shrinks slightly at once and softly returns on release or when the cursor leaves.
    /// Works on buttons that handle the press themselves too.
    /// </summary>
    public static void AttachPress(UIElement e)
    {
        e.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler((_, _) => Scale(e, PressedScale, PressIn)), true);
        PointerEventHandler release = (_, _) => Scale(e, 1f, PressOut);
        e.AddHandler(UIElement.PointerReleasedEvent, release, true);
        e.AddHandler(UIElement.PointerExitedEvent, release, true);
        e.AddHandler(UIElement.PointerCaptureLostEvent, release, true);
        e.AddHandler(UIElement.PointerCanceledEvent, release, true);
    }

    /// <summary>Hover highlight: the <paramref name="glow"/> layer fades in and out.</summary>
    public static void AttachHover(UIElement target, UIElement glow)
    {
        SetOpacity(glow, 0f);
        target.AddHandler(UIElement.PointerEnteredEvent, new PointerEventHandler((_, _) => Fade(glow, 1f, HoverIn)), true);
        PointerEventHandler leave = (_, _) => Fade(glow, 0f, HoverOut);
        target.AddHandler(UIElement.PointerExitedEvent, leave, true);
        target.AddHandler(UIElement.PointerCanceledEvent, leave, true);
        target.AddHandler(UIElement.PointerCaptureLostEvent, leave, true);
    }

    private static readonly HashSet<UIElement> Centered = new();

    /// <summary>Scale is from the element's center, also after its size changes.</summary>
    private static void KeepCentered(UIElement e)
    {
        if (e is not FrameworkElement fe) return;
        void Update() => VisualOf(fe).CenterPoint = new Vector3((float)fe.ActualWidth / 2, (float)fe.ActualHeight / 2, 0);
        Update();
        if (Centered.Add(e)) fe.SizeChanged += (_, _) => Update();
    }

    private static void Run(Visual v, string property, CompositionAnimation a, Action? done)
    {
        if (done == null)
        {
            v.StartAnimation(property, a);
            return;
        }
        var batch = v.Compositor.CreateScopedBatch(CompositionBatchTypes.Animation);
        v.StartAnimation(property, a);
        batch.End();
        batch.Completed += (_, _) => done();
    }
}
