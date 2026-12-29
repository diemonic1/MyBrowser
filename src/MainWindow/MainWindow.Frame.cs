using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// The window frame (behind the side and top panels) is one shared background, as in Yandex Browser: on the start page it is that page's picture
// stretched over the whole window, blurred and darkened; on any other tab — a solid color from settings ("Sidebar and top bar
// color"). Tint strength is the "Tint the sidebar and top bar" setting (SidebarTint). Port of ApplyTint/SampleTintAsync of the WPF version.
public sealed partial class MainWindow
{
    private Grid _frameBg = null!;
    private Image _frameA = null!, _frameB = null!;
    private Border _frameShade = null!, _frameSolid = null!;
    /// <summary>The picture in the frame now; null — none.</summary>
    private FramePicture? _framePicture;
    /// <summary>Last pictures of the open profile: a new window is tinted with its own from the first frame.</summary>
    private static SavedFrames _savedFrames = SavedFrames.None;
    private bool _frameLight, _frameLocked, _frameFrontA;
    /// <summary>The measurement in progress; null — none. A profile change forgets it: a capture of a closed page may never return.</summary>
    private object? _sampling;
    /// <summary>Number of the last shown picture: the fade-in of the previous one, cut off by a new one, hides nothing any more.</summary>
    private int _frameShow;
    /// <summary>Previous measurement of the start page: the frame changes only when two in a row are equal.</summary>
    private (FramePicture Picture, bool Light)? _lastSample;
    private DateTime? _startLoadedAt;
    /// <summary>The start page reported the wallpaper is in place: less waiting is left for rendering to finish.</summary>
    private bool _wallpaperShown;
    // When the start page became visible (switched to it) and when the window was shown (from tray, from minimized): a hidden page
    // is not rendered, and the first captures after showing are empty or stale. The page counts as "rendered" only from the latest of the three.
    private DateTime _homeShownAt, _windowShownAt;
    private bool _tintErrorLogged;
    private int _tintGeneration;
    private double? _shadeTarget, _solidTarget;

    /// <summary>Frame layer at the very bottom of the window (first child of Root). Called before the rest of the layout.</summary>
    private void BuildFrame()
    {
        // Transparency only through Motion (composition): layout Opacity is multiplied with it, and Fade would not reveal the picture.
        _frameA = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        _frameB = new Image { Stretch = Stretch.Fill, IsHitTestVisible = false };
        Motion.SetOpacity(_frameA, 0);
        Motion.SetOpacity(_frameB, 0);
        _frameShade = new Border { Background = new SolidColorBrush(Look.Bar), IsHitTestVisible = false };
        _frameSolid = new Border { Background = new SolidColorBrush(Look.Bar), IsHitTestVisible = false };
        _frameBg = new Grid { IsHitTestVisible = false };
        Grid.SetRowSpan(_frameBg, 4);
        Grid.SetColumnSpan(_frameBg, 2);
        foreach (var e in new UIElement[] { _frameA, _frameB, _frameShade, _frameSolid }) _frameBg.Children.Add(e);
        Root.Children.Insert(0, _frameBg);

        // The window was shown (start in tray, from minimized): measurements were skipped while hidden — restart the series.
        AppWindow.Changed += (_, e) =>
        {
            if (!e.DidVisibilityChange && !e.DidPresenterChange) return;
            UseOwnFrame();
            if (!WindowShowing()) return;
            _windowShownAt = DateTime.UtcNow;
            if (_active == null) QueueTint();
        };
    }

    private bool WindowShowing()
    {
        try { return AppWindow is { IsVisible: true } && _presenter?.State != Microsoft.UI.Windowing.OverlappedPresenterState.Minimized; }
        catch { return false; } // the window is already closed
    }

    /// <summary>A change of the frame look goes to the open trace (OpenTrace): what changed and who caused it.</summary>
    private void TraceFrameChange(string what, string why) => OpenTrace.Step($"window frame {_vw}: {what} — {why}");

