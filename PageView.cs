using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;

namespace MyBrowser.Next;

/// <summary>
/// Страница (вкладка, приложение, стартовая) — WebView2, который принимает перетаскивание файлов, но передаёт движку
/// движение над страницей не чаще 20 раз в секунду.
/// <para>
/// Сам WebView2 из WinUI (controls/dev/WebView2/WebView2.cpp) на каждое XAML-событие DragOver синхронно зовёт
/// движок (ICoreWebView2CompositionControllerInterop2.DragOver). События идут на каждое движение мыши — с игровой
/// мышью 100+ в секунду: у движка копилась очередь, страница отвечала на файл через секунды, значок у курсора дёргался.
/// Его обработчики подписываются при подключении движка (EnsureCoreWebView2Async), наши — раньше, в конструкторе,
/// поэтому срабатывают первыми: лишнее движение помечаем обработанным (Handled), и до движка оно не доходит.
/// </para>
/// </summary>
public partial class PageView : WebView2
{
    private const int OverEveryMs = 50;
    private long _lastOver, _started;
    private DataPackageOperation _lastOp;

    public PageView()
    {
        AllowDrop = true;
        GettingFocus += OnGettingFocus;
        PageHost.Attach(this);
        DragEnter += (_, e) => _started = Environment.TickCount64;
        DragOver += (_, e) =>
        {
            var now = Environment.TickCount64;
            if (now - _lastOver < OverEveryMs)
            {
                e.AcceptedOperation = _lastOp; // движку не передаём — отвечаем как в прошлый раз
                e.Handled = true;
                return;
            }
            _lastOver = now;
            _started = now;
        };
        DragLeave += (_, _) => _started = Environment.TickCount64;
        Drop += (_, _) => _started = Environment.TickCount64;
    }

    private bool _focusLater;

    /// <summary>
    /// Пока поверх окна открыт системный диалог (выбор файла, печать), окно отключено, и передать фокус движку нельзя: WebView2 из WinUI
    /// получает от него E_INVALIDARG и роняет всю программу (docs/ARCHITECTURE.md, п. 36). Такой переход отменяется, а страница
    /// получает фокус, когда окно снова включится, — если его за это время никуда больше не перевели.
    /// </summary>
    private void OnGettingFocus(UIElement sender, GettingFocusEventArgs e)
    {
        if (WindowEnabled()) return;
        if (!e.TryCancel()) Journal.Log(new Exception("Фокус в страницу отключённого окна не отменился"));
        if (!_focusLater) _ = FocusWhenEnabledAsync(e.OldFocusedElement);
    }

    private bool WindowEnabled()
    {
        try
        {
            if (XamlRoot?.ContentIslandEnvironment is not { } island) return true;
            var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(island.AppWindowId);
            return hwnd == 0 || Native.IsWindowEnabled(hwnd);
        }
        catch { return true; } // окно закрывается
    }

    private async Task FocusWhenEnabledAsync(DependencyObject? before)
    {
        _focusLater = true;
        try
        {
            while (!WindowEnabled()) await Task.Delay(200);
            if (XamlRoot is { } root && Visibility == Visibility.Visible && ReferenceEquals(FocusManager.GetFocusedElement(root), before))
                Focus(FocusState.Programmatic);
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _focusLater = false; }
    }

    /// <summary>Движок подключён (его обработчики уже подписаны): замер, сколько WebView2 передаёт событие движку.</summary>
    public void TraceAfterAttach()
    {
        AddHandler(DragEnterEvent, new DragEventHandler((_, e) => Done("enter", e)), true);
        AddHandler(DragOverEvent, new DragEventHandler((_, e) => { if (Environment.TickCount64 - _lastOver < 1000 && _started == _lastOver) Done("over", e); }), true);
        AddHandler(DragLeaveEvent, new DragEventHandler((_, e) => Done("leave", e)), true);
        AddHandler(DropEvent, new DragEventHandler((_, e) => Done("drop", e)), true);
    }

    private void Done(string kind, DragEventArgs e)
    {
        if (kind is "enter" or "over") _lastOp = e.AcceptedOperation;
        if (_started < 0) return;
        var ms = Environment.TickCount64 - _started;
        _started = -1;
        DragTrace.Forward(kind, ms, UrlUtil.HostOf(CoreWebView2?.Source ?? ""));
    }
}
