using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using Microsoft.Win32;

namespace MyBrowser.Next;

/// <summary>
/// Имя и значок программы для Windows (медиапанель с кнопками «пауза», «дальше»). Чтобы переименовать программу,
/// достаточно поменять <see cref="Name"/> (значок — файл Assets/app.ico, он зашивается при сборке).
/// </summary>
public static class AppIdentity
{
    /// <summary>Название, которое видно в Windows.</summary>
    public const string Name = "MyBrowser Next";

    /// <summary>
    /// AppUserModelID: по нему Windows находит имя и значок (ярлык в меню «Пуск» с этим ID и запись в реестре).
    /// Задаётся только скрытому окну медиапанели — окна браузера на панели задач группируются как раньше.
    /// </summary>
    public const string AppId = "MyBrowser.Next.Browser";

    /// <summary>Ярлык в меню «Пуск» и запись в реестре с именем и значком. Вызывается при запуске, ошибки не мешают работе.</summary>
    public static void Register()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            // Картинка для медиапанели Windows — из того же app.ico; переписывается, когда значок в сборке сменился.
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

            // Значок сменился — просим Проводник обновить кэш значков (exe, ярлыки, закреплённые на панели задач).
            if (iconChanged) SHChangeNotify(0x08000000 /* SHCNE_ASSOCCHANGED */, 0, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex) { Journal.Log(new Exception("Имя программы для Windows не записалось: " + ex.Message, ex)); }
    }

    /// <summary>Самая крупная картинка из .ico, если она хранится как PNG (так лежат кадры 256×256); иначе null.</summary>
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

    /// <summary>Окну — свой AppUserModelID (у остальных окон программы его нет).</summary>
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

    // ───────────────────────────── ярлык ─────────────────────────────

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
        finally { if (shell != null) Marshal.FinalReleaseComObject(shell); } // объект ярлыка — COM, освобождаем сразу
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

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("shell32.dll")]
    private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid iid, [MarshalAs(UnmanagedType.Interface)] out IPropertyStore? store);

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink;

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
