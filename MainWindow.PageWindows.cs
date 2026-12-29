using System.IO;
using Microsoft.UI.Xaml;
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
    /// Открывает окно сайта отдельным окном, если это всплывающее окно или «картинка в картинке». Пустое окно тоже забирает:
    /// что это, выяснится после открытия (<see cref="OpenBlankAsync"/>). false — обычная ссылка, её место — вкладка.
    /// </summary>
    /// <param name="context">Чья страница открывает окно: окно — её же владельца.</param>
    /// <param name="opener">Страница, которая открывает окно.</param>
    /// <param name="near">Окно, рядом с которым его показать.</param>
    /// <param name="back">Показать открывшую страницу (кнопка «картинки в картинке»).</param>
    private bool TryOpenPageWindow(CoreWebView2NewWindowRequestedEventArgs e, PictureHint? hint, TabContext context, WebView2? opener, nint near, Action? back)
    {
        if (VideoWindow.TryOpen(e, context, opener, near, back, ex => SayNotOpened(ex, context))) return true; // видео выносят в отдельное окно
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

    /// <summary>Пустое окно без имени и размера: так движок сообщает и о window.open(""), и о «картинке в картинке».</summary>
    private static bool IsBlankTab(CoreWebView2NewWindowRequestedEventArgs e) =>
        (e.Uri is null or "" or "about:blank") && string.IsNullOrEmpty(e.Name);

    /// <summary>
    /// Вкладка или «картинка в картинке» — заранее не узнать (Google Meet зовёт её в обход <see cref="PictureHint"/>), а пока окно
    /// не отдано движку, открывшая страница стоит. Поэтому страница создаётся без места на экране, и сразу после этого
    /// открывшая отвечает, её ли это «картинка».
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
                _pages.Children.Remove(view);
                window = new PageWindow(view, true, 0, 0, near, opener, SiteOf(opener), ++_extWindowSeq, back);
                if (await window.StartAsync()) AttachPageWindow(window, view.CoreWebView2);
                return;
            }
            var tab = OpenTab(null, context, activate: byUser, after: after, hold: !byUser, view: view);
            if (tab.Loaded != null) await tab.Loaded;
            // Открывшая страница могла уже заполнить вкладку или отправить на адрес — до того, как к ней подключились обработчики.
            if (tab.Removed || TryCore(view) is not { } cw) return;
            var w = Host(tab);
            if (cw.Source is { Length: > 0 } url && url != "about:blank") tab.Url = url;
            if (cw.DocumentTitle is { Length: > 0 } title && title != "about:blank") tab.Title = title;
            tab.Loading = false; // загрузка ещё идёт — о её конце сообщит NavigationCompleted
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
            else try { window.Close(); } catch { /* уже закрыто */ }
        }
    }

    private void DropView(PageView view)
    {
        _pages.Children.Remove(view);
        try { view.Close(); } catch { /* уже закрыта */ }
    }

    /// <summary>У страницы сейчас открыта «картинка в картинке».</summary>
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
        catch { return ""; } // страницу закрыли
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
                e.NewWindow = cw; // связь с открывшей страницей (window.opener, postMessage) остаётся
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
                try { window?.Close(); } catch { /* уже закрыто */ }
                SayNotOpened(ex, context);
            }
        }
        finally { deferral.Complete(); }
    }

    /// <summary>
    /// Движок не ответил вовремя, и открывшей странице уже сказано, что окна не будет. Адрес известен — окно остаётся и откроет его само, как только
    /// подключится, но уже без связи с открывшей: вход, который возвращается на сайт, придётся начать заново, о чём окно и говорит.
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

    /// <summary>Окно, которое просил сайт, не открылось, и само уже не откроется: заполняет его открывшая страница, а ей ответили, что окна нет.</summary>
    private void SayNotOpened(Exception ex, TabContext context)
    {
        if (ex is OperationCanceledException || context.IsClosed) return; // закрыли сами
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
        WireDownloads(cw, context, null, () => window.IsClosed ? 0 : window.Hwnd); // не от открывшего окна: его могли закрыть
        // Движок показал бы уведомление Windows сам, с адресом сайта, и оно осталось бы в центре уведомлений.
        if (context.IsIncognito) cw.NotificationReceived += (_, e) => e.Handled = true;
        PageMenu.Attach(cw);
        AttachImageMenu(cw, context, () => window.View, address => (HostFor(context) ?? this).OpenUrl(address, context), () => HostFor(context) ?? this, fromApp: true);
        if (context.HasExtensions) AttachExtensionMenu(cw, context, () => window.EngineWindow);
        _ = AddKeyScriptAsync(cw);
        if (!window.IsPicture) VideoWindow.Attach(cw);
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
                if (e.IsSuccess && IsWebUrl(cw.Source ?? "")) context.Store.RecordVisit(cw.Source!, cw.DocumentTitle ?? "", null);
            };
        }
        // Окно из окна: снова окно или вкладка в браузере.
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
        if (!window.View.Context.HasExtensions) return;
        try
        {
            if (await ExtensionRuntime.WindowIdAsync(cw) is not { } w || window.IsClosed) return;
            window.EngineWindow = w;
            window.View.Context.Extensions?.StateChanged();
        }
        catch { /* страницу уже закрыли */ }
    }
}
