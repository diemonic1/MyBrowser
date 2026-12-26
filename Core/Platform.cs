using System.IO;

namespace MyBrowser;

// То немногое, что ядру нужно от программы, но зависит от интерфейса (WPF или WinUI).

/// <summary>Журнал ошибок — errors.log в папке данных.</summary>
public static class Journal
{
    /// <summary>Журнал ограничен: когда вырастает больше, остаётся последняя половина.</summary>
    private const long MaxBytes = 1_000_000;

    private static readonly object Lock = new();

    /// <summary>Куда писать вместо файла (у открытого профиля с паролем журнал — внутри зашифрованных данных); null — в errors.log.</summary>
    public static Action<string>? Sink { get; set; }

    /// <summary>
    /// Открыто инкогнито: из сообщений убираются адреса, пути и имена (<see cref="ErrorReports.Clean"/>), стек остаётся. Какая страница виновата,
    /// по ошибке не узнать, поэтому — из всех.
    /// </summary>
    internal static bool HideDetails { get; set; }

    private static string Text(Exception? ex)
    {
        if (!HideDetails || ex == null) return ex?.ToString() ?? "";
        var lines = new List<string>();
        for (var x = ex; x != null && lines.Count < 20; x = x.InnerException)
        {
            lines.Add(x.GetType().FullName + ": " + ErrorReports.Clean(x.Message));
            if (x.StackTrace is { } stack) lines.Add(stack);
        }
        return string.Join("\n", lines);
    }

    public static void Log(Exception? ex)
    {
        try
        {
            var text = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {Text(ex)}\n\n";
            if (Sink is { } sink) sink(text);
            else WriteFile(text);
        }
        catch { /* журнал не критичен */ }
    }

    /// <summary>Строка в общий журнал при любом <see cref="Sink"/>: о профиле с паролем — без путей, имён и адресов (<see cref="PrivateJournal"/>).</summary>
    internal static void LogGeneral(string text)
    {
        try { WriteFile($"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}\n\n"); }
        catch { /* журнал не критичен */ }
    }

    private static void WriteFile(string text)
    {
        // Пишут из разных потоков (фоновая запись, таймеры) — по очереди, иначе строки теряются.
        lock (Lock)
        {
            Directory.CreateDirectory(Store.Dir);
            var file = Path.Combine(Store.Dir, "errors.log");
            if (File.Exists(file) && new FileInfo(file).Length > MaxBytes)
            {
                var old = File.ReadAllText(file);
                File.WriteAllText(file, old[^(int)(MaxBytes / 2)..]);
            }
            File.AppendAllText(file, text);
        }
    }
}

/// <summary>Картинки интерфейса: у WPF и WinUI разные типы, поэтому ядро работает с ними через эти функции.</summary>
public static class Images
{
    /// <summary>Картинка интерфейса из data:-адреса (null — не картинка).</summary>
    public static Func<string?, object?>? FromDataUrl { get; set; }

    /// <summary>Уменьшает картинку до указанной стороны и отдаёт PNG.</summary>
    public static Func<byte[], int, byte[]?>? ShrinkToPng { get; set; }
}

/// <summary>
/// Таймер, который срабатывает в потоке интерфейса: запоминает поток, в котором его запустили
/// (SynchronizationContext есть и у WPF, и у WinUI). Повторяется, пока не остановят, — как DispatcherTimer.
/// </summary>
public sealed class UiTimer
{
    private Timer? _timer;
    private int _version;

    public TimeSpan Interval { get; set; }
    public bool IsEnabled { get; private set; }
    public event EventHandler? Tick;

    public void Start()
    {
        Stop();
        IsEnabled = true;
        var version = _version;
        var context = SynchronizationContext.Current;
        _timer = new Timer(_ =>
        {
            if (context != null) context.Post(_ => Fire(version), null);
            else Fire(version);
        }, null, Interval, Interval);
    }

    public void Stop()
    {
        _version++;
        IsEnabled = false;
        _timer?.Dispose();
        _timer = null;
    }

    /// <summary>Срабатывание, отправленное до остановки или перезапуска, не считается.</summary>
    private void Fire(int version)
    {
        if (IsEnabled && version == _version) Tick?.Invoke(this, EventArgs.Empty);
    }
}
