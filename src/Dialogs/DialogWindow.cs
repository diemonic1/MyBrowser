using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace MyBrowser.Next;

/// <summary>
/// A question window on its own, above all windows (Dialogs.Info(null, …) of the WPF version): when the browser is in the tray or not yet created:
/// export result, sync question, "could not start", export progress. Inside is the same <see cref="DialogHost"/>,
/// the window adjusts to the card and is centered on the monitor with the cursor.
/// </summary>
public sealed class DialogWindow : Window
{
    private const double Margin = 0;
    private readonly nint _hwnd;
    private readonly Grid _root = new() { Background = new SolidColorBrush(Look.MenuBg) };
    private readonly TaskCompletionSource _loaded = new();
    private bool _placed;

    public DialogHost Dialogs { get; } = new();

    private DialogWindow()
    {
        Title = "MyBrowser";
        _hwnd = WindowNative.GetWindowHandle(this);
        var p = OverlappedPresenter.Create();
        p.SetBorderAndTitleBar(true, false);
        p.IsResizable = false;
        p.IsMaximizable = false;
        p.IsMinimizable = false;
        p.IsAlwaysOnTop = true;
        AppWindow.SetPresenter(p);
        Native.DarkFrame(_hwnd, 0x00333333);
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); } catch { /* without an icon */ }
        Dialogs.Background = new SolidColorBrush(Colors.Transparent);
        Dialogs.Plain = true;
        _root.Children.Add(Dialogs);
        Content = _root;
        _root.Loaded += (_, _) => _loaded.TrySetResult();
        Dialogs.CardResized += Fit;
        // Until the card is measured, a small window in the center, so that a large one does not flash.
        Place(480, 200);
    }

    /// <summary>Show a window with question <paramref name="ask"/> and close it after the answer.</summary>
    public static async Task<T> RunAsync<T>(Func<DialogHost, Task<T>> ask)
    {
        var w = new DialogWindow();
        w.Activate();
        Native.ForceForeground(w._hwnd);
        await w._loaded.Task;
        try { return await ask(w.Dialogs); }
        finally { w.Close(); }
    }

    public static Task RunAsync(Func<DialogHost, Task> ask) => RunAsync<object?>(async d => { await ask(d); return null; });

    /// <summary>A window that lives until it is closed (export progress): the content is set by the caller.</summary>
    public static async Task<DialogWindow> OpenAsync()
    {
        var w = new DialogWindow();
        w.Activate();
        await w._loaded.Task;
        return w;
    }

    private void Fit(Windows.Foundation.Size card)
    {
        if (card.Width <= 0 || card.Height <= 0) return;
        Place(card.Width + Margin * 2, card.Height + Margin * 2);
    }

    /// <summary>Size in interface units; centered in the work area of the monitor with the cursor (on first show).</summary>
    private void Place(double width, double height)
    {
        var cursor = Native.Cursor();
        var monitor = Native.Monitors().FirstOrDefault(m => m.Bounds.Contains(cursor)) ?? Native.Monitors().FirstOrDefault(m => m.IsPrimary);
        var k = monitor?.Scale ?? 1;
        var w = (int)Math.Ceiling(width * k);
        var h = (int)Math.Ceiling(height * k);
        if (!_placed && monitor != null)
        {
            var work = monitor.Work;
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(work.Left + (work.Width - w) / 2, work.Top + (work.Height - h) / 3, w, h));
        }
        else
        {
            // The height changes: the window stays at its center.
            var pos = AppWindow.Position;
            var size = AppWindow.Size;
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(pos.X + (size.Width - w) / 2, pos.Y + (size.Height - h) / 2, w, h));
        }
        _placed = true;
    }
}

/// <summary>
/// Where to show a message not tied to a page (export result, sync question): the browser is on screen, then in it;
/// in the tray, minimized or not yet created, then in a separate window above all, without pulling up the browser (as in the WPF version).
/// </summary>
public static class Notice
{
    private static DialogHost? Visible()
    {
        var w = MainWindow.FocusedAny;
        return w != null && w.IsOnScreen ? w.Dialogs : null;
    }

    public static Task Info(string heading, string text) =>
        Visible() is { } d ? d.Info(heading, text) : DialogWindow.RunAsync(x => x.Info(heading, text));

    public static Task<int> Choose(string heading, string text, params string[] buttons) =>
        Visible() is { } d ? d.Choose(heading, text, buttons) : DialogWindow.RunAsync(x => x.Choose(heading, text, buttons));
}
