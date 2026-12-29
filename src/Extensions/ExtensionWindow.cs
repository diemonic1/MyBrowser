using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Extension window from chrome.windows.create(type: "popup" or "panel"): a separate Windows window of the given size, without an address
/// bar, as in Chrome (password managers, translators, sign-in windows). It is a real extension window, not a hack against
/// flicker. Closed by the cross, the page's window.close() or chrome.windows.remove.
/// </summary>
public sealed class ExtensionWindow : Window
{
    private static readonly Color Dark = Color.FromArgb(255, 0x2A, 0x2A, 0x2A);
    private bool _closing;

    public ExtensionPage Page { get; }
    public bool IsActive { get; private set; }
    public nint Hwnd { get; }

    /// <summary>The window became active or stopped being so (for chrome.windows: which window is focused).</summary>
    public event Action? ActiveChanged;

    public ExtensionWindow(string extId, TabContext context, int? width, int? height, int? left, int? top, nint owner)
    {
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Page = new ExtensionPage(ExtensionPageKind.Window, extId, context);
        var root = new Grid { Background = new SolidColorBrush(Dark) };
        root.Children.Add(Page);
        Content = root;

        var entry = ExtensionLibrary.Find(extId);
        // Incognito has a single title: an extension would put a site in it, and it is visible on the taskbar.
        Title = context.IsIncognito ? MainWindow.IncognitoTitle : entry != null ? ExtensionsHub.DisplayName(entry) : L.T("extensions.extension");
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); } catch { /* without an icon */ }
        var bar = AppWindow.TitleBar;
        bar.BackgroundColor = bar.InactiveBackgroundColor = bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Dark;
        bar.ForegroundColor = bar.ButtonForegroundColor = Look.Text;
        bar.InactiveForegroundColor = bar.ButtonInactiveForegroundColor = Look.Muted;
        bar.ButtonHoverBackgroundColor = Color.FromArgb(255, 0x3A, 0x3A, 0x3A);
        bar.ButtonHoverForegroundColor = Colors.White;
        if (AppWindow.Presenter is OverlappedPresenter p) { p.IsMinimizable = true; p.IsMaximizable = false; }

        // Size from windows.create is the outer window size in CSS pixels, as in Chrome; position as the extension asks, else centered on the browser window.
        var scale = Native.GetDpiForWindow(owner) / 96.0;
        if (scale <= 0) scale = 1;
        var w = (int)Math.Round(Math.Clamp(width ?? 500, 200, 2000) * scale);
        var h = (int)Math.Round(Math.Clamp(height ?? 600, 150, 1600) * scale);
        AppWindow.Resize(new SizeInt32(w, h));
        if (Native.GetWindowRect(owner, out var r))
        {
            var x = r.Left + (r.Right - r.Left - w) / 2;
            var y = r.Top + Math.Max(40, (r.Bottom - r.Top - h) / 3);
            // An extension computes the position from windows.get (screen pixels) and the width in CSS pixels: at scale above 100 %
            // the window would go past the browser edge, so press it to its right edge and to the monitor work area.
            if (left is { } l) x = l < r.Right ? Math.Min(l, r.Right - w - 8) : l;
            if (top is { } t) y = t;
            var area = DisplayArea.GetFromPoint(new PointInt32(left ?? x, top ?? y), DisplayAreaFallback.Nearest).WorkArea;
            x = Math.Max(area.X, Math.Min(x, area.X + area.Width - w));
            y = Math.Max(area.Y, Math.Min(y, area.Y + area.Height - h));
            AppWindow.Move(new PointInt32(x, y));
        }

        if (!context.IsIncognito) Page.TitleChanged += t => Title = t;
        Page.Closed += () => { if (!_closing) Close(); };
        Activated += (_, e) =>
        {
            IsActive = e.WindowActivationState != WindowActivationState.Deactivated;
            if (IsActive) Page.FocusPage();
            ActiveChanged?.Invoke();
        };
        // The window is shown before the page attaches to the engine: it takes focus as soon as it can.
        Page.Attached += () => { if (!_closing && IsActive) Page.FocusPage(); };
        Closed += (_, _) =>
        {
            _closing = true;
            Page.Close();
        };
    }

    /// <summary>Raises an already open window and gives it the keyboard (chrome.windows.update with focused).</summary>
    public void BringToFront()
    {
        Activate();
        Native.ForceForeground(Hwnd);
    }

    public void Start(string url, bool focused)
    {
        AppWindow.Show(focused);
        // The keyboard goes to the window at once: a master password or PIN is typed in it (Bitwarden), while the click was on the browser page.
        if (focused) Native.ForceForeground(Hwnd);
        _ = Page.StartAsync(url);
    }
}
