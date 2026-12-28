using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Input;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;
using WinUIEx;

namespace MyBrowser.Next;

/// <summary>
/// Попап приложения (вид — как ServicePopup в WPF-версии): шапка #111111 со значком, названием и кнопками,
/// под ней страница приложения; углы скруглены, вокруг — мягкая тень.
///
/// Всё это — одно окно: тень рисуется в нём же, на прозрачных полях вокруг попапа (поля сквозные для мыши,
/// кроме узкой полосы у края попапа — за неё меняют размер). Страницы всех открывавшихся приложений живут в окне
/// и только прячутся: переключение между приложениями мгновенное, без перезагрузки и без мигания.
/// </summary>
public sealed class AppPopupWindow : Window
{
    public const double Radius = 8, HeaderHeight = 30, MinW = 320, MinH = 360;
    private const double Grip = 6;

    private readonly nint _hwnd;
    private readonly Grid _root = new() { Background = new SolidColorBrush(Colors.Transparent) };
    private readonly Grid _shadowHost = new() { IsHitTestVisible = false };
    private readonly Grid _frame = new();
    private readonly Grid _host = new() { Background = Look.Brush(Look.ContentBg) };
    public DialogHost Dialogs { get; } = new();
    private readonly Image _icon = new() { Width = 16, Height = 16, Margin = new Thickness(11, 0, 8, 0) };
    private readonly Border _letter = new() { Width = 16, Height = 16, CornerRadius = new CornerRadius(8), Margin = new Thickness(11, 0, 8, 0) };
    private readonly TextBlock _letterText = new() { FontSize = 9, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Colors.White), HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock _name = new()
    {
        FontSize = 12.5,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        Foreground = Look.Brush(Look.Text),
        FontFamily = Look.UiFont,
        VerticalAlignment = VerticalAlignment.Center,
        TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly Grid _layoutButton;

    private readonly Compositor _c;
    private readonly CompositionRoundedRectangleGeometry _shadowShape;
    private readonly ShapeVisual _shadowShapes;
    private readonly SpriteVisual _shadowLayer; // тень по маске формы — не LayerVisual (тот пропадал при частичной перерисовке)
    private readonly CompositionVisualSurface _shapeSurface;
    private readonly DropShadow _shadow;

    private double _pad = 42;
    private double _scale = 1;
    private bool _menuOpen;
    /// <summary>Куда попап поставила программа и когда: смена масштаба сразу после этого — от переезда, окно возвращается на место.</summary>
    private Native.RECT _placed;
    private DateTime _placedAt;

    /// <summary>Приложение, которое сейчас показано (null — попап закрыт).</summary>
    public Site? Site { get; private set; }

    public bool IsOpen => Site != null;
    public bool MenuOpen => _menuOpen;
    public PopupLayout CurrentLayout { get; set; }

    /// <summary>Попап передвинули или изменили размер мышью — место запоминается.</summary>
    public event Action? PlaceChangedByUser;
    public event Action<PopupLayout>? LayoutChosen;
    public event Action? ReloadClicked;
    public event Action? ExpandClicked;
    public event Action? CloseClicked;

    /// <summary>Выезд и уход анимацией (настройка «Анимация выезда»); выключено — сразу.</summary>
    public bool Animated { get; set; }

    public nint Hwnd => _hwnd;

    public AppPopupWindow()
    {
        Title = L.T("app_popup.window_title");
        SystemBackdrop = new TransparentTintBackdrop();

        // Шапка: за неё попап перетаскивают.
        var header = new Grid { Height = HeaderHeight, Background = Look.Brush(Look.Bar) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _letter.Child = _letterText;
        var iconBox = new Grid();
        iconBox.Children.Add(_letter);
        iconBox.Children.Add(_icon);
        header.Children.Add(iconBox);
        Grid.SetColumn(_name, 1);
        header.Children.Add(_name);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center };
        _layoutButton = Look.IconButton("", 28, 24, 12, L.T("app_popup.layout_button"), ShowLayoutMenu);
        buttons.Children.Add(_layoutButton);
        buttons.Children.Add(Look.IconButton("", 28, 24, 12, L.T("common.reload"), () => ReloadClicked?.Invoke()));
        buttons.Children.Add(Look.IconButton("", 28, 24, 12, L.T("common.open_in_browser"), () => ExpandClicked?.Invoke()));
        buttons.Children.Add(Look.IconButton("", 28, 24, 10, L.T("common.close"), () => CloseClicked?.Invoke()));
        foreach (var button in buttons.Children.OfType<FrameworkElement>())
            Hint.Attach(button, (string)button.Tag, this, HintSide.Below);
        Grid.SetColumn(buttons, 2);
        header.Children.Add(buttons);
        header.PointerPressed += OnHeaderPressed;

        _frame.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _frame.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        _frame.Children.Add(header);
        Grid.SetRow(_host, 1);
        _frame.Children.Add(_host);
        ZoomPopup.Attach(_host, _host);
        // Окна-вопросы страницы приложения (alert, confirm) — над ней, в самом попапе (ScriptDialogs.HostFor).
        Grid.SetRow(Dialogs, 1);
        _frame.Children.Add(Dialogs);
        // Скругление и тонкая рамка — как у скруглённого окна Windows в WPF-версии; страница обрезается по углам.
        var frameBorder = new Border
        {
            CornerRadius = new CornerRadius(Radius),
            Background = Look.Brush(Look.Bar),
            BorderBrush = new SolidColorBrush(Windows.UI.Color.FromArgb(255, 0x3A, 0x3A, 0x3A)),
            BorderThickness = new Thickness(1),
            Child = _frame,
        };
        _frameBorder = frameBorder;

        _root.Children.Add(_shadowHost);
        _root.Children.Add(frameBorder);
        AddGrips();
        Content = _root;
        MainWindow.AttachProfileHotkey(_root); // Alt+S, когда клавиатура у рамки окна, а не у страницы

        _hwnd = WindowNative.GetWindowHandle(this);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.SetBorderAndTitleBar(false, false);
            op.IsResizable = false;
            op.IsMaximizable = false;
            op.IsMinimizable = false;
            op.IsAlwaysOnTop = true;
        }
        // После настроек WinUI: они возвращают окну рамку, а от неё — белые полосы по краям.
        Native.MakeOverlay(_hwnd, noActivate: false);
        // Попап поставили на монитор с другим масштабом — обратно на посчитанное место. Перетащили мышью на другой
        // монитор — размер подбирает Windows (попап остаётся того же размера в единицах), пересчитываются поля под тень.
        DpiGuard.Attach(_hwnd, () => DateTime.UtcNow - _placedAt < TimeSpan.FromSeconds(1.5) ? _placed : null, scale =>
        {
            _scale = scale;
            UpdateHitRect();
        });

        // Тень: скруглённый прямоугольник под попапом в слое с тенью.
        _c = Motion.VisualOf(_shadowHost).Compositor;
        _shadowShape = _c.CreateRoundedRectangleGeometry();
        _shadowShape.CornerRadius = new Vector2((float)Radius);
        var shape = _c.CreateSpriteShape(_shadowShape);
        shape.FillBrush = _c.CreateColorBrush(Look.ContentBg);
        _shadowShapes = _c.CreateShapeVisual();
        _shadowShapes.Shapes.Add(shape);
        _shadow = _c.CreateDropShadow();
        _shadow.Color = Colors.Black;
        _shapeSurface = _c.CreateVisualSurface();
        _shapeSurface.SourceVisual = _shadowShapes;
        _shadow.Mask = _c.CreateSurfaceBrush(_shapeSurface);
        _shadowLayer = _c.CreateSpriteVisual();
        _shadowLayer.Shadow = _shadow;
        var container = _c.CreateContainerVisual();
        container.Children.InsertAtTop(_shadowLayer);
        container.Children.InsertAtTop(_shadowShapes);
        ElementCompositionPreview.SetElementChildVisual(_shadowHost, container);
        _root.SizeChanged += (_, _) => UpdateShadow();

        AppWindow.Show(false);
        Native.Cloak(_hwnd, true);
        Motion.SetOpacity(_root, 0);
    }

