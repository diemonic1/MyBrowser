using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace MyBrowser;

/// <summary>
/// Файлы тащат над иконкой приложения (на всплывающей или на боковой панели): курсор «+» вместо «нельзя» и рядом
/// своя подсказка «Открыть в …» (окно в оформлении программы, мышь и перетаскивание проходят сквозь него).
/// Картинку перетаскивания над панелями не показываем — она загораживала бы то, куда тащат.
/// Сами файлы иконка не принимает: задержка над ней открывает приложение (EdgeController.DragTick), и файлы кладут
/// прямо в страницу. Отпустили на иконке — приложение просто открывается.
/// </summary>
public static class FileDropHint
{
    /// <param name="open">Открыть приложение, если файлы отпустили прямо на его иконке.</param>
    public static void Attach(ItemsControl list, Action<PinnedSite> open)
    {
        list.AllowDrop = true;
        list.DragEnter += (_, e) => Over(list, e);
        list.DragOver += (_, e) => Over(list, e);
        list.DragLeave += (_, _) =>
        {
            // Переход с одной иконки на другую — тоже «ушли», но сразу следом «пришли» на другую: подсказку не дёргаем.
            var mark = _overCount;
            list.Dispatcher.BeginInvoke(() => { if (_overCount == mark) { Hide(); RestoreImage(); } },
                System.Windows.Threading.DispatcherPriority.Input);
        };
        list.Drop += (_, e) =>
        {
            if (!HasFiles(e)) return;
            var site = SiteOf(e);
            Hide();
            DropImage(e);
            // Ничего не «приняли»: программа, откуда тащили, не должна ничего удалять или считать скопированным.
            e.Effects = DragDropEffects.None;
            e.Handled = true;
            if (site != null) open(site);
        };
    }

    private static bool HasFiles(DragEventArgs e)
    {
        try
        {
            return e.Data.GetDataPresent(DataFormats.FileDrop) || e.Data.GetDataPresent("FileGroupDescriptorW");
        }
        catch { return false; }
    }

    private static PinnedSite? SiteOf(DragEventArgs e) =>
        (e.OriginalSource as FrameworkElement)?.DataContext as PinnedSite
        ?? (e.OriginalSource as FrameworkContentElement)?.DataContext as PinnedSite;

    private static int _overCount;

    private static void Over(ItemsControl list, DragEventArgs e)
    {
        _overCount++;
        if (!HasFiles(e)) return;
        HideImage(list, e);
        var site = SiteOf(e);
        var effect = site == null ? DragDropEffects.None
            : (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy
            : (e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link
            : DragDropEffects.None;
        e.Effects = effect;
        e.Handled = true;
        if (site == null || effect == DragDropEffects.None) Hide();
        else Show(site.Name);
    }

    // ───────────────────────────── подсказка у курсора ─────────────────────────────

    /// <summary>Подсказка стоит правее и ниже курсора — не под ним, чтобы не мешать бросить файлы.</summary>
    private const int OffsetX = 16, OffsetY = 20;

    private static Window? _hint;
    private static System.Windows.Documents.Run? _hintApp;
    private static bool _shown;

    /// <summary>Страховка: кнопку отпустили где-то ещё (событие «ушли» не пришло) — подсказку убираем.</summary>
    private static readonly System.Windows.Threading.DispatcherTimer _watch = NewWatch();

    private static System.Windows.Threading.DispatcherTimer NewWatch()
    {
        var t = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
        t.Tick += (_, _) => { if (!Native.MouseButtonDown()) Hide(); };
        return t;
    }

    private static void Show(string app)
    {
        var w = _hint ??= CreateHint();
        if (_hintApp!.Text != app) _hintApp.Text = app;
        if (!_shown)
        {
            _shown = true;
            w.Opacity = 0;
            if (!w.IsVisible) w.Show();
            w.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, TimeSpan.FromMilliseconds(120)));
            _watch.Start();
        }
        w.UpdateLayout();
        Place(w);
    }

    private static void Hide()
    {
        if (!_shown || _hint == null) return;
        _shown = false;
        _watch.Stop();
        _hint.BeginAnimation(UIElement.OpacityProperty, null);
        _hint.Opacity = 0;
        _hint.Hide();
    }

