using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace MyBrowser.Next;

/// <summary>
/// Page sound is played not by MyBrowser.exe but by a helper process of the WebView2 engine (msedgewebview2.exe, "AudioService"),
/// a grandchild of our program: MyBrowser → engine → sound. Hence two problems fixed here:
/// <list type="bullet">
/// <item>In the Windows volume mixer this sound shows as a nameless engine process. Its sessions get the MyBrowser name and icon.</item>
/// <item>Programs that look for sound by the taskbar window (for example the Windhawk mod "Taskbar Volume Control Per-App":
/// wheel volume over a taskbar button) look for a session of the window's process or its direct child
/// and do not find ours. So the program itself has its own silent "remote" session: its volume and mute
/// are applied to the engine sound, and changes of the engine sound (in the mixer) back to the "remote".</item>
/// </list>
/// The engine session appears when a page first plays sound and may be recreated, so we check every few seconds.
/// </summary>
public static class AudioSessions
{
    /// <summary>The "remote" session is permanent so that Windows remembers its volume between runs.</summary>
    private static readonly Guid ProxySession = new("6D0C4B7E-3F1A-4E8B-9C55-2A7B1E4D9F01");

    /// <summary>Mark of our own volume changes: we do not respond to them, or synchronization would loop.</summary>
    private static Guid _syncContext = new("B3E2A9C4-71D5-4F0E-8A16-5C9D3E7F2B48");

    private static readonly object Gate = new();
    private static Timer? _timer;
    private static int _busy;
    private static string? _icon;

    // The "remote" on the default output device.
    private static string? _proxyDevice;
    private static IAudioClient? _proxyClient;
    private static IAudioSessionControl2? _proxyControl;
    private static ISimpleAudioVolume? _proxyVolume;
    private static SessionEvents? _proxyEvents;

    /// <summary>Engine sessions whose volume we watch (the key is the session instance identifier).</summary>
    private static readonly Dictionary<string, Tracked> EngineSessions = new();

    private sealed record Tracked(IAudioSessionControl2 Control, ISimpleAudioVolume Volume, SessionEvents Events);

    public static void Start()
    {
        _timer ??= new Timer(_ => Tick(), null, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(4));
    }

    private static void Tick()
    {
        // The timer is on the thread pool (COM MTA), the program's windows do not wait.
        if (Interlocked.Exchange(ref _busy, 1) == 1) return;
        try
        {
            lock (Gate)
            {
                _icon ??= Environment.ProcessPath is { } exe ? exe + ",0" : null;
                var enumerator = (IMMDeviceEnumerator)new MMDeviceEnumerator();
                try
                {
                    EnsureProxy(enumerator);
                    TrackEngineSessions(enumerator);
                }
                finally { Marshal.ReleaseComObject(enumerator); }
            }
        }
        catch (Exception ex) { LogOnce("Audio sessions: " + ex.Message); }
        finally { _busy = 0; }
    }

    // ───────────────────────────── the "remote" ─────────────────────────────

    private static void EnsureProxy(IMMDeviceEnumerator enumerator)
    {
        if (enumerator.GetDefaultAudioEndpoint(0 /* eRender */, 1 /* eMultimedia */, out var device) != 0) { ReleaseProxy(); return; }
        try
        {
            device.GetId(out var id);
            if (id == _proxyDevice && _proxyClient != null) return;
            ReleaseProxy();

            var iid = typeof(IAudioClient).GUID;
            if (device.Activate(ref iid, 23 /* CLSCTX_ALL */, IntPtr.Zero, out var obj) != 0) return;
            var client = (IAudioClient)obj;
            if (client.GetMixFormat(out var format) != 0) { Marshal.ReleaseComObject(client); return; }
            try
            {
                // The stream is only created and never started: there is no sound, but there is a session with a volume.
                var session = ProxySession;
                var hr = client.Initialize(0 /* SHARED */, 0, 10_000_000, 0, format, ref session);
                if (hr != 0) { LogOnce($"Audio remote session not created: 0x{hr:X8}"); Marshal.ReleaseComObject(client); return; }
            }
            finally { Marshal.FreeCoTaskMem(format); }

            var controlIid = new Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"); // IAudioSessionControl; "2" is obtained by casting
            var volumeIid = typeof(ISimpleAudioVolume).GUID;
            if (client.GetService(ref controlIid, out var c) != 0 || client.GetService(ref volumeIid, out var v) != 0)
            {
                LogOnce("Audio remote session: no access to volume");
                Marshal.ReleaseComObject(client);
                return;
            }
            _proxyClient = client;
            _proxyControl = (IAudioSessionControl2)c;
            _proxyVolume = (ISimpleAudioVolume)v;
            _proxyDevice = id;

            var empty = Guid.Empty;
            _proxyControl.SetDisplayName(AppIdentity.Name, ref empty);
            if (_icon != null) _proxyControl.SetIconPath(_icon, ref empty);
            var group = ProxySession;
            _proxyControl.SetGroupingParam(ref group, ref empty);
            _proxyEvents = new SessionEvents(fromProxy: true);
            _proxyControl.RegisterAudioSessionNotification(_proxyEvents);

            // A new device: the engine sound adjusts to the volume of the "remote" on it.
            foreach (var t in EngineSessions.Values) CopyFromProxy(t.Volume);
        }
        finally { Marshal.ReleaseComObject(device); }
    }

