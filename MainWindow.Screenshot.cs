using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

// Скриншот с прокруткой: пункт меню правой кнопки на странице вкладки. Сама съёмка — PageShooter (Core), окно со снимком — DialogHost.Screenshot.
public sealed partial class MainWindow
{
    /// <summary>Пункт — на самой странице (не на ссылке, картинке, выделенном тексте или поле ввода), рядом с переводом.</summary>
    private void AddScreenshotItem(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, BrowserTab tab)
    {
        var target = e.ContextMenuTarget;
        if (!cw.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase) && !cw.Source.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) return;
        if (target.Kind != CoreWebView2ContextMenuTargetKind.Page || target.HasLinkUri || target.HasSelection || target.IsEditable) return;

        var item = PageMenu.Item(cw, "Сделать скриншот с прокруткой", CoreWebView2ContextMenuItemKind.Command);
        item.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() => _ = Host(tab).ScreenshotAsync(tab));

        // Перед «Просмотреть код» движка (там же группа перевода); его нет — в конце.
        var at = e.MenuItems.Count;
        for (var i = 0; i < e.MenuItems.Count; i++)
            if (e.MenuItems[i].Name == "inspectElement") { at = i; break; }
        e.MenuItems.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
        e.MenuItems.Insert(at, item);
        if (at > 0 && e.MenuItems[at - 1].Kind != CoreWebView2ContextMenuItemKind.Separator)
            e.MenuItems.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
    }

    private async Task ScreenshotAsync(BrowserTab tab)
    {
        if (tab.Capturing || tab.Removed || tab.View.CoreWebView2 is not { } cw) return;
        tab.Capturing = true; // снимок для карточки вкладки в это время не делается
        var (_, close) = _dialogs.Progress("Делаю скриншот", "Страница прокручивается до конца, чтобы всё загрузилось. Не переключайте вкладку.");
        try
        {
            var shot = await new PageShooter((method, json) => cw.CallDevToolsProtocolMethodAsync(method, json).AsTask()).TakeAsync();
            var shown = await _dialogs.OpenScreenshotAsync(shot, () => SaveScreenshotAsync(shot), () => CopyScreenshotAsync(shot));
            close(); // окно со снимком уже поверх — затемнение не мигает
            await shown;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            close();
            await _dialogs.Info("Скриншот не получился", ex is TimeoutException
                ? "Страница не ответила. Не переключайте вкладку и не сворачивайте окно, пока делается скриншот."
                : "Страница закрылась, сменилась или её не удалось снять. Попробуйте ещё раз.");
        }
        finally { tab.Capturing = false; }
    }

    private static async Task<string> SaveScreenshotAsync(PageShot shot)
    {
        var path = Downloads.UniquePath(Downloads.Folder(), shot.FileName);
        await File.WriteAllBytesAsync(path, shot.Png);
        return path;
    }

    private static async Task CopyScreenshotAsync(PageShot shot)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(shot.Png.AsBuffer());
        stream.Seek(0);
        var data = new DataPackage();
        data.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
        Clipboard.SetContent(data);
        Clipboard.Flush(); // картинка остаётся в буфере и после закрытия программы
    }
}
