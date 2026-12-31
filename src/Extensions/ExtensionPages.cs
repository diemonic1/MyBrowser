using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Input;
using Microsoft.Web.WebView2.Core;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>Popup is the icon popup; SidePanel is the side panel on the right; Window is the page of a separate window (<see cref="ExtensionWindow"/>).</summary>
public enum ExtensionPageKind { Popup, SidePanel, Window }

/// <summary>
/// An extension page over the browser page: the icon popup (under the button, sized to content, closed by clicking outside
/// and Esc) or the side panel (on the right until closed, the page becomes narrower). In the WPF version these are separate windows, here a layer in the browser window.
/// </summary>
public sealed class ExtensionPage : Grid, ISidePanel
{
    private const string SizeScript = """
        (() => {
          if (window.top !== window || !window.chrome || !chrome.webview) return;
          let last = '';
          function measure() {
            const de = document.documentElement, b = document.body;
            if (!b) return;
            const pw = de.style.width, ph = de.style.height;
            de.style.width = 'max-content';
            let w = Math.ceil(de.getBoundingClientRect().width);
            w = Math.max(25, Math.min(800, w));
            de.style.width = w + 'px';
            de.style.height = 'auto';
            const h = Math.ceil(Math.max(de.scrollHeight, b.scrollHeight, de.getBoundingClientRect().height));
            de.style.width = pw; de.style.height = ph;
            const s = w + '|' + Math.max(25, Math.min(600, h));
            if (s !== last) { last = s; chrome.webview.postMessage('mbsize|' + s); }
          }
          let timer = 0;
          const later = () => { clearTimeout(timer); timer = setTimeout(measure, 50); };
          document.addEventListener('DOMContentLoaded', () => {
            measure();
            try { new ResizeObserver(later).observe(document.body); } catch (e) { }
            try { new MutationObserver(later).observe(document.body, { childList: true, subtree: true }); } catch (e) { }
          });
          window.addEventListener('load', () => { measure(); setTimeout(measure, 150); setTimeout(measure, 600); });
          // Esc in the popup page closes it, as in Chrome (page keys do not reach the window).
          window.addEventListener('keydown', (e) => { if (e.key === 'Escape') chrome.webview.postMessage('mbclose'); }, true);
        })();
        """;

    private readonly ExtensionPageKind _kind;
    private readonly PageView _view;
    private readonly Border _frame = new();
    private readonly TextBlock _title = new();
    private bool _sized, _closed, _revealQueued;
    private double _w = 320, _h = 120;

    public string ExtensionId { get; }
    public ExtensionPageKind Kind => _kind;

    /// <summary>The engine window of the page became known (for chrome.tabs: a popup is not a tab).</summary>
    public event Action<int>? EngineWindow;
    /// <summary>A link from the page that must be opened in a tab.</summary>
    public event Action<string>? OpenInTab;
    /// <summary>A link to a computer application (link, whether there was a click).</summary>
    public event Action<string, bool>? OpenApp;
    public event Action? Closed;
    /// <summary>The page attached to the engine and can take focus.</summary>
    public event Action? Attached;
    /// <summary>The popup size changed: the layer places it again.</summary>
    public event Action? Resized;
    /// <summary>Page title (for the extension window).</summary>
    public event Action<string>? TitleChanged;
    /// <summary>The side panel is stretched by its left edge; on release its width is remembered.</summary>
    public event Action<double>? WidthDragged;
    public event Action? WidthChosen;

    /// <summary>Whose page.</summary>
    public TabContext Context => _view.Context;

    public ExtensionPage(ExtensionPageKind kind, string extId, TabContext context)
    {
        _view = new PageView(context);
        _kind = kind;
        ExtensionId = extId;
        var color = kind == ExtensionPageKind.Popup ? Colors.White : Color.FromArgb(255, 0x2A, 0x2A, 0x2A);
        _view.DefaultBackgroundColor = color;
        _frame.Background = new SolidColorBrush(Color.FromArgb(255, 0x2A, 0x2A, 0x2A));
        _frame.BorderBrush = new SolidColorBrush(Look.Line2);
        _frame.BorderThickness = new Thickness(1);
        _frame.CornerRadius = new CornerRadius(kind == ExtensionPageKind.Popup ? 8 : 10);
        Children.Add(_frame);
        if (kind == ExtensionPageKind.Popup)
        {
            Width = _w + 2;
            Height = _h + 2;
            Motion.SetOpacity(this, 0); // not the XAML Opacity: Motion.Fade changes composition opacity, and they multiply
            _frame.Child = _view;
            // Rounding to match the frame: the page does not stick out at the corners.
            var clip = new Microsoft.UI.Xaml.Media.RectangleGeometry();
            SizeChanged += (_, e) => clip.Rect = new Windows.Foundation.Rect(0, 0, e.NewSize.Width, e.NewSize.Height);
            Loaded += (_, _) => Clip = clip;
        }
        else if (kind == ExtensionPageKind.Window)
        {
            _frame.BorderThickness = new Thickness(0);
            _frame.CornerRadius = new CornerRadius(0);
            _frame.Child = _view;
        }
        else
        {
            Width = 400;
            _frame.BorderThickness = new Thickness(0);
            _frame.CornerRadius = SidePanelParts.Corner;
            Children.Add(SidePanelParts.Grip(this, w => WidthDragged?.Invoke(w), () => WidthChosen?.Invoke()));
            var entry = ExtensionLibrary.Find(ExtensionId);
            _title.Text = entry != null ? ExtensionsHub.DisplayName(entry) : L.T("extensions.extension");
            var icon = entry != null && ExtensionsHub.Icon(entry, 16) is { } source ? new Image { Source = source } : null;
            _frame.Child = SidePanelParts.WithHeader(icon, _title, _view, Close);
        }
    }

