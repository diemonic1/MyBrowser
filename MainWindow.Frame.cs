using System.Runtime.CompilerServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Storage.Streams;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Рамка окна (под боковой и верхней панелями) — один общий фон, как в Яндекс Браузере: на стартовой странице это её картинка,
// растянутая на всё окно, размытая и затемнённая; на любой другой вкладке — сплошной цвет из настроек («Цвет боковой и верхней
// панелей»). Сила окрашивания — настройка «Окрашивание» (SidebarTint). Порт ApplyTint/SampleTintAsync WPF-версии.
public sealed partial class MainWindow
{
    private Grid _frameBg = null!;
    private Image _frameA = null!, _frameB = null!;
    private Border _frameShade = null!, _frameSolid = null!;
    /// <summary>Картинка, которая сейчас в рамке; null — её нет.</summary>
    private FramePicture? _framePicture;
    /// <summary>Последние картинки открытого профиля: новое окно окрашено своей с первого кадра.</summary>
    private static SavedFrames _savedFrames = SavedFrames.None;
    private bool _frameLight, _frameLocked, _frameFrontA;
    /// <summary>Идущий замер; null — замера нет. Смена профиля его забывает: снимок закрытой страницы может не вернуться никогда.</summary>
    private object? _sampling;
    /// <summary>Номер последней показанной картинки: проявление прежней, оборванное новой, ничего больше не прячет.</summary>
    private int _frameShow;
    /// <summary>Прошлый замер стартовой: рамка меняется, только когда два подряд одинаковы.</summary>
    private (FramePicture Picture, bool Light)? _lastSample;
    private DateTime? _startLoadedAt;
    /// <summary>Стартовая сообщила, что обои на месте: дорисовки остаётся ждать меньше.</summary>
    private bool _wallpaperShown;
    // Когда стартовая стала видна (переключились на неё) и когда показали окно (из трея, из свёрнутого): спрятанная страница
    // не рисуется, и первые снимки после показа — пустые или старые. Считать страницу «дорисованной» можно только от позднего из трёх.
    private DateTime _homeShownAt, _windowShownAt;
    private bool _tintErrorLogged;
    private int _tintGeneration;
    private double? _shadeTarget, _solidTarget;

    /// <summary>Слой рамки на самом дне окна (первым ребёнком Root). Зовётся до остальной разметки.</summary>
    private void BuildFrame()
    {
        // Прозрачность — только через Motion (композиция): Opacity разметки с ней перемножается, и Fade не проявит картинку.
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

        // Окно показали (запуск в трее, из свёрнутого): пока оно было скрыто, замеры пропускались — начать серию заново.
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
        catch { return false; } // окно уже закрыто
    }

    /// <summary>Смена вида рамки — в журнал открытия (OpenTrace): что изменилось и кто это вызвал.</summary>
    private void TraceFrameChange(string what, string why) => OpenTrace.Step($"рамка окна {_vw}: {what} — {why}");

    /// <summary>
    /// Журнал открытия: сделанное сейчас дошло до экрана. Rendering приходит перед кадром, поэтому считается второй: первый кадр уже отдан.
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

    /// <summary>Прозрачность слоя рамки: в видимом окне — плавно, в скрытом — сразу (анимация там может не дойти до конца).</summary>
    private void FrameFade(UIElement e, float to, int ms, Action? done = null)
    {
        if (WindowShowing() && !_cloaked) { Motion.Fade(e, to, TimeSpan.FromMilliseconds(ms), done); return; }
        Motion.SetOpacity(e, to);
        done?.Invoke();
    }

