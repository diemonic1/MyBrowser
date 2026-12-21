using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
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
