using System.IO;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// Windows that sites open: what to open as a window (PageWindow) and what as a tab, and what is hooked to such a window's page.
public sealed partial class MainWindow
{
    /// <summary>
    /// The site asks for a window (window.open with size, position or "popup"), not a tab: the engine reports that its toolbar
    /// should not be shown. Chrome does not open a window without a person's click at all — here it is, as before, a background tab.
    /// </summary>
    private static bool WantsWindow(CoreWebView2NewWindowRequestedEventArgs e)
    {
        try { return e.IsUserInitiated && !e.WindowFeatures.ShouldDisplayToolbar; }
        catch { return false; } // no window features
    }

    /// <summary>
    /// Opens a site window as a separate window if it is a pop-up or picture-in-picture. Takes an empty window too:
    /// what it is becomes clear after opening (<see cref="OpenBlankAsync"/>). false — an ordinary link, it belongs in a tab.
    /// </summary>
    /// <param name="context">Whose page opens the window: the window has the same owner.</param>
    /// <param name="opener">The page opening the window.</param>
    /// <param name="near">Window to show it next to.</param>
    /// <param name="back">Show the opener page (the picture-in-picture button).</param>
    private bool TryOpenPageWindow(CoreWebView2NewWindowRequestedEventArgs e, PictureHint? hint, TabContext context, WebView2? opener, nint near, Action? back)
    {
        if (VideoWindow.TryOpen(e, context, opener, near, back, ex => SayNotOpened(ex, context))) return true; // video is taken out into a separate window
        var picture = hint?.Take(e);
        if (picture == null && opener != null && !WantsWindow(e) && IsBlankTab(e))
        {
            _ = OpenBlankAsync(e, context, opener, near, back);
            return true;
        }
        if (picture == null && (!WantsWindow(e) || IsSettingsLink(e.Uri))) return false;
        _ = OpenPageWindowAsync(e, picture, context, opener, near, back);
        return true;
    }

    /// <summary>An empty window with no name or size: that is how the engine reports both window.open("") and picture-in-picture.</summary>
    private static bool IsBlankTab(CoreWebView2NewWindowRequestedEventArgs e) =>
        (e.Uri is null or "" or "about:blank") && string.IsNullOrEmpty(e.Name);

    /// <summary>
    /// Tab or picture-in-picture cannot be told in advance (Google Meet calls it bypassing <see cref="PictureHint"/>), and while the window
    /// is not handed to the engine the opener page is blocked. So the page is created without a place on screen, and right after that
    /// the opener answers whether it is its "picture".
    /// </summary>
    private async Task OpenBlankAsync(CoreWebView2NewWindowRequestedEventArgs e, TabContext context, WebView2 opener, nint near, Action? back)
    {
        var byUser = e.IsUserInitiated;
        var after = _active;
        var deferral = e.GetDeferral();
        var view = new PageView(context) { Visibility = Visibility.Collapsed };
        var given = false;
        try
        {
            _pages.Children.Add(view);
            var hosts = PageHost.HostsIn(_hwnd);
            await context.Engine.AttachAsync(view);
            PageHost.Claim(view, _hwnd, hosts);
            e.NewWindow = view.CoreWebView2;
            given = true;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            SayNotOpened(ex, context);
        }
        finally
        {
            e.Handled = true;
            deferral.Complete();
        }
        PageWindow? window = null;
        try
        {
            var picture = given && await HasPictureAsync(opener);
            if (_closed || !given || context.IsClosed) { DropView(view); return; }
            if (picture)
            {
                PageGlass.Leave(view);
                _pages.Children.Remove(view);
                window = new PageWindow(view, true, 0, 0, near, opener, SiteOf(opener), ++_extWindowSeq, back);
                if (await window.StartAsync()) AttachPageWindow(window, view.CoreWebView2);
                return;
            }
            var tab = OpenTab(null, context, activate: byUser, after: after, hold: !byUser, view: view);
            if (tab.Loaded != null) await tab.Loaded;
            // The opener may already have filled the tab or sent it to an address — before the handlers were attached.
            if (tab.Removed || TryCore(view) is not { } cw) return;
            var w = Host(tab);
            if (cw.Source is { Length: > 0 } url && url != "about:blank") tab.Url = url;
            if (cw.DocumentTitle is { Length: > 0 } title && title != "about:blank") tab.Title = title;
            tab.Loading = false; // loading still goes on — NavigationCompleted reports its end
            w._strip.Refresh(tab);
            if (w._active != tab) return;
            w.UpdateReloadGlyph();
            w.ShowAddress();
            w.SetTitle(TitleOf(tab));
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (window == null) DropView(view);
            else try { window.Close(); } catch { /* already closed */ }
        }
    }

    private void DropView(PageView view)
    {
        _pages.Children.Remove(view);
        try { view.Close(); } catch { /* already closed */ }
    }

    /// <summary>The page has picture-in-picture open now.</summary>
    private static async Task<bool> HasPictureAsync(WebView2 opener)
    {
        for (var i = 0; i < 2; i++)
        {
            if (TryCore(opener) is not { } cw) return false;
            if (await cw.ExecuteScriptAsync("!!(window.documentPictureInPicture && documentPictureInPicture.window)") == "true") return true;
            await Task.Delay(40);
        }
        return false;
    }

    private static string SiteOf(WebView2? page)
    {
        try { return UrlUtil.HostOf(page?.CoreWebView2?.Source ?? ""); }
        catch { return ""; } // the page was closed
    }

