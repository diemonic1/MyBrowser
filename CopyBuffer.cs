using System.Runtime.InteropServices;
using Windows.ApplicationModel.DataTransfer;

namespace MyBrowser.Next;

/// <summary>Буфер обмена для скопированного со страниц.</summary>
internal static class CopyBuffer
{
    /// <summary>Кладёт в буфер; остаётся там и после выхода из программы. Буфер занят — исключение.</summary>
    /// <param name="incognito">Из инкогнито: в журнал буфера Windows (Win+V) и на другие устройства не попадает.</param>
    public static void Set(DataPackage data, bool incognito)
    {
        if (!incognito) Clipboard.SetContent(data);
        else if (!Clipboard.SetContentWithOptions(data, new ClipboardContentOptions { IsAllowedInHistory = false, IsRoamable = false }))
            throw new COMException("Буфер обмена занят");
        Clipboard.Flush();
    }
}
