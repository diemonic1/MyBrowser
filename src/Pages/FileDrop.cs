using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;
using Windows.ApplicationModel.DataTransfer;

namespace MyBrowser.Next;

/// <summary>
/// Files dragged over a page. If the drag is handed to the engine as usual, two draw the picture at the cursor: WinUI and the engine itself,
/// and the second, greyish one lags and jerks (docs/ARCHITECTURE.md, item 54). So the engine does not learn about the file drag: the page gets
/// the files via DevTools (Input.dispatchDragEvent), which gives real events with real files. Text and links take the old route.
/// </summary>
internal sealed class FileDrop(WebView2 view)
{
    private const string Message = "mb:file-drag:";

    // Whether the page accepts a file is visible only from its handlers: we look after them, even if the site stopped the event.
    internal const string Script = """
        (function () {
          if (window.__mbFileDropOn) return;
          window.__mbFileDropOn = 1;
          var last = '', wv = window.chrome && window.chrome.webview;
          if (!wv) return;
          function tell(s) { if (s !== last) { last = s; wv.postMessage('mb:file-drag:' + s); } }
          // The file was taken off the page: the program ends the drag with a "drop" with all modifier keys at once (Leave). The site does not see it
          // and gets an ordinary dragleave.
          function gone(e) { return e.isTrusted && e.ctrlKey && e.altKey && e.shiftKey && e.metaKey; }
          function hide(e) { e.preventDefault(); e.stopImmediatePropagation(); }
          window.addEventListener('dragenter', function (e) { last = ''; if (gone(e)) hide(e); }, true);
          window.addEventListener('drop', function (e) {
            if (!gone(e)) return;
            hide(e);
            e.composedPath()[0].dispatchEvent(new DragEvent('dragleave', { bubbles: true, cancelable: false, composed: true, relatedTarget: null, dataTransfer: e.dataTransfer }));
          }, true);
          window.addEventListener('dragover', function (e) {
            if (gone(e)) { hide(e); e.dataTransfer.dropEffect = 'copy'; return; }
            if (!e.isTrusted || !e.dataTransfer || [].indexOf.call(e.dataTransfer.types, 'Files') < 0) return;
            var t = e.composedPath()[0], d = e.dataTransfer;
            setTimeout(function () {
              if (e.defaultPrevented) tell(d.dropEffect === 'none' ? 'no' : 'yes');
              else tell(t && t.tagName === 'INPUT' && t.type === 'file' && !t.disabled ? 'yes' : 'open');
            }, 0);
          }, true);
        })();
        """;

    /// <summary>What to do with files if the page does not need them (label at the cursor and action); null: open the file instead of the page.</summary>
    public Func<string[], (string Caption, Action Run)?>? Unwanted { get; set; }

    private (string Caption, Action Run)? _instead;
    private string[]? _files;
    private int _mask;
    private Windows.Foundation.Point _at;
    private string _state = "open";
    private Task _queue = Task.CompletedTask;
    private Windows.Foundation.Point? _next;
    private bool _sending;
    private double _zoom = 1;

    public void Attach(CoreWebView2 cw)
    {
        _ = cw.AddScriptToExecuteOnDocumentCreatedAsync(Script);
        cw.WebMessageReceived += (_, e) => OnMessage(e);
        var frames = new HashSet<CoreWebView2Frame>(); // keep references: otherwise the garbage collector removes the frame together with the handler
        cw.FrameCreated += (_, e) =>
        {
            var frame = e.Frame;
            frames.Add(frame);
            frame.Destroyed += (_, _) => frames.Remove(frame);
            frame.WebMessageReceived += (_, m) => OnMessage(m);
        };
    }

    private void OnMessage(CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (_files == null) return;
        string? m = null;
        try { m = e.TryGetWebMessageAsString(); } catch { /* not a string */ }
        if (m != null && m.StartsWith(Message, StringComparison.Ordinal)) _state = m[Message.Length..];
    }

    /// <summary>A file entered the page. false: these are not files from disk, let the engine take them.</summary>
    public bool Enter(DragEventArgs e)
    {
        _files = null;
        if (view.CoreWebView2 == null || !e.AllowedOperations.HasFlag(DataPackageOperation.Copy) || Paths(e.DataView) is not { Length: > 0 } files) return false;
        _files = files;
        _instead = Unwanted?.Invoke(files);
        _mask = 1 | (e.AllowedOperations.HasFlag(DataPackageOperation.Link) ? 2 : 0) | (e.AllowedOperations.HasFlag(DataPackageOperation.Move) ? 16 : 0);
        _state = "yes"; // until the page has answered
        _next = null;
        _queue = ZoomAsync(_queue);
        Send("dragEnter", e.GetPosition(view));
        Answer(e);
        return true;
    }

    public bool Over(DragEventArgs e)
    {
        if (_files == null) return false;
        _next = e.GetPosition(view); // the previous position was not sent yet: the new one goes at once, no queue builds up
        if (!_sending) _ = MoveAsync();
        Answer(e);
        return true;
    }

    public bool Leave(DragEventArgs e)
    {
        if (_files == null) return false;
        _next = null;
        End();
        _files = null;
        e.Handled = true;
        return true;
    }