    /// <summary>
    /// Open trace: what was just done reached the screen. Rendering comes before a frame, so the second one counts: the first frame is already out.
    /// </summary>
    internal static void TraceFrame(string step)
    {
        var frames = 0;
        void Next(object? sender, object e)
        {
            if (++frames < 2) return;
            CompositionTarget.Rendering -= Next;
            OpenTrace.Step(step);
        }
        CompositionTarget.Rendering += Next;
    }

    /// <summary>Frame layer transparency: smooth in a visible window, instant in a hidden one (an animation there may never finish).</summary>
    private void FrameFade(UIElement e, float to, int ms, Action? done = null)
    {
        if (WindowShowing() && !_cloaked) { Motion.Fade(e, to, TimeSpan.FromMilliseconds(ms), done); return; }
        Motion.SetOpacity(e, to);
        done?.Invoke();
    }

    /// <summary>
    /// Tint strength: darkening over the picture. Full strength on the start page; light pages are not tinted at all.
    /// The animation starts only if the target differs: ApplyTint is called often, and every new animation redraws the whole background.
    /// </summary>
    private void ApplyTint([CallerMemberName] string why = "")
    {
        if (_frameBg == null) return;
        var k = Math.Clamp(_ui.SidebarTint, 0, 1);
        var visible = _framePicture != null && !_frameLight && k > 0.001;
        var show = visible ? Math.Clamp(0.12 + k * 1.05, 0, 1) : 0;
        var onStart = _active == null;
        var shade = 1 - show;
        if (_shadeTarget is not { } st || Math.Abs(st - shade) > 0.001)
        {
            _shadeTarget = shade;
            TraceFrameChange($"picture darkening -> {shade:0.00}", why);
            FrameFade(_frameShade, (float)shade, 220);
        }
        var color = ColorText.Parse(_ui.FrameColor, Look.Bar);
        if (_frameSolid.Background is SolidColorBrush b && b.Color != color)
        {
            b.Color = color;
            TraceFrameChange($"color -> {color}", why);
        }
        var solid = onStart ? 0.0 : 1.0;
        if (_solidTarget != solid)
        {
            _solidTarget = solid;
            TraceFrameChange($"solid color -> {solid:0}", why);
            FrameFade(_frameSolid, (float)solid, 220);
        }
    }

    /// <summary>
    /// A new frame picture fades in smoothly over the old one. Window not yet visible or profile just changing — it is set at once
    /// (<see cref="FrameFade"/>).
    /// </summary>
    private void ShowFramePicture(FramePicture picture, string why)
    {
        TraceFrameChange("new picture", why);
        _framePicture = picture;
        var (front, back) = _frameFrontA ? (_frameA, _frameB) : (_frameB, _frameA);
        // The new one is above the old one in the stack; the old one stays opaque until the new one has faded in.
        _frameBg.Children.Remove(back);
        _frameBg.Children.Insert(2, back);
        back.Source = picture.ToBitmap();
        // Pictures changed more often than every 280 ms: SetOpacity cuts off the previous fade-in, and its "done" would hide the new picture,
        // and the new one's "done" the previous: the frame was left with no picture at all.
        var show = ++_frameShow;
        Motion.SetOpacity(front, 1);
        Motion.SetOpacity(back, 0);
        _frameFrontA = !_frameFrontA;
        FrameFade(back, 1, 280, () => { if (show == _frameShow) Motion.SetOpacity(front, 0); });
    }

