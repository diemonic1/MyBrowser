using System.Collections.ObjectModel;
using System.IO;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>
/// Уведомления сайтов: показывает окна-уведомления (ToastWindow) стопкой у правого нижнего угла основного монитора,
/// играет звук и хранит историю последних 10 (кнопка с колокольчиком слева сверху).
/// В режиме «не беспокоить» окна и звук не показываются, но уведомления попадают в историю.
/// </summary>
public sealed class Notifier
{
    public const int HistorySize = 10;
    /// <summary>
    /// Сколько после загрузки страницы молчать: сайты (Telegram, почта…) при открытии присылают уведомления
    /// о сообщениях, накопившихся до запуска, — о них не уведомляем, они видны на счётчике непрочитанных.
    /// </summary>
    public static readonly TimeSpan StartupQuiet = TimeSpan.FromSeconds(20);
    private const int MaxOnScreen = 4;

    private readonly Func<UiSettings> _settings;
    private readonly Func<bool> _dnd;
    private readonly Action<DateTime?> _setDnd;
    private readonly List<ToastWindow> _toasts = new();
    /// <summary>Во время трансляции экрана уведомление (без подробностей) показывается не чаще, чем раз в столько.</summary>
    private static readonly TimeSpan SharingInterval = TimeSpan.FromMinutes(3);
    private DateTime _lastHiddenUtc = DateTime.MinValue;

    public ObservableCollection<NotificationRecord> History { get; } = new();

    /// <summary>История изменилась (её нужно сохранить).</summary>
    public event Action? HistoryChanged;

    /// <param name="setDnd">Включить «не беспокоить» до заданного времени — из меню-шестерёнки на самом уведомлении.</param>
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

    /// <summary>Только окно уведомления (со звуком), без записи в историю — например, уведомление другого профиля.</summary>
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

        var m = Native.Primary();
        if (m == null) return;
        var toast = hidden
            ? new ToastWindow(record.App, appIcon, record.App, "Новое уведомление", null,
                TimeSpan.FromSeconds(Math.Clamp(s.NotifySeconds, 1, 10)))
            : new ToastWindow(record.App, appIcon, record.Title, record.Body, record.AvatarImage as ImageSource,
                TimeSpan.FromSeconds(Math.Clamp(s.NotifySeconds, 1, 10)));
        toast.Clicked += onClick;
        toast.DndChosen += until => _setDnd(until);
        toast.Gone += t =>
        {
            _toasts.Remove(t);
            Restack();
        };

        // Лишние старые уведомления уходят, чтобы стопка не росла бесконечно. Dismiss только запускает затухание —
        // окно остаётся в списке до конца анимации, поэтому считаем лишь те, что ещё не уходят, и каждое гасим один раз.
        var alive = _toasts.Where(t => !t.IsClosing).ToList();
        for (var i = 0; i <= alive.Count - MaxOnScreen; i++) alive[i].Dismiss();
        _toasts.Add(toast);
        toast.ShowAt(m, NextBottom(m, toast));
    }

    /// <summary>Пробное уведомление из настроек.</summary>
    public void Test() => Show(new NotificationRecord
    {
        App = "MyBrowser",
        Title = "Проверка уведомлений",
        Body = "Так будут выглядеть уведомления сайтов.",
        TimeUtc = DateTime.UtcNow,
    }, TrayIcon.WindowIcon(), () => { });

    private int NextBottom(Native.Monitor m, ToastWindow except)
    {
        var bottom = m.Work.Bottom;
        foreach (var t in _toasts)
            if (t != except && t.PixelHeight > 0) bottom -= t.PixelHeight;
        return bottom;
    }

    private void Restack()
    {
        var m = Native.Primary();
        if (m == null) return;
        var bottom = m.Work.Bottom;
        foreach (var t in _toasts)
        {
            if (t.PixelHeight == 0) continue;
            t.MoveTo(m, bottom);
            bottom -= t.PixelHeight;
        }
    }

    /// <summary>
    /// Звук уведомления: WAV из ресурсов программы, громкость — пересчётом самих отсчётов.
    /// Играет системный SoundPlayer (раньше был WPF MediaPlayer — он при любой ошибке молчал, и звука не было).
    /// </summary>
    public void PlaySound(double volume)
    {
        if (volume <= 0.001) return;
        try
        {
            _sound ??= LoadSound();
            if (_sound == null) return;
            var data = Scale(_sound, Math.Clamp(volume, 0, 1));
            _player?.Stop();
            _player = new System.Media.SoundPlayer(new MemoryStream(data));
            _player.Play();   // асинхронно, интерфейс не ждёт
        }
        catch (Exception ex) { App.Log(ex); }
    }

    private byte[]? _sound;
    private System.Media.SoundPlayer? _player;

    private static byte[]? LoadSound()
    {
        using var stream = typeof(Notifier).Assembly.GetManifestResourceStream("notify.wav");
        if (stream == null) return null;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Копия WAV (16 бит) с отсчётами, умноженными на громкость (квадратичная кривая — ближе к слуху).</summary>
    private static byte[] Scale(byte[] wav, double volume)
    {
        var copy = (byte[])wav.Clone();
        var k = volume * volume;
        // Ищем блок «data»: отсчёты идут после его 8-байтного заголовка.
        var pos = 12;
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
        foreach (var t in _toasts.ToList()) t.Close();
        _toasts.Clear();
    }
}
