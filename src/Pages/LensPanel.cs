using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.Web.WebView2.Core;
using Windows.Storage.Streams;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Google Lens in the panel on the right: the picture is sent with the same form as image search, the answer is an ordinary Google page
/// with the picture attached to its question field. The engine is the page owner's one, so the Google sign-in is shared with tabs.
/// </summary>
internal sealed partial class LensPanel : Grid, ISidePanel
{
    private readonly PageView _view;
    private readonly Border _surface;
    private readonly FontIcon _cross = new() { Glyph = "\uE8BB", FontFamily = Look.IconFont, FontSize = 10, Foreground = new SolidColorBrush(Look.Text) };
    private Task? _attached;
    private bool _closed;

    public event Action<double>? WidthDragged;
    public event Action? WidthChosen;
    public event Action? Closed;
    /// <summary>A found site: it opens in a tab, Lens stays.</summary>
    public event Action<string>? OpenInTab;

    public TabContext Context => _view.Context;

    /// <param name="wire">What the window attaches to every page (menu, downloads, dialogs), before the first navigation.</param>
    public LensPanel(TabContext context, Action<PageView> wire)
    {
        _view = new PageView(context);
        _wire = wire;
        // No frame and no title: the page itself says it is Google. Only the cross is above it, on the page's own color.
        var close = Look.Button(_cross, 30, 26, "", Close, Color.FromArgb(0x38, 0x80, 0x80, 0x80));
        close.HorizontalAlignment = HorizontalAlignment.Right;
        close.VerticalAlignment = VerticalAlignment.Center;
        close.Margin = new Thickness(0, 0, 4, 0);
        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(30) });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.Children.Add(close);
        SetRow(_view, 1);
        root.Children.Add(_view);
        Children.Add(_surface = new Border { Background = new SolidColorBrush(Look.ContentBg), CornerRadius = SidePanelParts.Corner, Child = root });
        Children.Add(SidePanelParts.Grip(this, w => WidthDragged?.Invoke(w), () => WidthChosen?.Invoke()));
    }

    private readonly Action<PageView> _wire;

    /// <summary>Sends a picture; the previous answer in the panel is replaced. The panel must already be in the window.</summary>
    public async Task SendAsync((byte[] Png, int Width, int Height) image)
    {
        await (_attached ??= AttachAsync());
        if (_closed || _view.CoreWebView2 is not { } cw) return;
        await NavigateAsync(cw, Context, image);
        if (!_closed) _view.Focus(FocusState.Programmatic);
    }

    private async Task AttachAsync()
    {
        await Context.Engine.AttachAsync(_view);
        if (_closed) return;
        var cw = _view.CoreWebView2;
        _wire(_view);
        cw.NavigationStarting += (_, e) =>
        {
            if (!ImageSearch.LeavesLens(cw.Source, e.Uri)) return;
            e.Cancel = true;
            Out(e.Uri);
        };
        cw.DOMContentLoaded += (_, _) => _ = PaintAsync(cw);
        cw.NavigationCompleted += (_, _) => _ = PaintAsync(cw);
        cw.NewWindowRequested += (_, e) =>
        {
            e.Handled = true;
            Out(e.Uri);
        };
    }

    /// <summary>The strip with the cross takes the color of the page: light or dark, as in the Google account.</summary>
    private async Task PaintAsync(CoreWebView2 cw)
    {
        try
        {
            if (PageBackground.Parse(await cw.ExecuteScriptAsync(PageBackground.Script)) is not { } c || _closed) return;
            _surface.Background = new SolidColorBrush(Color.FromArgb(255, c.R, c.G, c.B));
            _cross.Foreground = new SolidColorBrush(PageBackground.IsLight(c) ? Color.FromArgb(255, 0x3C, 0x40, 0x43) : Look.Text);
        }
        catch (Exception ex) { if (!_closed) Journal.Log(ex); }
    }

    private void Out(string url)
    {
        if (UrlIsWeb(url)) DispatcherQueue.TryEnqueue(() => { if (!_closed) OpenInTab?.Invoke(url); });
    }

    private static bool UrlIsWeb(string url) => Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https";

    /// <summary>The upload form as a navigation of the page: its cookies go with it, and the results open in its place.</summary>
    internal static async Task NavigateAsync(CoreWebView2 cw, TabContext context, (byte[] Png, int Width, int Height) image)
    {
        var form = ImageSearch.GoogleUpload(image.Png, image.Width, image.Height);
        using var body = new InMemoryRandomAccessStream();
        await body.WriteAsync(form.Body.AsBuffer());
        body.Seek(0);
        var env = await context.Engine.Env;
        cw.NavigateWithWebResourceRequest(env.CreateWebResourceRequest(form.Url, "POST", body, "Content-Type: " + form.ContentType));
    }

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        try { _view.Close(); } catch { /* already */ }
        Closed?.Invoke();
    }
}
