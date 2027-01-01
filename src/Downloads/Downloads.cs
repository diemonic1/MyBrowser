using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.UI.Dispatching;
using Microsoft.Web.WebView2.Core;

namespace MyBrowser.Next;

public enum DownloadState { InProgress, Paused, Completed, Failed, Cancelled }

/// <summary>A downloaded (or downloading) file in the profile's download manager. The downloads.json format is the same as in the WPF version.</summary>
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
            if (value == DownloadState.Completed) _exists = true; // just downloaded, the file is there
            Changed();
        }
    }

    private string? _error;
    public string? Error { get => _error; set { if (Set(ref _error, value)) Changed(); } }

    /// <summary>Downloaded but not yet clicked in the manager (while there are such, the manager button is visible).</summary>
    private bool _isNew;
    public bool IsNew { get => _isNew; set => Set(ref _isNew, value); }

    private double _speed;
    /// <summary>Speed, bytes per second (while downloading).</summary>
    [JsonIgnore] public double Speed { get => _speed; set { if (Set(ref _speed, value)) Changed(); } }

    [JsonIgnore] public CoreWebView2DownloadOperation? Operation { get; set; }
    /// <summary>Interrupts a download that goes without the engine (by an extension); null for page downloads.</summary>
    [JsonIgnore] internal Action? Stop { get; set; }
    /// <summary>"Download again" for a download without the engine: the address alone may not be enough (headers, file name).</summary>
    [JsonIgnore] internal Action? Restart { get; set; }
    /// <summary>Closes the hidden page that lives only for this download (<see cref="MediaDownloads"/>); called when the download is over.</summary>
    [JsonIgnore] internal Action? Release { get; set; }
    /// <summary>Only the engine can pause.</summary>
    [JsonIgnore] public bool CanPause => Operation != null;
    /// <summary>When the engine last reported something (<see cref="DownloadWatch"/>).</summary>
    [JsonIgnore] internal DateTime LastEvent { get; set; } = DateTime.UtcNow;
    /// <summary>The file is being looked at in the background.</summary>
    [JsonIgnore] internal bool IsLooking { get; set; }
    /// <summary>The program finishes the download itself: engine events no longer count.</summary>
    [JsonIgnore] internal bool IsTakenOver { get; set; }
    /// <summary>The list containing this download; null means removed from it.</summary>
    [JsonIgnore] internal DownloadList? List { get; set; }
    [JsonIgnore] public long LastBytes { get; set; }
    [JsonIgnore] public DateTime LastTick { get; set; }
    /// <summary>
    /// How much is actually downloaded: the engine reports it very often, while ReceivedBytes (and the screen) get the number
    /// once a second (Downloads.UpdateSpeed), otherwise the row and bar were redrawn on every packet.
    /// </summary>
    [JsonIgnore] public long PendingBytes { get; set; }

    /// <summary>Whether the file is on disk, remembered; checked in the background when the list opens (Downloads.CheckFiles).</summary>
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

    /// <summary>Status line under the file name.</summary>
    [JsonIgnore]
    public string StatusText => State switch
    {
        DownloadState.InProgress when TotalBytes > 0 && ReceivedBytes >= TotalBytes => L.T("downloads.finishing", ("total", Size(TotalBytes))),
        DownloadState.InProgress => (TotalBytes > 0 ? L.T("downloads.received_of", ("received", Size(ReceivedBytes)), ("total", Size(TotalBytes))) : Size(ReceivedBytes)) +
                                    (Speed > 0 ? " · " + L.T("units.per_second", ("size", Size((long)Speed))) : "") + Remaining(),
        DownloadState.Paused => TotalBytes > 0 ? L.T("downloads.paused_of", ("received", Size(ReceivedBytes)), ("total", Size(TotalBytes)))
            : L.T("downloads.paused", ("received", Size(ReceivedBytes))),
        DownloadState.Completed => FileExists ? $"{Size(TotalBytes > 0 ? TotalBytes : ReceivedBytes)} · {UrlUtil.HostOf(Url)}" : L.T("downloads.file_gone"),
        DownloadState.Cancelled => L.T("downloads.cancelled"),
        _ => L.T("downloads.error", ("reason", ErrorText)),
    };

    // l10n-keys: downloads.errors.*
    /// <summary>Error reason: <see cref="Error"/> holds a text key; in lists saved before translations appeared, the Russian text itself.</summary>
    private string ErrorText => Error == null ? L.T("downloads.errors.other") : Error.StartsWith("downloads.errors.", StringComparison.Ordinal) ? L.T(Error) : Error;

    private string Remaining()
    {
        if (Speed <= 0 || TotalBytes <= 0 || ReceivedBytes >= TotalBytes) return "";
        var s = (TotalBytes - ReceivedBytes) / Speed;
        return " · " + (s < 60 ? L.T("downloads.left_seconds", ("time", Math.Ceiling(s))) : s < 3600 ? L.T("downloads.left_minutes", ("time", Math.Ceiling(s / 60)))
            : L.T("downloads.left_hours", ("time", $"{s / 3600:0.#}")));
    }

    public static string Size(long bytes) => bytes switch
    {
        < 1024 => L.T("units.bytes", ("size", bytes)),
        < 1024 * 1024 => L.T("units.kilobytes", ("size", (bytes / 1024.0).ToString("0.#"))),
        < 1024L * 1024 * 1024 => L.T("units.megabytes", ("size", (bytes / 1024.0 / 1024).ToString("0.#"))),
        _ => L.T("units.gigabytes", ("size", (bytes / 1024.0 / 1024 / 1024).ToString("0.##"))),
    };

    /// <summary>Recompute derived properties (status line, progress).</summary>
    public void Changed()
    {
        Raise(nameof(StatusText));
        Raise(nameof(Progress));
        Raise(nameof(HasTotal));
        Raise(nameof(IsActive));
        Raise(nameof(FileExists));
    }
}

