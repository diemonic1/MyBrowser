using System.Numerics;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;

namespace MyBrowser.Next;

/// <summary>
/// Анимации интерфейса. Правила (docs/ARCHITECTURE.md, «Живой и быстрый интерфейс»):
/// у каждого действия — видимый отклик; анимации быстрые (ничего дольше 250 мс); кривая «быстрый старт, мягкий конец»;
/// всё — через композицию, в своём потоке, поэтому не дёргается, когда поток интерфейса занят;
/// новая анимация продолжает с текущего места, а не с начала (навели и сразу увели — без рывка).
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

    private static int _instant;

    /// <summary>Сейчас анимаций нет: всё встаёт на место сразу (<see cref="Instantly"/>).</summary>
    public static bool IsInstant => _instant > 0;

    /// <summary>
    /// Пока не освобождено, анимации не идут, элементы сразу занимают конечный вид: профиль сменяется целиком, за один кадр, а не вкладка за
    /// вкладкой. Только для кода без ожиданий (await) внутри.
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

    /// <summary>Плавно меняет прозрачность (1 — видно).</summary>
    public static void Fade(UIElement e, float to, TimeSpan duration, Action? done = null)
    {
        if (IsInstant) { SetOpacity(e, to); done?.Invoke(); return; }
        var v = VisualOf(e);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(1f, to, EaseOut(v.Compositor));
        a.Duration = duration;
        Run(v, "Opacity", a, done);
    }

    /// <summary>Плавно меняет масштаб относительно центра элемента.</summary>
    public static void Scale(UIElement e, float to, TimeSpan duration, Action? done = null)
    {
        if (IsInstant) { SetScale(e, to); done?.Invoke(); return; }
        var v = VisualOf(e);
        KeepCentered(e);
        var a = v.Compositor.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(1f, new Vector3(to, to, 1f), EaseOut(v.Compositor));
        a.Duration = duration;
        Run(v, "Scale", a, done);
    }

    /// <summary>Плавно сдвигает элемент (смещение от его места в разметке).</summary>
    public static void Translate(UIElement e, Vector3 to, TimeSpan duration, Action? done = null)
    {
        if (IsInstant) { SetTranslation(e, to); done?.Invoke(); return; }
        ElementCompositionPreview.SetIsTranslationEnabled(e, true);
        var v = VisualOf(e);
        var a = v.Compositor.CreateVector3KeyFrameAnimation();
        a.InsertKeyFrame(1f, to, EaseOut(v.Compositor));
        a.Duration = duration;
        Run(v, "Translation", a, done);
    }

    /// <summary>Сразу ставит смещение, без анимации.</summary>
    public static void SetTranslation(UIElement e, Vector3 value)
    {
        ElementCompositionPreview.SetIsTranslationEnabled(e, true);
        var v = VisualOf(e);
        v.StopAnimation("Translation");
        v.Properties.InsertVector3("Translation", value);
    }

    public static void SetOpacity(UIElement e, float value)
    {
        var v = VisualOf(e);
        v.StopAnimation("Opacity");
        v.Opacity = value;
    }

    public static void SetScale(UIElement e, float value)
    {
        var v = VisualOf(e);
        KeepCentered(e);
        v.StopAnimation("Scale");
        v.Scale = new Vector3(value, value, 1f);
    }

    /// <summary>
    /// Отклик на нажатие: элемент сразу чуть сжимается и мягко возвращается, когда отпустили или увели курсор.
    /// Работает и на кнопках, которые сами обрабатывают нажатие.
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

    /// <summary>Подсветка при наведении: слой <paramref name="glow"/> проявляется и гаснет.</summary>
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

    /// <summary>Масштаб — от центра элемента, и после смены его размера тоже.</summary>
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