    private readonly Border _frameBorder;

    public void ApplySettings(UiSettings s)
    {
        var size = Math.Clamp(s.PopupShadowSize, 0, 120);
        _pad = Math.Ceiling(size) + 2;
        _frameBorder.Margin = new Thickness(_pad);
        _shadow.BlurRadius = (float)size;
        _shadow.Opacity = (float)Math.Clamp(s.PopupShadowOpacity, 0, 1);
        UpdateShadow();
    }

    private void UpdateShadow()
    {
        var w = (float)Math.Max(0, _root.ActualWidth - 2 * _pad);
        var h = (float)Math.Max(0, _root.ActualHeight - 2 * _pad);
        _shadowShape.Offset = new Vector2((float)_pad);
        _shadowShape.Size = new Vector2(w, h);
        _shadowShapes.Size = _shadowLayer.Size = _shapeSurface.SourceSize = new Vector2((float)_root.ActualWidth, (float)_root.ActualHeight);
    }

    // ───────────────────────────── место попапа ─────────────────────────────

    /// <summary>Прямоугольник самого попапа на экране (без полей под тень), в пикселях.</summary>
    public Native.RECT PopupRect
    {
        get
        {
            Native.GetWindowRect(_hwnd, out var r);
            var p = (int)Math.Round(_pad * _scale);
            return new Native.RECT { Left = r.Left + p, Top = r.Top + p, Right = r.Right - p, Bottom = r.Bottom - p };
        }
    }

