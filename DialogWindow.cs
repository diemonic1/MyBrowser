using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using WinRT.Interop;

namespace MyBrowser.Next;

/// <summary>
/// Окно-вопрос сам по себе, поверх всех окон (Dialogs.Info(null, …) WPF-версии): когда браузер в трее или ещё не создан —
/// итог экспорта, вопрос синхронизации, «не смог запуститься», ход экспорта. Внутри — тот же <see cref="DialogHost"/>,
/// окно подгоняется под карточку и стоит по центру монитора с курсором.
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
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); } catch { /* без значка */ }
        Dialogs.Background = new SolidColorBrush(Colors.Transparent);
        Dialogs.Plain = true;
        _root.Children.Add(Dialogs);
        Content = _root;
        _root.Loaded += (_, _) => _loaded.TrySetResult();
        Dialogs.CardResized += Fit;
        // Пока карточка не измерена — небольшое окно по центру, чтобы не мигало большим.
        Place(480, 200);
    }

    /// <summary>Показать окно с вопросом <paramref name="ask"/> и закрыть его после ответа.</summary>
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

    /// <summary>Окно, которое живёт, пока его не закроют (ход экспорта): содержимое ставит вызывающий.</summary>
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

    /// <summary>Размер в единицах интерфейса; по центру рабочей области монитора с курсором (при первом показе).</summary>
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
            // Высота меняется — окно остаётся на своём центре.
            var pos = AppWindow.Position;
            var size = AppWindow.Size;
            AppWindow.MoveAndResize(new Windows.Graphics.RectInt32(pos.X + (size.Width - w) / 2, pos.Y + (size.Height - h) / 2, w, h));
        }
        _placed = true;
    }
}

/// <summary>
/// Куда показать сообщение, не привязанное к странице (итог экспорта, вопрос синхронизации): браузер на экране — в нём,
/// в трее, свёрнут или ещё не создан — отдельным окном поверх всех, не вытаскивая браузер (как в WPF-версии).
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
