using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace MyBrowser;

/// <summary>
/// Показывается ли сейчас экран (трансляция, демонстрация в звонке, запись) — тогда уведомления не показываем и не звучим.
///
/// Как узнаём: Windows отмечает в реестре каждую программу, которая снимает экран системным способом
/// (Windows.Graphics.Capture — так делают OBS, Discord, Zoom, Telegram, Chrome/Edge/Яндекс и другие):
/// HKCU\...\CapabilityAccessManager\ConsentStore\graphicsCapture*\…\LastUsedTimeStart / LastUsedTimeStop.
/// Пока съёмка идёт, LastUsedTimeStop = 0. Плюс режим презентации Windows (SHQueryUserNotificationState).
/// </summary>
public static class ScreenShare
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    private static readonly string[] Capabilities = ["graphicsCaptureProgrammatic", "graphicsCaptureWithoutBorder"];

    private static DateTime _checkedAt = DateTime.MinValue;
    private static bool _active;

    /// <summary>Экран сейчас кто-то снимает (результат кэшируется на 2 секунды).</summary>
    public static bool IsActive()
    {
        if (DateTime.UtcNow - _checkedAt < TimeSpan.FromSeconds(2)) return _active;
        _checkedAt = DateTime.UtcNow;
        try { _active = Presenting() || Capturing(); }
        catch (Exception ex)
        {
            App.Log(ex);
            _active = false;
        }
        return _active;
    }

    private static bool Capturing()
    {
        foreach (var capability in Capabilities)
        {
            using var key = Registry.CurrentUser.OpenSubKey(Root + "\\" + capability);
            if (key != null && AnyInUse(key, depth: 0)) return true;
        }
        return false;
    }

    private static bool AnyInUse(RegistryKey key, int depth)
    {
        if (depth > 3) return false;
        if (key.GetValue("LastUsedTimeStart") is long start && start > 0
            && key.GetValue("LastUsedTimeStop") is long stop && stop == 0
            && !key.Name.Contains("MyBrowser", StringComparison.OrdinalIgnoreCase))
            return true;
        foreach (var name in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(name);
            if (sub != null && AnyInUse(sub, depth + 1)) return true;
        }
        return false;
    }

    // ── режим презентации Windows ──
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    private const int QunsPresentationMode = 4;

    private static bool Presenting() =>
        SHQueryUserNotificationState(out var state) == 0 && state == QunsPresentationMode;
}