    /// <summary>Курсор над попапом или над полосой у его края (за неё меняют размер). Вызывается и из потока хука.</summary>
    public bool HitTest(Native.POINT p) => IsOpen && _hitRect.Contains(p);

    private Native.RECT _hitRect;

    private void UpdateHitRect()
    {
        _hitRect = PopupRect.Inflate((int)Math.Ceiling(Grip * _scale));
    }

    public void SetInteractive(bool on) => Native.SetClickThrough(_hwnd, !on);

    /// <summary>Ставит попап: прямоугольник самого попапа в пикселях экрана.</summary>
    public void Place(Native.RECT popup, double scale)
    {
        _scale = scale;
        var p = (int)Math.Round(_pad * scale);
        _placed = new Native.RECT { Left = popup.Left - p, Top = popup.Top - p, Right = popup.Right + p, Bottom = popup.Bottom + p };
        _placedAt = DateTime.UtcNow;
        AppWindow.MoveAndResize(new RectInt32(_placed.Left, _placed.Top, _placed.Width, _placed.Height));
        DpiGuard.Recheck(_hwnd, _placed);
        _scale = scale; // переезд мог сменить его в обработчике масштаба — попап посчитан под этот монитор
        UpdateHitRect();
    }

    // ───────────────────────────── показ, смена приложения, скрытие ─────────────────────────────

    /// <summary>
    /// Показывает приложение. Если попап уже открыт с другим — новая страница проявляется поверх старой
    /// (без закрытия и открытия окна). <paramref name="slideFrom"/> — откуда выезжает при открытии (в единицах интерфейса).
    /// </summary>
    public void Show(Site site, Vector3 slideFrom)
    {
        var wasOpen = IsOpen;
        var previous = Site;
        if (previous != null && previous != site) previous.IsInPopup = false;
        if (previous != null) previous.Changed -= UpdateHeader;
        Site = site;
        site.IsInPopup = true;
        site.Changed += UpdateHeader; // переименовали, догрузился значок — шапка меняется сразу
        UpdateHeader();
        // Окно, у которого была клавиатура до открытия попапа: после закрытия она вернётся ему.
        if (!wasOpen)
        {
            var fg = Native.GetForegroundWindow();
            _returnFocusTo = fg != _hwnd ? fg : 0;
        }

        var view = site.MoveTo(_host);
        // Новая страница — наверх, старая прячется, когда новая проявилась.
        _host.Children.Remove(view);
        _host.Children.Add(view);
        PageHost.MoveTo(view, _hwnd);
        view.Visibility = Visibility.Visible;
        if (wasOpen && previous != site)
        {
            Motion.SetOpacity(view, 0);
            Motion.Fade(view, 1, TimeSpan.FromMilliseconds(120), () =>
            {
                foreach (var other in _host.Children.OfType<WebView2>())
                    ImageDrag.WhenFree(other, () => { if (other != Site?.View) other.Visibility = Visibility.Collapsed; });
            });
        }
        else
        {
            Motion.SetOpacity(view, 1);
            foreach (var other in _host.Children.OfType<WebView2>())
                if (other != view) other.Visibility = Visibility.Collapsed;
        }

        if (!wasOpen)
        {
            Native.Cloak(_hwnd, false);
            Native.RaiseTopmost(_hwnd);
            if (!Animated)
            {
                // Настройка «Анимация выезда» выключена — появляется сразу.
                Motion.SetOpacity(_root, 1);
                Motion.SetTranslation(_root, Vector3.Zero);
                Motion.SetScale(_root, 1);
            }
            else
            {
            // Появление: короткое проявление и сдвиг со стороны панели.
            Motion.SetOpacity(_root, 0);
            Motion.SetTranslation(_root, slideFrom);
            Motion.SetScale(_root, 0.98f);
            Motion.Fade(_root, 1, Motion.Show);
            Motion.Translate(_root, Vector3.Zero, Motion.Show);
            Motion.Scale(_root, 1, Motion.Show);
            }
        }
        Activate();
        Native.SetForegroundWindow(_hwnd);
        UpdateHitRect();
        view.Focus(FocusState.Programmatic);
    }

