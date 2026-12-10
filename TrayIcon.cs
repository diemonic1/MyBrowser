using System.Drawing;
using System.Drawing.Drawing2D;
using Image = System.Drawing.Image;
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

    /// <summary>Значок для трея из Assets/app.png под размер значков трея; для непрочитанных — красная точка.</summary>
    private static Icon Draw(bool unread)
    {
        var size = Math.Max(16, Forms.SystemInformation.SmallIconSize.Width);
        using var source = LoadPng();
        using var bmp = new Bitmap(size, size);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            g.DrawImage(source, 0, 0, size, size);

            if (unread)
            {
                float k = size / 32f;
                using var border = new SolidBrush(Color.FromArgb(0x1B, 0x1B, 0x1F));
                using var red = new SolidBrush(Color.FromArgb(0xE5, 0x48, 0x4D));
                g.FillEllipse(border, 18 * k, 0, 14 * k, 14 * k);
                g.FillEllipse(red, 20 * k, 2 * k, 10 * k, 10 * k);
            }
        }

        var handle = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(handle).Clone();
        Native.DestroyIcon(handle);
        return icon;
    }

    private static Bitmap LoadPng()
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.png"))
                   ?? throw new InvalidOperationException("Нет Assets/app.png");
        using var stream = info.Stream;
        using var image = Image.FromStream(stream);
        return new Bitmap(image);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _plain.Dispose();
        _unread.Dispose();
    }
}
