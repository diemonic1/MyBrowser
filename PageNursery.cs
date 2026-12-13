using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Скрытое окно за краем экрана, где создаются страницы, пока их не показывают: вкладка, открытая в фоне (средней
/// кнопкой по закладке или ссылке), восстановленные вкладки, приложение, загружаемое в память. Страница WebView2 —
/// отдельное окно Windows; когда движок создавал его прямо в окне браузера рядом с открытой страницей, открытая
/// страница на миг вспыхивала белым (первые несколько раз после запуска). В окно браузера страница переезжает,
/// когда её показывают (<see cref="MainWindow"/>.Activate) — тем же путём, что и вкладка, перетащенная в другое окно.
/// Окно живёт до выхода из программы: WebView2 выгружает страницу, когда закрывают окно, в котором её создали.
/// </summary>
internal static class PageNursery
{
    private static Window? _window;
    private static readonly Grid Grid = new();

    /// <summary>Кладёт страницу сюда скрытой (сначала убрав из прежнего места, если она где-то лежит).</summary>
    public static void Add(WebView2 view)
    {
        if (_window == null)
        {
            _window = new Window
            {
                Title = "MyBrowser", WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false, ShowActivated = false, Focusable = false,
                Left = -32000, Top = -32000, Width = 1024, Height = 720, Content = Grid,
            };
            new WindowInteropHelper(_window).EnsureHandle();
            Native.MakeNoActivate(_window); // не в Alt+Tab и не получает фокус
            _window.Show();
        }
        view.Visibility = Visibility.Collapsed;
        if (Grid.Children.Contains(view)) return;
        (view.Parent as Panel)?.Children.Remove(view);
        Grid.Children.Add(view);
    }

    /// <summary>Страница лежит здесь (создана, но ещё ни разу не показана в окне браузера).</summary>
    public static bool Holds(WebView2 view) => Grid.Children.Contains(view);

    public static void Remove(WebView2 view) => Grid.Children.Remove(view);

    /// <summary>Окно, поверх которого показывать окна-вопросы страницы: для страницы отсюда — окно браузера.</summary>
    public static Window? OwnerOf(WebView2 view)
    {
        var w = Window.GetWindow(view);
        return w != null && w == _window ? Application.Current?.MainWindow : w;
    }
}
