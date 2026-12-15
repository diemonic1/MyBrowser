using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser;

public enum DownloadState { InProgress, Paused, Completed, Failed, Cancelled }

/// <summary>Скачанный (или скачиваемый) файл в менеджере загрузок профиля.</summary>
public sealed class DownloadRecord : Notify
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Url { get; set; } = "";
    public string Path { get; set; } = "";
    public DateTime StartedUtc { get; set; } = DateTime.UtcNow;
    public DateTime? FinishedUtc { get; set; }

    private long _total, _received;
    public long TotalBytes { get => _total; set { if (Set(ref _total, value)) Changed(); } }
    public long ReceivedBytes { get => _received; set { if (Set(ref _received, value)) Changed(); } }

    private DownloadState _state;
    public DownloadState State
    {
        get => _state;
        set
        {
            if (!Set(ref _state, value)) return;
            if (value == DownloadState.Completed) _exists = true; // только что скачан — файл на месте
            Changed();
        }
    }

    private string? _error;
    public string? Error { get => _error; set { if (Set(ref _error, value)) Changed(); } }

    /// <summary>Скачан, а по нему ещё не щёлкали в менеджере (пока есть такие — кнопка менеджера видна).</summary>
    private bool _isNew;
    public bool IsNew { get => _isNew; set => Set(ref _isNew, value); }

    private double _speed;
    /// <summary>Скорость, байт в секунду (пока качается).</summary>
    [JsonIgnore] public double Speed { get => _speed; set { if (Set(ref _speed, value)) Changed(); } }

    [JsonIgnore] public CoreWebView2DownloadOperation? Operation { get; set; }
    [JsonIgnore] public long LastBytes { get; set; }
    [JsonIgnore] public DateTime LastTick { get; set; }
    /// <summary>
    /// Сколько скачано на самом деле: движок сообщает об этом очень часто, а в ReceivedBytes (и на экран) число
    /// попадает раз в секунду (Downloads.UpdateSpeed) — иначе строка и полоска перерисовывались на каждый пакет.
    /// </summary>
    [JsonIgnore] public long PendingBytes { get; set; }

    /// <summary>
    /// Есть ли файл на диске — запомненное (не спрашивать диск на каждую перерисовку строки). Проверяется в фоне,
    /// когда открывают список загрузок (Downloads.CheckFiles); пока не проверено — считаем, что есть.
    /// </summary>
    private bool? _exists;

    public void SetExists(bool exists)
    {
        if (_exists == exists) return;
        _exists = exists;
        Changed();
    }

    [JsonIgnore] public string FileName => System.IO.Path.GetFileName(Path);
    [JsonIgnore] public bool IsActive => State is DownloadState.InProgress or DownloadState.Paused;
    [JsonIgnore] public bool FileExists => State == DownloadState.Completed && (_exists ?? true);
    [JsonIgnore] public double Progress => TotalBytes > 0 ? Math.Clamp((double)ReceivedBytes / TotalBytes, 0, 1) : 0;
    [JsonIgnore] public bool HasTotal => TotalBytes > 0;

    /// <summary>Строка состояния под именем файла.</summary>
    [JsonIgnore]
    public string StatusText => State switch
    {
        DownloadState.InProgress => (TotalBytes > 0 ? $"{Size(ReceivedBytes)} из {Size(TotalBytes)}" : Size(ReceivedBytes)) +
                                    (Speed > 0 ? $" · {Size((long)Speed)}/с" : "") + Remaining(),
        DownloadState.Paused => $"Пауза · {Size(ReceivedBytes)}" + (TotalBytes > 0 ? $" из {Size(TotalBytes)}" : ""),
        DownloadState.Completed => FileExists ? $"{Size(TotalBytes > 0 ? TotalBytes : ReceivedBytes)} · {UrlUtil.HostOf(Url)}" : "Файл удалён или перемещён",
        DownloadState.Cancelled => "Отменено",
        _ => "Ошибка: " + (Error ?? "не удалось скачать"),
    };

    private string Remaining()
    {
        if (Speed <= 0 || TotalBytes <= 0 || ReceivedBytes >= TotalBytes) return "";
        var s = (TotalBytes - ReceivedBytes) / Speed;
        return " · осталось " + (s < 60 ? $"{Math.Ceiling(s)} с" : s < 3600 ? $"{Math.Ceiling(s / 60)} мин" : $"{s / 3600:0.#} ч");
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => bytes + " Б",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#") + " КБ",
        < 1024L * 1024 * 1024 => (bytes / 1024.0 / 1024).ToString("0.#") + " МБ",
        _ => (bytes / 1024.0 / 1024 / 1024).ToString("0.##") + " ГБ",
    };

    /// <summary>Пересчитать производные свойства (строку состояния, прогресс).</summary>
    public void Changed()
    {
        Raise(nameof(StatusText));
        Raise(nameof(Progress));
        Raise(nameof(HasTotal));
        Raise(nameof(IsActive));
        Raise(nameof(FileExists));
    }
}

