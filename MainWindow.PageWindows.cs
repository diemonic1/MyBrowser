using System.IO;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Окна, которые открывают сайты: что открыть окном (PageWindow), а что вкладкой, и что подключается к странице такого окна.
public sealed partial class MainWindow
{
    /// <summary>
    /// Сайт просит именно окно (window.open с размером, местом или «popup»), а не вкладку: движок сообщает, что панель инструментов
    /// у него показывать не надо. Окно без щелчка человека Chrome не открывает вовсе — у нас оно, как и раньше, вкладка в фоне.
    /// </summary>
    private static bool WantsWindow(CoreWebView2NewWindowRequestedEventArgs e)
    {
        try { return e.IsUserInitiated && !e.WindowFeatures.ShouldDisplayToolbar; }
        catch { return false; } // признаков окна нет
    }

    /// <summary>
    /// Открывает окно сайта отдельным окном, если это всплывающее окно или «картинка в картинке». false — это обычная ссылка, её место — вкладка.
    /// </summary>
    /// <param name="opener">Страница, которая открывает окно.</param>
    /// <param name="near">Окно, рядом с которым его показать.</param>
    /// <param name="back">Показать открывшую страницу (кнопка «картинки в картинке»).</param>
    private bool TryOpenPageWindow(CoreWebView2NewWindowRequestedEventArgs e, PictureHint? hint, WebView2? opener, nint near, Action? back)
    {
        var picture = hint?.Take(e);
        if (picture == null && (!WantsWindow(e) || IsSettingsLink(e.Uri))) return false;
        _ = OpenPageWindowAsync(e, picture, opener, near, back);
        return true;
    }

    private async Task OpenPageWindowAsync(CoreWebView2NewWindowRequestedEventArgs e, (int Width, int Height)? picture, WebView2? opener, nint near, Action? back)
    {
        var deferral = e.GetDeferral();
        PageWindow? window = null;
        try
        {
            var (width, height) = picture ?? (0, 0);
            if (picture == null && e.WindowFeatures is { HasSize: true } f) (width, height) = ((int)f.Width, (int)f.Height);
            var site = "";
            try { site = UrlUtil.HostOf(opener?.CoreWebView2?.Source ?? ""); } catch { /* страницу закрыли */ }
            window = new PageWindow(picture != null, width, height, near, opener, site, ++_extWindowSeq, back);
            window.ShowTitle(e.Uri, null);
            if (await window.StartAsync() && TryCore(window.View) is { } cw)
            {
                AttachPageWindow(window, cw);
                e.NewWindow = cw; // связь с открывшей страницей (window.opener, postMessage) остаётся
            }
            else window.Close();
            e.Handled = true;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            e.Handled = true;
            try { window?.Close(); } catch { /* уже закрыто */ }
        }
        finally { deferral.Complete(); }
    }

    private void AttachPageWindow(PageWindow window, CoreWebView2 cw)
    {
        cw.Settings.IsStatusBarEnabled = false;
        cw.StatusBarTextChanged += (_, _) => LinkStatus.For(window.Host).Set(ExtensionMenus.Safe(() => cw.StatusBarText));
        cw.WindowCloseRequested += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!window.IsClosed) window.Close(); });
        cw.ContainsFullScreenElementChanged += (_, _) => DispatcherQueue.TryEnqueue(() => { if (!window.IsClosed) window.SetFullScreen(cw.ContainsFullScreenElement); });
        cw.DocumentTitleChanged += (_, _) => window.ShowTitle(cw.Source, cw.DocumentTitle);
        cw.SourceChanged += (_, _) => window.ShowTitle(cw.Source, cw.DocumentTitle);
        ScriptDialogs.Attach(cw, () => window.IsClosed ? null : window.Dialogs, window.Reveal);
        WireDownloads(cw, null);
        AttachImageMenu(cw, () => window.View, address => (Focused ?? this).OpenUrl(address), fromApp: true);
        AttachExtensionMenu(cw, () => window.EngineWindow);
        _ = SmoothScroll.AttachAsync(cw, _ui);
        _ = AddKeyScriptAsync(cw);
        cw.WebMessageReceived += (_, e) =>
        {
            string? m = null;
            try { m = e.TryGetWebMessageAsString(); } catch { /* не строка */ }
            if (m == null) return;
            if (m.StartsWith("hk|", StringComparison.Ordinal)) OnPageKeyMessage(m, null, null);
            else if (m.StartsWith("sc|", StringComparison.Ordinal) && BrowserShortcut.Find(m[3..]) is { } found) RunWindowShortcut(window, cw, found.Shortcut.Action!);
        };
        if (!window.IsPicture)
        {
            cw.FaviconChanged += async (_, _) =>
            {
                try
                {
                    using var stream = await cw.GetFaviconAsync(CoreWebView2FaviconImageFormat.Png);
                    if (stream == null || stream.Size == 0) return;
                    using var memory = new MemoryStream();
                    await stream.AsStreamForRead().CopyToAsync(memory);
                    window.ShowIcon(memory.ToArray());
                }
                catch (Exception ex) { if (!window.IsClosed) Journal.Log(ex); }
            };
            cw.NavigationCompleted += (_, e) =>
            {
                if (e.IsSuccess && IsWebUrl(cw.Source ?? "")) Session.History.Record(cw.Source!, cw.DocumentTitle ?? "", null);
            };
        }
        // Окно из окна: снова окно или вкладка в браузере.
        var hint = new PictureHint(cw);
        cw.ContentLoading += (_, _) => PageWindow.ClosePictureOf(window.View);
        cw.NewWindowRequested += (sender, e) =>
        {
            var w = Focused ?? this;
            if (w.TryOpenPageWindow(e, hint, window.View, window.Hwnd, () => { if (!window.IsClosed) Native.ForceForeground(window.Hwnd); })) return;
            if (e.IsUserInitiated) w.BringToFront();
            _ = w.OpenLinkedTabAsync(e, after: w._active);
        };
        window.Closed += (_, _) =>
        {
            PageWindow.ClosePictureOf(window.View);
            if (window.EngineWindow != 0) ExtensionsHub.TabClosed(window.EngineWindow);
            ExtensionsHub.Runtime?.StateChanged();
        };
        window.ActiveChanged += () => ExtensionsHub.Runtime?.StateChanged();
        _ = RegisterPageWindowAsync(window, cw);
    }

    /// <summary>Сочетания браузера в окне сайта: только те, что относятся к самой странице; вкладки браузера они не трогают.</summary>
    private static void RunWindowShortcut(PageWindow window, CoreWebView2 cw, string action)
    {
        switch (action)
        {
            case "close": window.Close(); break;
            case "back": if (cw.CanGoBack) cw.GoBack(); break;
            case "forward": if (cw.CanGoForward) cw.GoForward(); break;
            case "reload" or "hardreload": if (!window.IsPicture) cw.Reload(); break;
        }
    }

    /// <summary>Для расширений это окно типа «popup» с одной вкладкой (менеджер паролей заполняет в нём вход).</summary>
    private static async Task RegisterPageWindowAsync(PageWindow window, CoreWebView2 cw)
    {
        try
        {
            if (await ExtensionRuntime.WindowIdAsync(cw) is not { } w || window.IsClosed) return;
            window.EngineWindow = w;
            ExtensionsHub.Runtime?.StateChanged();
        }
        catch { /* страницу уже закрыли */ }
    }
}
