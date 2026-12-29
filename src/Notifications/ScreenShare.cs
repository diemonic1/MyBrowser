using Microsoft.Win32;
using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Whether the screen is being shown now (casting, screen sharing in a call, recording): then we show no notifications and make no sound.
///
/// How we know: Windows marks in the registry every program that captures the screen by the system method
/// (Windows.Graphics.Capture, used by OBS, Discord, Zoom, Telegram, Chrome/Edge/Yandex and others):
/// HKCU\...\CapabilityAccessManager\ConsentStore\graphicsCapture*\…\LastUsedTimeStart / LastUsedTimeStop.
/// While capture goes on, LastUsedTimeStop = 0. Plus Windows presentation mode (SHQueryUserNotificationState).
///
/// Telegram Desktop (and its builds) captures the screen via DXGI Desktop Duplication, which Windows marks nowhere,
/// so there is no way to know that Telegram is showing the screen. Therefore a Telegram call (it holds the microphone, which Windows
/// marks the same way, in ConsentStore\microphone) is treated as possible screen sharing.
/// </summary>
public static class ScreenShare
{
    private const string Root = @"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";
    private static readonly string[] Capabilities = ["graphicsCaptureProgrammatic", "graphicsCaptureWithoutBorder"];
    /// <summary>Call programs whose screen sharing is not visible in the registry: their call (microphone in use) counts as casting.</summary>
    private static readonly string[] CallApps = ["Telegram.exe", "AyuGram.exe", "Kotatogram.exe", "64Gram.exe", "Unigram"];

    private static DateTime _checkedAt = DateTime.MinValue;
    private static bool _active;

    /// <summary>Someone is capturing the screen now (result cached for 2 seconds).</summary>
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

    // ── Windows presentation mode ──
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out int state);
    private const int QunsPresentationMode = 4;

    private static bool Presenting() =>
        SHQueryUserNotificationState(out var state) == 0 && state == QunsPresentationMode;
}
