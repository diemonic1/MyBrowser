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

        void Update()
        {
            var status = cw.StatusBarText;
            if (string.IsNullOrEmpty(status) || !view.IsVisible || Window.GetWindow(view) is not { IsActive: true })
            {
                popup.IsOpen = false;
                return;
            }
            text.Text = status;
            box.MaxWidth = Math.Max(160, view.ActualWidth * 0.6);
            if (popup.IsOpen)
            {
                // Пересчитать место: ширина подсказки поменялась.
                popup.HorizontalOffset += 0.01;
                popup.HorizontalOffset -= 0.01;
            }
            else popup.IsOpen = true;
        }

        cw.StatusBarTextChanged += (_, _) => Update();
        view.IsVisibleChanged += (_, _) => { if (!view.IsVisible) popup.IsOpen = false; };
        view.Unloaded += (_, _) => popup.IsOpen = false;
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
