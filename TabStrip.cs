using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Composition;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Hosting;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;
using Microsoft.Web.WebView2.Core;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>Вкладка браузера: своя страница и её «таблетка» в полосе вкладок (как BrowserTab в WPF-версии).</summary>
public sealed class BrowserTab
{
    public PageView View { get; }
    /// <summary>Чья это вкладка. Переносят в другое окно — остаётся прежним.</summary>
    public TabContext Context => View.Context;

    public BrowserTab(TabContext context) : this(new PageView(context) { Visibility = Visibility.Collapsed }) { }

    /// <summary>Страницу уже создали и поставили в окно.</summary>
    public BrowserTab(PageView view)
    {
        View = view;
        NewCell();
    }

    /// <summary>Постоянный, пока вкладка открыта, и после перезапуска тот же: по нему её закрывают с другого устройства.</summary>
    public string Id = Guid.NewGuid().ToString("N");
    public string Title = "";
    public string Url = "";
    public bool Loading;
    public bool IsActive;
    /// <summary>Номер окна движка этой страницы (для chrome.tabs расширений); 0 — ещё не известен.</summary>
    public int EngineWindow;
    /// <summary>До этого времени уведомления страницы не показываются (она только загрузилась).</summary>
    public DateTime NotifyQuietUntilUtc;
    /// <summary>Вкладка восстановлена с прошлого раза, страница ещё не загружена — загрузится, когда вкладку откроют.</summary>
    public string? PendingUrl;
    /// <summary>Адрес набрали, пока страница ждала движок: она откроет его вместо прежнего.</summary>
    public string? NextUrl;
    /// <summary>
    /// Вкладка открыта в фоне и ещё не показывалась: страница грузится сразу, но видео, аудио и звук страницы ждут
    /// первого показа (<see cref="MainWindow.HoldMediaScript"/>, снимается в Activate).
    /// </summary>
    public bool Held;
    public string? HoldScriptId;
    /// <summary>Страница подключается к движку (и переходит на адрес); завершилась — можно работать с CoreWebView2.</summary>
    public Task? Loaded;
    /// <summary>Странице есть что показать (или она не открылась): «Загружаю страницу…» больше не нужна.</summary>
    public bool Drawn;

    // «Таблетка» вкладки (шаблон вкладки старого MainWindow.xaml). Вкладка переехала в другое окно — таблетка там строится заново (NewCell).
    internal Grid Cell = null!;
    internal Border Hover = null!, Pill = null!;
    internal Grid Row = null!;
    internal Rectangle Divider = null!, EndDivider = null!;
    internal Image Icon = null!;
    internal Grid? IconBox;
    internal FontIcon Spinner = null!;
    /// <summary>Вид особой вкладки: значок владельца и выделение его цветом.</summary>
    internal TabOwnerFrame OwnerFrame = null!;
    internal TextBlock TitleText = null!;
    internal Grid Close = null!;
    internal bool Pointed;
    internal bool Removed;
    /// <summary>Вкладка «Настройки»: вместо страницы движка показывается <see cref="Page"/>, значок — шестерёнка.</summary>
    public bool IsSettings;
    public UIElement? Page;

    // Звук вкладки (MainWindow.Audio): динамик слева от крестика
    /// <summary>Звук вкладки выключен (щелчком по динамику или правилом «насовсем» для сайта).</summary>
    public bool IsMuted;
    /// <summary>Звук выключен правилом «Отключить звук насовсем» для сайта, а не щелчком по этой вкладке.</summary>
    public bool MutedBySite;
    /// <summary>Динамик виден: звук идёт, недавно шёл или выключен.</summary>
    public bool AudioVisible;
    public DateTime AudioStoppedUtc;
    internal Grid Speaker = null!;
    internal FontIcon SpeakerGlyph = null!;

    /// <summary>Перевод страницы этой вкладки (кнопка у строки адреса); null — страница ещё не подключена к движку.</summary>
    internal PageTranslation? Translation;

    // Автообновление вкладки (MainWindow.AutoReload)
    public int AutoReloadSeconds;
    public DateTime AutoReloadAtUtc;
    internal FontIcon Gear = null!;

    /// <summary>Смайлик-реакция на нижнем крае вкладки; null — нет. Держится, пока вкладку не закроют (и после перезапуска).</summary>
    public string? Reaction;
    internal Grid ReactionBox = null!;
    internal TextBlock ReactionText = null!;

    /// <summary>Окно браузера, в полосе которого вкладка сейчас (вкладку можно перенести в другое окно).</summary>
    internal MainWindow? Owner;

    // Карточка при наведении (TabPreview): последний снимок страницы и адрес, на котором он сделан
    internal WriteableBitmap? Shot;
    internal string ShotUrl = "";
    internal bool Capturing;
    /// <summary>Сколько памяти занимала страница при последнем замере, байт; 0 — не измеряли.</summary>
    internal long Memory;

    /// <summary>Вкладка переезжает в другое окно: её страница спрятана, пока движок не отпустит прежнее окно (<see cref="MainWindow.SettleAsync"/>).</summary>
    internal bool Settling;
    internal int SettleVersion;