    private nint _returnFocusTo;

    /// <summary>Имя и значок приложения в шапке.</summary>
    private void UpdateHeader()
    {
        if (Site is not { } site) return;
        _name.Text = site.Name;
        _icon.Source = site.Icon;
        _icon.Visibility = site.Icon != null ? Visibility.Visible : Visibility.Collapsed;
        _letter.Visibility = site.Icon == null ? Visibility.Visible : Visibility.Collapsed;
        _letter.Background = new SolidColorBrush(site.LetterColor);
        _letterText.Text = site.Letter;
    }

    /// <summary>Загружает страницу приложения заранее, не показывая попап.</summary>
    public void Preload(Site site) => site.MoveTo(_host);

    /// <summary>Страница приложения остаётся жить в попапе (спрятанной) — окно приложения закрыли, а оно «держится в памяти».</summary>
    public void Keep(Site site)
    {
        var view = site.MoveTo(_host);
        if (Site != site) view.Visibility = Visibility.Collapsed;
    }

    /// <summary>Страница приложения лежит в этом попапе.</summary>
    public bool Holds(Site site) => site.View != null && site.View.Parent == _host;

    /// <summary>Отдаёт страницу приложения (она уходит в отдельное окно); если попап показывает её — прячет.</summary>
    public void Release(Site site)
    {
        if (site.View is not { } view || view.Parent != _host) return;
        _host.Children.Remove(view);
    }

    /// <summary>Прячет попап (страницы остаются в памяти).</summary>
    public void HidePopup(Vector3 slideTo)
    {
        if (Site is not { } site) return;
        Hint.HideNow();
        site.Changed -= UpdateHeader;
        site.IsInPopup = false;
        Site = null;
        SetInteractive(false);
        // Клавиатура — окну, которое было активным до попапа (если попап всё ещё её держит), а не «в никуда».
        if (_returnFocusTo != 0 && Native.GetForegroundWindow() == _hwnd && Native.IsWindowVisible(_returnFocusTo))
            Native.SetForegroundWindow(_returnFocusTo);
        _returnFocusTo = 0;
        void Finish()
        {
            if (IsOpen) return;
            // Открыт системный диалог попапа («Сохранить как»): Windows спрятала бы его вместе с окном-владельцем. Попап уже прозрачный — ждём ответа.
            if (!Native.IsWindowEnabled(_hwnd)) { _ = Task.Delay(200).ContinueWith(_ => UiThread.Post(Finish)); return; }
            Native.Cloak(_hwnd, true);
            foreach (var v in _host.Children.OfType<WebView2>()) ImageDrag.WhenFree(v, () => { if (!IsOpen) v.Visibility = Visibility.Collapsed; });
        }
        if (!Animated) { Motion.SetOpacity(_root, 0); Finish(); return; }
        Motion.Translate(_root, slideTo, Motion.Hide);
        Motion.Fade(_root, 0, Motion.Hide, Finish);
    }