/// <summary>Downloads of one page owner (<see cref="TabContext"/>): stored in its files (downloads.json); without files, only in memory.</summary>
public sealed class DownloadList
{
    private const string FileName = "downloads.json";
    private const int Max = 300;

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    private ProfileFiles? _files;
    private readonly UiTimer _saveTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    /// <summary>Downloads, newest first.</summary>
    public ObservableCollection<DownloadRecord> Items { get; } = new();

    /// <summary>Whose downloads these are: "Download again" opens a page of this owner.</summary>
    internal TabContext? Owner { get; set; }

    /// <summary>Something changed: number of active downloads, new files, the list.</summary>
    public event Action? Changed;

    public DownloadList() => _saveTimer.Tick += (_, _) => Flush();

    /// <summary>Downloading or paused: the engine is still needed.</summary>
    public bool HasUnfinished => Items.Any(d => d.IsActive);
    public int ActiveCount => Items.Count(d => d.State == DownloadState.InProgress);
    public bool AnyNew => Items.Any(d => d.IsNew);

    /// <summary>Reads the list from profile files without changing the open one (can be in the background); null if absent or unreadable.</summary>
    internal static List<DownloadRecord>? Load(ProfileFiles files)
    {
        try { return files.ReadJson<List<DownloadRecord>>(FileName, Json); }
        catch (Exception ex) { Journal.Log(ex); return null; }
    }

    /// <summary>Opens the list from these files; previous downloads are cancelled. null closes.</summary>
    public void Reload(ProfileFiles? files) => Reload(files, files != null ? Load(files) : null);

    /// <param name="ready">Already read from <paramref name="files"/> (<see cref="Load"/>).</param>
    internal void Reload(ProfileFiles? files, List<DownloadRecord>? ready)
    {
        Flush();
        foreach (var d in Items.ToList())
        {
            try { d.Operation?.Cancel(); } catch { /* already */ }
            d.Stop?.Invoke();
            d.Release?.Invoke();
            Downloads.Forget(d);
            d.List = null; // the last events of a cancelled download are of no use to the next profile
        }
        _files = files;
        Items.Clear();
        foreach (var d in ready ?? [])
        {
            // Interrupted by closing the program: an error (can be fetched again with "Download again").
            if (d.IsActive) { d.State = DownloadState.Failed; d.Error = "downloads.errors.browser_closed"; }
            d.List = this;
            Items.Add(d);
        }
        RaiseChanged();
    }

