using System.Numerics;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Path = Microsoft.UI.Xaml.Shapes.Path;

namespace MyBrowser.Next;

/// <summary>
/// The question of <see cref="SitePermission"/>: a small card in the top left corner of the page that asks. Unlike a dialog it dims and blocks nothing and takes
/// no focus: the page can be used while it is open. It lies next to the page, is visible only together with it (another tab, a hidden popup) and follows it to another window.
/// </summary>
internal sealed partial class SitePermissionCard : Grid
{
    /// <summary>The map pin: the font has only a circle for the location.</summary>
    public const string Pin = "M8,1.2 C4.9,1.2 2.6,3.6 2.6,6.6 C2.6,10.2 8,15.2 8,15.2 C8,15.2 13.4,10.2 13.4,6.6 C13.4,3.6 11.1,1.2 8,1.2 Z M8,4.6 A2,2 0 1 1 8,8.6 A2,2 0 1 1 8,4.6 Z";

    private const double Edge = 12;

    private readonly PageView _view;
    private readonly TaskCompletionSource<int> _answer = new();

    /// <summary>Index of the clicked button: allow, this time, block; -1: closed without an answer.</summary>
    /// <param name="icon">A glyph of the icon font or <see cref="Pin"/>.</param>
    /// <param name="gone">The page has gone to another address: the question closes by itself.</param>
    public static async Task<int> AskAsync(PageView view, string site, IReadOnlyList<(string Icon, string Text)> wants, CancellationToken gone)
    {
        var card = new SitePermissionCard(view, site, wants);
        var watch = view.RegisterPropertyChangedCallback(VisibilityProperty, (_, _) => card.Follow());
        RoutedEventHandler moved = (_, _) => card.Follow();
        view.Loaded += moved;
        view.Unloaded += moved;
        using var left = gone.Register(() => card._answer.TrySetResult(-1)); // cancelled on the interface thread
        try
        {
            card.Follow();
            return await Task.WhenAny(card._answer.Task, view.Gone) == card._answer.Task ? await card._answer.Task : -1;
        }
        finally
        {
            view.Loaded -= moved;
            view.Unloaded -= moved;
            view.UnregisterPropertyChangedCallback(VisibilityProperty, watch);
            card.IsHitTestVisible = false;
            Motion.Fade(card, 0, Motion.Hide, card.Detach);
        }
    }