    /// <summary>Рядом с курсором, но в пределах его монитора (у правого или нижнего края — по другую сторону курсора).</summary>
    private static void Place(Window w)
    {
        var p = Native.Cursor();
        var m = Native.Monitors().FirstOrDefault(x => x.Bounds.Contains(p));
        var scale = m?.Scale ?? 1;
        var width = (int)Math.Ceiling(w.ActualWidth * scale);
        var height = (int)Math.Ceiling(w.ActualHeight * scale);
        var x = p.X + (int)(OffsetX * scale);
        var y = p.Y + (int)(OffsetY * scale);
        if (m != null)
        {
            if (x + width > m.Bounds.Right) x = p.X - (int)(OffsetX * scale) - width;
            if (y + height > m.Bounds.Bottom) y = p.Y - (int)(OffsetY * scale) - height;
        }
        Native.MoveTopmost(w, x, y);
    }

    private static Window CreateHint()
    {
        _hintApp = new System.Windows.Documents.Run { FontWeight = FontWeights.SemiBold };
        var text = new TextBlock { Foreground = (Brush)Application.Current.FindResource("TextBrush"), FontSize = 12 };
        text.Inlines.Add(new System.Windows.Documents.Run("Открыть в "));
        text.Inlines.Add(_hintApp);

        var w = new Window
        {
            WindowStyle = WindowStyle.None,
            AllowsTransparency = true,
            Background = Brushes.Transparent,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            ShowActivated = false,
            Topmost = true,
            Focusable = false,
            IsHitTestVisible = false,
            AllowDrop = false,
            SizeToContent = SizeToContent.WidthAndHeight,
            Left = -10000,
            Top = -10000,
            FontFamily = new FontFamily("Segoe UI Variable Text, Segoe UI"),
            Content = new Border
            {
                // Как подсказки (ToolTip) в программе.
                Background = new SolidColorBrush(Color.FromRgb(0x1E, 0x1E, 0x1E)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(9, 5, 9, 5),
                Child = text,
            },
        };
        w.SourceInitialized += (_, _) => Native.MakeClickThrough(w);
        return w;
    }

    // ───────────────────────────── картинка перетаскивания ─────────────────────────────
    // Программа, откуда тащат, рисует у курсора картинку (превью файла). Над панелями её прячем через помощник
    // оболочки Windows (IDropTargetHelper.Show(false)), а когда ушли с панели — показываем снова.

    private static IDropTargetHelper? _helper;
    private static bool _helperFailed;
    private static Window? _helperWindow;

    private static void HideImage(ItemsControl list, DragEventArgs e)
    {
        var window = Window.GetWindow(list);
        if (window == null || window == _helperWindow) return;
        HelperDo(h =>
        {
            if (e.Data is not System.Runtime.InteropServices.ComTypes.IDataObject data) return;
            if (_helperWindow != null) { h.Show(true); h.DragLeave(); }
            var p = Native.Cursor();
            h.DragEnter(Native.Handle(window), data, ref p, 0);
            h.Show(false);
            _helperWindow = window;
        });
    }

    private static void RestoreImage()
    {
        if (_helperWindow == null) return;
        _helperWindow = null;
        HelperDo(h => { h.Show(true); h.DragLeave(); });
    }

    private static void DropImage(DragEventArgs e)
    {
        if (_helperWindow == null) return;
        _helperWindow = null;
        HelperDo(h =>
        {
            var p = Native.Cursor();
            if (e.Data is System.Runtime.InteropServices.ComTypes.IDataObject data) h.Drop(data, ref p, 0);
            else h.DragLeave();
        });
    }

    private static void HelperDo(Action<IDropTargetHelper> action)
    {
        if (_helperFailed) return;
        try
        {
            _helper ??= (IDropTargetHelper)new DragDropHelper();
            action(_helper);
        }
        catch (Exception ex)
        {
            _helperFailed = true;
            App.Log(ex);
        }
    }

    [ComImport, Guid("4657278A-411B-11D2-839A-00C04FD918D0")]
    private class DragDropHelper;

    [ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTargetHelper
    {
        void DragEnter(IntPtr hwndTarget, System.Runtime.InteropServices.ComTypes.IDataObject data, ref Native.POINT pt, int effect);
        void DragLeave();
        void DragOver(ref Native.POINT pt, int effect);
        void Drop(System.Runtime.InteropServices.ComTypes.IDataObject data, ref Native.POINT pt, int effect);
        void Show([MarshalAs(UnmanagedType.Bool)] bool show);
    }
}
