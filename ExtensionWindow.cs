using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Окно расширения из chrome.windows.create(type: «popup» или «panel»): отдельное окно Windows заданного размера, без строки
/// адреса, как в Chrome (менеджеры паролей, переводчики, окна входа). Это настоящее окно расширения, а не костыль против
/// мигания. Закрывается крестиком, window.close() страницы или chrome.windows.remove.
/// </summary>
public sealed class ExtensionWindow : Window
{
    private static readonly Color Dark = Color.FromArgb(255, 0x2A, 0x2A, 0x2A);
    private bool _closing;

    public ExtensionPage Page { get; }
    public bool IsActive { get; private set; }
    public nint Hwnd { get; }

    /// <summary>Окно стало активным или перестало (для chrome.windows: какое окно в фокусе).</summary>
    public event Action? ActiveChanged;

    public ExtensionWindow(string extId, TabContext context, int? width, int? height, int? left, int? top, nint owner)
    {
        Hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        Page = new ExtensionPage(ExtensionPageKind.Window, extId, context);
        var root = new Grid { Background = new SolidColorBrush(Dark) };
        root.Children.Add(Page);
        Content = root;

        var entry = ExtensionLibrary.Find(extId);
        // У инкогнито заголовок один: расширение поставило бы в него сайт, а его видно на панели задач.
        Title = context.IsIncognito ? MainWindow.IncognitoTitle : entry != null ? ExtensionsHub.DisplayName(entry) : L.T("extensions.extension");
        try { AppWindow.SetIcon(System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "app.ico")); } catch { /* без значка */ }
        var bar = AppWindow.TitleBar;
        bar.BackgroundColor = bar.InactiveBackgroundColor = bar.ButtonBackgroundColor = bar.ButtonInactiveBackgroundColor = Dark;
        bar.ForegroundColor = bar.ButtonForegroundColor = Look.Text;
        bar.InactiveForegroundColor = bar.ButtonInactiveForegroundColor = Look.Muted;
        bar.ButtonHoverBackgroundColor = Color.FromArgb(255, 0x3A, 0x3A, 0x3A);
        bar.ButtonHoverForegroundColor = Colors.White;
        if (AppWindow.Presenter is OverlappedPresenter p) { p.IsMinimizable = true; p.IsMaximizable = false; }

        // Размер из windows.create — внешний размер окна в CSS-пикселях, как в Chrome; место — какое просит расширение, иначе по центру окна браузера.
        var scale = Native.GetDpiForWindow(owner) / 96.0;
        if (scale <= 0) scale = 1;
        var w = (int)Math.Round(Math.Clamp(width ?? 500, 200, 2000) * scale);
        var h = (int)Math.Round(Math.Clamp(height ?? 600, 150, 1600) * scale);
        AppWindow.Resize(new SizeInt32(w, h));
        if (Native.GetWindowRect(owner, out var r))
        {
            var x = r.Left + (r.Right - r.Left - w) / 2;
            var y = r.Top + Math.Max(40, (r.Bottom - r.Top - h) / 3);
            // Место расширение считает от windows.get (пиксели экрана), а ширину — в CSS-пикселях: при масштабе больше 100 %
            // окно вышло бы за край браузера, поэтому прижимаем к его правому краю и к рабочей области монитора.
            if (left is { } l) x = l < r.Right ? Math.Min(l, r.Right - w - 8) : l;
            if (top is { } t) y = t;
            var area = DisplayArea.GetFromPoint(new PointInt32(left ?? x, top ?? y), DisplayAreaFallback.Nearest).WorkArea;
            x = Math.Max(area.X, Math.Min(x, area.X + area.Width - w));
            y = Math.Max(area.Y, Math.Min(y, area.Y + area.Height - h));
            AppWindow.Move(new PointInt32(x, y));
        }

        if (!context.IsIncognito) Page.TitleChanged += t => Title = t;
        Page.Closed += () => { if (!_closing) Close(); };
        Activated += (_, e) =>
        {
            IsActive = e.WindowActivationState != WindowActivationState.Deactivated;
            if (IsActive) Page.FocusPage();
            ActiveChanged?.Invoke();
        };
        // Окно показано раньше, чем страница подключилась к движку: фокус она берёт, как только сможет.
        Page.Attached += () => { if (!_closing && IsActive) Page.FocusPage(); };
        Closed += (_, _) =>
        {
            _closing = true;
            Page.Close();
        };
    }

    /// <summary>Поднимает уже открытое окно и отдаёт ему клавиатуру (chrome.windows.update с focused).</summary>
    public void BringToFront()
    {
        Activate();
        Native.ForceForeground(Hwnd);
    }

    public void Start(string url, bool focused)
    {
        AppWindow.Show(focused);
        // Клавиатура — сразу окну: в нём вводят мастер-пароль или PIN-код (Bitwarden), а щёлкали по странице браузера.
        if (focused) Native.ForceForeground(Hwnd);
        _ = Page.StartAsync(url);
    }
}
