using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;

namespace MyBrowser.Next;

/// <summary>
/// The program's name and icon for Windows (media panel with "pause" and "next" buttons). To rename the program,
/// it is enough to change <see cref="Name"/> (the icon is Assets/app.ico, embedded at build time).
/// </summary>
public static class AppIdentity
{
    /// <summary>The name shown in Windows.</summary>
    public const string Name = "MyBrowser";

    /// <summary>
    /// AppUserModelID: Windows finds the name and icon by it (a Start menu shortcut with this ID and a registry entry).
    /// Set on the whole program (<see cref="ApplyToProcess"/>) so its windows join the pinned icon; engine windows
    /// (<see cref="EngineWindows"/>, a different process) and the media panel window get it separately.
    /// </summary>
#if DEMO
    public const string AppId = "MyBrowser.Demo";
#else
    public const string AppId = "MyBrowser.Browser";
#endif

    /// <summary>
    /// One ID for all windows of the program. Call before the first window. Without it Windows picks a window ID from the exe path, while a pinned
    /// shortcut has its own: if the guess failed, an extra icon stayed next to the window (docs/ARCHITECTURE.md, "Taskbar icon").
    /// </summary>
    public static void ApplyToProcess() => _ = SetCurrentProcessExplicitAppUserModelID(AppId);