/// <summary>
/// Менеджер загрузок: все скачивания со страниц профиля (вкладки, приложения) и расширений. Встроенное окно загрузок
/// движка не показывается — файлы сохраняются в папку из настроек, список — в файлах профиля (downloads.json).
/// </summary>
public static class Downloads
{
    private const string FileName = "downloads.json";
    private const int Max = 300;

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private static ProfileFiles? _files;
    private static readonly DispatcherTimer SaveTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private static readonly DispatcherTimer SpeedTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>Загрузки, новые — первыми.</summary>
    public static ObservableCollection<DownloadRecord> Items { get; } = new();

    /// <summary>Что-то поменялось: число идущих загрузок, новые файлы, список.</summary>
    public static event Action? Changed;

    /// <summary>Загрузка началась (false) или закончилась — успешно или нет (true): для короткого сообщения в окне.</summary>
    public static event Action<DownloadRecord, bool>? Notice;

    public static Func<UiSettings> Ui { get; set; } = () => new UiSettings();
    /// <summary>Скачать снова: открыть адрес в фоновой вкладке (она закроется сама, когда начнётся загрузка).</summary>
    public static Action<string> Retry { get; set; } = _ => { };

    static Downloads()
    {
        SaveTimer.Tick += (_, _) => Flush();
        SpeedTimer.Tick += (_, _) => UpdateSpeed();
    }

    public static int ActiveCount => Items.Count(d => d.State == DownloadState.InProgress);
    public static bool AnyNew => Items.Any(d => d.IsNew);