    /// <summary>Новая «таблетка» (у прежней обработчики полосы прежнего окна); значок вкладки сохраняется.</summary>
    internal void NewCell()
    {
        var icon = Icon?.Source;
        Cell = new() { Background = new SolidColorBrush(Colors.Transparent) };
        Hover = new() { CornerRadius = new CornerRadius(8) };
        Pill = new() { CornerRadius = new CornerRadius(8) };
        Divider = new() { Width = 1, Height = 16, HorizontalAlignment = HorizontalAlignment.Left };
        EndDivider = new() { Width = 1, Height = 16, HorizontalAlignment = HorizontalAlignment.Right };
        Icon = new() { Width = 16, Height = 16, Source = icon };
        Spinner = new() { Glyph = TabStrip.SpinnerGlyph, FontSize = 13 };
        OwnerFrame = new() { Margin = new Thickness(3, TabStrip.TabTop, 0, 0) };
        TitleText = new()
        {
            FontSize = 13, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            TextWrapping = TextWrapping.NoWrap,
        };
        Gear = new() { Glyph = "\uE713", FontSize = 13, Visibility = Visibility.Collapsed };
        ReactionText = EmojiPicker.Glyph("", 16);
        ReactionText.RenderTransformOrigin = new Windows.Foundation.Point(0.5, 0.5);
        ReactionText.RenderTransform = new RotateTransform { Angle = 12 };
        ReactionBox = new() { Width = 30, Height = 30, Visibility = Visibility.Collapsed };
        ReactionBox.Children.Add(ReactionText);
        Pointed = false;
    }
}

/// <summary>
/// Полоса вкладок в шапке окна. Вкладки стоят на холсте и переезжают анимацией композиции (новая — проявляется,
/// закрытая — гаснет, соседи съезжают на её место, перетаскиваемая едет за курсором), — без перекладки разметки.
/// </summary>
public sealed class TabStrip : Grid
{
    /// <summary>Отступ вкладки от верха окна. Снизу своего отступа нет: столько же до поля адреса даёт его строка (поле 32 в строке 42).</summary>
    internal const double TabTop = 5;
    internal const string SpinnerGlyph = "\uE72C";
    private const double MinTabWidth = 44, Left = 2;
    private static readonly TimeSpan Slide = TimeSpan.FromMilliseconds(160);

    private readonly Window _owner;
    private readonly UiSettings _s;
    private readonly Canvas _canvas = new();
    private readonly Grid _newTab;
    private readonly List<BrowserTab> _tabs = new();
    private double _tabWidth = 220;

    public event Action<BrowserTab>? Activated;
    public event Action<BrowserTab>? CloseRequested;
    public event Action? NewTabClicked;
    /// <summary>Щелчок по динамику вкладки: выключить/включить звук.</summary>
    public event Action<BrowserTab>? AudioClicked;
    /// <summary>Правая кнопка по динамику: меню «Отключить звук насовсем».</summary>
    public event Action<BrowserTab, FrameworkElement>? AudioMenuRequested;
    /// <summary>Правая кнопка на вкладке: меню в этой точке вкладки.</summary>
    public event Action<BrowserTab, Windows.Foundation.Point>? MenuRequested;
    /// <summary>Вкладку тащат за пределами полосы (вниз или в сторону от окна): окну — показать её копию у курсора.</summary>
    public event Action<BrowserTab>? DraggedOutside;
    /// <summary>Вкладку вернули в полосу: копия у курсора не нужна.</summary>
    public event Action? DraggedBack;
    /// <summary>Вкладку отпустили за пределами полосы: окну — вынести её в новое окно или в окно, над чьей полосой её отпустили.</summary>
    public event Action<BrowserTab>? DroppedOutside;
    /// <summary>Вкладки встали на новые места: окну надо обновить, где в шапке «заголовок», а где нажимаемое.</summary>
    public event Action? LayoutChanged;

    /// <summary>Нажимаемое в полосе (вкладки и «+»): остальное место полосы — заголовок окна, за него окно тянут.</summary>
    /// <remarks>
    /// Считается по местам вкладок в раскладке (Canvas.Left и ширина), а не по тому, где их сейчас видно: пока соседи
    /// съезжают на место закрытой, их смещение анимации входит в TransformToVisual — и место, куда вкладка уже встала,
    /// оставалось «заголовком», нажатия туда уходили Windows (вкладка не закрывалась средней кнопкой).
    /// </remarks>
    public (double Left, double Right)? InteractiveSpan
    {
        get
        {
            if (_tabs.Count == 0 && !NewTabAllowed) return null;
            var width = WidthFor(_tabs.Count);
            var right = SlotX(_tabs.Count, width);
            if (NewTabAllowed) right += 2 + (double.IsNaN(_newTab.Width) ? 28 : _newTab.Width);
            return (Left, right);
        }
    }

    private bool _newTabAllowed;

    /// <summary>«+» нужен, только когда открыта обычная вкладка: на стартовой он вёл бы туда же, где мы уже есть.</summary>
    public bool NewTabAllowed
    {
        get => _newTabAllowed;
        set
        {
            if (_newTabAllowed == value) return;
            _newTabAllowed = value;
            _newTab.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
            LayoutChanged?.Invoke(); // «+» — нажимаемое: шапке надо пересчитать, где тянуть окно
        }
    }