    public async Task StartAsync(string url)
    {
        var attached = false;
        try
        {
            await _view.Context.Engine.AttachAsync(_view);
            attached = true;
            if (_closed) return;
            _view.DefaultBackgroundColor = _kind == ExtensionPageKind.Popup ? Colors.White : Color.FromArgb(255, 0x2A, 0x2A, 0x2A);
            var cw = _view.CoreWebView2;
            if (Context.IsIncognito) ScriptDialogs.Attach(cw, Context, () => MainWindow.DialogsFor(Context), () => MainWindow.RevealFor(Context));
            else ScriptDialogs.Attach(cw, Context); // alert/confirm of the extension page: in the program's dialog, not Chromium's
            MainWindow.WireExtensionNotifications(cw, Context, ExtensionId);
            cw.WindowCloseRequested += (_, _) => Close();
            cw.DocumentTitleChanged += (_, _) =>
            {
                if (_kind == ExtensionPageKind.Popup || cw.DocumentTitle.Length == 0 || cw.DocumentTitle.StartsWith("chrome-extension")) return;
                _title.Text = cw.DocumentTitle;
                TitleChanged?.Invoke(cw.DocumentTitle);
            };
            AppLinks.Attach(cw, (url, _, byUser) => OpenApp?.Invoke(url, byUser));
            cw.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                var target = e.Uri;
                if (AppLinks.Is(target))
                {
                    var byUser = e.IsUserInitiated;
                    DispatcherQueue.TryEnqueue(() => OpenApp?.Invoke(target, byUser));
                    return;
                }
                DispatcherQueue.TryEnqueue(() => OpenInTab?.Invoke(target));
                if (_kind == ExtensionPageKind.Popup) DispatcherQueue.TryEnqueue(Close);
            };
            if (_kind == ExtensionPageKind.Popup)
            {
                await cw.AddScriptToExecuteOnDocumentCreatedAsync(SizeScript);
                cw.WebMessageReceived += OnMessage;
                cw.NavigationCompleted += (_, e) =>
                {
                    if (!e.IsSuccess) Journal.Log(new Exception("Popup of extension " + ExtensionId + " did not load: " + e.WebErrorStatus));
                    DispatcherQueue.TryEnqueue(async () =>
                    {
                        await Task.Delay(700);
                        if (!_sized && !_closed)
                        {
                            Journal.Log(new Exception("Popup of extension " + ExtensionId + ": size did not arrive, shown as is"));
                            Reveal(); // the size did not arrive, show as is
                        }
                    });
                };
                cw.ProcessFailed += (_, e) => Journal.Log(new Exception("Popup of extension " + ExtensionId + ": process failure " + e.ProcessFailedKind));
            }
            cw.Navigate(url);
            Attached?.Invoke();
            try { if (await ExtensionRuntime.WindowIdAsync(cw) is { } w) EngineWindow?.Invoke(w); } catch { /* not important */ }
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            // For a window and side panel the address is enough: they wait for the engine and open by themselves. A popup is invisible until loaded, it is simpler to open it again.
            if (!attached && ex is TimeoutException && !_closed && _kind != ExtensionPageKind.Popup && !_view.LeftAlone) _view.LoadWhenLate(() => !_closed, () => _ = StartAsync(url));
            else Close();
        }
    }

    private void OnMessage(CoreWebView2 sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        string? m;
        try { m = e.TryGetWebMessageAsString(); } catch { return; }
        if (m == "mbclose") { Close(); return; }
        if (m == null || !m.StartsWith("mbsize|")) return;
        var parts = m.Split('|');
        if (parts.Length < 3 || !double.TryParse(parts[1], System.Globalization.CultureInfo.InvariantCulture, out var w)
            || !double.TryParse(parts[2], System.Globalization.CultureInfo.InvariantCulture, out var h)) return;
        // A difference of a couple of pixels is no reason to move the popup.
        if (_sized && Math.Abs(w - _w) <= 2 && Math.Abs(h - _h) <= 2) return;
        _w = w;
        _h = h;
        if (_sized) { Width = _w + 2; Height = _h + 2; Resized?.Invoke(); }
        else if (!_revealQueued)
        {
            // The first sizes arrive in a batch (the page is still drawing): show when they settle, without jumps.
            _revealQueued = true;
            DispatcherQueue.TryEnqueue(async () => { await Task.Delay(90); if (!_sized && !_closed) Reveal(); });
        }
    }

    private void Reveal()
    {
        _sized = true;
        Width = _w + 2;
        Height = _h + 2;
        Resized?.Invoke();
        Motion.Fade(this, 1, Motion.Show);
        _view.Focus(FocusState.Programmatic);
    }

    /// <summary>Gives the keyboard to the page if it is already attached to the engine and does not have focus yet.</summary>
    public void FocusPage()
    {
        if (_closed || _view.CoreWebView2 == null || _view.FocusState != FocusState.Unfocused) return;
        _view.Focus(FocusState.Programmatic);
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        try { _view.Close(); } catch { /* already */ }
        Closed?.Invoke();
    }
}