    /// <summary>Start menu shortcut and registry entry with the name and icon. Called at startup, errors do not interfere.</summary>
    public static void Register()
    {
#if DEMO
        if (AppId.Length > 0) return; // the screenshots build leaves nothing in the Start menu and the registry
#endif
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            // Picture for the Windows media panel, from the same app.ico; rewritten when the icon in the build changes.
            var icon = Path.Combine(Store.Dir, "app-icon.png");
            var png = LargestPng(Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico"));
            var iconChanged = false;
            if (png != null)
            {
                iconChanged = !File.Exists(icon) || !File.ReadAllBytes(icon).AsSpan().SequenceEqual(png);
                if (iconChanged) File.WriteAllBytes(icon, png);
            }
            using (var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + AppId))
            {
                key.SetValue("DisplayName", Name);
                if (File.Exists(icon)) key.SetValue("IconUri", icon);
            }

            var programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            var link = Path.Combine(programs, Name + ".lnk");
            if (!File.Exists(link) || !string.Equals(LinkTarget(link), exe, StringComparison.OrdinalIgnoreCase)) CreateLink(link, exe);

            // The icon changed: ask Explorer to refresh the icon cache (exe, shortcuts, taskbar pins).
            if (iconChanged) SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex) { Journal.Log(new Exception("Program name for Windows was not written: " + ex.Message, ex)); }
    }

    /// <summary>The largest picture in the .ico, if stored as PNG (256×256 frames are); otherwise null.</summary>
    private static byte[]? LargestPng(string ico)
    {
        try
        {
            var data = File.ReadAllBytes(ico);
            int count = BitConverter.ToUInt16(data, 4), bestSize = 0, bestOffset = -1, bestLength = 0;
            for (var i = 0; i < count; i++)
            {
                var entry = 6 + i * 16;
                var width = data[entry] == 0 ? 256 : data[entry];
                var length = BitConverter.ToInt32(data, entry + 8);
                var offset = BitConverter.ToInt32(data, entry + 12);
                var isPng = offset + 4 <= data.Length && data[offset] == 0x89 && data[offset + 1] == 0x50 && data[offset + 2] == 0x4E && data[offset + 3] == 0x47;
                if (isPng && width > bestSize) { bestSize = width; bestOffset = offset; bestLength = length; }
            }
            return bestOffset < 0 ? null : data.AsSpan(bestOffset, bestLength).ToArray();
        }
        catch { return null; }
    }

    /// <summary>Gives a window its own AppUserModelID: the media panel window and engine windows on the taskbar (other windows take it from the process, <see cref="ApplyToProcess"/>).</summary>
    public static void SetWindowAppId(IntPtr hwnd)
    {
        var iid = typeof(IPropertyStore).GUID;
        if (SHGetPropertyStoreForWindow(hwnd, ref iid, out var store) != 0 || store == null) return;
        var key = AppUserModelIdKey;
        var value = PropVariant.FromString(AppId);
        try
        {
            store.SetValue(ref key, ref value);
            store.Commit();
        }
        finally
        {
            value.Free();
            Marshal.ReleaseComObject(store);
        }
    }

    // ───────────────────────────── taskbar icon jump list ─────────────────────────────

    /// <summary>
    /// Right click on the program's taskbar icon: the "New window" item (launches with --new-window, caught by the running copy).
    /// Without our own list, the list of the WebView2 browser engine appears there (its "New window" is launched by the engine, and nothing happens),
    /// so the list is set at startup and again after the engine has done some work (<see cref="ReapplyJumpListLater"/>). UI thread only.
    /// </summary>
    public static void SetJumpList()
    {
        ICustomDestinationList? list = null;
        IShellLinkW? link = null;
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            list = (ICustomDestinationList)new DestinationList();
            var removedIid = typeof(IObjectArray).GUID;
            list.BeginList(out _, ref removedIid, out var removed);
            if (removed != null) Marshal.ReleaseComObject(removed);

            link = (IShellLinkW)new ShellLink();
            link.SetPath(exe);
            link.SetArguments("--new-window");
            link.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
            link.SetIconLocation(exe, 0);
            link.SetDescription(L.T("app.jumplist_new_window_tip"));
            var store = (IPropertyStore)link;
            var key = new PropertyKey(new Guid("F29F85E0-4FF9-1068-AB91-08002B27B3D9"), 2); // PKEY_Title
            var value = PropVariant.FromString(L.T("app.jumplist_new_window"));
            try
            {
                store.SetValue(ref key, ref value);
                store.Commit();
            }
            finally { value.Free(); }

            var tasks = (IObjectCollection)new EnumerableObjectCollection();
            tasks.AddObject(link);
            list.AddUserTasks((IObjectArray)tasks);
            list.CommitList();
            Marshal.ReleaseComObject(tasks);
        }
        catch (Exception ex) { Journal.Log(new Exception("The taskbar icon list was not written: " + ex.Message, ex)); }
        finally
        {
            if (link != null) Marshal.FinalReleaseComObject(link);
            if (list != null) Marshal.FinalReleaseComObject(list);
        }
    }

    /// <summary>The WebView2 engine sets its own list on top at startup: set ours again after it has done some work.</summary>
    public static void ReapplyJumpListLater(Microsoft.UI.Dispatching.DispatcherQueue ui)
    {
        foreach (var seconds in new[] { 5, 20, 60 })
            _ = Task.Delay(TimeSpan.FromSeconds(seconds)).ContinueWith(_ => ui.TryEnqueue(SetJumpList));
    }

    // ───────────────────────────── shortcut ─────────────────────────────

    private static string? LinkTarget(string link)
    {
        IShellLinkW? shell = null;
        try
        {
            shell = (IShellLinkW)new ShellLink();
            ((IPersistFile)shell).Load(link, 0);
            var sb = new System.Text.StringBuilder(1024);
            shell.GetPath(sb, sb.Capacity, IntPtr.Zero, 0);
            var store = (IPropertyStore)shell;
            var key = AppUserModelIdKey;
            store.GetValue(ref key, out var v);
            var id = v.AsString();
            v.Free();
            return id == AppId ? sb.ToString() : null;
        }
        catch { return null; }
        finally { if (shell != null) Marshal.FinalReleaseComObject(shell); } // the shortcut object is COM, release it at once
    }

    private static void CreateLink(string link, string exe)
    {
        var shell = (IShellLinkW)new ShellLink();
        try
        {
            shell.SetPath(exe);
            shell.SetWorkingDirectory(Path.GetDirectoryName(exe)!);
            shell.SetIconLocation(exe, 0);
            shell.SetDescription(Name);
            var store = (IPropertyStore)shell;
            var key = AppUserModelIdKey;
            var value = PropVariant.FromString(AppId);
            try
            {
                store.SetValue(ref key, ref value);
                store.Commit();
            }
            finally { value.Free(); }
            ((IPersistFile)shell).Save(link, true);
        }
        finally { Marshal.FinalReleaseComObject(shell); }
    }

    // ───────────────────────────── COM ─────────────────────────────

    private static PropertyKey AppUserModelIdKey => new(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3"), 5);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PropertyKey(Guid fmtid, uint pid)
    {
        public Guid FormatId = fmtid;
        public uint PropertyId = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort Type;
        public ushort Reserved1, Reserved2, Reserved3;
        public IntPtr Value;
        public IntPtr Value2;

        public static PropVariant FromString(string s) => new() { Type = 31 /* VT_LPWSTR */, Value = Marshal.StringToCoTaskMemUni(s) };

        public string? AsString() => Type == 31 ? Marshal.PtrToStringUni(Value) : null;

        public void Free()
        {
            if (Type == 31 && Value != IntPtr.Zero) Marshal.FreeCoTaskMem(Value);
            Value = IntPtr.Zero;
            Type = 0;
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SetCurrentProcessExplicitAppUserModelID(string id);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

    [ComImport, Guid("77F10CF0-3DB5-4966-B520-B7C54FD35ED6")]
    private class DestinationList;

    [ComImport, Guid("2D3468C1-36A7-43B6-AC24-D3F02FD9607A")]
    private class EnumerableObjectCollection;

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("6332DEBF-87B5-4670-90C0-5E57B408A49E")]
    private interface ICustomDestinationList
    {
        void SetAppID([MarshalAs(UnmanagedType.LPWStr)] string id);
        void BeginList(out uint minSlots, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object? removed);
        void AppendCategory([MarshalAs(UnmanagedType.LPWStr)] string category, IObjectArray items);
        void AppendKnownCategory(int category);
        void AddUserTasks(IObjectArray items);
        void CommitList();
        void GetRemovedDestinations(ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object removed);
        void DeleteList([MarshalAs(UnmanagedType.LPWStr)] string? id);
        void AbortList();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("92CA9DCD-5622-4BBA-A805-5E9F541BD8C9")]
    private interface IObjectArray
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("5632B1A4-E38A-400A-928A-D4CD63230295")]
    private interface IObjectCollection
    {
        void GetCount(out uint count);
        void GetAt(uint index, ref Guid riid, [MarshalAs(UnmanagedType.Interface)] out object item);
        void AddObject([MarshalAs(UnmanagedType.Interface)] object item);
        void AddFromArray(IObjectArray items);
        void RemoveObjectAt(uint index);
        void Clear();
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int max, IntPtr data, int flags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder name, int max);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string name);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder dir, int max);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string dir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder args, int max);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string args);
        void GetHotkey(out short hotkey);
        void SetHotkey(short hotkey);
        void GetShowCmd(out int cmd);
        void SetShowCmd(int cmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder path, int max, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string path, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, int reserved);
        void Resolve(IntPtr hwnd, int flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    private interface IPropertyStore
    {
        void GetCount(out uint count);
        void GetAt(uint index, out PropertyKey key);
        void GetValue(ref PropertyKey key, out PropVariant value);
        void SetValue(ref PropertyKey key, ref PropVariant value);
        void Commit();
    }
}
