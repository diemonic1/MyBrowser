using Windows.ApplicationModel.DataTransfer;

namespace MyBrowser.Next;

/// <summary>
/// The Windows "Share" window with the page's link and title. The engine's own "Share" item shows nothing here,
/// so the program opens the window itself (docs/ARCHITECTURE.md, item 22).
/// </summary>
internal static class PageShare
{
    /// <summary>Takes the handler off the previous window: Windows may never have asked for the data.</summary>
    private static Action? _detach;

    /// <param name="hwnd">The program window the page is in: "Share" is attached to it.</param>
    public static void Show(nint hwnd, string url, string? title)
    {
        _detach?.Invoke();
        _detach = null;
        if (hwnd == 0 || url.Length == 0) return;

        var manager = DataTransferManagerInterop.GetForWindow(hwnd);
        void Provide(DataTransferManager sender, DataRequestedEventArgs e)
        {
            try
            {
                var data = e.Request.Data;
                data.Properties.Title = string.IsNullOrWhiteSpace(title) ? url : title; // without a title Windows refuses to share
                // Only web addresses are accepted as a link; a local file or an extension page goes as text.
                if (Uri.TryCreate(url, UriKind.Absolute, out var link) && (link.Scheme == Uri.UriSchemeHttp || link.Scheme == Uri.UriSchemeHttps)) data.SetWebLink(link);
                data.SetText(url);
            }
            catch (Exception ex) { Journal.Log(ex); }
        }
        manager.DataRequested += Provide;
        _detach = () =>
        {
            try { manager.DataRequested -= Provide; }
            catch (Exception ex) { Journal.Log(ex); } // that window is already closed
        };
        DataTransferManagerInterop.ShowShareUIForWindow(hwnd);
    }
}