    public IReadOnlyList<BrowserTab> Tabs => _tabs;

    /// <summary>Карточка со снимком страницы под вкладкой; ставит окно.</summary>
    internal TabPreview? Preview;
    private bool _overButton; // курсор на крестике или динамике: у них своя подсказка на том же месте

    private void HideHints()
    {
        Hint.HideNow();
        Preview?.HideNow();
    }

    public TabStrip(Window owner, UiSettings settings)
    {
        _owner = owner;
        _s = settings;
        Background = new SolidColorBrush(Colors.Transparent);
        Children.Add(_canvas);

        // «+» — новая вкладка; виден, только пока курсор над вкладками (как в WPF-версии).
        _newTab = Look.IconButton("", 28, 26, 11, "Новая вкладка (Ctrl+T)", () => NewTabClicked?.Invoke());
        Hint.Attach(_newTab, "Новая вкладка (Ctrl+T)", owner, HintSide.Below);
        _canvas.Children.Add(_newTab);
        Motion.SetOpacity(_newTab, 0);
        _newTab.Visibility = Visibility.Collapsed; // пока открыта стартовая

        // ВРЕМЕННО: что вообще доходит до полосы (и обработанное вкладкой тоже).
        AddHandler(PointerPressedEvent, new PointerEventHandler((_, e) =>
        {
            var p = e.GetCurrentPoint(_canvas);
            DebugLog.Write($"STRIP pressed kind={p.Properties.PointerUpdateKind} at={p.Position} handled={e.Handled} src={e.OriginalSource?.GetType().Name} cells={string.Join(",", _tabs.Select(t => $"[{Canvas.GetLeft(t.Cell):0}+{t.Cell.ActualWidth:0}]"))}");
        }), true);
        AddHandler(PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            var p = e.GetCurrentPoint(_canvas);
            DebugLog.Write($"STRIP released kind={p.Properties.PointerUpdateKind} at={p.Position} handled={e.Handled} src={e.OriginalSource?.GetType().Name}");
        }), true);
        PointerCanceled += (_, e) => DebugLog.Write($"STRIP canceled at={e.GetCurrentPoint(_canvas).Position}");
        PointerCaptureLost += (_, _) => DebugLog.Write("STRIP capture lost");
        PointerEntered += (_, _) =>
        {
            Motion.Fade(_newTab, 1, Motion.HoverIn);
            // Скорее всего, сейчас переключат вкладку: снять открытую, пока она ещё на экране.
            if (_tabs.FirstOrDefault(t => t.IsActive) is { } active) _ = TabPreview.CaptureAsync(active);
        };
        PointerExited += (_, _) => Motion.Fade(_newTab, 0, Motion.HoverOut);
        SizeChanged += (_, _) => Layout(animate: false);
    }

    // ───────────────────────────── вкладки ─────────────────────────────

    /// <summary>Добавляет вкладку (после открытой или в конец) — она проявляется, соседи расступаются.</summary>
    public void Add(BrowserTab tab, int index)
    {
        Build(tab);
        index = Math.Clamp(index, 0, _tabs.Count);
        _tabs.Insert(index, tab);
        _canvas.Children.Add(tab.Cell);
        // Встаёт сразу на своё место; соседи съезжают анимацией.
        Canvas.SetLeft(tab.Cell, SlotX(index, WidthFor(_tabs.Count)));
        Motion.SetOpacity(tab.Cell, 0);
        Motion.SetScale(tab.Cell, 0.92f);
        Layout(animate: true);
        Motion.Fade(tab.Cell, 1, Motion.Show);
        Motion.Scale(tab.Cell, 1, Motion.Show);
    }

    /// <summary>Убирает вкладку: она гаснет, соседи съезжают на её место.</summary>
    public void Remove(BrowserTab tab)
    {
        if (!_tabs.Remove(tab)) return;
        DebugLog.Write($"TAB removed left={Canvas.GetLeft(tab.Cell):0}");
        tab.Removed = true;
        _overButton = false; // закрыли крестиком: ухода курсора с него уже не будет
        tab.Shot = null;
        tab.Cell.IsHitTestVisible = false;
        HideHints();
        Motion.Scale(tab.Cell, 0.92f, Motion.Hide);
        Motion.Fade(tab.Cell, 0, Motion.Hide, () => _canvas.Children.Remove(tab.Cell));
        Layout(animate: true);
    }

    /// <summary>Вкладка уходит в другое окно: убрать сразу, без угасания (страница не закрывается).</summary>
    public void Detach(BrowserTab tab)
    {
        if (!_tabs.Remove(tab)) return;
        if (_dragged == tab) { _dragged = null; _dragging = false; _outside = false; }
        HideHints();
        _canvas.Children.Remove(tab.Cell);
        Layout(animate: true);
    }

    /// <summary>Куда встанет вкладка, брошенная в точку экрана (пиксели) над этой полосой.</summary>
    public int IndexAt(Native.POINT screen, nint hwnd)
    {
        var r = Native.ElementRect(this, hwnd);
        var k = XamlRoot?.RasterizationScale ?? 1;
        var x = (screen.X - r.Left) / k;
        return Math.Clamp((int)Math.Round((x - Left) / Math.Max(1, _tabWidth)), 0, _tabs.Count);
    }

    /// <summary>Перерисовать вид вкладки: название, значок, загрузка, открыта ли.</summary>
    public void Refresh(BrowserTab tab)
    {
        tab.TitleText.Text = TitleOf(tab);
        // Под курсором название светлеет (как в WPF-версии)
        var dark = tab.IsActive && ActiveIsLight;
        tab.TitleText.Foreground = new SolidColorBrush(dark ? DarkText : tab.IsActive ? Colors.White : tab.Pointed ? Look.Text : TabTextColor);
        if (tab.Pill.Background is SolidColorBrush pill && pill.Color != ActiveColor) pill.Color = ActiveColor;
        tab.Gear.Foreground = tab.Spinner.Foreground = new SolidColorBrush(dark ? DarkText : Look.Text);
        PaintButton(tab, tab.Close, Look.Muted, false);
        PaintButton(tab, tab.Speaker, Look.Text, false);
        tab.TitleText.FontSize = TextOf(_s);
        tab.Icon.Visibility = tab.Loading || tab.IsSettings ? Visibility.Collapsed : Visibility.Visible;
        tab.Gear.Visibility = tab.IsSettings && !tab.Loading ? Visibility.Visible : Visibility.Collapsed;
        tab.Spinner.Visibility = tab.Loading ? Visibility.Visible : Visibility.Collapsed;
        tab.Pill.CornerRadius = tab.Hover.CornerRadius = TabCorner;
        tab.SpeakerGlyph.Glyph = tab.IsMuted ? "\uE74F" : "\uE767";
        tab.Speaker.Visibility = tab.AudioVisible || tab.IsMuted ? Visibility.Visible : Visibility.Collapsed;
        PlaceOwner(tab);
        ShowReaction(tab);
        if (tab.Loading) Spin(tab.Spinner); else Motion.VisualOf(tab.Spinner).StopAnimation("RotationAngleInDegrees");
        Motion.Fade(tab.Pill, tab.IsActive ? 1 : 0, Motion.HoverIn);
        Motion.Fade(tab.Close, tab.IsActive || tab.Pointed ? 1 : 0, Motion.HoverIn);
        Motion.Fade(tab.Speaker, tab.Pointed ? 1 : 0.5f, Motion.HoverIn); // динамик полупрозрачный до наведения
        UpdateDividers();
    }

    private void ShowReaction(BrowserTab tab)
    {
        var emoji = _s.TabReactions ? tab.Reaction : null;
        if (emoji == null) { tab.ReactionBox.Visibility = Visibility.Collapsed; return; }
        if (tab.ReactionBox.Visibility == Visibility.Visible && tab.ReactionText.Text == emoji) return;
        tab.ReactionText.Text = emoji;
        tab.ReactionBox.Visibility = Visibility.Visible;
        Motion.SetScale(tab.ReactionBox, 0.4f);
        Motion.Scale(tab.ReactionBox, 1, Motion.Show);
    }

    /// <summary>Центр смайлика — на нижнем крае вкладки, ближе к правому краю (до крестика).</summary>
    private void PlaceReaction(BrowserTab tab)
    {
        Canvas.SetLeft(tab.ReactionBox, Math.Round(_tabWidth * 0.74 - tab.ReactionBox.Width / 2));
        Canvas.SetTop(tab.ReactionBox, RowHeight - tab.ReactionBox.Height / 2);
    }

    /// <summary>Название вкладки: заголовок страницы, без него — её сайт, пока адреса нет — «Загрузка…» (как в WPF-версии).</summary>
    private static string TitleOf(BrowserTab tab)
    {
        if (!string.IsNullOrWhiteSpace(tab.Title)) return tab.Title;
        if (tab.Url.Length == 0) return tab.Loading ? "Загрузка…" : "Новая вкладка";
        var host = UrlUtil.HostOf(tab.Url);
        return host.Length > 0 ? host : tab.Url;
    }

    /// <summary>Перерисовать все вкладки (изменились размер или цвет текста).</summary>
    public void RefreshAll()
    {
        foreach (var t in _tabs) { SizeIcon(t); SizeHeight(t); Refresh(t); }
        Layout(animate: false); // могли смениться «Ширина вкладок» и «Высота вкладок»
    }

    /// <summary>«Ширина вкладок» из настроек — пока вкладки помещаются в полосу.</summary>
    private double MaxTabWidth => Math.Clamp(_s.TabWidth, 100, 400);

    /// <summary>«Высота вкладок» из настроек.</summary>
    internal double TabHeight => HeightOf(_s);
    internal static double HeightOf(UiSettings s) => Math.Clamp(s.TabHeight, 26, 41);

    /// <summary>Высота строки вкладок (шапки окна): вкладка и отступ над ней.</summary>
    internal double RowHeight => TabTop + TabHeight;

    /// <summary>Ставит вкладку и всё, что на ней, по высоте из настроек.</summary>
    private void SizeHeight(BrowserTab tab)
    {
        tab.Cell.Height = RowHeight;
        tab.Pill.Margin = tab.Hover.Margin = new Thickness(3, TabTop, 3, 0);
        tab.Divider.Margin = tab.EndDivider.Margin = new Thickness(0, TabTop, 0, 0);
        PlaceOwner(tab);
    }

    // ───────────────────────────── особые вкладки ─────────────────────────────

    /// <summary>Чья вкладка, если она особая: инкогнито или другого профиля; null — обычная для этого окна.</summary>
    internal TabOwner? SpecialOwner(BrowserTab tab)
    {
        var context = tab.Context;
        if (tab.IsSettings || context.Engine == EngineHost.None) return null; // открыта, когда профиля ещё не было
        var window = (_owner as MainWindow)?.WindowContext.Kind ?? PageOwnerKind.OpenProfile;
        return SpecialTabLook.IsSpecial(context.Kind, window) ? context.Owner : null;
    }

    /// <summary>Ставит на особую вкладку значок владельца и выделение его цветом, у обычной — убирает. Иконка сайта сдвигается, давая значку место.</summary>
    private void PlaceOwner(BrowserTab tab)
    {
        if (tab.Row == null) return;
        if (SpecialOwner(tab) is not { } owner)
        {
            tab.OwnerFrame.Hide();
            tab.Row.Margin = new Thickness(13, TabTop, 7, 0);
            return;
        }
        var width = Math.Max(0, _tabWidth - 6);
        var look = tab.OwnerFrame.Show(owner, _s.SpecialTabs ?? SpecialTabStyle.Outline, width, TabHeight, RadiusOf(_s), IconOf(_s),
            covered: tab.Loading || tab.Icon.Source != null);
        tab.Row.Margin = new Thickness(3 + look.IconLeft, TabTop, width < SpecialTabLook.NarrowWidth ? 4 : 7, 0);
    }

    /// <summary>У какого-то профиля сменились цвет, имя или аватарка.</summary>
    public void RefreshOwners()
    {
        foreach (var t in _tabs)
        {
            t.OwnerFrame.Forget();
            PlaceOwner(t);
        }
    }

    /// <summary>«Закругление углов» вкладки — у подсветки открытой и под курсором.</summary>
    internal CornerRadius TabCorner => new(RadiusOf(_s));
    internal static double RadiusOf(UiSettings s) => Math.Clamp(s.TabRadius, 0, 14);

    /// <summary>Значок сайта на вкладке — «Размер иконок сайтов» (общий с закладками, как в WPF-версии), не больше 22 по высоте вкладки.</summary>
    private void SizeIcon(BrowserTab tab)
    {
        var size = IconOf(_s);
        if (tab.IconBox != null) tab.IconBox.Width = tab.IconBox.Height = size;
        tab.Icon.Width = tab.Icon.Height = size;
    }

    internal static double IconOf(UiSettings s) => Math.Clamp(s.BookmarkIconPx, 12, 22);

    public void SetIcon(BrowserTab tab, BitmapImage? icon)
    {
        tab.Icon.Source = icon;
        if (tab.OwnerFrame.IsShown) PlaceOwner(tab); // без иконки значок владельца виден целиком
    }

    internal static double TextOf(UiSettings s) => Math.Clamp(s.TabTextSize, 9, 18);
    private Color TabTextColor => TextColorOf(_s);
    internal static Color TextColorOf(UiSettings s) => ColorText.Parse(s.TabTextColor, Color.FromArgb(255, 0xDD, 0xDD, 0xDD));

    internal static readonly Color DarkText = Color.FromArgb(255, 0x1A, 0x1A, 0x1A);

    /// <summary>«Цвет фона открытой вкладки» из настроек.</summary>
    private Color ActiveColor => ActiveColorOf(_s);
    internal static Color ActiveColorOf(UiSettings s) => ColorText.Parse(s.TabActiveColor, Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF));

    /// <summary>Открытая вкладка светлая (с учётом прозрачности — поверх цвета шапки): белое название на ней не видно, нужно тёмное.</summary>
    private bool ActiveIsLight => IsActiveLight(_s);

    internal static bool IsActiveLight(UiSettings s)
    {
        Color c = ActiveColorOf(s), back = ColorText.Parse(s.FrameColor, Look.Bar);
        var a = c.A / 255.0;
        double Mix(byte over, byte under) => over * a + under * (1 - a);
        return 0.299 * Mix(c.R, back.R) + 0.587 * Mix(c.G, back.G) + 0.114 * Mix(c.B, back.B) > 150;
    }

    /// <summary>Крестик и динамик: на светлой открытой вкладке — тёмные, и под курсором тоже.</summary>
    private void PaintButton(BrowserTab tab, Grid button, Color normal, bool hover)
    {
        if (button?.Children[^1] is FontIcon icon)
            icon.Foreground = new SolidColorBrush(tab.IsActive && ActiveIsLight ? DarkText : hover ? Look.Text : normal);
    }

    private void WirePaint(BrowserTab tab, Grid button, Color normal)
    {
        // После обработчиков самой кнопки: они ставят светлый значок.
        button.AddHandler(PointerEnteredEvent, new PointerEventHandler((_, _) => PaintButton(tab, button, normal, true)), true);
        button.AddHandler(PointerExitedEvent, new PointerEventHandler((_, _) => PaintButton(tab, button, normal, false)), true);
    }

    private void Build(BrowserTab tab)
    {
        var cell = tab.Cell;
        var line = new SolidColorBrush(Color.FromArgb(0x4D, 0xFF, 0xFF, 0xFF));
        tab.Divider.Fill = line;
        tab.EndDivider.Fill = line;
        tab.Divider.Visibility = tab.EndDivider.Visibility = Visibility.Collapsed;
        tab.Hover.Background = new SolidColorBrush(Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF));
        tab.Pill.Background = new SolidColorBrush(ActiveColor);
        Motion.SetOpacity(tab.Pill, 0);
        cell.Children.Add(tab.Divider);
        cell.Children.Add(tab.EndDivider);
        cell.Children.Add(tab.Hover);
        cell.Children.Add(tab.Pill);
        cell.Children.Add(tab.OwnerFrame);

        var row = tab.Row = new Grid();
        SizeHeight(tab);
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var iconBox = new Grid { Width = 16, Height = 16, Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center };
        tab.IconBox = iconBox;
        SizeIcon(tab);
        tab.Spinner.FontFamily = Look.IconFont;
        tab.Spinner.Foreground = new SolidColorBrush(Look.Text);
        tab.Spinner.HorizontalAlignment = HorizontalAlignment.Center;
        tab.Spinner.VerticalAlignment = VerticalAlignment.Center;
        tab.Spinner.Visibility = Visibility.Collapsed;
        iconBox.Children.Add(tab.Icon);
        tab.Gear.FontFamily = Look.IconFont;
        tab.Gear.Foreground = new SolidColorBrush(Look.Text);
        tab.Gear.HorizontalAlignment = HorizontalAlignment.Center;
        tab.Gear.VerticalAlignment = VerticalAlignment.Center;
        iconBox.Children.Add(tab.Gear);
        iconBox.Children.Add(tab.Spinner);
        row.Children.Add(iconBox);

        tab.TitleText.FontSize = Math.Clamp(_s.TabTextSize, 9, 18);
        SetColumn(tab.TitleText, 1);
        row.Children.Add(tab.TitleText);

        // Динамик: пока со вкладки идёт звук (и ещё 2 секунды после) или звук выключен.
        tab.Speaker = Look.IconButton("\uE767", 22, 22, 11, "", () => AudioClicked?.Invoke(tab),
            foreground: Look.Text, hoverBackground: Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), hoverForeground: Look.Text);
        tab.SpeakerGlyph = (FontIcon)tab.Speaker.Children[^1];
        tab.Speaker.VerticalAlignment = VerticalAlignment.Center;
        tab.Speaker.Visibility = Visibility.Collapsed;
        tab.Speaker.AddHandler(UIElement.PointerReleasedEvent, new PointerEventHandler((_, e) =>
        {
            if (e.GetCurrentPoint(tab.Speaker).Properties.PointerUpdateKind != Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased) return;
            e.Handled = true;
            HideHints();
            if (!tab.Removed) AudioMenuRequested?.Invoke(tab, tab.Speaker);
        }), true);
        Hint.Attach(tab.Speaker, () => (tab.IsMuted ? "Включить звук вкладки" : "Выключить звук вкладки") + " (Ctrl+M). Правой кнопкой — отключить насовсем",
            _owner, () => HintSide.Below);
        WirePaint(tab, tab.Speaker, Look.Text);
        SetColumn(tab.Speaker, 2);
        row.Children.Add(tab.Speaker);

        tab.Close = Look.IconButton("", 22, 22, 8.5, "Закрыть вкладку (Ctrl+W)", () => CloseRequested?.Invoke(tab),
            foreground: Look.Muted, hoverBackground: Color.FromArgb(0x26, 0xFF, 0xFF, 0xFF), hoverForeground: Look.Text);
        tab.Close.VerticalAlignment = VerticalAlignment.Center;
        Hint.Attach(tab.Close, "Закрыть вкладку (Ctrl+W)", _owner, HintSide.Below);
        Motion.SetOpacity(tab.Close, 0);
        WirePaint(tab, tab.Close, Look.Muted);
        SetColumn(tab.Close, 3);
        row.Children.Add(tab.Close);
        cell.Children.Add(row);
        // Холст не обрезает содержимое: нижняя половина смайлика свисает на строку адреса.
        var over = new Canvas { IsHitTestVisible = false };
        over.Children.Add(tab.ReactionBox);
        cell.Children.Add(over);

        Motion.AttachHover(cell, tab.Hover);
        cell.PointerEntered += (_, _) => { tab.Pointed = true; Refresh(tab); if (!_overButton && !_dragging) Preview?.Enter(tab); };
        cell.PointerExited += (_, _) => { tab.Pointed = false; _overButton = false; Refresh(tab); Preview?.Leave(tab); };
        cell.PointerCanceled += (_, _) => Preview?.HideNow();
        foreach (var button in new[] { tab.Speaker, tab.Close })
        {
            button.AddHandler(PointerEnteredEvent, new PointerEventHandler((_, _) => { _overButton = true; Preview?.HideNow(); }), true);
            button.AddHandler(PointerExitedEvent, new PointerEventHandler((_, _) =>
            {
                _overButton = false;
                if (tab.Pointed && !tab.Removed && !_dragging) Preview?.Enter(tab); // с крестика — обратно на саму вкладку
            }), true);
        }
        cell.PointerPressed += (_, e) => OnTabPressed(tab, e);
        cell.PointerMoved += (_, e) => OnTabMoved(tab, e);
        cell.PointerReleased += (_, e) => OnTabReleased(tab, e);
        cell.PointerCaptureLost += (_, _) => EndDrag(tab);
        Refresh(tab);
    }

    internal static void Spin(UIElement e)
    {
        var v = Motion.VisualOf(e);
        if (e is FrameworkElement fe) v.CenterPoint = new Vector3((float)fe.ActualWidth / 2, (float)fe.ActualHeight / 2, 0);
        // Значок ещё не измерен — центр по размеру шрифта.
        if (v.CenterPoint == Vector3.Zero) v.CenterPoint = new Vector3(6.5f, 6.5f, 0);
        var a = v.Compositor.CreateScalarKeyFrameAnimation();
        a.InsertKeyFrame(0f, 0f);
        a.InsertKeyFrame(1f, 360f, v.Compositor.CreateLinearEasingFunction());
        a.Duration = TimeSpan.FromMilliseconds(900);
        a.IterationBehavior = AnimationIterationBehavior.Forever;
        v.StartAnimation("RotationAngleInDegrees", a);
    }

    // ───────────────────────────── раскладка ─────────────────────────────

    /// <summary>Вкладки сжимаются, чтобы не залезать на кнопки окна и оставлять место, за которое окно перетаскивают.</summary>
    private double WidthFor(int count)
    {
        var room = ActualWidth - 2 - 28 - 4 - 56;
        if (room <= 0) return _tabWidth;
        return Math.Clamp(Math.Floor(room / Math.Max(1, count)) - 2, MinTabWidth, MaxTabWidth);
    }

    private static double SlotX(int index, double width) => Left + index * width;

    private BrowserTab? _dragged;

    private void Layout(bool animate)
    {
        _tabWidth = WidthFor(_tabs.Count);
        for (var i = 0; i < _tabs.Count; i++)
        {
            var t = _tabs[i];
            t.Cell.Width = _tabWidth;
            PlaceReaction(t);
            if (t.OwnerFrame.IsShown) PlaceOwner(t); // ширина могла смениться
            if (t == _dragged) continue;
            MoveTo(t.Cell, SlotX(i, _tabWidth), animate);
        }
        Canvas.SetTop(_newTab, TabTop + (TabHeight - 26) / 2); // по середине вкладки
        MoveTo(_newTab, SlotX(_tabs.Count, _tabWidth) + 2, animate);
        UpdateDividers();
        LayoutChanged?.Invoke();
    }

    /// <summary>Ставит элемент на новое место: сразу или съездом с прежнего (смещение гаснет до нуля).</summary>
    private static void MoveTo(UIElement e, double x, bool animate)
    {
        var old = Canvas.GetLeft(e);
        Canvas.SetLeft(e, x);
        if (!animate || Math.Abs(old - x) < 0.5) return;
        Motion.SetTranslation(e, new Vector3((float)(old - x), 0, 0));
        Motion.Translate(e, Vector3.Zero, Slide);
    }

    /// <summary>Черта между фоновыми вкладками и после последней (у открытой, обведённой и их соседей черты нет).</summary>
    private void UpdateDividers()
    {
        var outline = (_s.SpecialTabs ?? SpecialTabStyle.Outline) == SpecialTabStyle.Outline;
        bool Framed(BrowserTab t) => t.IsActive || outline && t.OwnerFrame.IsShown;
        for (var i = 0; i < _tabs.Count; i++)
        {
            var t = _tabs[i];
            t.Divider.Visibility = i > 0 && !Framed(t) && !Framed(_tabs[i - 1]) ? Visibility.Visible : Visibility.Collapsed;
            t.EndDivider.Visibility = i == _tabs.Count - 1 && !Framed(t) ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    // ───────────────────────────── нажатие и перетаскивание ─────────────────────────────

    private double _dragStartX, _dragGrab, _dragLeft;
    private bool _dragging, _outside;
    private BrowserTab? _middle; // вкладка, над которой нажали среднюю кнопку

    /// <summary>Где за вкладку взялись (от её левого края, в пикселях разметки) — копия у курсора держится так же.</summary>
    public double DragGrab => _dragGrab;
    public double TabWidth => _tabWidth;

    private void OnTabPressed(BrowserTab tab, PointerRoutedEventArgs e)
    {
        var props = e.GetCurrentPoint(tab.Cell).Properties;
        DebugLog.Write($"TAB pressed kind={props.PointerUpdateKind} L={props.IsLeftButtonPressed} M={props.IsMiddleButtonPressed} R={props.IsRightButtonPressed} at={e.GetCurrentPoint(_canvas).Position} removed={tab.Removed} src={e.OriginalSource?.GetType().Name}");
        e.Handled = true;
        HideHints();
        if (props.IsMiddleButtonPressed)
        {
            // Закрывается по отпусканию над этой же вкладкой: увёл курсор — передумал
            _middle = tab;
            tab.Cell.CapturePointer(e.Pointer);
            return;
        }
        if (!props.IsLeftButtonPressed) return;
        Activated?.Invoke(tab);
        _dragged = null;
        _dragging = false;
        _dragStartX = e.GetCurrentPoint(_canvas).Position.X;
        _dragGrab = _dragStartX - Canvas.GetLeft(tab.Cell);
        tab.Cell.CapturePointer(e.Pointer);
    }

    private void OnTabMoved(BrowserTab tab, PointerRoutedEventArgs e)
    {
        if (tab.Cell.PointerCaptures is not { Count: > 0 } || tab.Removed) return;
        var at = e.GetCurrentPoint(_canvas).Position;
        var x = at.X;
        if (!_dragging)
        {
            if (Math.Abs(x - _dragStartX) < 5 && Math.Abs(at.Y - ActualHeight / 2) < 20) return;
            _dragging = true;
            _dragged = tab;
            Canvas.SetZIndex(tab.Cell, 10);
            Motion.Fade(tab.Cell, 0.6f, Motion.HoverIn); // перетаскиваемая — полупрозрачная, как в WPF-версии
            HideHints();
        }

        // Утащили вниз от полосы (или в сторону за окно) — вкладку выносят из окна; её место в полосе бледнеет, за курсором едет копия.
        var outside = at.Y > ActualHeight + 30 || at.Y < -30 || x < -30 || x > ActualWidth + 30;
        if (outside != _outside)
        {
            _outside = outside;
            Motion.Fade(tab.Cell, outside ? 0.35f : 0.6f, Motion.HoverIn);
            if (!outside) DraggedBack?.Invoke();
        }
        if (outside)
        {
            DraggedOutside?.Invoke(tab);
            return;
        }

        // Вкладка едет за курсором, не выходя за полосу.
        var maxX = SlotX(_tabs.Count - 1, _tabWidth);
        var left = Math.Clamp(x - _dragGrab, Left, Math.Max(Left, maxX));
        var index = Math.Clamp((int)Math.Round((left - Left) / _tabWidth), 0, _tabs.Count - 1);
        var current = _tabs.IndexOf(tab);
        if (index != current)
        {
            _tabs.RemoveAt(current);
            _tabs.Insert(index, tab);
            Layout(animate: true);
        }
        _dragLeft = left;
        Motion.SetTranslation(tab.Cell, new Vector3((float)(left - Canvas.GetLeft(tab.Cell)), 0, 0));
    }

    private void OnTabReleased(BrowserTab tab, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(tab.Cell);
        DebugLog.Write($"TAB released kind={point.Properties.PointerUpdateKind} at={e.GetCurrentPoint(_canvas).Position} handled={e.Handled}");
        if (point.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.RightButtonReleased)
        {
            e.Handled = true;
            HideHints();
            if (!tab.Removed) MenuRequested?.Invoke(tab, point.Position);
            return;
        }
        if (point.Properties.PointerUpdateKind == Microsoft.UI.Input.PointerUpdateKind.MiddleButtonReleased)
        {
            e.Handled = true;
            var p = point.Position;
            var inside = p.X >= 0 && p.Y >= 0 && p.X < tab.Cell.ActualWidth && p.Y < tab.Cell.ActualHeight;
            var pressed = _middle == tab;
            _middle = null;
            tab.Cell.ReleasePointerCaptures();
            if (pressed && inside && !tab.Removed) CloseRequested?.Invoke(tab);
            return;
        }
        tab.Cell.ReleasePointerCaptures();
        EndDrag(tab);
    }

    /// <summary>Отпустили: вкладка доезжает до своего места.</summary>
    private void EndDrag(BrowserTab tab)
    {
        if (_dragged != tab) return;
        _dragged = null;
        _dragging = false;
        Motion.Fade(tab.Cell, 1, Motion.HoverIn);
        if (_outside)
        {
            _outside = false;
            DraggedBack?.Invoke();
            DroppedOutside?.Invoke(tab); // окно решит: новое окно, другое окно или ничего (тогда вкладка доедет на место)
            if (!_tabs.Contains(tab)) return;
        }
        var slot = SlotX(Math.Max(0, _tabs.IndexOf(tab)), _tabWidth);
        Canvas.SetLeft(tab.Cell, slot);
        Motion.SetTranslation(tab.Cell, new Vector3((float)(_dragLeft - slot), 0, 0));
        Motion.Translate(tab.Cell, Vector3.Zero, Slide, () => Canvas.SetZIndex(tab.Cell, 0));
        UpdateDividers();
        LayoutChanged?.Invoke();
    }
}
