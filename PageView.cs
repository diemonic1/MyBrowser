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
/// Файлы с диска до движка не доходят совсем — их передаёт странице <see cref="FileDrop"/>; здесь остаются текст и ссылки.
/// </para>
/// </summary>
public partial class PageView : WebView2
{
    private const int OverEveryMs = 50;
    private long _lastOver, _started;
    private DataPackageOperation _lastOp;

    private readonly FileDrop _drop;
    private readonly WheelGlide _wheel;

    /// <summary>Файлы, которые тащат над страницей.</summary>
    internal FileDrop Files => _drop;

    /// <summary>Чья это страница: какой движок её открывает и куда она пишет. Один на всю её жизнь.</summary>
    public TabContext Context { get; }

    private readonly TaskCompletionSource _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Страницу закрыли: подключать её к движку уже не надо.</summary>
    public Task Gone => _gone.Task;

    /// <summary>Сам WebView2 не говорит, что его закрыли, поэтому страницы закрываются только отсюда.</summary>
    public new void Close()
    {
        _gone.TrySetResult();
        base.Close();
    }

    public PageView(TabContext context)
    {
        Context = context;
        _drop = new FileDrop(this);
        _wheel = new WheelGlide(this);
        AllowDrop = true;
        GettingFocus += OnGettingFocus;
        PageHost.Attach(this);
        DragEnter += (_, e) => { if (!RefuseOwn(e) && !_drop.Enter(e)) _started = Environment.TickCount64; };
        DragOver += (_, e) =>
        {
            if (RefuseOwn(e) || _drop.Over(e)) return;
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
        DragLeave += (_, e) => { if (!RefuseOwn(e) && !_drop.Leave(e)) _started = Environment.TickCount64; };
        Drop += (_, e) => { if (!RefuseOwn(e) && !_drop.Drop(e)) _started = Environment.TickCount64; };
    }

    /// <summary>Страница, из которой сейчас тянут картинку (<see cref="ImageDrag"/>): на саму себя она её не принимает, иначе открыла бы файл вместо сайта.</summary>
    internal static object? DragSource;

    private bool RefuseOwn(DragEventArgs e)
    {
        if (!ReferenceEquals(DragSource, this)) return false;
        e.AcceptedOperation = DataPackageOperation.None;
        e.Handled = true; // до движка не доходит
        return true;
    }

    private bool _focusLater;

    /// <summary>
    /// Пока поверх окна открыт системный диалог (выбор файла, печать), окно отключено; бывает оно и свёрнуто. Передать фокус движку тогда нельзя: WebView2 из WinUI
    /// получает от него E_INVALIDARG и роняет всю программу (docs/ARCHITECTURE.md, п. 36). Такой переход отменяется, а страница
    /// получает фокус, когда окно снова включится или развернётся, — если его за это время никуда больше не перевели.
    /// </summary>
    private void OnGettingFocus(UIElement sender, GettingFocusEventArgs e)
    {
        if (PageHost.CanFocus(this)) return;
        if (!e.TryCancel()) Journal.Log(new Exception("Фокус в страницу отключённого или свёрнутого окна не отменился"));
        if (!_focusLater) _ = FocusWhenEnabledAsync(e.OldFocusedElement);
    }

    private async Task FocusWhenEnabledAsync(DependencyObject? before)
    {
        _focusLater = true;
        try
        {
            while (IsLoaded && !PageHost.CanFocus(this)) await Task.Delay(200);
            if (XamlRoot is { } root && Visibility == Visibility.Visible && ReferenceEquals(FocusManager.GetFocusedElement(root), before))
                Focus(FocusState.Programmatic);
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { _focusLater = false; }
    }

    /// <summary>Движок подключён (его обработчики уже подписаны): замер, сколько WebView2 передаёт событие движку.</summary>
    public void TraceAfterAttach()
    {
        _drop.Attach(CoreWebView2);
        _wheel.Attach(CoreWebView2);
        AttachZoom(CoreWebView2);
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
        DragTrace.Forward(kind, ms);
    }
}