    /// <summary>
    /// Сила окрашивания: затемнение поверх картинки. В полную силу — на стартовой странице; светлые страницы не окрашивают совсем.
    /// Анимацию запускаем, только если цель другая: ApplyTint зовут часто, а каждая новая анимация перерисовывает весь фон.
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
            TraceFrameChange($"затемнение картинки -> {shade:0.00}", why);
            FrameFade(_frameShade, (float)shade, 220);
        }
        var color = ColorText.Parse(_ui.FrameColor, Look.Bar);
        if (_frameSolid.Background is SolidColorBrush b && b.Color != color)
        {
            b.Color = color;
            TraceFrameChange($"цвет -> {color}", why);
        }
        var solid = onStart ? 0.0 : 1.0;
        if (_solidTarget != solid)
        {
            _solidTarget = solid;
            TraceFrameChange($"сплошной цвет -> {solid:0}", why);
            FrameFade(_frameSolid, (float)solid, 220);
        }
    }

    /// <summary>
    /// Новая картинка рамки плавно проявляется поверх старой. Окна ещё не видно или профиль как раз сменяется — встаёт сразу
    /// (<see cref="FrameFade"/>).
    /// </summary>
    private void ShowFramePicture(FramePicture picture, string why)
    {
        TraceFrameChange("новая картинка", why);
        _framePicture = picture;
        var (front, back) = _frameFrontA ? (_frameA, _frameB) : (_frameB, _frameA);
        // Новая — выше старой в стопке; старая остаётся непрозрачной, пока новая не проявилась.
        _frameBg.Children.Remove(back);
        _frameBg.Children.Insert(2, back);
        back.Source = picture.ToBitmap();
        // Картинки сменились чаще, чем за 280 мс: SetOpacity обрывает прежнее проявление, и его «готово» прятало бы новую картинку,
        // а «готово» новой — прежнюю: рамка оставалась совсем без картинки.
        var show = ++_frameShow;
        Motion.SetOpacity(front, 1);
        Motion.SetOpacity(back, 0);
        _frameFrontA = !_frameFrontA;
        FrameFade(back, 1, 280, () => { if (show == _frameShow) Motion.SetOpacity(front, 0); });
    }

    /// <summary>
    /// Окрашивание после переключения или загрузки стартовой, показа окна: замеры, пока снимок не зафиксирован — сначала
    /// чаще, потом раз в 1,5 с, как таймер WPF-версии. Раньше серия была одна, на 4 с: если окно
    /// в это время было скрыто (запуск в трее) или стартовая ещё грузила обои, рамка так и оставалась неокрашенной.
    /// Новый вызов отменяет старую серию; серия кончается, когда снимок зафиксирован или открыта вкладка.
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
                // Окно скрыто долго — ждём его показа (AppWindow.Changed начнёт серию заново), а не крутимся впустую.
                if (!WindowShowing() && DateTime.UtcNow - started > TimeSpan.FromSeconds(10)) return;
                await SampleTintAsync();
            }
        });
    }

    private bool _wasOnTab = true;

    /// <summary>Обои стартовой загрузились: снимок, сделанный раньше (на медленном запуске — пустой фон), больше не годится.</summary>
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
        // Фон рамки берётся только со стартовой страницы и один раз: когда она загрузилась, дорисовалась и перестала меняться,
        // снимок фиксируется. До этого рамка не меняется: в ней картинка с прошлого раза (frame.png), и первые, недорисованные снимки
        // её только портили бы. Дорисованная стартовая такая же — не меняется и потом.
        if (_frameLocked || _ui.SidebarTint <= 0.001 || _sampling != null || !WindowShowing()) return;
        if (_active != null || _startLoadedAt is not { } loaded || _home is not { } home || home.CoreWebView2 is not { } cw) return;
        var now = DateTime.UtcNow;
        // От позднего из трёх: загрузилась, стала видна, показали окно. До этого страница могла не рисоваться.
        var since = new[] { loaded, _homeShownAt, _windowShownAt }.Max();
        var settled = now - since > TimeSpan.FromSeconds(_wallpaperShown ? 1.5 : 2.5);
        // Страница всё ещё меняется (часы, догружаются обои) — дольше этого не ждём: фиксируем, что есть.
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
            // Пока снимали, серию начали заново (обои пришли) — этот снимок устарел, его не фиксируем.
            if (!settled || !(stable || final) || generation != _tintGeneration) return;
            _frameLocked = true;
            var (picture, light) = sample;
            if (light)
            {
                TraceFrameChange("не окрашивается", "стартовая дорисована, она светлая");
                _frameLight = true;
                ApplyTint();
                if (IsIncognito) return; // картинки профиля меняют только его окна
                _savedFrames = SavedFrames.None;
                Session.Files?.Delete(FramePicture.File);
                Session.Files?.Delete(FramePicture.WindowFile);
                return;
            }
            var changed = _framePicture is not { } shown || _frameLight || !shown.Same(picture);
            var difference = _framePicture?.Difference(picture);
            var text = $"стартовая дорисована, отличие от картинки в рамке: {(difference is { } d ? $"среднее {d.Mean:0.0}, наибольшее {d.Max} из 255" : "картинки не было")}";
            if (!changed)
            {
                OpenTrace.Step($"рамка окна {_vw}: не меняется — {text}");
                if (_savedFrames.Own(maximized) == null) await SaveFrameAsync(picture, maximized); // была показана картинка окна другого вида
                return;
            }
            _frameLight = false;
            ShowFramePicture(picture, text);
            ApplyTint();
            await SaveFrameAsync(picture, maximized);
        }
        catch (Exception ex)
        {
            // Страница ещё не готова — попробуем при следующем замере. В журнал — только первый сбой за сеанс профиля.
            if (!_tintErrorLogged) { _tintErrorLogged = true; Journal.Log(ex); }
        }
        finally { if (_sampling == sampling) _sampling = null; }
    }

    private async Task SaveFrameAsync(FramePicture picture, bool maximized)
    {
        try
        {
            if (IsIncognito || Session.Files is not { } files) return;
            // Дополнительное окно другого размера не переписывает картинку основного: окна перекрашивали бы друг друга.
            if (!_isPrimary && _savedFrames.Own(maximized) is { } own && own.H != picture.H) return;
            _savedFrames = _savedFrames.With(maximized, picture);
            var png = await picture.ToPngAsync();
            if (Session.Files == files) files.Write(maximized ? FramePicture.File : FramePicture.WindowFile, png);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Окно развёрнуто или развернётся при первом показе.</summary>
    private bool MaximizedFrame => _maximizeOnShow || _presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Maximized;

    private string SavedText => $"сохранённая ({(_savedFrames.Own(MaximizedFrame) == null ? "окна другого вида" : MaximizedFrame ? "развёрнутого окна" : "окна обычного размера")})";

    /// <summary>Окно развернули или вернули к обычному размеру раньше, чем снята стартовая (так открывается профиль): поставить картинку этого вида.</summary>
    private void UseOwnFrame()
    {
        if (_closed || _frameLocked || _framePicture is not { } shown || shown != _savedFrames.Own(!MaximizedFrame)) return;
        if (_savedFrames.Own(MaximizedFrame) is { } own) ShowFramePicture(own, SavedText);
    }

    /// <summary>Открыли профиль или новое окно: рамка сразу такая, какой была в прошлый раз (<see cref="_savedFrames"/>), без проявления.</summary>
    private void OpenFrame()
    {
        ForgetFrame();
        _frameLight = false;
        _homeShownAt = default;
        _wasOnTab = true;
        if (_savedFrames.For(MaximizedFrame) is { } saved) { ShowFramePicture(saved, SavedText); return; }
        if (_framePicture == null) return;
        TraceFrameChange("картинка убрана", "у профиля её нет");
        _framePicture = null;
        _frameShow++;
        foreach (var image in new[] { _frameA, _frameB })
        {
            image.Source = null;
            Motion.SetOpacity(image, 0);
        }
    }

    /// <summary>Профиль закрывается: замеры его стартовой забываются. Картинка остаётся, пока новый профиль не поставит свою.</summary>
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

    /// <summary>Сменили адрес стартовой: открыть новую и снять с неё рамку заново.</summary>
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
