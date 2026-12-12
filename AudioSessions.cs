using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace MyBrowser;

/// <summary>
/// Звук страниц играет не MyBrowser.exe, а служебный процесс движка WebView2 (msedgewebview2.exe, «AudioService»).
/// Поэтому в микшере громкости Windows он виден безымянным процессом движка, а не нашей программой.
/// Здесь звуковым сеансам этих процессов (детей и внуков нашей программы) ставятся имя и значок MyBrowser.
/// Сеанс появляется, когда страница впервые заиграет звук, и может пересоздаваться — поэтому проверяем раз в несколько секунд.
/// </summary>
public static class AudioSessions
{
    private static Timer? _timer;
    private static int _busy;

    public static void Start()
    {
        _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(4));
    }

    private static void Tick()
    {
        // Таймер — в пуле потоков (COM MTA), окна программы не ждут.
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try { NameSessions(); }
        catch (Exception ex) { Debug.WriteLine("Звуковые сеансы: " + ex.Message); }
        finally { _busy = 0; }
    }

    private static string? _icon;

    private static void NameSessions()
    {
        _icon ??= Environment.ProcessPath is { } exe ? exe + ",0" : null;
        var ours = OurDescendants();
        if (ours.Count == 0) return;

        var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        try
        {
            if (enumerator.EnumAudioEndpoints(0 /* eRender */, 1 /* DEVICE_STATE_ACTIVE */, out var devices) != 0) return;
            try
            {
                devices.GetCount(out var count);
                for (uint d = 0; d < count; d++)
                {
                    if (devices.Item(d, out var device) != 0) continue;
                    try { NameOnDevice(device, ours); }
                    finally { Marshal.ReleaseComObject(device); }
                }
            }
            finally { Marshal.ReleaseComObject(devices); }
        }
        finally { Marshal.ReleaseComObject(enumerator); }
    }

    private static void NameOnDevice(IMMDevice device, HashSet<uint> ours)
    {
        var iid = typeof(IAudioSessionManager2).GUID;
        if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var obj) != 0) return;
        var manager = (IAudioSessionManager2)obj;
        try
        {
            if (manager.GetSessionEnumerator(out var sessions) != 0) return;
            try
            {
                sessions.GetCount(out var n);
                for (var i = 0; i < n; i++)
                {
                    if (sessions.GetSession(i, out var s) != 0) continue;
                    try
                    {
                        if (s.GetProcessId(out var pid) != 0 || !ours.Contains(pid)) continue;
                        var empty = Guid.Empty;
                        if (s.GetDisplayName(out var name) == 0 && name != AppIdentity.Name) s.SetDisplayName(AppIdentity.Name, ref empty);
                        if (_icon != null && s.GetIconPath(out var icon) == 0 && !string.Equals(icon, _icon, StringComparison.OrdinalIgnoreCase))
                            s.SetIconPath(_icon, ref empty);
                    }
                    finally { Marshal.ReleaseComObject(s); }
                }
            }
            finally { Marshal.ReleaseComObject(sessions); }
        }
        finally { Marshal.ReleaseComObject(manager); }
    }

    /// <summary>Процессы движка, запущенные нашей программой (дети и их дети).</summary>
    private static HashSet<uint> OurDescendants()
    {
        var parents = new Dictionary<uint, uint>();
        var snap = CreateToolhelp32Snapshot(2 /* TH32CS_SNAPPROCESS */, 0);
        if (snap == IntPtr.Zero || snap == new IntPtr(-1)) return new();
        try
        {
            var e = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
            for (var ok = Process32First(snap, ref e); ok; ok = Process32Next(snap, ref e))
                if (string.Equals(Path.GetFileNameWithoutExtension(e.ExeFile), "msedgewebview2", StringComparison.OrdinalIgnoreCase))
                    parents[e.ProcessId] = e.ParentProcessId;
        }
        finally { CloseHandle(snap); }

        var me = (uint)Environment.ProcessId;
        var result = new HashSet<uint>();
        foreach (var (pid, parent) in parents)
        {
            // Цепочка родителей до нашей программы (звуковой процесс — внук: программа → движок → звук).
            var p = parent;
            for (var depth = 0; depth < 4; depth++)
            {
                if (p == me) { result.Add(pid); break; }
                if (!parents.TryGetValue(p, out p)) break;
            }
        }
        return result;
    }

    // ───────────────────────────── WinAPI / Core Audio ─────────────────────────────

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage, ProcessId;
        public IntPtr DefaultHeapId;
        public uint ModuleId, Threads, ParentProcessId;
        public int PriClassBase;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string ExeFile;
    }

    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32FirstW")] private static extern bool Process32First(IntPtr snap, ref ProcessEntry e);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "Process32NextW")] private static extern bool Process32Next(IntPtr snap, ref ProcessEntry e);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);

    [ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] private class MMDeviceEnumerator;

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int state, out IMMDeviceCollection devices);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object obj);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr guid, int flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr guid, int flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string name);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string name, ref Guid context);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string path);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string path, ref Guid context);
        [PreserveSig] int GetGroupingParam(out Guid param);
        [PreserveSig] int SetGroupingParam(ref Guid param, ref Guid context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr client);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
    }
}