    /// <summary>
    /// Tinting after a switch or load of the start page, or showing the window: measurements until the capture is fixed — first
    /// more often, then every 1.5 s, like the WPF version's timer. There used to be one series of 4 s: if the window
    /// was hidden then (start in tray) or the start page was still loading wallpaper, the frame stayed untinted.
    /// A new call cancels the old series; a series ends when the capture is fixed or a tab is open.
    /// </summary>
    private void QueueTint()
    {
        var generation = ++_tintGeneration;
        if (_active == null) _homeShownAt = _homeShownAt == default || _wasOnTab ? DateTime.UtcNow : _homeShownAt;
        _wasOnTab = _active != null;
        ApplyTint();
        if (_ui.SidebarTint <= 0.001 || _frameLocked || _active != null) return;
        DispatcherQueue.TryEnqueue(async () =>
        {
            var started = DateTime.UtcNow;
            foreach (var delay in Enumerable.Repeat(700, 6).Concat(Enumerable.Repeat(1500, int.MaxValue)))
            {
                await Task.Delay(delay);
                if (generation != _tintGeneration || _frameLocked || _active != null || _ui.SidebarTint <= 0.001) return;
                // The window is hidden for long — wait until it is shown (AppWindow.Changed restarts the series) instead of spinning.
                if (!WindowShowing() && DateTime.UtcNow - started > TimeSpan.FromSeconds(10)) return;
                await SampleTintAsync();
            }
        });
    }

    private bool _wasOnTab = true;

    /// <summary>The start page wallpaper loaded: a capture made earlier (on a slow start — an empty background) is no longer good.</summary>
    private void RetakeFrame()
    {
        _frameLocked = false;
        _lastSample = null;
        _wallpaperShown = true;
        _startLoadedAt = DateTime.UtcNow;
        QueueTint();
    }

    private async Task SampleTintAsync()
    {
        // The frame background is taken only from the start page and once: when it has loaded, rendered and stopped changing,
        // the capture is fixed. Until then the frame does not change: it holds the picture from last time (frame.png), and the first, half-rendered captures
        // would only spoil it. A rendered start page is the same — it does not change later either.
        if (_frameLocked || _ui.SidebarTint <= 0.001 || _sampling != null || !WindowShowing()) return;
        if (_active != null || _startLoadedAt is not { } loaded || _home is not { } home || home.CoreWebView2 is not { } cw) return;
        var now = DateTime.UtcNow;
        // From the latest of three: loaded, became visible, window shown. Before that the page may not have been rendering.
        var since = new[] { loaded, _homeShownAt, _windowShownAt }.Max();
        var settled = now - since > TimeSpan.FromSeconds(_wallpaperShown ? 1.5 : 2.5);
        // The page is still changing (clock, wallpaper still loading) — no waiting longer than this: fix what there is.
        var final = now - since > TimeSpan.FromSeconds(12);
        var sampling = _sampling = new object();
        var generation = _tintGeneration;
        var maximized = MaximizedFrame;
        try
        {
            byte[] jpeg;
            using (var stream = new InMemoryRandomAccessStream())
            {
                await cw.CapturePreviewAsync(CoreWebView2CapturePreviewImageFormat.Jpeg, stream);
                if (stream.Size == 0) return;
                jpeg = new byte[stream.Size];
                stream.Seek(0);
                await stream.ReadAsync(jpeg.AsBuffer(), (uint)jpeg.Length, InputStreamOptions.None);
            }
            var shot = await FramePicture.FromShotAsync(jpeg);
            if (shot is not { } sample || _frameLocked || _active != null || _home != home || MaximizedFrame != maximized) return;
            var stable = _lastSample is { } last && last.Light == sample.Light && last.Picture.Same(sample.Picture);
            _lastSample = sample;
            // While capturing, the series was restarted (wallpaper arrived) — this capture is stale, not fixed.
            if (!settled || !(stable || final) || generation != _tintGeneration) return;
            _frameLocked = true;
            var (picture, light) = sample;
            if (light)
            {
                TraceFrameChange("not tinted", "start page rendered, it is light");
                _frameLight = true;
                ApplyTint();
                if (!IsRegular) return; // only the profile's windows change its pictures
                _savedFrames = SavedFrames.None;
                Session.Files?.Delete(FramePicture.File);
                Session.Files?.Delete(FramePicture.WindowFile);
                return;
            }
            var changed = _framePicture is not { } shown || _frameLight || !shown.Same(picture);
            var difference = _framePicture?.Difference(picture);
            var text = $"start page rendered, difference from the frame picture: {(difference is { } d ? $"mean {d.Mean:0.0}, max {d.Max} of 255" : "there was no picture")}";
            if (!changed)
            {
                OpenTrace.Step($"window frame {_vw}: unchanged — {text}");
                if (_savedFrames.Own(maximized) == null) await SaveFrameAsync(picture, maximized); // the picture of the other window kind was shown
                return;
            }
            _frameLight = false;
            ShowFramePicture(picture, text);
            ApplyTint();
            await SaveFrameAsync(picture, maximized);
        }
        catch (Exception ex)
        {
            // The page is not ready yet — try at the next measurement. Only the first failure per profile session is logged.
            if (!_tintErrorLogged) { _tintErrorLogged = true; Journal.Log(ex); }
        }
        finally { if (_sampling == sampling) _sampling = null; }
    }

