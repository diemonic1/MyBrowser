using System.Collections.ObjectModel;
using System.IO;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// Site notifications (like Notifier of the WPF version): notification windows (ToastWindow) stacked at the bottom right corner of the primary
/// monitor, sound, and a history of the last 10 (the bell button on the sidebar). In "do not disturb" mode windows and sound
/// are not shown, but notifications go to the history. The history can be turned off (<see cref="UiSettings.NotifyHistory"/>).
/// </summary>
public sealed class Notifier
{
    public const int HistorySize = 10;
    /// <summary>
    /// How long to stay silent after a page loads: sites (Telegram, mail…) send notifications on opening about messages
    /// accumulated before launch; we do not notify about them, they show on the unread badge.
    /// </summary>
    public static readonly TimeSpan StartupQuiet = TimeSpan.FromSeconds(20);
    private const int MaxOnScreen = 4;
    /// <summary>During screen sharing a notification (without details) is shown at most once per this period.</summary>
    private static readonly TimeSpan SharingInterval = TimeSpan.FromMinutes(3);

    private readonly Func<UiSettings> _settings;
    private readonly Func<bool> _dnd;
    private readonly Action<DateTime?> _setDnd;
    private readonly List<ToastWindow> _toasts = new();
    private DateTime _lastHiddenUtc = DateTime.MinValue;
    private byte[]? _sound;
    private nint _playing; // memory winmm is playing now (do not free while it sounds)

    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern bool PlaySound(nint sound, nint module, uint flags);

    public ObservableCollection<NotificationRecord> History { get; } = new();

    /// <summary>The history changed (it needs saving).</summary>
    public event Action? HistoryChanged;

    public Notifier(Func<UiSettings> settings, Func<bool> dnd, Action<DateTime?> setDnd)
    {
        _settings = settings;
        _dnd = dnd;
        _setDnd = setDnd;
    }

    public void LoadHistory(IEnumerable<NotificationRecord> items)
    {
        History.Clear();
        foreach (var r in items.Take(HistorySize)) History.Add(r);
    }

    public void ClearHistory()
    {
        History.Clear();
        HistoryChanged?.Invoke();
    }

    /// <summary>New notification: into the history, and unless "do not disturb", on screen with sound.</summary>
    public void Show(NotificationRecord record, ImageSource? appIcon, Action onClick)
    {
        if (_settings().NotifyHistory)
        {
            record.AppIcon = appIcon;
            if (record.Key != null && History.FirstOrDefault(r => r.Key == record.Key) is { } previous) History.Remove(previous);
            History.Insert(0, record);
            while (History.Count > HistorySize) History.RemoveAt(History.Count - 1);
            HistoryChanged?.Invoke();
        }
        ShowToast(record, appIcon, onClick);
    }

    /// <summary>Notification window only (with sound), without a history entry.</summary>
    public void ShowToast(NotificationRecord record, ImageSource? appIcon, Action onClick)
    {
        if (_dnd()) return;
        var s = _settings();
        // Screen sharing or casting is on: the window shows only the service name, no text, sender or avatar
        // (viewers must not see them), and at most once in 3 minutes. The full notification is in the history.
        var hidden = s.QuietWhileSharing && ScreenShare.IsActive();
        if (hidden)
        {
            if (DateTime.UtcNow - _lastHiddenUtc < SharingInterval) return;
            _lastHiddenUtc = DateTime.UtcNow;
        }
        else _lastHiddenUtc = DateTime.MinValue; // sharing ended, the limit is lifted
        PlaySound(s.NotifyVolume);

        var m = Native.Monitors().FirstOrDefault(x => x.IsPrimary);
        if (m == null) return;
        var life = TimeSpan.FromSeconds(Math.Clamp(s.NotifySeconds, 1, 10));
        var toast = hidden
            ? new ToastWindow(record.App, appIcon, record.App, L.T("notifications.fallback_title"), null, life)
            : new ToastWindow(record.App, appIcon, record.Title, record.Body, record.AvatarImage as ImageSource, life);
        toast.Clicked += onClick;
        toast.DndChosen += until => _setDnd(until);
        toast.Gone += t =>
        {
            _toasts.Remove(t);
            Restack();
        };

        // Excess old notifications leave so the stack does not grow forever.
        var alive = _toasts.Where(t => !t.IsClosing).ToList();
        for (var i = 0; i <= alive.Count - MaxOnScreen; i++) alive[i].Dismiss();
        _toasts.Add(toast);
        toast.ShowAt(m, NextBottom(m, toast));
    }