    private async Task OpenPageWindowAsync(CoreWebView2NewWindowRequestedEventArgs e, (int Width, int Height)? picture, TabContext context, WebView2? opener, nint near, Action? back)
    {
        var deferral = e.GetDeferral();
        PageWindow? window = null;
        var url = e.Uri;
        try
        {
            var (width, height) = picture ?? (0, 0);
            if (picture == null && e.WindowFeatures is { HasSize: true } f) (width, height) = ((int)f.Width, (int)f.Height);
            window = new PageWindow(new PageView(context), picture != null, width, height, near, opener, SiteOf(opener), ++_extWindowSeq, back);
            window.ShowTitle(e.Uri, null);
            if (await window.StartAsync() && TryCore(window.View) is { } cw)
            {
                AttachPageWindow(window, cw);
                e.NewWindow = cw; // the link to the opener page (window.opener, postMessage) stays
            }
            else window.Close();
            e.Handled = true;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            e.Handled = true;
            if (ex is TimeoutException && picture == null && IsWebUrl(url) && window is { IsClosed: false } late && !late.View.LeftAlone) OpenWhenLate(late, url);
            else
            {
                try { window?.Close(); } catch { /* already closed */ }
                SayNotOpened(ex, context);
            }
        }
        finally { deferral.Complete(); }
    }

    /// <summary>
    /// The engine did not answer in time and the opener was already told there is no window. The address is known — the window stays and opens it itself once
    /// connected, but without the link to the opener: a sign-in that returns to the site has to start over, and the window says so.
    /// </summary>
    private void OpenWhenLate(PageWindow window, string url)
    {
        window.ShowWaiting(L.T("page_window.waiting"));
        window.View.LoadWhenLate(() => !window.IsClosed, () =>
        {
            if (TryCore(window.View) is not { } cw) return;
            window.ShowWaiting(null);
            AttachPageWindow(window, cw);
            cw.Navigate(url);
        });
    }

    /// <summary>The window a site asked for did not open and will not: the opener page fills it, and it was told there is no window.</summary>
    private void SayNotOpened(Exception ex, TabContext context)
    {
        if (ex is OperationCanceledException || context.IsClosed) return; // closed by ourselves
        if ((HostFor(context) ?? this) is { _closed: false } w && w.AppWindow.IsVisible) _ = w._dialogs.ForPage().Info(L.T("page_window.not_opened_title"), L.T("page_window.not_opened_text"));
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
        var context = window.View.Context;
        WireDownloads(cw, context, null, () => window.IsClosed ? 0 : window.Hwnd); // not from the opener window: it may be closed
        // The engine would show a Windows notification itself, with the site address, and it would stay in the notification center.
        if (context.IsIncognito) cw.NotificationReceived += (_, e) => e.Handled = true;
        PageMenu.Attach(cw);
        AttachImageMenu(cw, context, () => window.View, address => (HostFor(context) ?? this).OpenUrl(address, context), () => HostFor(context) ?? this, fromApp: true);
        if (context.HasExtensions) AttachExtensionMenu(cw, context, () => window.EngineWindow);
        _ = AddKeyScriptAsync(cw);
        if (!window.IsPicture) VideoWindow.Attach(cw);
        cw.WebMessageReceived += (_, e) =>
        {
            string? m = null;
            try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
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
                if (e.IsSuccess && IsWebUrl(cw.Source ?? "")) context.Store.RecordVisit(cw.Source!, cw.DocumentTitle ?? "", null);
            };
        }
        // A window from a window: again a window or a tab in the browser.
        var hint = new PictureHint(cw);
        cw.ContentLoading += (_, _) => PageWindow.ClosePictureOf(window.View);
        void OpenApp(string url, string from, bool byUser)
        {
            if (!window.IsClosed) _ = AppLinks.OpenAsync(url, from, byUser, window.IsPicture ? (HostFor(context) ?? this)._dialogs : window.Dialogs,
                remember: KeepsAddresses(context));
        }
        AppLinks.Attach(cw, OpenApp);
        cw.NewWindowRequested += (sender, e) =>
        {
            var w = HostFor(context) ?? this;
            if (AppLinks.Is(e.Uri))
            {
                e.Handled = true;
                var (link, from, byUser) = (e.Uri, AppLinks.OpenerOf(cw, e), e.IsUserInitiated);
                DispatcherQueue.TryEnqueue(() => OpenApp(link, from, byUser));
                return;
            }
            if (w.TryOpenPageWindow(e, hint, context, window.View, window.Hwnd, () => { if (!window.IsClosed) Native.ForceForeground(window.Hwnd); })) return;
            if (e.IsUserInitiated) w.BringToFront();
            _ = w.OpenLinkedTabAsync(e, context, after: w._active);
        };
        window.Closed += (_, _) =>
        {
            PageWindow.ClosePictureOf(window.View);
            if (window.EngineWindow != 0) ExtensionsHub.TabClosed(context.Extensions, window.EngineWindow);
            context.Extensions?.StateChanged();
        };
        window.ActiveChanged += () => context.Extensions?.StateChanged();
        _ = RegisterPageWindowAsync(window, cw);
    }

    /// <summary>Browser shortcuts in a site window: only those concerning the page itself; browser tabs are not touched.</summary>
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

    /// <summary>For extensions this is a "popup" window with one tab (a password manager fills in sign-in there).</summary>
    private static async Task RegisterPageWindowAsync(PageWindow window, CoreWebView2 cw)
    {
        if (!window.View.Context.HasExtensions) return;
        try
        {
            if (await ExtensionRuntime.WindowIdAsync(cw) is not { } w || window.IsClosed) return;
            window.EngineWindow = w;
            window.View.Context.Extensions?.StateChanged();
        }
        catch { /* the page is already closed */ }
    }
}
