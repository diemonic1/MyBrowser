using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace MyBrowser.Next;

/// <summary>Clipboard for what is copied from pages.</summary>
internal static class CopyBuffer
{
    /// <summary>Puts into the clipboard; stays there after the program exits. Clipboard busy: exception.</summary>
    /// <param name="incognito">From incognito: does not get into the Windows clipboard history (Win+V) or to other devices.</param>
    public static void Set(DataPackage data, bool incognito)
    {
        if (!incognito) Clipboard.SetContent(data);
        else if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
            throw new COMException("The clipboard is busy");
        Clipboard.Flush();
    }
}
