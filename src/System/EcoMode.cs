using System.Runtime.InteropServices;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// The power saving mode: less work in the background and less memory. On or off as a whole (<see cref="UiSettings.EcoMode"/>), each device has its own.
/// What it does is in docs/ARCHITECTURE.md, item 88; a part of the program that saves something asks <see cref="IsOn"/>.
/// </summary>
public static class EcoMode
{
    public const string Leaf = "\uE8BE";
    public static readonly Color Green = Color.FromArgb(255, 0x4C, 0xC3, 0x5F);

    public static bool IsOn => Session.Ui.EcoMode;

    public static string Status(bool on) => on ? L.T("eco.on") : L.T("eco.off");

    /// <summary>The leaf for a menu: green when the mode is on, like the other icons when it is off.</summary>
    public static FrameworkElement Icon(double size) => new FontIcon
    {
        Glyph = Leaf, FontFamily = Look.IconFont, FontSize = size, Foreground = Look.Brush(IsOn ? Green : Look.PopupMuted),
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>From a menu; the switch in settings goes the way of all settings.</summary>
    public static void Toggle()
    {
        MainWindow.FlushPendingSettings(); // otherwise a change being made on the settings page would be lost
        Session.Ui.EcoMode = !Session.Ui.EcoMode;
        MainWindow.SettingsSynced([nameof(UiSettings.EcoMode)]);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatus
    {
        public uint Length, Load;
        public ulong TotalPhys, AvailPhys, TotalPageFile, AvailPageFile, TotalVirtual, AvailVirtual, AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")] private static extern bool GlobalMemoryStatusEx(ref MemoryStatus status);

    /// <summary>Percent of the computer's memory in use.</summary>
    internal static int MemoryLoad()
    {
        var status = new MemoryStatus { Length = (uint)Marshal.SizeOf<MemoryStatus>() };
        return GlobalMemoryStatusEx(ref status) ? (int)status.Load : 0;
    }
}
