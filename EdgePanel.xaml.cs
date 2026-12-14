using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Всплывающая панель — панель-«чёлка» с приложениями у края экрана (см. словарь понятий в Models.cs). Окно стоит на месте и всегда размером с открытую панель;
/// при открытии и закрытии меняется только нарисованный контур (пружинная анимация), поэтому ничего не прыгает.
/// Прозрачная часть окна пропускает щелчки насквозь.
/// </summary>
public partial class EdgePanel : Window
{
    private const double HandleLength = 84, HandleDepth = 5, SlideDistance = 10;

    /// <summary>
    /// Сколько ручка перетаскивания добавляет к длине панели на каждом конце; браться за неё можно ещё на GripReach
    /// дальше — в отступе у конца панели (так панель не длиннее, чем нужно, а ручка не узкая).
    /// </summary>
    private const double GripLength = 7, GripReach = 7;

    private readonly SpringMotion _motion = new();
    private UiSettings _s = new();
    private double _openLength, _openDepth;
    private bool _handleVisible = true;
    private Native.RECT _placedRect;

    // Тень панели — отдельное окно под ней с тем же контуром.
    private readonly NotchSurface _shadowShape = new();
    private readonly ShadowWindow _shadow;
    private IntPtr _shadowAbove;

    public event Action<PinnedSite>? SiteClicked;
    public event Action? OpenClicked;

    /// <summary>Размер панели изменился (добавили или убрали сайт): её нужно поставить заново.</summary>
    public event Action? LayoutChanged;

    /// <summary>Панель взяли за ручку на конце и тащат: начало, каждое движение (курсор в пикселях экрана) и конец.</summary>
    public event Action? MoveStarted;
    public event Action<Native.POINT>? MoveDragged;
    public event Action? MoveEnded;

    /// <summary>Панель сейчас перетаскивают за ручку.</summary>
    public bool Moving { get; private set; }

    public EdgeSide Side => _s.EdgeSide;
    public bool IsOpen { get; private set; }

    /// <summary>Монитор, у края которого стоит панель.</summary>
    public Native.Monitor? Monitor { get; private set; }

    private readonly ExtraApps _extra;
    private readonly HoverFlyout _flyout;

    public EdgePanel(IEnumerable<PinnedSite> sites, ExtraApps extra)
    {
        InitializeComponent();
        _extra = extra;
        MoreCell.DataContext = extra;
        ExtraList.ItemsSource = extra.Items;
        _flyout = new HoverFlyout(MoreCell, ExtraFlyout);
        MoreCell.MouseEnter += (s, e) => { Tile_MouseEnter(s, e); MoreHighlight.Background = (Brush)Resources["TileHoverBrush"]; };
        MoreCell.MouseLeave += (s, e) => { Tile_MouseLeave(s, e); MoreHighlight.Background = Brushes.Transparent; };
        extra.Items.CollectionChanged += (_, _) => QueueRelayout();
        MoreCell.Visibility = extra.HasAny ? Visibility.Visible : Visibility.Collapsed;
        _shadowShape.SetColor(Colors.Black, 1);
        _shadowShape.Glass = false;
        _shadow = new ShadowWindow(_shadowShape);
        Closed += (_, _) => _shadow.Close();
        SitesList.ItemsSource = sites;
        // Файлы над иконкой: курсор «откроется в приложении», а не «нельзя»; отпустили на иконке — приложение открывается.
        FileDropHint.Attach(SitesList, site => SiteClicked?.Invoke(site));
        FileDropHint.Attach(ExtraList, site => SiteClicked?.Invoke(site));
        if (sites is INotifyCollectionChanged changes)
            changes.CollectionChanged += (_, _) => QueueRelayout();

        Surface.ContourChanged += SyncContent;

        // Свет под курсором: проявляется при наведении и следует за мышью.
        Root.MouseMove += (_, e) => Surface.SetLight(e.GetPosition(Surface));
        Root.MouseEnter += (_, e) => { Surface.SetLight(e.GetPosition(Surface)); FadeGlow(1, 260); };
        Root.MouseLeave += (_, _) => FadeGlow(0, 420);
        SourceInitialized += (_, _) => Native.MakeNoActivate(this);
    }

    // ───────────────────────────── настройка и размеры ─────────────────────────────

