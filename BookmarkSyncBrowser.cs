using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace MyBrowser;

/// <summary>
/// Браузер, с которым синхронизируются закладки, когда он закрыт: MyBrowser запускает его без окон
/// (<c>--no-startup-window</c> — профиль, расширения и облачная синхронизация браузера работают, окон и значка нет),
/// а после сверки закрывает. Проверено на Яндекс Браузере:
/// <list type="bullet">
/// <item>у него есть скрытое окно браузера (класс …WidgetWin_1) — вежливое WM_CLOSE ему закрывает профиль штатно
/// (в Preferences: exit_type = Normal, при следующем запуске нет «браузер был закрыт неправильно»);</item>
/// <item>после этого пустой главный процесс сам не выходит (его держит --no-startup-window), а WM_ENDSESSION
/// он не слушает — его можно завершить: данные профиля уже записаны.</item>
/// </list>
/// </summary>
internal static class SyncBrowserProcess
{
    public static Process Launch(string exe) => Process.Start(new ProcessStartInfo(exe, "--no-startup-window")
    {
        UseShellExecute = false,
        WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
    }) ?? throw new InvalidOperationException("Процесс не запустился.");

    /// <summary>Процессы этого exe (главный и его дочерние: вкладки, GPU, сеть).</summary>
    public static List<Process> ProcessesOf(string exe)
    {
        var result = new List<Process>();
        foreach (var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe)))
        {
            try
            {
                if (string.Equals(p.MainModule?.FileName, exe, StringComparison.OrdinalIgnoreCase)) { result.Add(p); continue; }
            }
            catch { /* чужой процесс без доступа — не наш браузер */ }
            p.Dispose();
        }
        return result;
    }

    /// <summary>У процесса есть видимое окно браузера — им пользуются, закрывать нельзя.</summary>
    public static bool HasVisibleWindow(int pid) => BrowserWindows(pid).Any(IsWindowVisible);

    /// <summary>Вежливо закрывает скрытые окна браузера процесса (как крестик): профиль сохраняется штатно.</summary>
    public static int CloseHiddenWindows(int pid)
    {
        var n = 0;
        foreach (var h in BrowserWindows(pid))
            if (!IsWindowVisible(h) && PostMessage(h, 0x0010 /* WM_CLOSE */, IntPtr.Zero, IntPtr.Zero)) n++;
        return n;
    }

    private static List<IntPtr> BrowserWindows(int pid)
    {
        var list = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out var owner);
            if (owner == pid)
            {
                var cls = new StringBuilder(256);
                GetClassName(h, cls, cls.Capacity);
                if (cls.ToString().EndsWith("WidgetWin_1", StringComparison.Ordinal)) list.Add(h);
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }

    /// <summary>
    /// Чей exe открыл соединение с нашим портом: по таблице TCP Windows находим процесс на другом конце
    /// (у браузеров это сетевой процесс того же exe). Так MyBrowser узнаёт, где лежит браузер, — без вопросов.
    /// </summary>
    public static string? ExeOfConnection(int clientPort, int serverPort)
    {
        var size = 0;
        GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2 /* AF_INET */, 4 /* TCP_TABLE_OWNER_PID_CONNECTIONS */, 0);
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (GetExtendedTcpTable(buffer, ref size, false, 2, 4, 0) != 0) return null;
            var count = Marshal.ReadInt32(buffer);
            var rowSize = Marshal.SizeOf<TcpRow>();
            for (var i = 0; i < count; i++)
            {
                var row = Marshal.PtrToStructure<TcpRow>(buffer + 4 + i * rowSize);
                if (Port(row.LocalPort) != clientPort || Port(row.RemotePort) != serverPort) continue;
                using var p = Process.GetProcessById((int)row.OwningPid);
                return p.MainModule?.FileName;
            }
        }
        catch { /* не узнали — спросим в другой раз */ }
        finally { Marshal.FreeHGlobal(buffer); }
        return null;
    }

    private static int Port(uint raw) => (int)(((raw & 0xFF) << 8) | ((raw >> 8) & 0xFF));

    [StructLayout(LayoutKind.Sequential)]
    private struct TcpRow
    {
        public uint State, LocalAddr, LocalPort, RemoteAddr, RemotePort, OwningPid;
    }

    private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder name, int max);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
    [DllImport("iphlpapi.dll")] private static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int af, int tableClass, uint reserved);
}
