using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media.Imaging;
using Forms = System.Windows.Forms;

namespace MyBrowser;

/// <summary>Значок в области уведомлений: открыть браузер, настройки, выход; красная точка — есть непрочитанные.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon = new();
    private readonly Icon _plain = Draw(false);
    private readonly Icon _unread = Draw(true);
    private int _total = -1;

    public event Action? OpenRequested;
    public event Action? SettingsRequested;
    public event Action? ExitRequested;

    public TrayIcon()
    {
        _icon.Icon = _plain;
        _icon.Text = "MyBrowser";
        // Виден ли значок, решает настройка «Не показывать значок в трее» (см. SetVisible).
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left) OpenRequested?.Invoke();
            else if (e.Button == Forms.MouseButtons.Right) ShowMenu();
        };
    }

    /// <summary>Значок программы (Assets/app.ico) для окон и уведомлений: WPF сам берёт нужный размер.</summary>
    public static BitmapSource WindowIcon() => _windowIcon ??= LoadWindowIcon();
    private static BitmapSource? _windowIcon;

    private static BitmapSource LoadWindowIcon()
    {
        var frame = BitmapFrame.Create(new Uri("pack://application:,,,/Assets/app.ico"));
        frame.Freeze();
        return frame;
    }

    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern IntPtr SendMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [System.Runtime.InteropServices.DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);

    /// <summary>
    /// Ставит окну значок программы напрямую, в точных размерах под масштаб экрана (большой — панель задач и Alt+Tab,
    /// маленький — заголовок): так панель задач не показывает пустую плашку.
    /// </summary>
    public static void ApplyWindowIcon(Window window)
    {
        void Set()
        {
            var hwnd = new WindowInteropHelper(window).Handle;
            if (hwnd == IntPtr.Zero) return;
            var dpi = GetDpiForWindow(hwnd);
            if (dpi == 0) dpi = 96;
            SendMessage(hwnd, 0x0080 /* WM_SETICON */, (IntPtr)1 /* ICON_BIG */, IconHandle(GetSystemMetricsForDpi(11 /* SM_CXICON */, dpi)));
            SendMessage(hwnd, 0x0080, IntPtr.Zero /* ICON_SMALL */, IconHandle(GetSystemMetricsForDpi(49 /* SM_CXSMICON */, dpi)));
        }
        if (new WindowInteropHelper(window).Handle != IntPtr.Zero) Set();
        else window.SourceInitialized += (_, _) => Set();
        window.DpiChanged += (_, _) => Set();
        window.Loaded += (_, _) => Set(); // WPF ставит свой значок при создании окна — наш поверх
    }

    private static readonly Dictionary<int, Icon> WindowIcons = new();

    /// <summary>Значок нужного размера из Assets/app.ico (живёт до конца работы программы, окна держат его handle).</summary>
    private static IntPtr IconHandle(int size)
    {
        if (size <= 0) size = 32;
        if (!WindowIcons.TryGetValue(size, out var icon))
        {
            using var bmp = AppIconBitmap(size);
            icon = Icon.FromHandle(bmp.GetHicon());
            WindowIcons[size] = icon;
        }
        return icon.Handle;
    }

    /// <summary>Показывает или прячет значок; программа при этом продолжает работать.</summary>
    public void SetVisible(bool visible)
    {
        if (_icon.Visible != visible) _icon.Visible = visible;
    }

    public void SetUnread(int total)
    {
        if (total == _total) return;
        _total = total;
        _icon.Icon = total > 0 ? _unread : _plain;
        _icon.Text = total > 0 ? $"MyBrowser — непрочитанных: {total}" : "MyBrowser";
    }

    private void ShowMenu()
    {
        var menu = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };

        void Add(string header, Action? action)
        {
            var item = new MenuItem { Header = header };
            item.Click += (_, _) => action?.Invoke();
            menu.Items.Add(item);
        }

        Add("Открыть MyBrowser", OpenRequested);
        Add("Настройки…", SettingsRequested);
        Add("Выход", ExitRequested);

        // Меню закрывается щелчком мимо него только если наше приложение на переднем плане.
        menu.Opened += (_, _) =>
        {
            if (PresentationSource.FromVisual(menu) is HwndSource source) Native.SetForegroundWindow(source.Handle);
        };
        menu.IsOpen = true;
    }

    /// <summary>Значок для трея из Assets/app.ico под размер значков трея; для непрочитанных — красная точка.</summary>
    private static Icon Draw(bool unread)
    {
        var size = Math.Max(16, Forms.SystemInformation.SmallIconSize.Width);
        using var bmp = AppIconBitmap(size);
        if (unread)
        {
            using var g = Graphics.FromImage(bmp);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            float k = size / 32f;
            using var border = new SolidBrush(Color.FromArgb(0x1B, 0x1B, 0x1F));
            using var red = new SolidBrush(Color.FromArgb(0xE5, 0x48, 0x4D));
            g.FillEllipse(border, 18 * k, 0, 14 * k, 14 * k);
            g.FillEllipse(red, 20 * k, 2 * k, 10 * k, 10 * k);
        }

        var handle = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(handle).Clone();
        Native.DestroyIcon(handle);
        return icon;
    }

    /// <summary>
    /// Значок программы из Assets/app.ico размером size×size (32 бита с прозрачностью). Берётся кадр ровно этого размера,
    /// а если такого в .ico нет — самый крупный, уменьшенный до нужного. Единственный источник значка программы:
    /// окна, панель задач, трей, медиапанель Windows (exe получает тот же файл через ApplicationIcon при сборке).
    /// </summary>
    public static Bitmap AppIconBitmap(int size)
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"))
                   ?? throw new InvalidOperationException("Нет Assets/app.ico");
        using var ms = new MemoryStream();
        using (var stream = info.Stream) stream.CopyTo(ms);

        ms.Position = 0;
        using (var exact = new Icon(ms, size, size))
            if (exact.Width == size && exact.Height == size) return exact.ToBitmap();

        ms.Position = 0;
        using var largest = new Icon(ms, 256, 256);
        using var source = largest.ToBitmap();
        var bmp = new Bitmap(size, size, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(source, 0, 0, size, size);
        }
        return bmp;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _plain.Dispose();
        _unread.Dispose();
    }
}
