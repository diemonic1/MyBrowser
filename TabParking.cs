using System.Windows;
using System.Windows.Controls;

namespace MyBrowser;

/// <summary>
/// Скрытое окно за краем экрана, где грузятся страницы фоновых вкладок, пока их ни разу не открывали. Страница
/// движка (WebView2) — окно Windows, и ей нужно окно-родитель; положенная прямо в окно браузера рядом с открытой
/// страницей, она заставляла ту мигнуть. Когда вкладку открывают, её страница переезжает в окно браузера уже
/// загруженной (Activate → Attach). Одно на всю программу: фоновую вкладку можно унести в другое окно браузера.
/// </summary>
internal static class TabParking
{
    private static Window? _window;
    private static Grid? _grid;

    /// <summary>Положить страницу сюда (из прежнего места, если она где-то лежала). Размер — как у места страницы в браузере.</summary>
    public static void Park(FrameworkElement view, Size size)
    {
        Ensure();
        if (size.Width >= 200 && size.Height >= 200)
        {
            _window!.Width = size.Width;
            _window.Height = size.Height;
        }
        if (view.Parent == _grid) return;
        (view.Parent as Panel)?.Children.Remove(view);
        _grid!.Children.Add(view);
    }

    private static void Ensure()
    {
        if (_window != null) return;
        _grid = new Grid();
        _window = new Window
        {
            Title = "MyBrowser — фоновые вкладки", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false, ShowActivated = false, Focusable = false,
            Left = -32000, Top = -32000, Width = 1280, Height = 800, Content = _grid,
        };
        // После сна или смены мониторов Windows переносит окна из-за экрана на экран — прятать ещё и средствами DWM.
        Native.Cloak(_window, true);
        Native.MakeNoActivate(_window);
        _window.Show();
    }
}
