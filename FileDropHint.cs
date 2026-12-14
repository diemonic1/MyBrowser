using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using ComDataObject = System.Runtime.InteropServices.ComTypes.IDataObject;

namespace MyBrowser;

/// <summary>
/// Файлы тащат над иконкой приложения (на всплывающей или на боковой панели): курсор показывает, что так можно, —
/// «+» и подпись «Открыть в …» у картинки перетаскивания (если её рисует программа, откуда тащат), а не «нельзя».
/// Сами файлы иконка не принимает: задержка над ней открывает приложение (EdgeController.DragTick), и файлы кладут
/// прямо в страницу. Отпустили на иконке — приложение просто открывается.
/// </summary>
public static class FileDropHint
{
    /// <param name="open">Открыть приложение, если файлы отпустили прямо на его иконке.</param>
    public static void Attach(ItemsControl list, Action<PinnedSite> open)
    {
        list.AllowDrop = true;
        list.DragEnter += (_, e) => Over(list, e, enter: true);
        list.DragOver += (_, e) => Over(list, e, enter: false);
        list.DragLeave += (_, e) =>
        {
            // Переход с одной иконки на другую — тоже «ушли» (с иконки), но не со списка: картинку не дёргаем.
            var at = e.GetPosition(list);
            if (at.X >= 0 && at.Y >= 0 && at.X < list.ActualWidth && at.Y < list.ActualHeight) return;
            Leave(e);
        };
        list.Drop += (_, e) =>
        {
            if (!HasFiles(e)) return;
            var site = SiteOf(e);
            SetDescription(e, null);
            HelperDo(h =>
            {
                var p = Native.Cursor();
                if (e.Data is ComDataObject data) h.Drop(data, ref p, 0);
            });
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

    private static void Over(ItemsControl list, DragEventArgs e, bool enter)
    {
        if (!HasFiles(e)) return;
        var site = SiteOf(e);
        var effect = site == null ? DragDropEffects.None
            : (e.AllowedEffects & DragDropEffects.Copy) != 0 ? DragDropEffects.Copy
            : (e.AllowedEffects & DragDropEffects.Link) != 0 ? DragDropEffects.Link
            : DragDropEffects.None;
        e.Effects = effect;
        e.Handled = true;
        SetDescription(e, site == null || effect == DragDropEffects.None ? null : site.Name,
            effect == DragDropEffects.Link ? DropImageLink : DropImageCopy);

        var window = Window.GetWindow(list);
        HelperDo(h =>
        {
            var p = Native.Cursor();
            if (enter || window != _helperWindow)
            {
                if (e.Data is not ComDataObject data || window == null) return;
                if (_helperWindow != null) h.DragLeave();
                _helperWindow = window;
                h.DragEnter(Native.Handle(window), data, ref p, (int)effect);
            }
            else h.DragOver(ref p, (int)effect);
        });
    }

    private static void Leave(DragEventArgs e)
    {
        if (!HasFiles(e)) return;
        SetDescription(e, null);
        HelperDo(h =>
        {
            if (_helperWindow == null) return;
            _helperWindow = null;
            h.DragLeave();
        });
    }

    // ───────────────────────────── картинка и подпись перетаскивания (оболочка Windows) ─────────────────────────────

    private const int DropImageInvalid = -1, DropImageCopy = 1, DropImageLink = 4;

    private static IDropTargetHelper? _helper;
    private static bool _helperFailed;
    private static Window? _helperWindow;
    private static object? _descData;
    private static string? _descKey;

    /// <summary>Помощник оболочки рисует картинку перетаскивания над нашим окном (с подписью); не вышло — без неё.</summary>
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

    /// <summary>
    /// Подпись у картинки перетаскивания: «Открыть в {приложение}»; null — убрать (иначе она осталась бы над другими окнами).
    /// </summary>
    private static void SetDescription(DragEventArgs e, string? app, int image = DropImageCopy)
    {
        if (e.Data is not ComDataObject data) return;
        // Подпись меняем, только когда она другая (DragOver приходит на каждое движение мыши).
        var key = app == null ? null : image + app;
        if (ReferenceEquals(data, _descData) && key == _descKey) return;
        _descData = data;
        _descKey = key;
        var hGlobal = IntPtr.Zero;
        try
        {
            var d = new DROPDESCRIPTION
            {
                type = app == null ? DropImageInvalid : image,
                szMessage = app == null ? "" : "Открыть в %1",
                szInsert = app ?? "",
            };
            var size = Marshal.SizeOf<DROPDESCRIPTION>();
            hGlobal = GlobalAlloc(0x0042 /* GHND */, (UIntPtr)size);
            if (hGlobal == IntPtr.Zero) return;
            var ptr = GlobalLock(hGlobal);
            Marshal.StructureToPtr(d, ptr, false);
            GlobalUnlock(hGlobal);

            var format = new System.Runtime.InteropServices.ComTypes.FORMATETC
            {
                cfFormat = (short)DataFormats.GetDataFormat("DropDescription").Id,
                dwAspect = System.Runtime.InteropServices.ComTypes.DVASPECT.DVASPECT_CONTENT,
                lindex = -1,
                tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
            };
            var medium = new System.Runtime.InteropServices.ComTypes.STGMEDIUM
            {
                tymed = System.Runtime.InteropServices.ComTypes.TYMED.TYMED_HGLOBAL,
                unionmember = hGlobal,
            };
            data.SetData(ref format, ref medium, true);
            hGlobal = IntPtr.Zero; // память теперь у объекта данных
        }
        catch { /* программа, откуда тащат, подписи не поддерживает — останется просто курсор «+» */ }
        finally
        {
            if (hGlobal != IntPtr.Zero) GlobalFree(hGlobal);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DROPDESCRIPTION
    {
        public int type;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szMessage;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szInsert;
    }

    [ComImport, Guid("4657278A-411B-11D2-839A-00C04FD918D0")]
    private class DragDropHelper;

    [ComImport, Guid("4657278B-411B-11D2-839A-00C04FD918D0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDropTargetHelper
    {
        void DragEnter(IntPtr hwndTarget, ComDataObject data, ref Native.POINT pt, int effect);
        void DragLeave();
        void DragOver(ref Native.POINT pt, int effect);
        void Drop(ComDataObject data, ref Native.POINT pt, int effect);
        void Show([MarshalAs(UnmanagedType.Bool)] bool show);
    }

    [DllImport("kernel32.dll")] private static extern IntPtr GlobalAlloc(uint flags, UIntPtr bytes);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern bool GlobalUnlock(IntPtr h);
    [DllImport("kernel32.dll")] private static extern IntPtr GlobalFree(IntPtr h);
}
