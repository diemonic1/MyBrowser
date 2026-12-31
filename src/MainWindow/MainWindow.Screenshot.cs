using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

// Screenshot of the whole page: an item of the right-click menu on a tab page. The capture itself — PageShooter (Core), the preview window — DialogHost.Screenshot.
public sealed partial class MainWindow
{
    /// <summary>The page is a site or a file from the disk, not one of the program's own.</summary>
    private static bool CanShoot(CoreWebView2 cw) =>
        cw.Source.StartsWith("http", StringComparison.OrdinalIgnoreCase) || cw.Source.StartsWith("file:", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// "Ask Google Lens" (<see cref="CanAskLens"/>) and the screenshot, one group next to translation. The screenshot is on the page itself only
    /// (not on a link, image, selected text or input field).
    /// </summary>
    private void AddShotItems(CoreWebView2 cw, CoreWebView2ContextMenuRequestedEventArgs e, BrowserTab tab)
    {
        var target = e.ContextMenuTarget;
        var items = new List<CoreWebView2ContextMenuItem>();
        void Add(string label, string picture, Action run)
        {
            var item = PageMenu.Item(cw, label, CoreWebView2ContextMenuItemKind.Command, PageMenu.Picture(picture));
            item.CustomItemSelected += (_, _) => DispatcherQueue.TryEnqueue(() => run());
            items.Add(item);
        }
        if (CanAskLens(cw, target)) Add(L.T("page_menu.ask_lens"), "lens", () => _ = Host(tab).AskLensAsync(tab));
        if (CanShoot(cw) && target.Kind == CoreWebView2ContextMenuTargetKind.Page && !target.HasLinkUri && !target.HasSelection && !target.IsEditable)
            Add(L.T("page_menu.screenshot"), "screenshot", () => _ = Host(tab).ScreenshotAsync(tab));
        if (items.Count == 0) return;

        // Before the engine's "Inspect" (the translation group is there too); if absent — at the end.
        var at = e.MenuItems.Count;
        for (var i = 0; i < e.MenuItems.Count; i++)
            if (e.MenuItems[i].Name == "inspectElement") { at = i; break; }
        e.MenuItems.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
        foreach (var item in Enumerable.Reverse(items)) e.MenuItems.Insert(at, item);
        if (at > 0 && e.MenuItems[at - 1].Kind != CoreWebView2ContextMenuItemKind.Separator)
            e.MenuItems.Insert(at, PageMenu.Item(cw, "", CoreWebView2ContextMenuItemKind.Separator));
    }

    private async Task ScreenshotAsync(BrowserTab tab)
    {
        if (tab.Capturing || tab.Removed || tab.View.CoreWebView2 is not { } cw) return;
        tab.Capturing = true; // no tab card snapshot is taken meanwhile
        var (_, close) = _dialogs.ForPage().Progress(L.T("screenshot.progress_title"), L.T("screenshot.progress_text"));
        try
        {
            var shot = await new PageShooter((method, json) => cw.CallDevToolsProtocolMethodAsync(method, json).AsTask()).TakeAsync();
            var shown = await _dialogs.OpenScreenshotAsync(shot, () => SaveScreenshotAsync(shot), () => CopyScreenshotAsync(shot, tab.Context));
            close(); // the screenshot window is already on top — the dimming does not flicker
            await shown;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            close();
            await _dialogs.ForPage().Info(L.T("screenshot.failed_title"), ex is TimeoutException
                ? L.T("screenshot.failed_timeout")
                : L.T("screenshot.failed_text"));
        }
        finally { tab.Capturing = false; }
    }

    private static async Task<string> SaveScreenshotAsync(PageShot shot)
    {
        var path = Downloads.UniquePath(Downloads.Folder(), shot.FileName);
        await File.WriteAllBytesAsync(path, shot.Png);
        return path;
    }

    private static async Task CopyScreenshotAsync(PageShot shot, TabContext context)
    {
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(shot.Png.AsBuffer());
        stream.Seek(0);
        var data = new DataPackage();
        data.SetBitmap(RandomAccessStreamReference.CreateFromStream(stream));
        CopyBuffer.Set(data, context.IsIncognito);
    }
}