    private static readonly HashSet<string> Logged = new();

    /// <summary>A failure goes to errors.log, but each only once: the check runs every few seconds.</summary>
    private static void LogOnce(string message)
    {
        if (Logged.Add(message)) Journal.Log(new Exception(message));
    }

    private static void ReleaseProxy()
    {
        try { if (_proxyControl != null && _proxyEvents != null) _proxyControl.UnregisterAudioSessionNotification(_proxyEvents); } catch { /* the device is gone */ }
        foreach (var o in new object?[] { _proxyVolume, _proxyControl, _proxyClient })
            if (o != null) try { Marshal.ReleaseComObject(o); } catch { /* already released */ }
        _proxyVolume = null;
        _proxyControl = null;
        _proxyClient = null;
        _proxyEvents = null;
        _proxyDevice = null;
    }

    private static void CopyFromProxy(ISimpleAudioVolume target)
    {
        if (_proxyVolume == null) return;
        try
        {
            _proxyVolume.GetMasterVolume(out var level);
            _proxyVolume.GetMute(out var mute);
            target.SetMasterVolume(level, ref _syncContext);
            target.SetMute(mute, ref _syncContext);
        }
        catch { /* the session closed */ }
    }

    // ───────────────────────────── engine sessions ─────────────────────────────

    private static void TrackEngineSessions(IMMDeviceEnumerator enumerator)
    {
        var ours = OurDescendants();
        var seen = new HashSet<string>();
        if (ours.Count > 0 && enumerator.EnumAudioEndpoints(0 /* eRender */, 1 /* DEVICE_STATE_ACTIVE */, out var devices) == 0)
        {
            try
            {
                devices.GetCount(out var count);
                for (uint d = 0; d < count; d++)
                {
                    if (devices.Item(d, out var device) != 0) continue;
                    try { TrackOnDevice(device, ours, seen); }
                    finally { Marshal.ReleaseComObject(device); }
                }
            }
            finally { Marshal.ReleaseComObject(devices); }
        }

        foreach (var key in EngineSessions.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            var t = EngineSessions[key];
            EngineSessions.Remove(key);
            try { t.Control.UnregisterAudioSessionNotification(t.Events); } catch { /* the session closed */ }
            try { Marshal.ReleaseComObject(t.Volume); } catch { /* already released */ }
            try { Marshal.ReleaseComObject(t.Control); } catch { /* already released */ }
        }
    }