    private SitePermissionCard(PageView view, string site, IReadOnlyList<(string Icon, string Text)> wants)
    {
        _view = view;
        HorizontalAlignment = HorizontalAlignment.Left;
        VerticalAlignment = VerticalAlignment.Top;
        Margin = new Thickness(Edge);
        RequestedTheme = ElementTheme.Dark;
        Canvas.SetZIndex(this, 1002); // pages are moved to the top, the card still stays above them

        var body = new Body();
        var title = new Grid();
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        title.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        title.Children.Add(Text(L.T("site_permission.title", ("site", site)), bold: true));
        var close = Look.IconButton("\uE711", 24, 24, 10, "", () => _answer.TrySetResult(-1), Look.Muted);
        close.VerticalAlignment = VerticalAlignment.Top;
        close.Margin = new Thickness(8, -2, -4, 0);
        SetColumn(close, 1);
        title.Children.Add(close);
        body.Children.Add(title);
        foreach (var (icon, text) in wants)
        {
            var line = new Grid { ColumnSpacing = 10 };
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            line.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            line.Children.Add(Icon(icon, Look.Text));
            var label = Text(text, bold: false);
            SetColumn(label, 1);
            line.Children.Add(label);
            body.Children.Add(line);
        }
        string[] buttons = [L.T("notify_permission.allow"), L.T("site_permission.once"), L.T("notify_permission.block")];
        body.Buttons = buttons.Length;
        for (var i = 0; i < buttons.Length; i++)
        {
            var index = i;
            body.Children.Add(DialogHost.ButtonOf(buttons[i], i == 0, () => _answer.TrySetResult(index)));
        }

        var shadow = new Border { IsHitTestVisible = false };
        var shade = PanelShadow.Attach(shadow, 12, Look.MenuBg);
        var card = new Border
        {
            Background = Look.Brush(Look.MenuBg), BorderBrush = Look.Brush(Look.MenuBorder), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 12, 14, 14), Child = body,
        };
        Glass.Attach(shadow, card, 12, Look.MenuBg, shade);
        Children.Add(shadow);
        Children.Add(card);
        PointerPressed += (_, e) => e.Handled = true; // a click on the card itself is not for the window under it
    }

    private static TextBlock Text(string text, bool bold) => new()
    {
        Text = text, FontSize = 13.5, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        Foreground = Look.Brush(Look.Text), FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
    };

    /// <param name="icon">A glyph of the icon font or <see cref="Pin"/>.</param>
    internal static FrameworkElement Icon(string icon, Windows.UI.Color color) => icon == Pin
        ? new Path
        {
            Data = (Geometry)XamlBindingHelper.ConvertValue(typeof(Geometry), Pin), Stroke = Look.Brush(color), StrokeThickness = 1.3,
            Width = 20, Height = 20, Stretch = Stretch.Uniform, VerticalAlignment = VerticalAlignment.Center,
        }
        : new FontIcon
        {
            Glyph = icon, FontFamily = Look.IconFont, FontSize = 18, Width = 20, Foreground = Look.Brush(color), VerticalAlignment = VerticalAlignment.Center,
        };

    /// <summary>Puts the card next to the page, where it is now, and shows it only while the page is on screen.</summary>
    private void Follow()
    {
        if (!_view.IsLoaded) { Detach(); return; }
        DependencyObject? place = _view.Parent;
        while (place != null && place is not Panel) place = VisualTreeHelper.GetParent(place);
        if (place is not Panel panel) { Detach(); return; }
        if (Parent != panel)
        {
            Detach();
            if (_view.Parent == panel)
            {
                SetRow(this, GetRow(_view));
                SetColumn(this, GetColumn(_view));
            }
            panel.Children.Add(this);
            Appear();
        }
        else if (Visibility == Visibility.Collapsed && _view.Visibility == Visibility.Visible) Appear();
        Visibility = _view.Visibility;
    }

    private void Appear()
    {
        Motion.SetOpacity(this, 0);
        Motion.SetTranslation(this, new Vector3(0, -8, 0));
        Motion.Fade(this, 1, Motion.Show);
        Motion.Translate(this, Vector3.Zero, Motion.Show);
    }

    private void Detach() => (Parent as Panel)?.Children.Remove(this);

    /// <summary>
    /// Lines with the buttons under them. The width is that of the buttons, which depends on the language; the text wraps to it.
    /// Where the buttons do not fit in a row (a narrow app popup), they stand one under another.
    /// </summary>
    private sealed partial class Body : Panel
    {
        private const double Gap = 8, LineGap = 10, AboveButtons = 14;
        public int Buttons;
        private bool _stacked;

        private IEnumerable<UIElement> Lines => Children.Take(Children.Count - Buttons);
        private IEnumerable<UIElement> Row => Children.Skip(Children.Count - Buttons);

        protected override Windows.Foundation.Size MeasureOverride(Windows.Foundation.Size room)
        {
            foreach (var b in Row) b.Measure(new Windows.Foundation.Size(double.PositiveInfinity, double.PositiveInfinity));
            var wide = Row.Sum(b => b.DesiredSize.Width) + Gap * (Buttons - 1);
            _stacked = wide > room.Width;
            var width = _stacked ? room.Width : wide;
            var height = Row.Sum(b => b.DesiredSize.Height) + Gap * (Buttons - 1);
            if (!_stacked) height = Row.Max(b => b.DesiredSize.Height);
            foreach (var line in Lines)
            {
                line.Measure(new Windows.Foundation.Size(width, double.PositiveInfinity));
                height += line.DesiredSize.Height;
            }
            return new Windows.Foundation.Size(width, height + LineGap * (Children.Count - Buttons - 1) + AboveButtons);
        }

        protected override Windows.Foundation.Size ArrangeOverride(Windows.Foundation.Size size)
        {
            double y = 0, x = 0;
            foreach (var line in Lines)
            {
                line.Arrange(new Windows.Foundation.Rect(0, y, size.Width, line.DesiredSize.Height));
                y += line.DesiredSize.Height + LineGap;
            }
            y += AboveButtons - LineGap;
            foreach (var b in Row)
            {
                b.Arrange(new Windows.Foundation.Rect(x, y, _stacked ? size.Width : b.DesiredSize.Width, b.DesiredSize.Height));
                if (_stacked) y += b.DesiredSize.Height + Gap;
                else x += b.DesiredSize.Width + Gap;
            }
            return size;
        }
    }
}
