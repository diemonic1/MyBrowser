using System.Windows.Interop;
using System.Windows.Media;

namespace MyBrowser;

/// <summary>
/// Аппаратное ускорение (настройка <see cref="UiSettings.HardwareAcceleration"/>, по умолчанию включено).
/// Читается один раз при запуске: и WPF, и браузерный движок выбирают способ рисования только при старте,
/// а у всех окружений WebView2 одной папки данных аргументы запуска обязаны совпадать.
/// </summary>
public static class Gpu
{
    /// <summary>Включено ли ускорение в этом запуске программы.</summary>
    public static bool Enabled { get; private set; } = true;

    /// <summary>Аргументы движка для этого запуска: общие + про видеокарту.</summary>
    public static string BrowserArgs(string baseArgs) => baseArgs + (Enabled
        // Растеризация и декодирование видео на видеокарте; список «плохих» видеокарт не мешает включить ускорение.
        ? " --enable-gpu-rasterization --enable-zero-copy --ignore-gpu-blocklist --enable-accelerated-video-decode"
        : " --disable-gpu --disable-gpu-compositing --disable-gpu-rasterization");

    /// <summary>Вызывается до создания первого окна.</summary>
    public static void Init()
    {
        _loaded = null;
        try
        {
            if (Store.Exists) _loaded = Store.Load();
            Enabled = _loaded?.Ui?.HardwareAcceleration != false;
        }
        catch (Exception ex)
        {
            App.Log(ex);
            Enabled = true;
        }
        RenderOptions.ProcessRenderMode = Enabled ? RenderMode.Default : RenderMode.SoftwareOnly;
    }

    private static AppConfig? _loaded;

    /// <summary>
    /// Настройки, прочитанные здесь при запуске, — окно браузера берёт их один раз, чтобы не читать config.json второй раз.
    /// null — не читали (файла нет или ошибка): тогда окно читает файл само.
    /// </summary>
    public static AppConfig? TakeLoadedConfig()
    {
        var c = _loaded;
        _loaded = null;
        return c;
    }

    /// <summary>Рисует ли WPF это окно на видеокарте (уровень 2 — полное ускорение).</summary>
    public static bool IsHardware => RenderCapability.Tier >> 16 >= 2 && Enabled;
}