    private static void TrackOnDevice(IMMDevice device, HashSet<uint> ours, HashSet<string> seen)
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
                    var keep = false;
                    try
                    {
                        if (s.GetProcessId(out var pid) != 0 || !ours.Contains(pid)) continue;
                        var empty = Guid.Empty;
                        if (s.GetDisplayName(out var name) == 0 && name != AppIdentity.Name) s.SetDisplayName(AppIdentity.Name, ref empty);
                        if (_icon != null && s.GetIconPath(out var icon) == 0 && !string.Equals(icon, _icon, StringComparison.OrdinalIgnoreCase))
                            s.SetIconPath(_icon, ref empty);
                        // One group with the "remote": the classic mixer shows them as one row.
                        var group = ProxySession;
                        if (s.GetGroupingParam(out var current) == 0 && current != group) s.SetGroupingParam(ref group, ref empty);

                        if (s.GetSessionInstanceIdentifier(out var key) != 0 || string.IsNullOrEmpty(key)) continue;
                        seen.Add(key);
                        if (EngineSessions.ContainsKey(key)) continue;
                        var volume = (ISimpleAudioVolume)s;
                        var events = new SessionEvents(fromProxy: false);
                        s.RegisterAudioSessionNotification(events);
                        EngineSessions[key] = new Tracked(s, volume, events);
                        keep = true;
                        CopyFromProxy(volume);
                    }
                    finally { if (!keep) Marshal.ReleaseComObject(s); }
                }
            }
            finally { Marshal.ReleaseComObject(sessions); }
        }
        finally { Marshal.ReleaseComObject(manager); }
    }

    /// <summary>The volume was changed from outside (wheel, mixer): apply it to our other sessions.</summary>
    private static void OnVolumeChanged(bool fromProxy, float level, bool mute)
    {
        // Notifications arrive on the audio service thread: answer from the pool without delaying it.
        ThreadPool.QueueUserWorkItem(_ =>
        {
            lock (Gate)
            {
                try
                {
                    if (!fromProxy && _proxyVolume != null)
                    {
                        _proxyVolume.SetMasterVolume(level, ref _syncContext);
                        _proxyVolume.SetMute(mute, ref _syncContext);
                    }
                    foreach (var t in EngineSessions.Values)
                    {
                        try
                        {
                            t.Volume.SetMasterVolume(level, ref _syncContext);
                            t.Volume.SetMute(mute, ref _syncContext);
                        }
                        catch { /* the session closed */ }
                    }
                }
                catch (Exception ex) { Debug.WriteLine("Volume synchronization: " + ex.Message); }
            }
        });
    }

    private sealed class SessionEvents(bool fromProxy) : IAudioSessionEvents
    {
        public int OnDisplayNameChanged(IntPtr name, IntPtr context) => 0;
        public int OnIconPathChanged(IntPtr path, IntPtr context) => 0;

        public int OnSimpleVolumeChanged(float level, int mute, IntPtr context)
        {
            if (context != IntPtr.Zero && Marshal.PtrToStructure<Guid>(context) == _syncContext) return 0;
            OnVolumeChanged(fromProxy, level, mute != 0);
            return 0;
        }

        public int OnChannelVolumeChanged(uint count, IntPtr volumes, uint changed, IntPtr context) => 0;
        public int OnGroupingParamChanged(IntPtr group, IntPtr context) => 0;
        public int OnStateChanged(int state) => 0;
        public int OnSessionDisconnected(int reason) => 0;
    }

    /// <summary>Engine processes started by our program (children and their children).</summary>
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
            // Chain of parents up to our program (the audio process is a grandchild: program → engine → sound).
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
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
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
        [PreserveSig] int OpenPropertyStore(int access, out IntPtr store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr format, ref Guid session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int shareMode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long defaultPeriod, out long minimumPeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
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

    [ComImport, Guid("24918ACC-64B3-37C1-8CA9-74A66E9957A8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEvents
    {
        [PreserveSig] int OnDisplayNameChanged(IntPtr name, IntPtr context);
        [PreserveSig] int OnIconPathChanged(IntPtr path, IntPtr context);
        [PreserveSig] int OnSimpleVolumeChanged(float level, int mute, IntPtr context);
        [PreserveSig] int OnChannelVolumeChanged(uint count, IntPtr volumes, uint changed, IntPtr context);
        [PreserveSig] int OnGroupingParamChanged(IntPtr group, IntPtr context);
        [PreserveSig] int OnStateChanged(int state);
        [PreserveSig] int OnSessionDisconnected(int reason);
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
        [PreserveSig] int RegisterAudioSessionNotification(IAudioSessionEvents client);
        [PreserveSig] int UnregisterAudioSessionNotification(IAudioSessionEvents client);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetProcessId(out uint pid);
    }
}