    // ───────────────────────────── перетаскивание и размер ─────────────────────────────

    private void OnHeaderPressed(object sender, PointerRoutedEventArgs e)
    {
        if (!e.GetCurrentPoint(_root).Properties.IsLeftButtonPressed) return;
        // Нажали на кнопку в шапке — это не перетаскивание.
        if (e.OriginalSource is DependencyObject d && IsInside(d, _layoutButton.Parent as UIElement)) return;
        var before = PopupRect;
        _placedAt = DateTime.MinValue; // дальше место выбирает пользователь
        Native.DragMove(_hwnd); // возвращается, когда кнопку отпустили
        var after = PopupRect;
        UpdateHitRect();
        if (before.Left != after.Left || before.Top != after.Top) PlaceChangedByUser?.Invoke();
    }

    private static bool IsInside(DependencyObject d, UIElement? container)
    {
        for (var x = d; x != null; x = VisualTreeHelper.GetParent(x))
            if (x == container) return true;
        return false;
    }

    /// <summary>Невидимые полосы по краям попапа и углы: за них меняют размер.</summary>
    private void AddGrips()
    {
        (HorizontalAlignment H, VerticalAlignment V, Native.SizeEdge Edge, InputSystemCursorShape Cursor)[] grips =
        [
            (HorizontalAlignment.Stretch, VerticalAlignment.Top, Native.SizeEdge.Top, InputSystemCursorShape.SizeNorthSouth),
            (HorizontalAlignment.Stretch, VerticalAlignment.Bottom, Native.SizeEdge.Bottom, InputSystemCursorShape.SizeNorthSouth),
            (HorizontalAlignment.Left, VerticalAlignment.Stretch, Native.SizeEdge.Left, InputSystemCursorShape.SizeWestEast),
            (HorizontalAlignment.Right, VerticalAlignment.Stretch, Native.SizeEdge.Right, InputSystemCursorShape.SizeWestEast),
            (HorizontalAlignment.Left, VerticalAlignment.Top, Native.SizeEdge.TopLeft, InputSystemCursorShape.SizeNorthwestSoutheast),
            (HorizontalAlignment.Right, VerticalAlignment.Bottom, Native.SizeEdge.BottomRight, InputSystemCursorShape.SizeNorthwestSoutheast),
            (HorizontalAlignment.Right, VerticalAlignment.Top, Native.SizeEdge.TopRight, InputSystemCursorShape.SizeNortheastSouthwest),
            (HorizontalAlignment.Left, VerticalAlignment.Bottom, Native.SizeEdge.BottomLeft, InputSystemCursorShape.SizeNortheastSouthwest),
        ];
        foreach (var g in grips)
        {
            var corner = g.H != HorizontalAlignment.Stretch && g.V != VerticalAlignment.Stretch;
            var grip = new GripArea(g.Cursor)
            {
                HorizontalAlignment = g.H,
                VerticalAlignment = g.V,
                Background = new SolidColorBrush(Colors.Transparent),
                Width = g.H == HorizontalAlignment.Stretch ? double.NaN : (corner ? 2 * Grip + 10 : 2 * Grip),
                Height = g.V == VerticalAlignment.Stretch ? double.NaN : (corner ? 2 * Grip + 10 : 2 * Grip),
            };
            var edge = g.Edge;
            grip.PointerPressed += (_, e) =>
            {
                if (!e.GetCurrentPoint(_root).Properties.IsLeftButtonPressed) return;
                e.Handled = true;
                StartResize(edge);
            };
            _grips.Add((grip, g.H, g.V));
            _root.Children.Add(grip);
        }
        _root.SizeChanged += (_, _) => PlaceGrips();
    }

    private readonly List<(FrameworkElement Grip, HorizontalAlignment H, VerticalAlignment V)> _grips = new();

