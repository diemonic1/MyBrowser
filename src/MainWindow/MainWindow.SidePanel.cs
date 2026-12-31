using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

// The panel on the right of the page, one per window: Google Lens or an extension's side panel. The page becomes narrower by its width.
// "Ask Google Lens" in the page menu: select an area → its shot opens in Lens in this panel.
public sealed partial class MainWindow
{
    private FrameworkElement? _side;
    private LensPanel? _lens;
    private AreaPicker? _areaPicker;

    /// <summary>Shows a panel (<see cref="ISidePanel"/>) instead of the current one; it leaves the window by itself when closed.</summary>
    private void ShowSide<T>(T panel) where T : FrameworkElement, ISidePanel
    {
        (_side as ISidePanel)?.Close();
        if (_pageFullScreen) LeaveFullScreen(); // it would be hidden there
        _side = panel;
        panel.HorizontalAlignment = HorizontalAlignment.Right;
        panel.VerticalAlignment = VerticalAlignment.Stretch;
        Grid.SetRow(panel, 3);
        Grid.SetColumn(panel, 1);
        panel.WidthDragged += PlaceSide;
        panel.WidthChosen += () =>
        {
            _ui.ExtSidePanelWidth = Math.Round(panel.Width);
            Session.SaveSoon();
        };
        panel.Closed += () =>
        {
            Root.Children.Remove(panel);
            _hiddenByFullScreen.Remove(panel);
            if (_side != panel) return;
            _side = null;
            PlaceSide();
        };
        // Right above the page: windows of the toolbar (downloads, extensions) and dialogs open over it.
        Root.Children.Insert(Root.Children.IndexOf(_content) + 1, panel);
        PlaceSide();
    }

    private void PlaceSide() => PlaceSide(_ui.ExtSidePanelWidth);

    /// <summary>Panel width and the room it takes from the page. Called on every change of the window size.</summary>
    private void PlaceSide(double wanted)
    {
        double taken = 0;
        if (_side != null)
        {
            _side.Width = SidePanelLayout.Width(wanted, Root.ActualWidth - Root.ColumnDefinitions[0].ActualWidth);
            if (!_pageFullScreen) taken = SidePanelLayout.Taken(_side.Width);
        }
        if (_content.Margin.Right == taken) return;
        _content.Margin = new Thickness(0, 0, taken, 0);
        // The page is rounded on the side of the panel too, as at the sidebar.
        var corner = _contentClip.CornerRadius;
        _contentBg.CornerRadius = _contentClip.CornerRadius = new CornerRadius(corner.TopLeft, taken > 0 ? 10 : 0, 0, 0);
    }

    // ───────────────────────────── Google Lens ─────────────────────────────

    /// <summary>Anywhere on a site where the menu is about the page or a picture, not about selected text, an input field or a text link.</summary>
    private static bool CanAskLens(CoreWebView2 cw, CoreWebView2ContextMenuTarget target) =>
        CanShoot(cw) && !target.HasSelection && !target.IsEditable && (!target.HasLinkUri || target.Kind == CoreWebView2ContextMenuTargetKind.Image);

    private async Task AskLensAsync(BrowserTab tab)
    {
        if (tab.Capturing || tab.Removed || tab != _active || tab.View.CoreWebView2 is not { } cw) return;
        _areaPicker?.Cancel();
        AreaPicker? mine = null;
        try
        {
            var area = await AreaPicker.PickAsync(tab.View, p => _areaPicker = mine = p);
            if (mine != null && _areaPicker == mine) _areaPicker = null;
            if (area == null || tab.Removed || tab.Context.IsClosed || _closed)
            {
                if (!tab.Removed && tab == _active) tab.View.Focus(FocusState.Programmatic);
                return;
            }
            (byte[] Png, int Width, int Height) image;
            tab.Capturing = true; // no tab card snapshot is taken meanwhile
            try { image = await AreaShot.TakeAsync((method, json) => cw.CallDevToolsProtocolMethodAsync(method, json).AsTask(), area.Value); }
            finally { tab.Capturing = false; }
            if (_closed || tab.Context.IsClosed) return;
            await OpenLens(tab.Context).SendAsync(image);
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            if (_closed || tab.Context.IsClosed || ex is OperationCanceledException) return;
            _lens?.Close();
            await _dialogs.ForPage().Info(L.T("lens.failed_title"), L.T("lens.failed_text"));
        }
    }

    /// <summary>The Lens panel of this owner: the open one takes the next picture too.</summary>
    private LensPanel OpenLens(TabContext context)
    {
        if (_lens is { } open && open.Context == context) return open;
        var panel = new LensPanel(context, view =>
        {
            var cw = view.CoreWebView2;
            ScriptDialogs.Attach(cw, context, () => _closed ? null : _dialogs, RevealForDialog);
            WireDownloads(cw, context, null);
            PageMenu.Attach(cw);
            AttachImageMenu(cw, context, () => view, url => OpenFromLens(url, context), () => this, fromApp: true);
        });
        panel.OpenInTab += url => OpenFromLens(url, context);
        panel.Closed += () => { if (_lens == panel) _lens = null; };
        ShowSide(panel);
        return _lens = panel;
    }

    private void OpenFromLens(string url, TabContext context)
    {
        if (!_closed && !context.IsClosed) OpenTab(url, context, activate: true, after: _active);
    }
}
