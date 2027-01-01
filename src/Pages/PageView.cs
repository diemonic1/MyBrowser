using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.ApplicationModel.DataTransfer;

namespace MyBrowser.Next;

/// <summary>
/// A page (tab, app, start page): a WebView2 that accepts file drag and drop but passes to the engine
/// movement over the page at most 20 times a second.
/// <para>
/// WebView2 from WinUI itself (controls/dev/WebView2/WebView2.cpp) synchronously calls the engine on every XAML DragOver
/// event (ICoreWebView2CompositionControllerInterop2.DragOver). Events come on every mouse move, 100+ a second with a gaming
/// mouse: the engine piled up a queue, the page reacted to a file seconds later, the cursor icon jittered.
/// Its handlers are subscribed when the engine is attached (EnsureCoreWebView2Async), ours earlier, in the constructor,
/// so ours fire first: an extra move is marked Handled and does not reach the engine.
/// Files from disk never reach the engine: <see cref="FileDrop"/> hands them to the page; text and links remain here.
/// </para>
/// </summary>
public partial class PageView : WebView2
{
    private const int OverEveryMs = 50;
    private long _lastOver;
    private bool _overPassed; // the "over the page" event was given to the engine: its reply is remembered
    private DataPackageOperation _lastOp;

    private readonly FileDrop _drop;
    private readonly WheelGlide _wheel;

    /// <summary>Files being dragged over the page.</summary>
    internal FileDrop Files => _drop;

    /// <summary>Whose page this is: which engine opens it and where it writes. One for its whole life.</summary>
    public TabContext Context { get; }

    /// <summary>The background under a page is always dark, not white as for sites (<see cref="EngineHost"/>): the video window is drawn by our script.</summary>
    internal bool AlwaysDark { get; init; }

    private readonly TaskCompletionSource _gone = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The page was closed: no need to attach it to the engine any more.</summary>
    public Task Gone => _gone.Task;

    private readonly TaskCompletionSource _connected = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>The page attached to the engine and is set up; this can happen after it was no longer waited for (<see cref="EngineHost"/>).</summary>
    internal Task Connected => _connected.Task;
    internal void SetConnected() => _connected.TrySetResult();

    /// <summary>Nothing left to open on the page: it, its profile or the whole program was closed, or the profile data was not unpacked.</summary>
    internal bool LeftAlone => App.IsExiting || Gone.IsCompleted || Context.IsClosed || !Context.Engine.Env.IsCompletedSuccessfully || Context.Engine.IsClosed;

    /// <summary>
    /// The page was no longer waited for but attached after all: load as if there was no error. Call only while nothing is
    /// subscribed to the page yet, otherwise everything would be subscribed twice.
    /// </summary>
    internal async void LoadWhenLate(Func<bool> stillNeeded, Action load)
    {
        try
        {
            if (!await LatePage.ArrivedAsync(Connected, Gone, () => !LeftAlone && stillNeeded())) return;
            Journal.Log(new Exception("The page attached to the engine later than expected: loading it"));
            load();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>WebView2 itself does not say it was closed, so pages are closed only from here. It does not override the
    /// base one: through a variable of type WebView2 the base one is called, and the page stays "alive" for <see cref="PageGlass"/> and <see cref="Gone"/>.</summary>
    public new void Close()
    {
        _gone.TrySetResult();
        PageGlass.Closed(this);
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
        DragEnter += (_, e) => { if (!RefuseOwn(e)) _drop.Enter(e); };
        DragOver += (_, e) =>
        {
            if (RefuseOwn(e) || _drop.Over(e)) return;
            var now = Environment.TickCount64;
            if (now - _lastOver < OverEveryMs)
            {
                e.AcceptedOperation = _lastOp; // not passed to the engine: reply as last time
                e.Handled = true;
                return;
            }
            _lastOver = now;
            _overPassed = true;
        };
        DragLeave += (_, e) => { if (!RefuseOwn(e)) _drop.Leave(e); };
        Drop += (_, e) => { if (!RefuseOwn(e)) _drop.Drop(e); };
    }

    /// <summary>The page a picture is being dragged from (<see cref="ImageDrag"/>): it does not accept it onto itself, or it would open the file instead of the site.</summary>
    internal static object? DragSource;

    private bool RefuseOwn(DragEventArgs e)
    {
        if (!ReferenceEquals(DragSource, this)) return false;
        e.AcceptedOperation = DataPackageOperation.None;
        e.Handled = true; // does not reach the engine
        return true;
    }

    private bool _focusLater;

    /// <summary>
    /// While a system dialog (file picker, print) is open over the window, the window is disabled; it can also be minimized. Focus must not be passed to the engine then: WebView2 from WinUI
    /// gets E_INVALIDARG from it and crashes the whole program (docs/ARCHITECTURE.md, item 36). Such a focus change is cancelled, and the page
    /// gets focus when the window is enabled or restored, unless focus went elsewhere meanwhile.
    /// </summary>
    private void OnGettingFocus(UIElement sender, GettingFocusEventArgs e)
    {
        if (PageHost.CanFocus(this)) return;
        if (!e.TryCancel()) Journal.Log(new Exception("Focus into a page of a disabled or minimized window was not cancelled"));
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

    /// <summary>The engine is attached and its handlers are subscribed; ours that need its reply go after them.</summary>
    public void AfterAttach()
    {
        _drop.Attach(CoreWebView2);
        _wheel.Attach(CoreWebView2);
        AttachZoom(CoreWebView2);
        PageGlass.Attached(this);
        SitePermission.Attach(this);
        AddHandler(DragEnterEvent, new DragEventHandler((_, e) => _lastOp = e.AcceptedOperation), true);
        AddHandler(DragOverEvent, new DragEventHandler((_, e) =>
        {
            if (!_overPassed) return;
            _overPassed = false;
            _lastOp = e.AcceptedOperation;
        }), true);
    }
}
