using System.Drawing;
using System.Drawing.Drawing2D;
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

    /// <summary>Значок окна в том же стиле, что и в трее.</summary>
    public static BitmapSource WindowIcon()
    {
        using var icon = Draw(false);
        return Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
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

    /// <summary>Рисует значок: голубая плашка с окном и боковой панелью; для непрочитанных — красная точка.</summary>
    private static Icon Draw(bool unread)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Color.Transparent);

            using (var bg = Rounded(new RectangleF(1, 1, 30, 30), 8))
            using (var accent = new SolidBrush(Color.FromArgb(0x7C, 0x9C, 0xFF)))
                g.FillPath(accent, bg);

            using (var window = Rounded(new RectangleF(7, 8, 18, 16), 3.5f))
            using (var pen = new Pen(Color.FromArgb(0x10, 0x13, 0x1C), 2.4f))
                g.DrawPath(pen, window);
            using (var dark = new SolidBrush(Color.FromArgb(0x10, 0x13, 0x1C)))
                g.FillRectangle(dark, 8, 9, 5, 14);

            if (unread)
            {
                using var border = new SolidBrush(Color.FromArgb(0x1B, 0x1B, 0x1F));
                using var red = new SolidBrush(Color.FromArgb(0xE5, 0x48, 0x4D));
                g.FillEllipse(border, 18, 0, 14, 14);
                g.FillEllipse(red, 20, 2, 10, 10);
            }
        }

        var handle = bmp.GetHicon();
        var icon = (Icon)Icon.FromHandle(handle).Clone();
        Native.DestroyIcon(handle);
        return icon;
    }

    private static GraphicsPath Rounded(RectangleF r, float radius)
    {
        var d = radius * 2;
        var path = new GraphicsPath();
        path.AddArc(r.X, r.Y, d, d, 180, 90);
        path.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        path.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        path.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _plain.Dispose();
        _unread.Dispose();
    }
}