    /// <summary>Полосы лежат на краю попапа: половина — на попапе, половина — на поле под тень.</summary>
    private void PlaceGrips()
    {
        var inset = Math.Max(0, _pad - Grip);
        foreach (var (grip, h, v) in _grips)
        {
            var corner = h != HorizontalAlignment.Stretch && v != VerticalAlignment.Stretch;
            var along = corner ? 0 : _pad + Radius;
            grip.Margin = new Thickness(
                h == HorizontalAlignment.Right ? 0 : (h == HorizontalAlignment.Left ? inset : along),
                v == VerticalAlignment.Bottom ? 0 : (v == VerticalAlignment.Top ? inset : along),
                h == HorizontalAlignment.Left ? 0 : (h == HorizontalAlignment.Right ? inset : along),
                v == VerticalAlignment.Top ? 0 : (v == VerticalAlignment.Bottom ? inset : along));
        }
    }

    /// <summary>Меняет размер, пока кнопка мыши зажата: окно следует за курсором, не меньше 320×360.</summary>
    private void StartResize(Native.SizeEdge edge)
    {
        var start = Native.Cursor();
        _placedAt = DateTime.MinValue;
        Native.GetWindowRect(_hwnd, out var r0);
        var minW = (int)Math.Round((MinW + 2 * _pad) * _scale);
        var minH = (int)Math.Round((MinH + 2 * _pad) * _scale);
        var timer = DispatcherQueue.CreateTimer();
        timer.Interval = TimeSpan.FromMilliseconds(8);
        var last = start;
        timer.Tick += (_, _) =>
        {
            var p = Native.Cursor();
            if (!Native.MouseButtonDown())
            {
                timer.Stop();
                UpdateHitRect();
                PlaceChangedByUser?.Invoke();
                return;
            }
            if (p.X == last.X && p.Y == last.Y) return;
            last = p;
            int dx = p.X - start.X, dy = p.Y - start.Y;
            int l = r0.Left, t = r0.Top, rr = r0.Right, b = r0.Bottom;
            if (edge is Native.SizeEdge.Left or Native.SizeEdge.TopLeft or Native.SizeEdge.BottomLeft) l = Math.Min(r0.Left + dx, rr - minW);
            if (edge is Native.SizeEdge.Right or Native.SizeEdge.TopRight or Native.SizeEdge.BottomRight) rr = Math.Max(r0.Right + dx, l + minW);
            if (edge is Native.SizeEdge.Top or Native.SizeEdge.TopLeft or Native.SizeEdge.TopRight) t = Math.Min(r0.Top + dy, b - minH);
            if (edge is Native.SizeEdge.Bottom or Native.SizeEdge.BottomLeft or Native.SizeEdge.BottomRight) b = Math.Max(r0.Bottom + dy, t + minH);
            AppWindow.MoveAndResize(new RectInt32(l, t, rr - l, b - t));
        };
        timer.Start();
    }

    /// <summary>Невидимая полоса с курсором «изменить размер».</summary>
    private sealed partial class GripArea : Grid
    {
        public GripArea(InputSystemCursorShape cursor) => ProtectedCursor = InputSystemCursor.Create(cursor);
    }

    // ───────────────────────────── меню расположения ─────────────────────────────

    private void ShowLayoutMenu()
    {
        (string Text, PopupLayout Layout)[] items =
        [
            (L.T("app_popup.layout_narrow"), PopupLayout.CenterCompact),
            (L.T("app_popup.layout_wide_start"), PopupLayout.WideStart),
            (L.T("app_popup.layout_wide_center"), PopupLayout.WideCenter),
            (L.T("app_popup.layout_tall_center"), PopupLayout.TallCenter),
            (L.T("app_popup.layout_window"), PopupLayout.Fullscreen),
        ];
        var menu = Look.Menu(items.Select(i => new Look.MenuItem(i.Text, i.Layout == CurrentLayout, () => LayoutChosen?.Invoke(i.Layout))),
            () => _menuOpen = false);
        _menuOpen = true;
        menu.ShowAt(_layoutButton);
    }

    /// <summary>Перед выходом: страницы закрываются штатно, движок дописывает данные.</summary>
    public void Shutdown()
    {
        foreach (var v in _host.Children.OfType<PageView>().ToList()) // именно PageView: у него свой Close
        {
            try { v.Close(); } catch (Exception ex) { Journal.Log(ex); }
        }
        Close();
    }
}
