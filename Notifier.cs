using System.Collections.ObjectModel;
using System.IO;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// Уведомления сайтов (как Notifier WPF-версии): окна-уведомления (ToastWindow) стопкой у правого нижнего угла основного
/// монитора, звук и история последних 10 (кнопка с колокольчиком на боковой панели). В режиме «не беспокоить» окна и звук
/// не показываются, но уведомления попадают в историю.
/// </summary>
public sealed class Notifier
{
    public const int HistorySize = 10;
    /// <summary>
    /// Сколько после загрузки страницы молчать: сайты (Telegram, почта…) при открытии присылают уведомления о сообщениях,
    /// накопившихся до запуска, — о них не уведомляем, они видны на счётчике непрочитанных.
    /// </summary>
    public static readonly TimeSpan StartupQuiet = TimeSpan.FromSeconds(20);
    private const int MaxOnScreen = 4;
    /// <summary>Во время трансляции экрана уведомление (без подробностей) показывается не чаще, чем раз в столько.</summary>
    private static readonly TimeSpan SharingInterval = TimeSpan.FromMinutes(3);

    private readonly Func<UiSettings> _settings;
    private readonly Func<bool> _dnd;
    private readonly Action<DateTime?> _setDnd;
    private readonly List<ToastWindow> _toasts = new();
    private DateTime _lastHiddenUtc = DateTime.MinValue;
    private byte[]? _sound;
    private nint _playing; // память, которую сейчас проигрывает winmm (пока звучит — не освобождать)

    [System.Runtime.InteropServices.DllImport("winmm.dll")] private static extern bool PlaySound(nint sound, nint module, uint flags);

    public ObservableCollection<NotificationRecord> History { get; } = new();

    /// <summary>История изменилась (её нужно сохранить).</summary>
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

    /// <summary>Новое уведомление: в историю, а если не «не беспокоить» — на экран и со звуком.</summary>
    public void Show(NotificationRecord record, ImageSource? appIcon, Action onClick)
    {
        record.AppIcon = appIcon;
        History.Insert(0, record);
        while (History.Count > HistorySize) History.RemoveAt(History.Count - 1);
        HistoryChanged?.Invoke();
        ShowToast(record, appIcon, onClick);
    }

    /// <summary>Только окно уведомления (со звуком), без записи в историю.</summary>
    public void ShowToast(NotificationRecord record, ImageSource? appIcon, Action onClick)
    {
        if (_dnd()) return;
        var s = _settings();
        // Идёт трансляция или демонстрация экрана: в окне только название сервиса, без текста, отправителя и аватарки
        // (их не должны увидеть зрители), и не чаще раза в 3 минуты. Полное уведомление — в истории.
        var hidden = s.QuietWhileSharing && ScreenShare.IsActive();
        if (hidden)
        {
            if (DateTime.UtcNow - _lastHiddenUtc < SharingInterval) return;
            _lastHiddenUtc = DateTime.UtcNow;
        }
        else _lastHiddenUtc = DateTime.MinValue; // трансляция закончилась — ограничение снято
        PlaySound(s.NotifyVolume);

        var m = Native.Monitors().FirstOrDefault(x => x.IsPrimary);
        if (m == null) return;
        var life = TimeSpan.FromSeconds(Math.Clamp(s.NotifySeconds, 1, 10));
        var toast = hidden
            ? new ToastWindow(record.App, appIcon, record.App, "Новое уведомление", null, life)
            : new ToastWindow(record.App, appIcon, record.Title, record.Body, record.AvatarImage as ImageSource, life);
        toast.Clicked += onClick;
        toast.DndChosen += until => _setDnd(until);
        toast.Resized += Restack;
        toast.Gone += t =>
        {
            _toasts.Remove(t);
            Restack();
        };

        // Лишние старые уведомления уходят, чтобы стопка не росла бесконечно.
        var alive = _toasts.Where(t => !t.IsClosing).ToList();
        for (var i = 0; i <= alive.Count - MaxOnScreen; i++) alive[i].Dismiss();
        _toasts.Add(toast);
        toast.ShowAt(m, NextBottom(m, toast));
    }

    /// <summary>Пробное уведомление (из настроек).</summary>
    public void Test() => Show(new NotificationRecord
    {
        App = "MyBrowser",
        Title = "Проверка уведомлений",
        Body = "Так будут выглядеть уведомления сайтов.",
        TimeUtc = DateTime.UtcNow,
    }, AppIcon(), () => { });

    /// <summary>Значок программы для пробного уведомления (как в WPF-версии); нет файла — без значка.</summary>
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

    /// <summary>Звук уведомления: WAV из папки Assets рядом с программой, громкость — пересчётом самих отсчётов.</summary>
    public void PlaySound(double volume)
    {
        if (volume <= 0.001) return;
        try
        {
            _sound ??= LoadSound();
            if (_sound == null) return;
            var data = Scale(_sound, Math.Clamp(volume, 0, 1));
            const uint SND_ASYNC = 1, SND_MEMORY = 4, SND_NODEFAULT = 2;
            PlaySound(0, 0, 0); // предыдущий звук — стоп, и его память можно отдать
            if (_playing != 0) System.Runtime.InteropServices.Marshal.FreeHGlobal(_playing);
            _playing = System.Runtime.InteropServices.Marshal.AllocHGlobal(data.Length);
            System.Runtime.InteropServices.Marshal.Copy(data, 0, _playing, data.Length);
            PlaySound(_playing, 0, SND_MEMORY | SND_ASYNC | SND_NODEFAULT); // асинхронно, интерфейс не ждёт
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private static byte[]? LoadSound()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Assets", "notify.wav");
        return File.Exists(path) ? File.ReadAllBytes(path) : null;
    }

    /// <summary>Копия WAV (16 бит) с отсчётами, умноженными на громкость (квадратичная кривая — ближе к слуху).</summary>
    private static byte[] Scale(byte[] wav, double volume)
    {
        var copy = (byte[])wav.Clone();
        var k = volume * volume;
        var pos = 12; // блок «data»: отсчёты идут после его 8-байтного заголовка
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
