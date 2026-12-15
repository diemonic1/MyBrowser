using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shell;

namespace MyBrowser;

/// <summary>
/// Менеджер расширений — попап под кнопкой справа от строки адреса. Два вида (UiSettings.ExtPopupMode):
/// профессиональный (как D!EMONIC Extension Manager) и компактный (как в Яндекс Браузере). Тянется за края,
/// размер каждого вида запоминается. Закрывается, когда уходит фокус.
/// </summary>
public sealed class ExtensionsManagerPopup : Window
{
    private static ExtensionsManagerPopup? _open;
    private static FrameworkElement? _closedAnchor;
    private static DateTime _closedUtc;

    private readonly FrameworkElement _anchor;
    private readonly bool _pro;
    private readonly ScrollViewer _scroll = new() { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
    private readonly TextBlock _count = new() { Foreground = ExtensionList.Muted, FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBox? _search;
    private readonly System.Windows.Threading.DispatcherTimer? _searchTimer;
    private int _modal;
    private bool _closing;

    /// <summary>Открыть (или закрыть, если уже открыт у этой кнопки).</summary>
    public static void Toggle(FrameworkElement anchor, Window owner)
    {
        if (_open is { } o)
        {
            var same = o._anchor == anchor;
            o.CloseNow();
            if (same) return;
        }
        // Щелчок по кнопке сначала уводит фокус — попап закрывается сам; этот же щелчок не должен открыть его снова.
        else if (_closedAnchor == anchor && DateTime.UtcNow - _closedUtc < TimeSpan.FromMilliseconds(350)) return;
        _open = new ExtensionsManagerPopup(anchor, owner);
        _open.Show();
    }

    public static void CloseOpen() => _open?.CloseNow();

    private ExtensionsManagerPopup(FrameworkElement anchor, Window owner)
    {
        _anchor = anchor;
        Owner = owner;
        var ui = ExtensionsHub.Ui();
        _pro = ui.ExtPopupMode == ExtPopupMode.Professional;
        Title = "Расширения";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0)); // почти прозрачный: за края можно тянуть
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.CanResize;
        WindowChrome.SetWindowChrome(this, new WindowChrome
        {
            CaptionHeight = 0, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(8), UseAeroCaptionButtons = false,
        });
        MinWidth = 280;
        MinHeight = 220;
        Width = Math.Max(MinWidth, _pro ? ui.ExtProWidth : ui.ExtCompactWidth);
        Height = Math.Max(MinHeight, _pro ? ui.ExtProHeight : ui.ExtCompactHeight);

        var root = new DockPanel();
        // Шапка
        var head = new DockPanel { Margin = new Thickness(14, 12, 10, 8), LastChildFill = true };
        var title = new TextBlock { Text = "Расширения", Foreground = ExtensionList.Text, FontSize = 15, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center };
        DockPanel.SetDock(title, Dock.Left);
        head.Children.Add(title);
        if (_pro)
        {
            _search = new TextBox
            {
                Width = 220, Margin = new Thickness(14, 0, 0, 0), Padding = new Thickness(8, 5, 8, 5), FontSize = 13,
                Background = ExtensionList.RowBg, Foreground = ExtensionList.Text, BorderThickness = new Thickness(0),
                CaretBrush = ExtensionList.Text, HorizontalAlignment = HorizontalAlignment.Right, ToolTip = "Поиск по названию",
            };
            // Список перестраивается не на каждую букву, а когда набор приостановился.
            _searchTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _searchTimer.Tick += (_, _) => { _searchTimer.Stop(); if (!_closing) Fill(); };
            _search.TextChanged += (_, _) => { _searchTimer.Stop(); _searchTimer.Start(); };
            DockPanel.SetDock(_search, Dock.Right);
            head.Children.Add(_search);
        }
        DockPanel.SetDock(head, Dock.Top);
        root.Children.Add(head);

        // Низ: «Добавить расширение» (и в профессиональном — счётчик)
        var foot = new DockPanel { Margin = new Thickness(12, 6, 12, 12) };
        var add = new Button { Style = (Style)FindResource("DialogButton"), Content = "Добавить расширение", Padding = new Thickness(14, 7, 14, 7) };
        add.Click += (_, _) => { CloseNow(); ExtensionsHub.OpenUrl("https://chromewebstore.google.com/"); };
        if (_pro)
        {
            DockPanel.SetDock(add, Dock.Right);
            foot.Children.Add(add);
            foot.Children.Add(_count);
        }
        else
        {
            add.HorizontalAlignment = HorizontalAlignment.Stretch;
            foot.Children.Add(add);
        }
        DockPanel.SetDock(foot, Dock.Bottom);
        root.Children.Add(foot);

        _scroll.Padding = new Thickness(_pro ? 12 : 6, 0, _pro ? 12 : 6, 0);
        root.Children.Add(_scroll);

        var slide = new TranslateTransform(0, -8);
        Opacity = 0;
        Loaded += (_, _) =>
        {
            // Плавное появление: проявляется и чуть съезжает вниз из-под кнопки.
            var ease = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut };
            BeginAnimation(OpacityProperty, new System.Windows.Media.Animation.DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(150)) { EasingFunction = ease });
            slide.BeginAnimation(TranslateTransform.YProperty, new System.Windows.Media.Animation.DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(170)) { EasingFunction = ease });
        };
        // Тень — у отдельной подложки под карточкой: наведение на строки списка не пересчитывает размытие всего содержимого.
        var shadow = new Border
        {
            Background = ExtensionList.Bg, CornerRadius = new CornerRadius(12), Margin = new Thickness(8),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 16, ShadowDepth = 2, Opacity = 0.5 },
        };
        var card = new Border
        {
            Background = ExtensionList.Bg, CornerRadius = new CornerRadius(12), Margin = new Thickness(8),
            BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)), BorderThickness = new Thickness(1),
            Child = root,
        };
        var layers = new Grid { RenderTransform = slide };
        layers.Children.Add(shadow);
        layers.Children.Add(card);
        Content = layers;

        Fill();
        Place();
        ExtensionsHub.Changed += OnChanged;
        // Окно-вопрос над менеджером (например «закреплено уже 10») уводит фокус — менеджер под ним не закрывается.
        Deactivated += (_, _) => { if (_modal == 0 && OwnedWindows.Count == 0) CloseNow(); };
        PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; CloseNow(); } };
        SizeChanged += (_, _) => { if (IsLoaded) Remember(); };
        Closed += (_, _) =>
        {
            ExtensionsHub.Changed -= OnChanged;
            _searchTimer?.Stop();
            if (_open == this) _open = null;
        };
        Loaded += (_, _) => { if (_search != null) _search.Focus(); };
    }

    private void OnChanged() => Dispatcher.BeginInvoke(() => { if (!_closing) Fill(); });

    private void Fill()
    {
        var offset = _scroll.VerticalOffset;
        var ctx = new ExtensionList.Context
        {
            Owner = this,
            Modal = async f =>
            {
                _modal++;
                try { await f(); }
                finally { _modal--; if (!_closing) Activate(); }
            },
            BeforeLeave = CloseNow,
            ShowInfo = e =>
            {
                _modal++;
                var card = ExtensionInfoCard.Show(e, this, onLeave: CloseNow);
                card.Closed += (_, _) =>
                {
                    _modal--;
                    if (!_closing) Activate();
                };
            },
        };
        _scroll.Content = ExtensionList.Build(_pro, ctx, _search?.Text);
        _scroll.ScrollToVerticalOffset(offset);
        _count.Text = "Количество установленных расширений: " + ExtensionsHub.Visible.Count;
    }

    private void Remember()
    {
        var ui = ExtensionsHub.Ui();
        if (_pro) { ui.ExtProWidth = Math.Round(Width); ui.ExtProHeight = Math.Round(Height); }
        else { ui.ExtCompactWidth = Math.Round(Width); ui.ExtCompactHeight = Math.Round(Height); }
    }

    /// <summary>Под кнопкой, по её правому краю (тень — снаружи карточки, поэтому с поправкой на поля).</summary>
    private void Place()
    {
        var source = PresentationSource.FromVisual(_anchor);
        if (source?.CompositionTarget == null) return;
        var toDip = source.CompositionTarget.TransformFromDevice;
        var br = toDip.Transform(_anchor.PointToScreen(new Point(_anchor.ActualWidth, _anchor.ActualHeight)));
        var work = SystemParameters.WorkArea;
        try
        {
            var px = _anchor.PointToScreen(new Point(0, 0));
            var screen = System.Windows.Forms.Screen.FromPoint(new System.Drawing.Point((int)px.X, (int)px.Y)).WorkingArea;
            work = new Rect(toDip.Transform(new Point(screen.Left, screen.Top)), toDip.Transform(new Point(screen.Right, screen.Bottom)));
        }
        catch { /* основной экран */ }
        Height = Math.Min(Height, work.Height - 20);
        Left = Math.Max(work.Left, Math.Min(br.X - Width + 8, work.Right - Width));
        Top = Math.Min(br.Y - 2, work.Bottom - Height);
    }

    private void CloseNow()
    {
        if (_closing) return;
        _closing = true;
        _closedAnchor = _anchor;
        _closedUtc = DateTime.UtcNow;
        Remember();
        ExtensionsHub.SaveUi();
        Dispatcher.BeginInvoke(() => { try { Close(); } catch { /* уже */ } });
    }
}