    public void Configure(UiSettings s)
    {
        _s = s;
        var vertical = s.EdgeSide is EdgeSide.Left or EdgeSide.Right;

        SitesList.ItemsPanel = (ItemsPanelTemplate)Resources[vertical ? "VerticalItems" : "HorizontalItems"];
        Stack.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;

        var tile = Math.Clamp(s.TileSize, 24, 96);
        var gap = Math.Clamp(s.TileGap, 0, 40);
        var cell = tile + gap;
        Resources["TileSize"] = tile;
        // Кнопка «Открыть браузер» стоит в такой же ячейке, а расстояние до неё задаётся отдельно.
        var openShift = Math.Clamp(s.OpenButtonGap, 0, 60) - gap;
        OpenCell.Margin = vertical ? new Thickness(0, openShift, 0, 0) : new Thickness(openShift, 0, 0, 0);
        // Иконку можно сделать больше или меньше — ячейка и сама панель от этого не меняются.
        var icon = Math.Clamp(s.IconSize, 12, 64);
        Resources["IconSize"] = icon;
        // Подсветка под курсором — небольшой круг вокруг иконки, не во всю высоту панели.
        Resources["HighlightSize"] = icon + 8;
        var badge = Math.Clamp(s.BadgeSize, 10, 28);
        Resources["BadgeSize"] = badge;
        Resources["BadgeRadius"] = new CornerRadius(badge / 2);
        Resources["BadgeFontSize"] = Math.Round(badge * 0.57, 1);
        Resources["BadgeBorder"] = new Thickness(badge >= 14 ? 1.5 : 1);
        Resources["OpenButtonSize"] = Math.Clamp(s.OpenButtonSize, 8, 36);
        Resources["CellWidth"] = vertical ? tile : cell;
        Resources["CellHeight"] = vertical ? cell : tile;
        Resources["TileRadius"] = new CornerRadius(tile / 2);

        // Ручки перетаскивания — на обоих концах панели, поперёк неё — короткая чёрточка, видная при наведении.
        foreach (var (grip, mark) in new[] { (GripStart, GripStartMark), (GripEnd, GripEndMark) })
        {
            grip.Width = vertical ? tile : GripLength + GripReach;
            grip.Height = vertical ? GripLength + GripReach : tile;
            var outward = grip == GripStart ? -GripReach : 0;
            var outwardEnd = grip == GripEnd ? -GripReach : 0;
            grip.Margin = vertical ? new Thickness(0, outward, 0, outwardEnd) : new Thickness(outward, 0, outwardEnd, 0);
            mark.Width = vertical ? 14 : 3;
            mark.Height = vertical ? 3 : 14;
            // Чёрточка ближе к краю экрана и прижата к соседнему значку (а не посередине ручки).
            var inner = grip == GripStart; // у начальной ручки значки — дальше по панели
            mark.HorizontalAlignment = vertical
                ? (s.EdgeSide == EdgeSide.Left ? HorizontalAlignment.Left : HorizontalAlignment.Right)
                : (inner ? HorizontalAlignment.Right : HorizontalAlignment.Left);
            mark.VerticalAlignment = vertical
                ? (inner ? VerticalAlignment.Bottom : VerticalAlignment.Top)
                : (s.EdgeSide == EdgeSide.Top ? VerticalAlignment.Top : VerticalAlignment.Bottom);
            const double toEdge = 4, toIcon = -2; // отрицательный — заходит в зазор ячейки значка
            mark.Margin = s.EdgeSide switch
            {
                EdgeSide.Left => inner ? new Thickness(toEdge, 0, 0, toIcon) : new Thickness(toEdge, toIcon, 0, 0),
                EdgeSide.Right => inner ? new Thickness(0, 0, toEdge, toIcon) : new Thickness(0, toIcon, toEdge, 0),
                EdgeSide.Top => inner ? new Thickness(0, toEdge, toIcon, 0) : new Thickness(toIcon, toEdge, 0, 0),
                _ => inner ? new Thickness(0, 0, toIcon, toEdge) : new Thickness(toIcon, 0, 0, toEdge),
            };
        }

        var panelColor = ParseColor(s.PanelColor, Colors.Black);
        Resources["PanelBrush"] = Frozen(new SolidColorBrush(panelColor));
        // Счётчик прижат к иконке и не выходит за край квадратика — значит, и за край панели и экрана.
        var inset = Math.Max(0, (tile - icon) / 2 - 6);
        var (bh, bv, bm) = BadgeLayout.For(s.BadgeCorner, inset, 0);
        Resources["BadgeH"] = bh;
        Resources["BadgeV"] = bv;
        Resources["BadgeMargin"] = bm;
        Resources["PanelBadgeBrush"] = Frozen(new SolidColorBrush(ParseColor(s.BadgeColor, Color.FromRgb(0xE5, 0x48, 0x4D))));
        Resources["TileBrush"] = Frozen(new SolidColorBrush(Colors.Transparent));
        Resources["TileHoverBrush"] = Frozen(new SolidColorBrush(Lighten(panelColor, 22)));
        Resources["TileActiveBrush"] = Frozen(new SolidColorBrush(Lighten(panelColor, 40)));

        // Загруженное приложение: полоска со стороны края экрана или приглушённые незагруженные.
        var bar = s.LoadedStyle == LoadedStyle.Bar;
        Resources["LoadedBarVisibility"] = bar ? Visibility.Visible : Visibility.Collapsed;
        Resources["UnloadedOpacity"] = bar ? 1.0 : 0.45;
        Resources["LoadedBarWidth"] = vertical ? 3.0 : 8.0;
        Resources["LoadedBarHeight"] = vertical ? 8.0 : 3.0;
        Resources["LoadedBarH"] = s.EdgeSide switch
        {
            EdgeSide.Left => HorizontalAlignment.Left,
            EdgeSide.Right => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center,
        };
        Resources["LoadedBarV"] = s.EdgeSide switch
        {
            EdgeSide.Top => VerticalAlignment.Top,
            EdgeSide.Bottom => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center,
        };
        Resources["LoadedBarMargin"] = new Thickness(1);

        // Список дополнительных приложений — столбиком, выпадает от «⋯» внутрь экрана.
        ExtraList.Resources["CellWidth"] = tile;
        ExtraList.Resources["CellHeight"] = cell;
        ExtraList.Resources["LoadedBarWidth"] = 3.0;
        ExtraList.Resources["LoadedBarHeight"] = 8.0;
        ExtraList.Resources["LoadedBarH"] = HorizontalAlignment.Left;
        ExtraList.Resources["LoadedBarV"] = VerticalAlignment.Center;
        ExtraList.Resources["LoadedBarMargin"] = new Thickness(-3, 0, 0, 0);
        // Открытое приложение выделено так же, как на боковой панели (вид — из настроек).
        Theme.ApplyActiveLook(Resources, s, barAcross: !vertical, highlight: icon + 8);
        Theme.ApplyActiveLook(ExtraList.Resources, s, barAcross: false, highlight: icon + 8);
        ExtraFlyout.Placement = s.EdgeSide switch
        {
            EdgeSide.Top => System.Windows.Controls.Primitives.PlacementMode.Bottom,
            EdgeSide.Bottom => System.Windows.Controls.Primitives.PlacementMode.Top,
            EdgeSide.Left => System.Windows.Controls.Primitives.PlacementMode.Right,
            _ => System.Windows.Controls.Primitives.PlacementMode.Left,
        };
        // Маленький зазор между панелью и попапом «⋯», чтобы они не слипались.
        const double flyoutGap = 4;
        ExtraFlyout.HorizontalOffset = s.EdgeSide switch { EdgeSide.Left => flyoutGap, EdgeSide.Right => -flyoutGap, _ => 0 };
        ExtraFlyout.VerticalOffset = s.EdgeSide switch { EdgeSide.Top => flyoutGap, EdgeSide.Bottom => -flyoutGap, _ => 0 };

        Surface.Side = s.EdgeSide;
        Surface.Radius = s.PanelRadius;
        Surface.Notch = s.PanelNotch;
        Surface.Glass = s.PanelGlass;
        Surface.GlowIntensity = s.GlowIntensity;
        Surface.SetColor(panelColor, s.PanelOpacity);
        // Попап дополнительных приложений выглядит как сама панель: тот же цвет, прозрачность и скругление, без обводки.
        var flyoutColor = panelColor;
        flyoutColor.A = (byte)Math.Round(255 * Math.Clamp(s.PanelOpacity, 0.05, 1));
        ExtraBox.Background = Frozen(new SolidColorBrush(flyoutColor));
        ExtraBox.CornerRadius = new CornerRadius(Math.Min(s.PanelRadius, tile / 2 + 4));
        _shadowShape.Side = s.EdgeSide;
        _shadowShape.Radius = s.PanelRadius;
        _shadowShape.Notch = s.PanelNotch;
        _shadow.Configure(s.PanelShadowOpacity, s.PanelShadowSize);

        // Содержимое прижато к краю экрана, отступ от края — как у дальнего края.
        var pad = Math.Clamp(s.PanelPadding, 0, 40);
        Stack.HorizontalAlignment = s.EdgeSide switch
        {
            EdgeSide.Left => HorizontalAlignment.Left,
            EdgeSide.Right => HorizontalAlignment.Right,
            _ => HorizontalAlignment.Center,
        };
        Stack.VerticalAlignment = s.EdgeSide switch
        {
            EdgeSide.Top => VerticalAlignment.Top,
            EdgeSide.Bottom => VerticalAlignment.Bottom,
            _ => VerticalAlignment.Center,
        };
        Stack.Margin = s.EdgeSide switch
        {
            EdgeSide.Left => new Thickness(pad, 0, 0, 0),
            EdgeSide.Right => new Thickness(0, 0, pad, 0),
            EdgeSide.Top => new Thickness(0, pad, 0, 0),
            _ => new Thickness(0, 0, 0, pad),
        };

        var k = Math.Clamp(s.EdgeScale, 0.5, 3);
        Root.LayoutTransform = new ScaleTransform(k, k);
        ExtraBox.LayoutTransform = new ScaleTransform(k, k);
        _shadowShape.LayoutTransform = new ScaleTransform(k, k);

        MeasurePanel();
        SnapToState();
    }