    /// <summary>Test notification (from the settings).</summary>
    public void Test() => Show(new NotificationRecord
    {
        App = "MyBrowser",
        Title = L.T("notifications.test_title"),
        Body = L.T("notifications.test_text"),
        TimeUtc = DateTime.UtcNow,
    }, AppIcon(), () => { });

    /// <summary>Program icon for the test notification (as in the WPF version); no file, no icon.</summary>
    private static Microsoft.UI.Xaml.Media.ImageSource? AppIcon()
    {
        var file = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico");
        try { return File.Exists(file) ? new Microsoft.UI.Xaml.Media.Imaging.BitmapImage(new Uri(file)) : null; }
        catch (Exception ex) { Journal.Log(ex); return null; }
    }

    private int NextBottom(Native.Monitor m, ToastWindow except)
    {
        var bottom = m.Work.Bottom;
        foreach (var t in _toasts)
            if (t != except && t.PixelHeight > 0) bottom -= t.PixelHeight;
        return bottom;
    }

    private void Restack()
    {
        var m = Native.Monitors().FirstOrDefault(x => x.IsPrimary);
        if (m == null) return;
        var bottom = m.Work.Bottom;
        foreach (var t in _toasts)
        {
            if (t.PixelHeight == 0) continue;
            t.MoveTo(bottom);
            bottom -= t.PixelHeight;
        }
    }

    /// <summary>Notification sound: WAV from the Assets folder next to the program, volume applied by recomputing the samples.</summary>
    public void PlaySound(double volume)
    {
        if (volume <= 0.001) return;
        try
        {
            _sound ??= LoadSound();
            if (_sound == null) return;
            var data = Scale(_sound, Math.Clamp(volume, 0, 1));
            const uint SND_ASYNC = 1, SND_MEMORY = 4, SND_NODEFAULT = 2;
            PlaySound(0, 0, 0); // stop the previous sound so its memory can be released
            if (_playing != 0) System.Runtime.InteropServices.Marshal.FreeHGlobal(_playing);
            _playing = System.Runtime.InteropServices.Marshal.AllocHGlobal(data.Length);
            System.Runtime.InteropServices.Marshal.Copy(data, 0, _playing, data.Length);
            PlaySound(_playing, 0, SND_MEMORY | SND_ASYNC | SND_NODEFAULT); // asynchronous, the UI does not wait
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static byte[]? LoadSound()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "notify.wav");
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>Copy of a WAV (16 bit) with samples multiplied by the volume (quadratic curve, closer to hearing).</summary>
    private static byte[] Scale(byte[] wav, double volume)
    {
        var copy = (byte[])wav.Clone();
        var k = volume * volume;
        var pos = 12; // the "data" chunk: samples follow its 8-byte header
        while (pos + 8 <= copy.Length)
        {
            var id = System.Text.Encoding.ASCII.GetString(copy, pos, 4);
            var size = BitConverter.ToInt32(copy, pos + 4);
            if (id == "data")
            {
                var end = Math.Min(copy.Length, pos + 8 + size);
                for (var i = pos + 8; i + 1 < end; i += 2)
                {
                    var sample = (short)(copy[i] | (copy[i + 1] << 8));
                    var scaled = (short)Math.Clamp(sample * k, short.MinValue, short.MaxValue);
                    copy[i] = (byte)(scaled & 0xFF);
                    copy[i + 1] = (byte)((scaled >> 8) & 0xFF);
                }
                break;
            }
            pos += 8 + size + (size & 1);
        }
        return copy;
    }

    public void CloseAll()
    {
        foreach (var t in _toasts.ToList()) t.CloseNow();
        _toasts.Clear();
    }
}
