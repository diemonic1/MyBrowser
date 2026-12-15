using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Graphics;
using WinRT.Interop;
using WinUIEx;

namespace MyBrowser.Next;

/// <summary>
/// Проба этапа 0: прозрачное окно без рамки в форме «чёлки» у верхнего края основного монитора.
/// Проверяем: нет чёрного фона при появлении; вне фигуры щелчки проходят насквозь; окно не забирает фокус
/// и не появляется на панели задач; выезд и уезд — быстрые, без мигания, их можно прервать на полпути.
///
/// Окно всё время открыто, а «спрятано» — значит, его область пустая: нет ни показа окна (и его первого кадра),
/// ни помех щелчкам под ним.
/// </summary>
public sealed class NotchWindow : Window
{
    private const double Length = 380, Depth = 68, Radius = 22;

    private readonly nint _hwnd;
    private readonly Grid _panel = new();
    private readonly List<Windows.Foundation.Point> _shape = NotchShape.Top(Length, Depth, Radius);
    private double _scale = 1;

    public bool IsShown { get; private set; }

    public NotchWindow()
    {
        Title = "MyBrowser Next — проба панели";
        SystemBackdrop = new TransparentTintBackdrop();

        var outline = new Polygon
        {
            Fill = new SolidColorBrush(ColorHelper.FromArgb(0xF2, 0x1C, 0x1D, 0x22)),
            Stroke = new SolidColorBrush(ColorHelper.FromArgb(0x38, 0xFF, 0xFF, 0xFF)),
            StrokeThickness = 1,
        };
        foreach (var p in _shape) outline.Points.Add(p);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 4),
        };
        buttons.Children.Add(IconButton("", "Проба: наведение и нажатие", null));
        buttons.Children.Add(IconButton("", "Проба: наведение и нажатие", null));
        buttons.Children.Add(IconButton("", "Проба: наведение и нажатие", null));
        buttons.Children.Add(IconButton("", "Спрятать панель", Hide));

        _panel.Width = Length;
        _panel.Height = Depth;
        _panel.HorizontalAlignment = HorizontalAlignment.Left;
        _panel.VerticalAlignment = VerticalAlignment.Top;
        _panel.Children.Add(outline);
        _panel.Children.Add(buttons);

        var root = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        root.Children.Add(_panel);
        Content = root;

        _hwnd = WindowNative.GetWindowHandle(this);
        Native.MakeToolNoActivate(_hwnd);
        Native.NoSystemFrame(_hwnd);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.SetBorderAndTitleBar(false, false);
            op.IsResizable = false;
            op.IsMaximizable = false;
            op.IsMinimizable = false;
            op.IsAlwaysOnTop = true;
        }

        // Сначала на нужный монитор, потом размер — уже в его масштабе.
        var area = DisplayArea.Primary.OuterBounds;
        AppWindow.Move(new PointInt32(area.X + area.Width / 2, area.Y));
        _scale = Native.GetDpiForWindow(_hwnd) / 96.0;
        int w = (int)Math.Ceiling(Length * _scale), h = (int)Math.Ceiling(Depth * _scale);
        AppWindow.MoveAndResize(new RectInt32(area.X + (area.Width - w) / 2, area.Y, w, h));

        Native.SetEmptyShape(_hwnd);
        Motion.SetTranslation(_panel, new Vector3(0, (float)-Depth, 0));
        AppWindow.Show(false);
        _panel.Loaded += (_, _) => Show();
    }

    public void Toggle()
    {
        if (IsShown) Hide();
        else Show();
    }

    public void Show()
    {
        IsShown = true;
        Native.SetShape(_hwnd, _shape, _scale);
        Motion.Translate(_panel, Vector3.Zero, Motion.Show);
    }

    public void Hide()
    {
        IsShown = false;
        Motion.Translate(_panel, new Vector3(0, (float)-Depth, 0), Motion.Hide, () =>
        {
            if (!IsShown) Native.SetEmptyShape(_hwnd);
        });
    }

    /// <summary>Круглая кнопка со значком: подсветка при наведении, сжатие при нажатии.</summary>
    private static FrameworkElement IconButton(string glyph, string tip, Action? click)
    {
        var glow = new Microsoft.UI.Xaml.Shapes.Ellipse { Fill = new SolidColorBrush(ColorHelper.FromArgb(0x33, 0xFF, 0xFF, 0xFF)) };
        var icon = new FontIcon { Glyph = glyph, FontSize = 16 };
        var button = new Grid { Width = 40, Height = 40, Background = new SolidColorBrush(Colors.Transparent) };
        button.Children.Add(glow);
        button.Children.Add(icon);
        ToolTipService.SetToolTip(button, tip);
        Motion.AttachHover(button, glow);
        Motion.AttachPress(button);
        if (click != null) button.Tapped += (_, _) => click();
        return button;
    }
}
