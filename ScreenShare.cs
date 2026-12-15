using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Показывается ли сейчас экран (трансляция, демонстрация в звонке, запись) — тогда уведомления не показываем и не звучим.
///
/// Как узнаём: Windows отмечает в реестре каждую программу, которая снимает экран системным способом
/// (Windows.Graphics.Capture — так делают OBS, Discord, Zoom, Telegram, Chrome/Edge/Яндекс и другие):
/// HKCU\...\CapabilityAccessManager\ConsentStore\graphicsCapture*\…\LastUsedTimeStart / LastUsedTimeStop.
/// Пока съёмка идёт, LastUsedTimeStop = 0. Плюс режим презентации Windows (SHQueryUserNotificationState).
///
/// Telegram Desktop (и его сборки) снимает экран через DXGI Desktop Duplication — этот способ Windows нигде не отмечает,
/// и узнать, что Telegram показывает экран, нельзя. Поэтому звонок в Telegram (он держит микрофон — это Windows
/// отмечает так же, в ConsentStore\microphone) считаем возможной демонстрацией экрана.
/// </summary>
public static class ScreenShare
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    private static readonly string[] Capabilities = ["graphicsCaptureProgrammatic", "graphicsCaptureWithoutBorder"];
    /// <summary>Программы звонков, чья демонстрация экрана не видна в реестре: их звонок (занятый микрофон) считаем трансляцией.</summary>
    private static readonly string[] CallApps = ["Telegram.exe", "AyuGram.exe", "Kotatogram.exe", "64Gram.exe", "Unigram"];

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
            Journal.Log(ex);
            _active = false;
        }
        return _active;
    }

    private static bool Capturing()
    {
        foreach (var capability in Capabilities)
        {
            using var key = Registry.CurrentUser.OpenSubKey(Root + "\\" + capability);
            if (key != null && AnyInUse(key, depth: 0, _ => true)) return true;
        }
        using (var mic = Registry.CurrentUser.OpenSubKey(Root + "\\microphone"))
            if (mic != null && AnyInUse(mic, depth: 0, IsCallApp)) return true;
        return false;
    }

    private static bool IsCallApp(string keyName)
    {
        var leaf = keyName[(keyName.LastIndexOf('\\') + 1)..];
        return CallApps.Any(a => leaf.EndsWith("#" + a, StringComparison.OrdinalIgnoreCase)
            || (!a.EndsWith(".exe") && leaf.Contains(a, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool AnyInUse(RegistryKey key, int depth, Func<string, bool> match)
    {
        if (depth > 3) return false;
        if (key.GetValue("LastUsedTimeStart") is long start && start > 0
            && key.GetValue("LastUsedTimeStop") is long stop && stop == 0
            && !key.Name.Contains("MyBrowser", StringComparison.OrdinalIgnoreCase)
            && match(key.Name))
            return true;
        foreach (var name in key.GetSubKeyNames())
        {
            using var sub = key.OpenSubKey(name);
            if (sub != null && AnyInUse(sub, depth + 1, match)) return true;
        }
        return false;
    }

    // ── режим презентации Windows ──
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    private const int QunsPresentationMode = 4;

    private static bool Presenting() =>
        SHQueryUserNotificationState(out var state) == 0 && state == QunsPresentationMode;
}