    /// <summary>Папка для загрузок: из настроек или «Загрузки» Windows.</summary>
    public static string Folder()
    {
        var custom = Ui().DownloadFolder;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            try { Directory.CreateDirectory(custom); return custom; }
            catch { /* недоступна — в стандартную */ }
        }
        return DefaultFolder();
    }

    /// <summary>Папка «Загрузки» Windows.</summary>
    public static string DefaultFolder()
    {
        try
        {
            if (Native.KnownFolder(new Guid("374DE290-123F-4565-9164-39C4925E467B")) is { } p) return p;
        }
        catch { /* ниже */ }
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>Свободное имя в папке: «файл.zip», «файл (1).zip»…</summary>
    public static string UniquePath(string folder, string name)
    {
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (string.IsNullOrWhiteSpace(name)) name = "download";
        var path = System.IO.Path.Combine(folder, name);
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var ext = System.IO.Path.GetExtension(name);
        for (var i = 1; File.Exists(path) || Items.Any(d => d.IsActive && string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)); i++)
            path = System.IO.Path.Combine(folder, $"{stem} ({i}){ext}");
        return path;
    }

    // ───────────────────────────── хранение ─────────────────────────────

    public static void Reload(ProfileFiles? files)
    {
        Flush();
        foreach (var d in Items.Where(d => d.Operation != null)) try { d.Operation!.Cancel(); } catch { /* уже */ }
        _files = files;
        Items.Clear();
        try
        {
            if (files?.ReadJson<List<DownloadRecord>>(FileName, Json) is { } list)
                foreach (var d in list)
                {
                    // Прерванные закрытием программы — ошибка (докачать можно кнопкой «Повторить»).
                    if (d.IsActive) { d.State = DownloadState.Failed; d.Error = "прервано закрытием браузера"; }
                    Items.Add(d);
                }
        }
        catch (Exception ex) { App.Log(ex); }
        RaiseChanged();
    }

    /// <summary>Проверяет в фоне, на месте ли скачанные файлы (при открытии списка загрузок).</summary>
    public static void CheckFiles()
    {
        var done = Items.Where(d => d.State == DownloadState.Completed).Select(d => (Record: d, d.Path)).ToList();
        if (done.Count == 0) return;
        var dispatcher = Dispatcher.CurrentDispatcher;
        Task.Run(() =>
        {
            var result = done.Select(x => (x.Record, Exists: File.Exists(x.Path))).ToList();
            dispatcher.BeginInvoke(() => { foreach (var (d, exists) in result) d.SetExists(exists); }, DispatcherPriority.Background);
        });
    }

    public static void Touch()
    {
        SaveTimer.Stop();
        SaveTimer.Start();
    }

    public static void Flush()
    {
        SaveTimer.Stop();
        if (_files == null) return;
        try { _files.WriteText(FileName, JsonSerializer.Serialize(Items.ToList(), Json)); }
        catch (Exception ex) { App.Log(ex); }
    }

    private static void RaiseChanged()
    {
        Changed?.Invoke();
        Touch();
    }

    // ───────────────────────────── загрузки со страниц ─────────────────────────────

    /// <summary>
    /// Подключает страницу: её загрузки идут в менеджер. <paramref name="retryTab"/> — страница открыта только ради
    /// повторной загрузки; <paramref name="closePage"/> закрывает её, когда загрузка началась.
    /// </summary>
    public static void Attach(CoreWebView2 cw, Func<bool> retryTab, Action closePage)
    {
        cw.DownloadStarting += (_, e) =>
        {
            e.Handled = true; // своё окно загрузок у движка не показываем
            var op = e.DownloadOperation;
            var suggested = System.IO.Path.GetFileName(e.ResultFilePath);
            if (Ui().DownloadAsk)
            {
                var dialog = new Microsoft.Win32.SaveFileDialog { FileName = suggested, InitialDirectory = Folder(), Title = "Сохранить файл" };
                if (dialog.ShowDialog() != true) { e.Cancel = true; if (retryTab()) closePage(); return; }
                e.ResultFilePath = dialog.FileName;
            }
            else e.ResultFilePath = UniquePath(Folder(), suggested);

            var record = new DownloadRecord
            {
                Url = op.Uri, Path = e.ResultFilePath, TotalBytes = (long)(op.TotalBytesToReceive ?? 0),
                State = DownloadState.InProgress, Operation = op, LastTick = DateTime.UtcNow,
            };
            Track(record, op);
            Items.Insert(0, record);
            while (Items.Count > Max) Items.RemoveAt(Items.Count - 1);
            RaiseChanged();
            Notice?.Invoke(record, false);
            if (retryTab()) closePage();
        };
    }

    private static void Track(DownloadRecord record, CoreWebView2DownloadOperation op)
    {
        op.BytesReceivedChanged += (_, _) =>
        {
            record.PendingBytes = op.BytesReceived;
            if (op.TotalBytesToReceive is { } t && (long)t != record.TotalBytes) record.TotalBytes = (long)t;
        };
        op.StateChanged += (_, _) =>
        {
            try { record.ReceivedBytes = record.PendingBytes = op.BytesReceived; } catch { /* операция уже недоступна */ }
            switch (op.State)
            {
                case CoreWebView2DownloadState.Completed:
                    record.Path = op.ResultFilePath;
                    record.ReceivedBytes = op.BytesReceived;
                    record.TotalBytes = Math.Max(record.TotalBytes, op.BytesReceived);
                    record.State = DownloadState.Completed;
                    record.FinishedUtc = DateTime.UtcNow;
                    record.IsNew = true;
                    record.Operation = null;
                    Notice?.Invoke(record, true);
                    break;
                case CoreWebView2DownloadState.Interrupted:
                    if (op.CanResume && (record.State == DownloadState.Paused || op.InterruptReason is CoreWebView2DownloadInterruptReason.UserPaused or CoreWebView2DownloadInterruptReason.None))
                    {
                        record.State = DownloadState.Paused;
                        break;
                    }
                    record.State = op.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled ? DownloadState.Cancelled : DownloadState.Failed;
                    record.Error = Reason(op.InterruptReason);
                    record.FinishedUtc = DateTime.UtcNow;
                    record.Operation = null;
                    if (record.State == DownloadState.Failed) Notice?.Invoke(record, true);
                    break;
                default:
                    if (record.State != DownloadState.Paused) record.State = DownloadState.InProgress;
                    break;
            }
            record.Speed = 0;
            RaiseChanged();
        };
        SpeedTimer.Start();
    }

    private static void UpdateSpeed()
    {
        var now = DateTime.UtcNow;
        var any = false;
        foreach (var d in Items)
        {
            if (d.State != DownloadState.InProgress) continue;
            any = true;
            if (d.PendingBytes > d.ReceivedBytes) d.ReceivedBytes = d.PendingBytes;
            var dt = (now - d.LastTick).TotalSeconds;
            if (dt <= 0) continue;
            var instant = Math.Max(0, (d.ReceivedBytes - d.LastBytes) / dt);
            d.Speed = d.Speed <= 0 ? instant : d.Speed * 0.6 + instant * 0.4; // сглаживание, чтобы цифры не прыгали
            d.LastBytes = d.ReceivedBytes;
            d.LastTick = now;
        }
        if (!any) SpeedTimer.Stop();
    }

    private static string Reason(CoreWebView2DownloadInterruptReason r) => r switch
    {
        CoreWebView2DownloadInterruptReason.FileAccessDenied => "нет доступа к папке",
        CoreWebView2DownloadInterruptReason.FileNoSpace => "на диске нет места",
        CoreWebView2DownloadInterruptReason.FileNameTooLong => "слишком длинное имя файла",
        CoreWebView2DownloadInterruptReason.FileTooLarge => "файл слишком большой",
        CoreWebView2DownloadInterruptReason.FileMalicious or CoreWebView2DownloadInterruptReason.FileBlockedByPolicy
            or CoreWebView2DownloadInterruptReason.FileSecurityCheckFailed => "файл заблокирован проверкой безопасности",
        CoreWebView2DownloadInterruptReason.NetworkFailed or CoreWebView2DownloadInterruptReason.NetworkDisconnected => "сеть недоступна",
        CoreWebView2DownloadInterruptReason.NetworkTimeout => "сервер не отвечает",
        CoreWebView2DownloadInterruptReason.ServerUnauthorized or CoreWebView2DownloadInterruptReason.ServerForbidden => "сервер не разрешил скачать",
        CoreWebView2DownloadInterruptReason.ServerBadContent or CoreWebView2DownloadInterruptReason.ServerFailed => "ошибка сервера",
        CoreWebView2DownloadInterruptReason.UserCanceled => "отменено",
        CoreWebView2DownloadInterruptReason.UserPaused => "пауза",
        CoreWebView2DownloadInterruptReason.DownloadProcessCrashed or CoreWebView2DownloadInterruptReason.UserShutdown => "прервано закрытием браузера",
        _ => "не удалось скачать",
    };

    /// <summary>Файл скачан не со страницы (расширением) — тоже в список.</summary>
    public static void AddFinished(string url, string path)
    {
        long size = 0;
        try { size = new FileInfo(path).Length; } catch { /* нет */ }
        Items.Insert(0, new DownloadRecord
        {
            Url = url, Path = path, TotalBytes = size, ReceivedBytes = size, State = DownloadState.Completed,
            FinishedUtc = DateTime.UtcNow, IsNew = true,
        });
        RaiseChanged();
    }

    // ───────────────────────────── действия ─────────────────────────────

    /// <summary>Открыть скачанный файл (и он больше не новый).</summary>
    public static void Open(DownloadRecord d)
    {
        MarkSeen(d);
        if (!File.Exists(d.Path)) { ShowInFolder(d); return; }
        try { Process.Start(new ProcessStartInfo(d.Path) { UseShellExecute = true }); }
        catch (Exception ex) { App.Log(ex); }
    }

    public static void ShowInFolder(DownloadRecord d)
    {
        MarkSeen(d);
        try
        {
            if (File.Exists(d.Path)) Process.Start("explorer.exe", "/select,\"" + d.Path + "\"");
            else OpenFolder();
        }
        catch (Exception ex) { App.Log(ex); }
    }

    public static void OpenFolder()
    {
        try { Process.Start("explorer.exe", "\"" + Folder() + "\""); }
        catch (Exception ex) { App.Log(ex); }
    }

    public static void MarkSeen(DownloadRecord d)
    {
        if (!d.IsNew) return;
        d.IsNew = false;
        RaiseChanged();
    }

    public static void Pause(DownloadRecord d)
    {
        if (d.Operation == null) return;
        try { d.Operation.Pause(); d.State = DownloadState.Paused; d.Speed = 0; RaiseChanged(); } catch { /* уже */ }
    }

    public static void Resume(DownloadRecord d)
    {
        if (d.Operation is { CanResume: true } op)
        {
            try
            {
                op.Resume();
                d.State = DownloadState.InProgress;
                d.LastBytes = d.ReceivedBytes;
                d.LastTick = DateTime.UtcNow;
                SpeedTimer.Start();
                RaiseChanged();
                return;
            }
            catch { /* ниже */ }
        }
        Again(d);
    }

    public static void Cancel(DownloadRecord d) { try { d.Operation?.Cancel(); } catch { /* уже */ } }

    /// <summary>Скачать заново (строка уходит из списка — придёт новая).</summary>
    public static void Again(DownloadRecord d)
    {
        if (d.IsActive) Cancel(d);
        Items.Remove(d);
        RaiseChanged();
        if (Uri.TryCreate(d.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") Retry(d.Url);
    }

    public static void Remove(DownloadRecord d)
    {
        if (d.IsActive) Cancel(d);
        Items.Remove(d);
        RaiseChanged();
    }

    /// <summary>Очистить список: уходят законченные, идущие остаются; новых файлов больше нет.</summary>
    public static void Clear()
    {
        // Одним сбросом списка, а не по строке: каждое удаление перерисовывало список загрузок.
        var active = Items.Where(d => d.IsActive).ToList();
        Items.Clear();
        foreach (var d in active) Items.Add(d);
        foreach (var d in Items) d.IsNew = false;
        RaiseChanged();
    }
}