    /// <summary>The drag ended without a drop. The engine ignores "dragCancel": the page gets no dragleave and thinks the file is still over it.</summary>
    private void End() => Send("drop", _at, modifiers: 15);

    public bool Drop(DragEventArgs e)
    {
        if (_files is not { } files) return false;
        _next = null;
        var at = e.GetPosition(view);
        Answer(e);
        if (_state == "open")
        {
            // The page does not need the file: open it, as any browser does.
            End();
            try
            {
                if (_instead is { } instead) instead.Run();
                else view.CoreWebView2?.Navigate(new Uri(files[0]).AbsoluteUri);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
        else Send("drop", at);
        _files = null;
        return true;
    }

    /// <summary>The program itself drops a file in the middle of the page (image search). false: the page did not agree to accept it in 10 seconds.</summary>
    public async Task<bool> GiveAsync(string file)
    {
        if (view.CoreWebView2 == null || _files != null) return false;
        _files = [file];
        _mask = 1;
        _state = "";
        try
        {
            var at = new Windows.Foundation.Point(Math.Max(1, view.ActualWidth / 2), Math.Max(1, view.ActualHeight / 2));
            _queue = ZoomAsync(_queue);
            Send("dragEnter", at);
            // The site may not have set up file acceptance yet: repeat the movement, as in a real drag.
            for (var i = 0; i < 50 && _state != "yes"; i++)
            {
                Send("dragOver", at);
                await _queue;
                await Task.Delay(200);
            }
            if (_state == "yes") Send("drop", at); else End();
            await _queue;
            return _state == "yes";
        }
        finally { _files = null; }
    }

    private void Answer(DragEventArgs e)
    {
        // Always "copy": with "move" Explorer would delete its file.
        e.AcceptedOperation = _state == "no" ? DataPackageOperation.None : DataPackageOperation.Copy;
        if (_state == "open" && e.DragUIOverride is { } ui) ui.Caption = _instead?.Caption ?? L.T("common.open");
        e.Handled = true; // does not reach the engine
    }

    private async Task MoveAsync()
    {
        _sending = true;
        try
        {
            while (_next is { } at)
            {
                _next = null;
                Send("dragOver", at);
                await _queue;
            }
        }
        finally { _sending = false; }
    }

    /// <summary>The DevTools position is in page units: on a zoomed page (Ctrl and wheel), without a correction the file would miss. </summary>
    private async Task ZoomAsync(Task before)
    {
        await before;
        try
        {
            var ratio = double.Parse(await view.CoreWebView2.ExecuteScriptAsync("devicePixelRatio"), System.Globalization.CultureInfo.InvariantCulture);
            _zoom = ratio > 0 ? ratio / (view.XamlRoot?.RasterizationScale ?? 1) : 1;
        }
        catch { _zoom = 1; }
    }

    private void Send(string type, Windows.Foundation.Point at, int modifiers = 0)
    {
        _at = at;
        var data = new { items = Array.Empty<object>(), files = _files, dragOperationsMask = _mask };
        _queue = Next(_queue);
        async Task Next(Task before)
        {
            await before;
            var json = JsonSerializer.Serialize(new { type, x = at.X / _zoom, y = at.Y / _zoom, modifiers, data });
            try { if (view.CoreWebView2 is { } cw) await cw.CallDevToolsProtocolMethodAsync("Input.dispatchDragEvent", json); }
            catch (Exception ex) { Journal.Log(ex); }
        }
    }

    // ───────────────────────────── file paths ─────────────────────────────

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(nint drop, uint index, StringBuilder? name, uint size);
    [DllImport("ole32.dll")] private static extern void ReleaseStgMedium(ref STGMEDIUM medium);

    /// <summary>Paths of dragged files and folders (CF_HDROP), at once, without waiting; null: no files on disk.</summary>
    internal static string[]? Paths(DataPackageView data)
    {
        try
        {
            var iid = new Guid("0000010e-0000-0000-C000-000000000046"); // IDataObject
            if (Marshal.QueryInterface(((WinRT.IWinRTObject)(object)data).NativeObject.ThisPtr, in iid, out var pointer) != 0) return null;
            try
            {
                var source = (IDataObject)Marshal.GetObjectForIUnknown(pointer);
                var format = new FORMATETC { cfFormat = 15 /* CF_HDROP */, dwAspect = DVASPECT.DVASPECT_CONTENT, lindex = -1, tymed = TYMED.TYMED_HGLOBAL };
                if (source.QueryGetData(ref format) != 0) return null;
                source.GetData(ref format, out var medium);
                try
                {
                    var files = new string[DragQueryFile(medium.unionmember, uint.MaxValue, null, 0)];
                    for (uint i = 0; i < files.Length; i++)
                    {
                        var name = new StringBuilder((int)DragQueryFile(medium.unionmember, i, null, 0) + 1);
                        DragQueryFile(medium.unionmember, i, name, (uint)name.Capacity);
                        files[i] = name.ToString();
                    }
                    return files;
                }
                finally { ReleaseStgMedium(ref medium); }
            }
            finally { Marshal.Release(pointer); }
        }
        catch (Exception ex) { Journal.Log(ex); return null; }
    }
}