    private async Task SaveFrameAsync(FramePicture picture, bool maximized)
    {
        try
        {
            if (!IsRegular || Session.Files is not { } files) return;
            // An extra window of another size does not overwrite the primary one's picture: the windows would repaint each other.
            if (!_isPrimary && _savedFrames.Own(maximized) is { } own && own.H != picture.H) return;
            _savedFrames = _savedFrames.With(maximized, picture);
            var png = await picture.ToPngAsync();
            if (Session.Files == files) files.Write(maximized ? FramePicture.File : FramePicture.WindowFile, png);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>The window is maximized or will be on first show.</summary>
    private bool MaximizedFrame => _maximizeOnShow || _presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized;

    private string SavedText => $"saved ({(_savedFrames.Own(MaximizedFrame) == null ? "of the other window kind" : MaximizedFrame ? "of a maximized window" : "of a normal-size window")})";

    /// <summary>The window was maximized or restored before the start page was captured (that is how a profile opens): set the picture of this kind.</summary>
    private void UseOwnFrame()
    {
        if (_closed || _frameLocked || _framePicture is not { } shown || shown != _savedFrames.Own(!MaximizedFrame)) return;
        if (_savedFrames.Own(MaximizedFrame) is { } own) ShowFramePicture(own, SavedText);
    }

    /// <summary>A profile or a new window was opened: the frame is at once as it was last time (<see cref="_savedFrames"/>), without fade-in.</summary>
    private void OpenFrame()
    {
        ForgetFrame();
        _frameLight = false;
        _homeShownAt = default;
        _wasOnTab = true;
        if (_savedFrames.For(MaximizedFrame) is { } saved) { ShowFramePicture(saved, SavedText); return; }
        if (_framePicture == null) return;
        TraceFrameChange("picture removed", "the profile has none");
        _framePicture = null;
        _frameShow++;
        foreach (var image in new[] { _frameA, _frameB })
        {
            image.Source = null;
            Motion.SetOpacity(image, 0);
        }
    }

    /// <summary>The profile is closing: measurements of its start page are forgotten. The picture stays until the new profile sets its own.</summary>
    private void ForgetFrame()
    {
        _lastSample = null;
        _wallpaperShown = false;
        _frameLocked = false;
        _startLoadedAt = null;
        _tintErrorLogged = false;
        _tintGeneration++;
        _sampling = null;
    }

    /// <summary>The start page address changed: open the new one and take the frame from it again.</summary>
    private void ReloadStartPage()
    {
        _frameLocked = false;
        _lastSample = null;
        _wallpaperShown = false;
        _startLoadedAt = null;
        _homeReady = false;
        try { _home?.CoreWebView2?.Navigate(UrlUtil.TryNormalizeSite(_ui.StartUrl) ?? UiSettings.DefaultStartUrl); }
        catch (Exception ex) { Journal.Log(ex); }
    }
}