    private void Touch()
    {
        if (_files != null) _saveTimer.Start(); // restart: we write 2 seconds after the last change
    }

    public void Flush()
    {
        _saveTimer.Stop();
        if (_files == null) return;
        try { _files.WriteText(FileName, JsonSerializer.Serialize(Items.ToList(), Json)); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    internal void RaiseChanged()
    {
        Changed?.Invoke();
        Touch();
    }

    internal void Add(DownloadRecord d)
    {
        d.List = this;
        Items.Insert(0, d);
        while (Items.Count > Max) Items.RemoveAt(Items.Count - 1);
        RaiseChanged();
    }

    internal void Remove(DownloadRecord d)
    {
        Items.Remove(d);
        RaiseChanged();
    }

    /// <summary>Checks in the background whether downloaded files are still there (when the download list opens).</summary>
    public void CheckFiles()
    {
        var done = Items.Where(d => d.State == DownloadState.Completed).Select(d => (Record: d, d.Path)).ToList();
        if (done.Count == 0) return;
        Task.Run(() =>
        {
            var result = done.Select(x => (x.Record, Exists: File.Exists(x.Path))).ToList();
            UiThread.Post(() => { foreach (var (d, exists) in result) d.SetExists(exists); });
        });
    }

    /// <summary>Clear the list: finished ones go, active ones stay; there are no new files anymore.</summary>
    public void Clear()
    {
        var active = Items.Where(d => d.IsActive).ToList();
        Items.Clear();
        foreach (var d in active) Items.Add(d);
        foreach (var d in Items) d.IsNew = false;
        RaiseChanged();
    }
}

/// <summary>
/// Download manager: all downloads from pages (tabs, apps). The engine's built-in download window is not shown; files
/// are saved to the folder from settings. The button and panel show the list of the open profile (<see cref="Open"/>).
/// </summary>
public static class Downloads
{
    private static DispatcherQueue _ui = null!;
    private static DispatcherQueueTimer _speedTimer = null!;

    /// <summary>Downloads in progress now, of all owners.</summary>
    private static readonly HashSet<DownloadRecord> Running = new();

    /// <summary>Downloads of the open profile.</summary>
    public static DownloadList Open { get; } = new();

    /// <inheritdoc cref="DownloadList.Items"/>
    public static ObservableCollection<DownloadRecord> Items => Open.Items;

    /// <summary>Something changed in the downloads of the open profile.</summary>
    public static event Action? Changed { add => Open.Changed += value; remove => Open.Changed -= value; }

    /// <summary>A download started (false) or ended, successfully or not (true): for a short message in the window.</summary>
    public static event Action<DownloadRecord, bool>? Notice;

    public static Func<UiSettings> Ui { get; set; } = () => new UiSettings();
    /// <summary>Download again: open the address in a background tab (it closes itself when the download starts) of the same owner.</summary>
    internal static Action<string, TabContext> Retry { get; set; } = (_, _) => { };
    /// <summary>The window that file pickers open from (set by the main window).</summary>
    public static nint Hwnd { get; set; }
    /// <summary>The open app popup (0: closed): it is above everything, so the save window opens from it, or it would end up underneath.</summary>
    public static Func<nint> OpenPopup { get; set; } = () => 0;

    public static void Init(DispatcherQueue ui)
    {
        _ui = ui;
        _speedTimer = ui.CreateTimer();
        _speedTimer.Interval = TimeSpan.FromSeconds(1);
        _speedTimer.IsRepeating = true;
        _speedTimer.Tick += (_, _) => UpdateSpeed();
    }

    public static int ActiveCount => Open.ActiveCount;
    public static bool AnyNew => Open.AnyNew;

    /// <summary>Download folder: from settings or the Windows "Downloads".</summary>
    public static string Folder()
    {
        var custom = Ui().DownloadFolder;
        if (!string.IsNullOrWhiteSpace(custom))
        {
            try { Directory.CreateDirectory(custom); return custom; }
            catch { /* unavailable: use the standard one */ }
        }
        return DefaultFolder();
    }

    /// <summary>The Windows "Downloads" folder.</summary>
    public static string DefaultFolder()
    {
        try
        {
            if (Windows.Storage.UserDataPaths.GetDefault().Downloads is { Length: > 0 } p) return p;
        }
        catch { /* below */ }
        return System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
    }

    /// <summary>A free name in the folder: "file.zip", "file (1).zip"…</summary>
    public static string UniquePath(string folder, string name)
    {
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        if (string.IsNullOrWhiteSpace(name)) name = "download";
        var path = System.IO.Path.Combine(folder, name);
        var stem = System.IO.Path.GetFileNameWithoutExtension(name);
        var ext = System.IO.Path.GetExtension(name);
        for (var i = 1; File.Exists(path) || Running.Any(d => d.IsActive && string.Equals(d.Path, path, StringComparison.OrdinalIgnoreCase)); i++)
            path = System.IO.Path.Combine(folder, $"{stem} ({i}){ext}");
        return path;
    }

    // ───────────────────────────── downloads from pages ─────────────────────────────

    /// <summary>
    /// Attaches a page: its downloads go to its owner's list. <paramref name="retryTab"/>: the page is open only for
    /// downloading again; <paramref name="closePage"/> closes it when the download has started.
    /// <paramref name="window"/> is the window where the page is now (0: not on screen): "Save as" opens from it.
    /// <paramref name="settled"/>: the download has started, or was given up (null).
    /// </summary>
    internal static void Attach(CoreWebView2 cw, TabContext context, Func<bool> retryTab, Action closePage, Func<nint>? window = null, Action<DownloadRecord?>? settled = null)
    {
        cw.DownloadStarting += async (_, e) =>
        {
            e.Handled = true; // the engine's own download window is not shown
            var deferral = e.GetDeferral();
            DownloadRecord? record = null;
            try
            {
                var op = e.DownloadOperation;
                var suggested = System.IO.Path.GetFileName(e.ResultFilePath);
                if (Ui().DownloadAsk)
                {
                    var picked = await PickPathAsync(suggested, window?.Invoke() ?? 0);
                    // While the destination was being chosen, the profile was closed: there is nowhere to record the download.
                    if (context.IsClosed) { e.Cancel = true; return; }
                    if (picked == null) { e.Cancel = true; if (retryTab()) closePage(); return; }
                    e.ResultFilePath = picked;
                }
                else e.ResultFilePath = UniquePath(Folder(), suggested);

                record = new DownloadRecord
                {
                    Url = op.Uri, Path = e.ResultFilePath, TotalBytes = Math.Max(0, (long)op.TotalBytesToReceive),
                    State = DownloadState.InProgress, Operation = op, LastTick = DateTime.UtcNow,
                };
                Track(record, op, context.IsIncognito);
                context.Downloads.Add(record);
                Notice?.Invoke(record, false);
                if (retryTab()) closePage();
            }
            catch (Exception ex) { Journal.Log(ex); }
            finally
            {
                deferral.Complete();
                settled?.Invoke(record);
            }
        };
    }

    /// <summary>
    /// "Ask where to save": the dialog opens in the download folder from settings, with "All files" (as in the WPF version).
    /// The path is chosen with the new Windows App SDK dialog; if it created an empty file itself, the file is removed, or the engine would save "file (1)".
    /// </summary>
    internal static async Task<string?> PickPathAsync(string suggested, nint owner = 0)
    {
        if (owner == 0) owner = OpenPopup();
        if (owner == 0) owner = Hwnd;
        var started = DateTime.Now;
        try
        {
            var ext = System.IO.Path.GetExtension(suggested);
            Microsoft.Windows.Storage.Pickers.FileSavePicker Make(bool allFiles)
            {
                var picker = new Microsoft.Windows.Storage.Pickers.FileSavePicker(Microsoft.UI.Win32Interop.GetWindowIdFromWindow(owner))
                {
                    SuggestedFileName = System.IO.Path.GetFileNameWithoutExtension(suggested),
                };
                try { if (Directory.Exists(Folder())) picker.SuggestedFolder = Folder(); } catch { /* old build without SuggestedFolder */ }
                if (ext.Length > 1) picker.FileTypeChoices.Add(L.T("downloads.file_type", ("extension", ext.TrimStart('.').ToUpperInvariant())), new List<string> { ext });
                if (allFiles || ext.Length <= 1) picker.FileTypeChoices.Add(L.T("downloads.all_files"), new List<string> { "*" });
                return picker;
            }
            Microsoft.Windows.Storage.Pickers.PickFileResult? result;
            try { result = await Make(allFiles: true).PickSaveFileAsync(); }
            catch (ArgumentException) when (ext.Length > 1) { result = await Make(allFiles: false).PickSaveFileAsync(); } // "*" not accepted
            var path = result?.Path;
            if (string.IsNullOrEmpty(path)) return null;
            try
            {
                var f = new FileInfo(path);
                if (f.Exists && f.Length == 0 && f.CreationTime >= started.AddSeconds(-2)) f.Delete();
            }
            catch (Exception ex) { Journal.Log(ex); }
            return path;
        }
        catch (Exception ex)
        {
            Journal.Log(ex);
            return null;
        }
    }

    /// <summary>A file from incognito stays on disk: the file and page addresses are removed from its "from the internet" mark (private mode has none anyway).</summary>
    private static async Task CleanMarkAsync(string path)
    {
        try
        {
            if (!await Task.Run(() => ZoneMark.RemoveAddresses(path))) Journal.Log(new IOException("Addresses were not removed from the mark of the downloaded file."));
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static void Track(DownloadRecord record, CoreWebView2DownloadOperation op, bool incognito)
    {
        op.BytesReceivedChanged += (_, _) =>
        {
            record.PendingBytes = (long)op.BytesReceived;
            record.LastEvent = DateTime.UtcNow;
            var t = (long)op.TotalBytesToReceive;
            if (t > 0 && t != record.TotalBytes) record.TotalBytes = t;
        };
        op.StateChanged += (_, _) =>
        {
            if (record.IsTakenOver || !record.IsActive) return;
            record.LastEvent = DateTime.UtcNow;
            try { record.ReceivedBytes = record.PendingBytes = (long)op.BytesReceived; } catch { /* the operation is no longer available */ }
            switch (op.State)
            {
                case CoreWebView2DownloadState.Completed:
                    record.Path = op.ResultFilePath;
                    record.TotalBytes = Math.Max(record.TotalBytes, (long)op.BytesReceived);
                    if (incognito) _ = CleanMarkAsync(record.Path);
                    End(record, DownloadState.Completed);
                    return;
                case CoreWebView2DownloadState.Interrupted:
                    if (op.CanResume && (record.State == DownloadState.Paused || op.InterruptReason is CoreWebView2DownloadInterruptReason.UserPaused or CoreWebView2DownloadInterruptReason.None))
                    {
                        record.State = DownloadState.Paused;
                        break;
                    }
                    End(record, op.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled ? DownloadState.Cancelled : DownloadState.Failed, Reason(op.InterruptReason));
                    return;
                default:
                    if (record.State != DownloadState.Paused) record.State = DownloadState.InProgress;
                    break;
            }
            record.Speed = 0;
            record.List?.RaiseChanged();
        };
        Running.Add(record);
        _speedTimer.Start();
    }

    /// <summary>A download that goes without the engine started: it is in the list at once, not only when it has finished.</summary>
    internal static void Begin(DownloadList list, DownloadRecord record)
    {
        record.State = DownloadState.InProgress;
        record.LastTick = DateTime.UtcNow;
        Running.Add(record);
        _speedTimer.Start();
        list.Add(record);
        Notice?.Invoke(record, false);
    }

    /// <summary>The download is over, one way or another; a second call does nothing.</summary>
    internal static void End(DownloadRecord record, DownloadState state, string? error = null)
    {
        if (!record.IsActive) return;
        if (state == DownloadState.Completed)
        {
            record.TotalBytes = Math.Max(record.TotalBytes, record.PendingBytes);
            record.ReceivedBytes = record.PendingBytes = record.TotalBytes;
            record.IsNew = true;
        }
        record.Error = error;
        record.FinishedUtc = DateTime.UtcNow;
        record.Operation = null;
        record.Stop = null;
        record.Release?.Invoke();
        record.Release = null;
        record.Speed = 0;
        record.State = state;
        Running.Remove(record);
        record.List?.RaiseChanged();
        if (state != DownloadState.Cancelled) Notice?.Invoke(record, true);
    }

    /// <summary>The engine is silent about this download: the file itself tells how it goes (<see cref="DownloadWatch"/>).</summary>
    private static async Task LookAsync(DownloadRecord d, TimeSpan silent)
    {
        d.IsLooking = true;
        try
        {
            var (path, total) = (d.Path, d.TotalBytes);
            var (verdict, size) = await Task.Run(() => DownloadWatch.Look(path, total, silent));
            if (d.State != DownloadState.InProgress || d.IsTakenOver) return;
            if (size > d.PendingBytes) d.PendingBytes = size;
            if (verdict == DownloadWatch.Verdict.Done)
            {
                if (d.List?.Owner is { IsIncognito: true }) _ = CleanMarkAsync(path);
                End(d, DownloadState.Completed);
            }
            else if (verdict == DownloadWatch.Verdict.Stuck) await TakeOverAsync(d);
        }
        catch (Exception ex) { Journal.Log(ex); }
        finally { d.IsLooking = false; }
    }

    /// <summary>
    /// The file is whole but the engine never finishes with it. It still considers the file unfinished and deletes it on cancelling or exit,
    /// so the file steps aside, the engine's download is cancelled and the file returns.
    /// </summary>
    private static async Task TakeOverAsync(DownloadRecord d)
    {
        var (path, aside) = (d.Path, d.Path + ".ready");
        d.IsTakenOver = true;
        try { await Task.Run(() => { ZoneMark.Put(path); File.Move(path, aside); }); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { d.IsTakenOver = false; return; } // busy: next time
        try { d.Operation?.Cancel(); } catch { /* its page is closed */ }
        await Task.Delay(1500); // the engine deletes by name, in the background
        try
        {
            if (!d.IsActive) { await Task.Run(() => File.Delete(aside)); return; } // cancelled meanwhile
            if (File.Exists(path)) d.Path = UniquePath(System.IO.Path.GetDirectoryName(path)!, System.IO.Path.GetFileName(path));
            var target = d.Path;
            await Task.Run(() => File.Move(aside, target));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Journal.Log(ex); d.Path = aside; }
        End(d, DownloadState.Completed);
    }

    /// <summary>The profile was closed: events from this download may never come.</summary>
    internal static void Forget(DownloadRecord d) => Running.Remove(d);

    private static void UpdateSpeed()
    {
        var now = DateTime.UtcNow;
        var any = false;
        foreach (var d in Running)
        {
            if (d.State != DownloadState.InProgress) continue;
            any = true;
            if (d.Operation != null && !d.IsLooking && !d.IsTakenOver && now - d.LastEvent is var silent && silent >= DownloadWatch.Silence) _ = LookAsync(d, silent);
            if (d.PendingBytes > d.ReceivedBytes) d.ReceivedBytes = d.PendingBytes;
            var dt = (now - d.LastTick).TotalSeconds;
            if (dt <= 0) continue;
            var instant = Math.Max(0, (d.ReceivedBytes - d.LastBytes) / dt);
            d.Speed = d.Speed <= 0 ? instant : d.Speed * 0.6 + instant * 0.4; // smoothing, so the numbers do not jump
            d.LastBytes = d.ReceivedBytes;
            d.LastTick = now;
        }
        if (!any) _speedTimer.Stop();
    }

    private static string Reason(CoreWebView2DownloadInterruptReason r) => r switch
    {
        CoreWebView2DownloadInterruptReason.FileAccessDenied => "downloads.errors.access_denied",
        CoreWebView2DownloadInterruptReason.FileNoSpace => "downloads.errors.no_space",
        CoreWebView2DownloadInterruptReason.FileNameTooLong => "downloads.errors.name_too_long",
        CoreWebView2DownloadInterruptReason.FileTooLarge => "downloads.errors.too_large",
        CoreWebView2DownloadInterruptReason.FileMalicious or CoreWebView2DownloadInterruptReason.FileBlockedByPolicy
            or CoreWebView2DownloadInterruptReason.FileSecurityCheckFailed => "downloads.errors.blocked",
        CoreWebView2DownloadInterruptReason.NetworkFailed or CoreWebView2DownloadInterruptReason.NetworkDisconnected => "downloads.errors.network",
        CoreWebView2DownloadInterruptReason.NetworkTimeout => "downloads.errors.timeout",
        CoreWebView2DownloadInterruptReason.ServerUnauthorized or CoreWebView2DownloadInterruptReason.ServerForbidden => "downloads.errors.forbidden",
        CoreWebView2DownloadInterruptReason.ServerBadContent or CoreWebView2DownloadInterruptReason.ServerFailed => "downloads.errors.server",
        CoreWebView2DownloadInterruptReason.UserCanceled => "downloads.errors.cancelled",
        CoreWebView2DownloadInterruptReason.UserPaused => "downloads.errors.paused",
        CoreWebView2DownloadInterruptReason.DownloadProcessCrashed or CoreWebView2DownloadInterruptReason.UserShutdown => "downloads.errors.browser_closed",
        _ => "downloads.errors.other",
    };

    /// <summary>A file downloaded not from a page (by an extension) goes into the list too.</summary>
    public static void AddFinished(DownloadList list, string url, string path)
    {
        long size = 0;
        try { size = new System.IO.FileInfo(path).Length; } catch { /* none */ }
        list.Add(new DownloadRecord
        {
            Url = url, Path = path, TotalBytes = size, ReceivedBytes = size, State = DownloadState.Completed,
            FinishedUtc = DateTime.UtcNow, IsNew = true,
        });
    }

    // ───────────────────────────── actions ─────────────────────────────

    /// <summary>Open the downloaded file (and it is no longer new).</summary>
    public static void OpenFile(DownloadRecord d)
    {
        MarkSeen(d);
        if (!File.Exists(d.Path)) { ShowInFolder(d); return; }
        try { Process.Start(new ProcessStartInfo(d.Path) { UseShellExecute = true }); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    public static void ShowInFolder(DownloadRecord d)
    {
        MarkSeen(d);
        try
        {
            if (File.Exists(d.Path)) Process.Start("explorer.exe", "/select,\"" + d.Path + "\"");
            else OpenFolder();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    public static void OpenFolder()
    {
        try { Process.Start("explorer.exe", "\"" + Folder() + "\""); }
        catch (Exception ex) { Journal.Log(ex); }
    }

    public static void MarkSeen(DownloadRecord d)
    {
        if (!d.IsNew) return;
        d.IsNew = false;
        d.List?.RaiseChanged();
    }

    public static void Pause(DownloadRecord d)
    {
        if (d.Operation == null) return;
        try { d.Operation.Pause(); d.State = DownloadState.Paused; d.Speed = 0; d.List?.RaiseChanged(); } catch { /* already */ }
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
                d.LastTick = d.LastEvent = DateTime.UtcNow;
                Running.Add(d);
                _speedTimer.Start();
                d.List?.RaiseChanged();
                return;
            }
            catch { /* below */ }
        }
        Again(d);
    }

    public static void Cancel(DownloadRecord d)
    {
        if (d.Stop is { } stop) { stop(); return; }
        try { d.Operation?.Cancel(); }
        catch { End(d, DownloadState.Cancelled); return; } // its page is closed: the engine takes no commands and sends no answer
        _ = EndSilentAsync(d);
    }

    /// <summary>The engine did not answer the cancel: the row must not hang forever.</summary>
    private static async Task EndSilentAsync(DownloadRecord d)
    {
        await Task.Delay(2000);
        End(d, DownloadState.Cancelled);
    }

    /// <summary>Download again (the row leaves the list, a new one will come).</summary>
    public static void Again(DownloadRecord d)
    {
        var owner = d.List?.Owner;
        Remove(d);
        if (d.Restart is { } restart && owner is { IsClosed: false }) { restart(); return; }
        if (owner != null && Uri.TryCreate(d.Url, UriKind.Absolute, out var u) && u.Scheme is "http" or "https") Retry(d.Url, owner);
    }

    public static void Remove(DownloadRecord d)
    {
        if (d.IsActive) Cancel(d);
        d.List?.Remove(d);
        d.List = null;
    }

    /// <inheritdoc cref="DownloadList.Clear"/>
    public static void Clear() => Open.Clear();
}