    private bool _relayoutQueued;

    /// <summary>
    /// Приложения добавили или убрали (часто пачкой — при перестановке, смене профиля): размер панели пересчитываем
    /// один раз, когда пачка закончилась. Открытая панель плавно меняет длину, а ставит её заново EdgeController (LayoutChanged).
    /// </summary>
    private void QueueRelayout()
    {
        if (_relayoutQueued) return;
        _relayoutQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _relayoutQueued = false;
            MoreCell.Visibility = _extra.HasAny ? Visibility.Visible : Visibility.Collapsed;
            if (!_extra.HasAny) _flyout.Close();
            MeasurePanel();
            if (IsOpen)
            {
                _motion.Go(Surface, NotchSurface.LengthProperty, _openLength, Math.Max(160, Duration * 0.6));
                _motion.Go(Surface, NotchSurface.DepthProperty, _openDepth, Math.Max(160, Duration * 0.6));
            }
            else
            {
                _motion.Go(Surface, NotchSurface.LengthProperty, ClosedLength, Math.Max(160, Duration * 0.6));
            }
            _motion.OnComplete(() => { });
            LayoutChanged?.Invoke();
        });
    }

    /// <summary>Пересчитывает размер открытой панели по числу сервисов.</summary>
    private void MeasurePanel()
    {
        var tile = Math.Clamp(_s.TileSize, 24, 96);
        var gap = Math.Clamp(_s.TileGap, 0, 40);
        var cell = tile + gap;
        var pad = Math.Clamp(_s.PanelPadding, 0, 40);
        var count = SitesList.Items.Count + 1 + (_extra.HasAny ? 1 : 0); // + «⋯» и кнопка «открыть браузер»
        var openShift = Math.Clamp(_s.OpenButtonGap, 0, 60) - gap;

        _openDepth = tile + 2 * pad;
        var shoulder = _s.PanelNotch ? Math.Min(16, _openDepth * 0.36) : 0;
        _openLength = Math.Max(cell, count * cell + openShift) + 2 * GripLength + 2 * pad + 2 * shoulder;

        var k = Math.Clamp(_s.EdgeScale, 0.5, 3);
        var vertical = _s.EdgeSide is EdgeSide.Left or EdgeSide.Right;
        Width = (vertical ? _openDepth : _openLength) * k;
        Height = (vertical ? _openLength : _openDepth) * k;
    }

    private double ClosedLength => Math.Min(HandleLength, _openLength);
    private double ClosedDepth => _handleVisible && _s.ShowHandle ? HandleDepth : 0;
    private double Duration => Math.Clamp(_s.AnimationMs, 0, 2000);

    // ───────────────────────────── место на экране ─────────────────────────────

    /// <summary>Ставит панель (пока закрытую) к краю монитора со сдвигом из настроек.</summary>
    public void Park(Native.Monitor m)
    {
        Monitor = m;
        var k = Math.Clamp(_s.EdgeScale, 0.5, 3);
        var vertical = _s.EdgeSide is EdgeSide.Left or EdgeSide.Right;
        int w = (int)Math.Ceiling((vertical ? _openDepth : _openLength) * k * m.Scale);
        int h = (int)Math.Ceiling((vertical ? _openLength : _openDepth) * k * m.Scale);

        // Вдоль края — в пределах рабочей области (не заезжая под панель задач), сдвиг от центра к углам.
        var offset = Math.Clamp(_s.EdgeOffset, -1, 1);
        int Along(int start, int length, int size) =>
            start + (int)Math.Round(Math.Max(0, length - size) * (offset + 1) / 2);

        int x, y;
        switch (_s.EdgeSide)
        {
            case EdgeSide.Left: x = m.Bounds.Left; y = Along(m.Work.Top, m.Work.Height, h); break;
            case EdgeSide.Right: x = m.Bounds.Right - w; y = Along(m.Work.Top, m.Work.Height, h); break;
            case EdgeSide.Top: y = m.Bounds.Top; x = Along(m.Work.Left, m.Work.Width, w); break;
            default: y = m.Bounds.Bottom - h; x = Along(m.Work.Left, m.Work.Width, w); break;
        }

        _placedRect = new Native.RECT { Left = x, Top = y, Right = x + w, Bottom = y + h };
        if (!IsVisible) Show();
        Native.MoveTopmost(this, x, y, w, h);
        UpdateShadow();

        // При переходе на монитор с другим масштабом Windows может подправить размер окна: ставим точно ещё раз.
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (Monitor != m || !IsVisible) return;
            Native.MoveTopmost(this, x, y, w, h);
            UpdateShadow();
        });
    }

    /// <summary>Длина открытой панели вдоль края на мониторе, в пикселях (одинакова у всех краёв).</summary>
    public int LengthPx(Native.Monitor m) => (int)Math.Ceiling(_openLength * Math.Clamp(_s.EdgeScale, 0.5, 3) * m.Scale);

    /// <summary>Прямоугольник открытой панели на экране, в пикселях.</summary>
    public Native.RECT ScreenRect => _placedRect;

    /// <summary>Поднимает окно поверх остальных (другие «поверх всех» окна могли его перекрыть).</summary>
    public void BringToTop()
    {
        if (!IsVisible) return;
        Native.MoveTopmost(this, _placedRect.Left, _placedRect.Top);
        UpdateShadow();
    }

    /// <summary>Под каким окном держать тень панели (под окном сервиса, чтобы тень его не затемняла); Zero — под самой панелью.</summary>
    public void ShadowBelow(IntPtr window)
    {
        _shadowAbove = window;
        UpdateShadow();
    }

    private void UpdateShadow()
    {
        if (!IsVisible || Monitor == null)
        {
            _shadow.Conceal();
            return;
        }
        // Тень держим под окном попапа (чтобы не затемняла его), но никогда не выше самой панели: если попап сейчас
        // над панелью (его только что активировали), тень под ним легла бы на панель — та на миг становилась чёрной.
        var me = Native.Handle(this);
        var above = _shadowAbove != IntPtr.Zero && Native.IsAbove(me, _shadowAbove) ? _shadowAbove : me;
        _shadow.Cover(_placedRect, Monitor.Scale, above);
    }

    /// <summary>Курсор над списком дополнительных приложений (он выходит за пределы панели).</summary>
    public bool FlyoutContains(Native.POINT p) => _flyout.Contains(p);

    public void CloseFlyout() => _flyout.Close();

    /// <summary>Приложение под курсором, пока над панелью тащат файлы (с учётом открытого списка «⋯»).</summary>
    public PinnedSite? DragSiteAt(Native.POINT p) =>
        DragHit.SiteAt(SitesList, p) ?? (_flyout.IsOpen ? DragHit.SiteAt(ExtraList, p) : null);

    /// <summary>Курсор над кнопкой «⋯».</summary>
    public bool MoreAt(Native.POINT p) => MoreCell.IsVisible && _flyout.AnchorContains(p);

    public void OpenFlyout() => _flyout.Open();

    /// <summary>Подсветка иконки, над которой держат файлы (событий наведения во время перетаскивания нет).</summary>
    public void DragHighlight(PinnedSite? site)
    {
        var brush = (Brush)Resources["TileHoverBrush"];
        DragHit.Highlight(SitesList, site, brush);
        DragHit.Highlight(ExtraList, site, brush);
    }

    /// <summary>Иконка приложения на панели, в пикселях экрана.</summary>
    public Native.RECT? TileRect(PinnedSite site)
    {
        try
        {
            if (SitesList.ItemContainerGenerator.ContainerFromItem(site) is not FrameworkElement cell || !cell.IsVisible) return null;
            var a = cell.PointToScreen(new Point(0, 0));
            var b = cell.PointToScreen(new Point(cell.ActualWidth, cell.ActualHeight));
            return new Native.RECT { Left = (int)a.X, Top = (int)a.Y, Right = (int)b.X, Bottom = (int)b.Y };
        }
        catch { return null; }
    }

    // ───────────────────────────── открытие и закрытие ─────────────────────────────

    public void Expand()
    {
        if (IsOpen) return;
        IsOpen = true;
        BringToTop();
        Body.IsHitTestVisible = true;
        _motion.Go(Surface, NotchSurface.LengthProperty, _openLength, Duration);
        _motion.Go(Surface, NotchSurface.DepthProperty, _openDepth, Duration);
        _motion.Go(Surface, NotchSurface.RevealProperty, 1, Duration);
        _motion.OnComplete(() => { });
    }

    public void Retract(bool instant = false)
    {
        if (!IsOpen && !instant) return;
        IsOpen = false;
        _flyout.Close();
        Body.IsHitTestVisible = false;
        var ms = instant ? 0 : Math.Max(160, Duration * 0.78);
        _motion.Go(Surface, NotchSurface.LengthProperty, ClosedLength, ms);
        _motion.Go(Surface, NotchSurface.DepthProperty, ClosedDepth, ms);
        _motion.Go(Surface, NotchSurface.RevealProperty, 0, ms);
        _motion.OnComplete(() => { });
    }

    /// <summary>Язычок прячем, например, когда на мониторе игра или видео во весь экран.</summary>
    public void SetHandleVisible(bool visible)
    {
        if (_handleVisible == visible) return;
        _handleVisible = visible;
        if (!IsOpen) _motion.Go(Surface, NotchSurface.DepthProperty, ClosedDepth, Math.Max(160, Duration * 0.6));
    }

    private void SnapToState()
    {
        _motion.Stop();
        _motion.Snap(Surface, NotchSurface.LengthProperty, IsOpen ? _openLength : ClosedLength);
        _motion.Snap(Surface, NotchSurface.DepthProperty, IsOpen ? _openDepth : ClosedDepth);
        _motion.Snap(Surface, NotchSurface.RevealProperty, IsOpen ? 1 : 0);
        Body.IsHitTestVisible = IsOpen;
        Surface.Refresh();
    }

    /// <summary>Содержимое обрезается по контуру, проявляется и чуть выезжает из-за края вместе с ним.</summary>
    private void SyncContent()
    {
        // Длина и глубина тени — одной перестройкой контура, а не двумя.
        _shadowShape.SetShape(Surface.Length, Surface.Depth);
        Body.Clip = Surface.Contour;
        var r = Math.Clamp(Surface.Reveal, 0, 1);
        Body.Opacity = Math.Clamp((r - 0.3) / 0.7, 0, 1);
        var shift = (1 - r) * SlideDistance;
        (Slide.X, Slide.Y) = _s.EdgeSide switch
        {
            EdgeSide.Left => (-shift, 0d),
            EdgeSide.Right => (shift, 0d),
            EdgeSide.Top => (0d, -shift),
            _ => (0d, shift),
        };
    }

    private void FadeGlow(double to, double ms) =>
        Surface.BeginAnimation(NotchSurface.GlowProperty, new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        });

    public void HideNow()
    {
        IsOpen = false;
        _flyout.Close();
        SnapToState();
        if (IsVisible) Hide();
        _shadow.Conceal();
        Monitor = null;
    }

    // ───────────────────────────── квадратики ─────────────────────────────

    private static ScaleTransform? TileScale(object sender)
    {
        if (sender is not Grid { Children.Count: > 0 } cell || cell.Children[0] is not FrameworkElement tile) return null;
        // Трансформация из шаблона общая и «заморожена» — анимировать её нельзя, ставим свою.
        if (tile.RenderTransform is ScaleTransform { IsFrozen: false } own) return own;
        var fresh = new ScaleTransform();
        tile.RenderTransform = fresh;
        return fresh;
    }

    private static void ScaleTo(object sender, double value, double ms)
    {
        if (TileScale(sender) is not { } t) return;
        var a = new DoubleAnimation(value, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = new ExponentialEase { Exponent = 5, EasingMode = EasingMode.EaseOut },
        };
        t.BeginAnimation(ScaleTransform.ScaleXProperty, a);
        t.BeginAnimation(ScaleTransform.ScaleYProperty, a);
    }

    private void Tile_MouseEnter(object sender, MouseEventArgs e) => ScaleTo(sender, 1.05, 220);
    private void Tile_MouseLeave(object sender, MouseEventArgs e) => ScaleTo(sender, 1, 220);
    private void Tile_MouseDown(object sender, MouseButtonEventArgs e) => ScaleTo(sender, 0.94, 100);

    private void Site_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        ScaleTo(sender, 1.05, 160);
        if ((sender as FrameworkElement)?.DataContext is not PinnedSite site) return;
        if (site.IsExtra) _flyout.Close();
        SiteClicked?.Invoke(site);
    }

    /// <summary>Заполняет меню приложения по правой кнопке (его даёт окно браузера — те же пункты, что на боковой панели).</summary>
    public static Action<ContextMenu, PinnedSite>? SiteMenuFill { get; set; }

    /// <summary>Открыто меню приложения: панель (и список «⋯») не задвигаются, пока оно открыто.</summary>
    public bool MenuOpen { get; private set; }

    private void Site_ContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: PinnedSite site, ContextMenu: { } menu } || SiteMenuFill == null) { e.Handled = true; return; }
        menu.Items.Clear();
        SiteMenuFill(menu, site);
        menu.DataContext = site;
        menu.Opened -= MenuOpened;
        menu.Closed -= MenuClosed;
        menu.Opened += MenuOpened;
        menu.Closed += MenuClosed;
    }

    private void MenuOpened(object sender, RoutedEventArgs e) => MenuOpen = true;
    private void MenuClosed(object sender, RoutedEventArgs e) => MenuOpen = false;

    private void Open_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        ScaleTo(sender, 1, 160);
        OpenClicked?.Invoke();
    }

    // ───────────────────────────── перетаскивание за ручку ─────────────────────────────

    private void Grip_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if (!IsOpen || sender is not UIElement grip) return;
        e.Handled = true;
        _flyout.Close();
        Moving = true;
        grip.CaptureMouse();
        MoveStarted?.Invoke();
    }

    private void Grip_MouseMove(object sender, MouseEventArgs e)
    {
        if (!Moving) return;
        if (e.LeftButton != MouseButtonState.Pressed) { EndMove(sender); return; }
        MoveDragged?.Invoke(Native.Cursor());
    }

    private void Grip_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (!Moving) return;
        e.Handled = true;
        EndMove(sender);
    }

    private void Grip_LostCapture(object sender, MouseEventArgs e) => EndMove(sender);

    private void EndMove(object sender)
    {
        if (!Moving) return;
        Moving = false;
        if (sender is UIElement { IsMouseCaptured: true } grip) grip.ReleaseMouseCapture();
        GripMark(GripStart, GripStart.IsMouseOver);
        GripMark(GripEnd, GripEnd.IsMouseOver);
        MoveEnded?.Invoke();
    }

    private void Grip_MouseEnter(object sender, MouseEventArgs e) => GripMark(sender, true);
    private void Grip_MouseLeave(object sender, MouseEventArgs e) => GripMark(sender, Moving && ((UIElement)sender).IsMouseCaptured);

    private void GripMark(object grip, bool on)
    {
        var mark = grip == GripStart ? GripStartMark : GripEndMark;
        mark.BeginAnimation(OpacityProperty, new DoubleAnimation(on ? 0.55 : 0, TimeSpan.FromMilliseconds(160)));
    }

    // ───────────────────────────── цвета ─────────────────────────────

    public static Color ParseColor(string? text, Color fallback)
    {
        try { return (Color)ColorConverter.ConvertFromString(text ?? ""); }
        catch { return fallback; }
    }

    public static Color Lighten(Color c, int d) => Color.FromArgb(255,
        (byte)Math.Min(255, c.R + d), (byte)Math.Min(255, c.G + d), (byte)Math.Min(255, c.B + d));

    private static Brush Frozen(Brush b)
    {
        b.Freeze();
        return b;
    }
}
