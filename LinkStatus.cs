using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Адрес ссылки под курсором в левом нижнем углу страницы — вместо встроенной строки состояния WebView2
/// (у той жёсткий чёрный фон и её цвет не меняется). Фон — как у боковой и верхней панели (BarBrush).
/// Рисуется в Popup: обычный WPF-элемент поверх окна страницы не виден (страница — отдельное окно Windows).
/// Мышь сквозь подсказку проходит к странице.
/// </summary>
public static class LinkStatus
{
    public static void Attach(WebView2 view)
    {
        var cw = view.CoreWebView2;
        cw.Settings.IsStatusBarEnabled = false;

        var text = new TextBlock
        {
            FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };
        text.SetResourceReference(TextBlock.ForegroundProperty, "TextBrush");
        var box = new Border
        {
            Child = text, Padding = new Thickness(9, 4, 10, 5), BorderThickness = new Thickness(0, 1, 1, 0),
            CornerRadius = new CornerRadius(0, 7, 0, 0), IsHitTestVisible = false,
        };
        box.SetResourceReference(Border.BackgroundProperty, "BarBrush");
        box.SetResourceReference(Border.BorderBrushProperty, "Line2Brush");
        var popup = new Popup
        {
            Child = box, AllowsTransparency = true, PlacementTarget = view, Placement = PlacementMode.Custom,
            StaysOpen = true, Focusable = false,
            CustomPopupPlacementCallback = (size, target, _) =>
                [new CustomPopupPlacement(new Point(0, target.Height - size.Height), PopupPrimaryAxis.None)],
        };
        popup.Opened += (_, _) => MakeClickThrough(box);

        // Пока курсор ходит по ссылкам, окно подсказки не пересоздаётся: оно остаётся открытым, а прячется только
        // его содержимое — и не сразу, а через 150 мс (между соседними ссылками адрес на миг пустеет, подсказка мигала).
        var hideTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        hideTimer.Tick += (_, _) => { hideTimer.Stop(); box.Visibility = Visibility.Hidden; };
        Window? owner = null;
        // Подсказка обновляется, когда адрес перестал меняться (см. подписку на StatusBarTextChanged ниже).
        var settle = new System.Windows.Threading.DispatcherTimer(System.Windows.Threading.DispatcherPriority.Background)
            { Interval = TimeSpan.FromMilliseconds(70) };

        void Close()
        {
            hideTimer.Stop();
            settle.Stop();
            popup.IsOpen = false;
        }

        void Update()
        {
            var status = cw.StatusBarText;
            var window = Window.GetWindow(view);
            if (window != owner)
            {
                if (owner != null) owner.Deactivated -= OnDeactivated;
                owner = window;
                if (owner != null) owner.Deactivated += OnDeactivated;
            }
            if (!view.IsVisible || window is not { IsActive: true })
            {
                Close();
                return;
            }
            if (string.IsNullOrEmpty(status))
            {
                if (popup.IsOpen && box.Visibility == Visibility.Visible && !hideTimer.IsEnabled) hideTimer.Start();
                return;
            }
            hideTimer.Stop();
            text.Text = status;
            box.MaxWidth = Math.Max(160, view.ActualWidth * 0.6);
            box.Visibility = Visibility.Visible;
            if (popup.IsOpen)
            {
                // Пересчитать место: ширина подсказки поменялась.
                popup.HorizontalOffset += 0.01;
                popup.HorizontalOffset -= 0.01;
            }
            else popup.IsOpen = true;
        }

        void OnDeactivated(object? sender, EventArgs e) => Close();

        // Адрес меняется и когда страницу крутят: ссылки проезжают под неподвижным курсором — на каждом кадре.
        // Ввод (колесо) идёт в страницу через поток интерфейса программы, и если на каждое изменение спрашивать текст
        // у движка и перерисовывать прозрачное окно подсказки, колесо доходит до страницы пачками — прокрутка дёргается.
        // Поэтому подсказку обновляем, только когда адрес перестал меняться, и с низким приоритетом — после ввода.
        settle.Tick += (_, _) => { settle.Stop(); Update(); };
        cw.StatusBarTextChanged += (_, _) => { settle.Stop(); settle.Start(); };
        view.IsVisibleChanged += (_, _) => { if (!view.IsVisible) Close(); };
        view.Unloaded += (_, _) =>
        {
            Close();
            // Окно живёт дольше вкладки: отписываемся, чтобы оно не держало закрытую страницу.
            if (owner != null) owner.Deactivated -= OnDeactivated;
            owner = null;
        };
    }

    private const int GwlExStyle = -20;
    private const int WsExTransparent = 0x20;
    private const int WsExLayered = 0x80000;
    private const int WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    private static void MakeClickThrough(Visual child)
    {
        if (PresentationSource.FromVisual(child) is not HwndSource source) return;
        var style = (long)GetWindowLongPtr(source.Handle, GwlExStyle);
        SetWindowLongPtr(source.Handle, GwlExStyle, (IntPtr)(style | WsExTransparent | WsExLayered | WsExNoActivate));
    }
}
