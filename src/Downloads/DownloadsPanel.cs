using System.Collections.Specialized;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.System;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Download manager (like DownloadsPopup and DownloadsView of the WPF version): a card in the top right corner of the page, under the downloads button.
/// The layer covers the whole page: a click outside the card closes it. Rows live only while the card is open.
/// </summary>
public sealed class DownloadsPanel : Grid
{
    private static readonly Color Text = Color.FromArgb(255, 0xE8, 0xE8, 0xE8);
    private static Color Muted => Glass.On ? Look.PopupMuted : Color.FromArgb(255, 0x9A, 0x9A, 0x9A);
    private static readonly Color ErrorColor = Color.FromArgb(255, 0xF0, 0x7A, 0x7A);
    private static Color Hover => Glass.Veil(Color.FromArgb(255, 0x2C, 0x2C, 0x2C));
    internal static readonly Color Track = Color.FromArgb(255, 0x3A, 0x3A, 0x3A);
    private static readonly Color NewDot = Color.FromArgb(255, 0x4C, 0xA8, 0xFF);
    private static readonly Color CardBg = Color.FromArgb(255, 0x1F, 0x1F, 0x1F);

    private readonly Window _owner;
    private readonly Border _card;
    private readonly StackPanel _list = new();
    private readonly TextBlock _empty;
    private readonly Dictionary<DownloadRecord, FrameworkElement> _rows = new();
    private readonly List<Action> _unsubscribe = new();
    private bool _pending;

    private readonly Func<DownloadList> _downloads;
    private DownloadList? _shown;
    public bool IsOpen => Visibility == Visibility.Visible;
    /// <summary>"Show in folder" and the like was clicked: the card closes.</summary>
    public event Action? Closed;

    /// <param name="list">Whose downloads to show: the open profile's or the incognito session's. Changes only while the list is closed.</param>
    public DownloadsPanel(Window owner, Func<DownloadList> list)
    {
        _owner = owner;
        _downloads = list;
        Visibility = Visibility.Collapsed;
        Background = new SolidColorBrush(Colors.Transparent);
        PointerPressed += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject src && IsInside(src, _card)) return;
            Hide();
        };

        _empty = new TextBlock
        {
            Text = L.T("downloads.empty"), Foreground = new SolidColorBrush(Muted), FontSize = 13, Margin = new Thickness(8, 18, 8, 18),
            HorizontalAlignment = HorizontalAlignment.Center, FontFamily = Look.UiFont,
        };

        var root = new Grid();
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        var head = new Grid { Margin = new Thickness(16, 12, 10, 8) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(new TextBlock
        {
            Text = L.T("downloads.title"), Foreground = new SolidColorBrush(Look.Text), FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        Grid.SetColumn(buttons, 1);
        var folder = Look.IconButton("", 32, 30, 15, "", () => { Hide(); Downloads.OpenFolder(); });
        Hint.Attach(folder, L.T("downloads.open_folder_tip"), owner, HintSide.Below);
        buttons.Children.Add(folder);
        buttons.Children.Add(LinkButton(L.T("downloads.clear_list"), () => _downloads().Clear()));
        head.Children.Add(buttons);
        root.Children.Add(head);

        var scroll = new ScrollViewer
        {
            Content = _list, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Padding = new Thickness(8, 0, 8, 0),
        };
        Grid.SetRow(scroll, 1);
        root.Children.Add(scroll);
        // At the bottom, a way into the "Downloads" settings section (folder, "ask where", button), as in the WPF version.
        var settings = LinkButton(L.T("downloads.settings"), () => { Hide(); SettingsRequested?.Invoke(); });
        settings.HorizontalAlignment = HorizontalAlignment.Left;
        settings.Height = 22;
        settings.Margin = new Thickness(8, 6, 16, 12);
        ((TextBlock)((Grid)settings).Children[0]).FontSize = 12.5;
        Grid.SetRow(settings, 2);
        root.Children.Add(settings);

        var shadow = new Border { IsHitTestVisible = false };
        var shade = PanelShadow.Attach(shadow, 12, CardBg);
        _card = new Border
        {
            Background = new SolidColorBrush(CardBg), BorderBrush = new SolidColorBrush(Look.Line2), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Child = root,
        };
        Glass.Attach(shadow, _card, 12, CardBg, shade);
        _host = new Grid { HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 4, 14, 14) };
        _host.Children.Add(shadow);
        _host.Children.Add(_card);
        Children.Add(_host);
        AddGrips();
        PreviewKey();
    }

    private readonly Grid _host;
    private UiSettings? _ui;
    private const double MinW = 320, MinH = 200;

    /// <summary>"Download settings" at the bottom of the card was clicked.</summary>
    public event Action? SettingsRequested;

    /// <summary>
    /// Resize handles: left and bottom edges and the bottom left corner (the card is anchored to the button at the top right, like the extension manager).
    /// The size is remembered in settings (DownloadsWidth/Height), like the download window of the WPF version.
    /// </summary>
    private void AddGrips()
    {
        (HorizontalAlignment H, VerticalAlignment V, Microsoft.UI.Input.InputSystemCursorShape Cursor, bool X, bool Y)[] grips =
        [
            (HorizontalAlignment.Left, VerticalAlignment.Stretch, Microsoft.UI.Input.InputSystemCursorShape.SizeWestEast, true, false),
            (HorizontalAlignment.Stretch, VerticalAlignment.Bottom, Microsoft.UI.Input.InputSystemCursorShape.SizeNorthSouth, false, true),
            (HorizontalAlignment.Left, VerticalAlignment.Bottom, Microsoft.UI.Input.InputSystemCursorShape.SizeNortheastSouthwest, true, true),
        ];
        foreach (var g in grips)
        {
            var grip = new CursorGrid(g.Cursor)
            {
                HorizontalAlignment = g.H, VerticalAlignment = g.V,
                Width = g.H == HorizontalAlignment.Stretch ? double.NaN : (g.Y ? 16 : 8),
                Height = g.V == VerticalAlignment.Stretch ? double.NaN : (g.X ? 16 : 8),
                Margin = new Thickness(g.X ? -4 : 0, 0, 0, g.Y ? -4 : 0),
            };
            double w0 = 0, h0 = 0;
            grip.OnDrag(
                () => { w0 = _card.Width; h0 = _card.ActualHeight; },
                (dx, dy) =>
                {
                    var (maxW, maxH) = Limits();
                    if (g.X) _card.Width = Math.Clamp(w0 - dx, MinW, Math.Max(MinW, maxW));
                    if (g.Y) _card.Height = Math.Clamp(h0 + dy, MinH, Math.Max(MinH, maxH));
                },
                Remember);
            _host.Children.Add(grip);
        }
    }

    private void Remember()
    {
        if (_ui == null) return;
        _ui.DownloadsWidth = Math.Round(_card.Width);
        if (!double.IsNaN(_card.Height)) _ui.DownloadsHeight = Math.Round(_card.Height);
        Session.SaveSoon();
    }

    /// <summary>How much space the card has on the page.</summary>
    private (double W, double H) Limits() =>
        (ActualWidth - _host.Margin.Right - 8, ActualHeight - _host.Margin.Top - 12);

    private void PreviewKey()
    {
        var esc = new KeyboardAccelerator { Key = VirtualKey.Escape };
        esc.Invoked += (_, e) => { if (IsOpen) { Hide(); e.Handled = true; } };
        KeyboardAccelerators.Add(esc);
    }

    private static bool IsInside(DependencyObject element, DependencyObject container)
    {
        for (var e = element; e != null; e = VisualTreeHelper.GetParent(e))
            if (e == container) return true;
        return false;
    }

    private static FrameworkElement LinkButton(string text, Action click)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = 13, Foreground = new SolidColorBrush(Look.Accent), VerticalAlignment = VerticalAlignment.Center, FontFamily = Look.UiFont,
        };
        var b = new HandGrid { Padding = new Thickness(8, 0, 6, 0), Background = new SolidColorBrush(Colors.Transparent) };
        b.Children.Add(label);
        b.PointerEntered += (_, _) => Motion.Fade(label, 0.7f, Motion.HoverIn);
        b.PointerExited += (_, _) => Motion.Fade(label, 1, Motion.HoverOut);
        b.Tapped += (_, e) => { e.Handled = true; click(); };
        return b;
    }

    // ───────────────────────────── show ─────────────────────────────

    public void Show(UiSettings ui)
    {
        _ui = ui;
        Visibility = Visibility.Visible;
        UpdateLayout();
        var (maxW, maxH) = ActualWidth > 0 ? Limits() : (720, 900);
        _card.Width = Math.Clamp(ui.DownloadsWidth, MinW, Math.Max(MinW, maxW));
        _card.Height = Math.Clamp(ui.DownloadsHeight, MinH, Math.Max(MinH, maxH));
        Fill();
        _shown = _downloads();
        _shown.Items.CollectionChanged += ItemsChanged;
        _shown.CheckFiles(); // whether downloaded files are still there, in the background
        Motion.SetOpacity(_card, 0);
        Motion.SetTranslation(_card, new System.Numerics.Vector3(0, -8, 0));
        Motion.Fade(_card, 1, Motion.Show);
        Motion.Translate(_card, System.Numerics.Vector3.Zero, Motion.Show);
    }

    public void Hide()
    {
        if (!IsOpen) return;
        // Exactly the list that was shown: the window may already have moved to another owner's downloads.
        if (_shown != null) _shown.Items.CollectionChanged -= ItemsChanged;
        _shown = null;
        foreach (var u in _unsubscribe) u();
        _unsubscribe.Clear();
        _rows.Clear();
        _list.Children.Clear();
        Visibility = Visibility.Collapsed;
        Closed?.Invoke();
    }

    /// <summary>Several edits in a row (clear, retry) mean one list update.</summary>
    private void ItemsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (_pending) return;
        _pending = true;
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () => { _pending = false; if (IsOpen) Fill(); });
    }

    /// <summary>Download rows are not recreated on every list change, only new ones; extra ones are removed.</summary>
    private void Fill()
    {
        var target = new List<UIElement>();
        foreach (var d in _downloads().Items)
        {
            if (!_rows.TryGetValue(d, out var row)) _rows[d] = row = Row(d);
            target.Add(row);
        }
        if (_downloads().Items.Count == 0) target.Add(_empty);
        var wanted = new HashSet<UIElement>(target);
        foreach (var gone in _rows.Where(r => !wanted.Contains(r.Value)).Select(r => r.Key).ToList()) _rows.Remove(gone);
        for (var i = _list.Children.Count - 1; i >= 0; i--)
            if (!wanted.Contains(_list.Children[i])) _list.Children.RemoveAt(i);
        for (var i = 0; i < target.Count; i++)
        {
            if (i < _list.Children.Count && _list.Children[i] == target[i]) continue;
            if (_list.Children.Contains(target[i])) _list.Children.Remove(target[i]);
            _list.Children.Insert(Math.Min(i, _list.Children.Count), target[i]);
        }
    }

    // ───────────────────────────── row ─────────────────────────────

    private FrameworkElement Row(DownloadRecord d)
    {
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var icon = new Image { Width = 28, Height = 28, Source = FileIcons.For(d.Path), Margin = new Thickness(0, 0, 12, 0), VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(icon);

        var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var nameLine = new StackPanel { Orientation = Orientation.Horizontal };
        var dot = new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3), Background = new SolidColorBrush(NewDot), Margin = new Thickness(0, 0, 6, 0), VerticalAlignment = VerticalAlignment.Center };
        nameLine.Children.Add(dot);
        var name = new TextBlock
        {
            Text = d.FileName, Foreground = new SolidColorBrush(Look.Text), FontSize = 13.5, TextTrimming = TextTrimming.CharacterEllipsis,
            FontFamily = Look.UiFont, MaxWidth = 300,
        };
        nameLine.Children.Add(name);
        info.Children.Add(nameLine);
        Hint.Attach(dot, L.T("downloads.new_file_tip"), _owner, HintSide.Below);
        Hint.Attach(name, () => d.Path, _owner, () => HintSide.Below); // full file path
        var status = new TextBlock { FontSize = 12, Margin = new Thickness(0, 2, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis, FontFamily = Look.UiFont };
        info.Children.Add(status);
        // Bar: two parts of the row, downloaded and remaining.
        var bar = new Grid { Height = 4, Margin = new Thickness(0, 5, 0, 0), Background = new SolidColorBrush(Track), CornerRadius = new CornerRadius(2) };
        var done = new ColumnDefinition { Width = new GridLength(0, GridUnitType.Star) };
        var rest = new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) };
        bar.ColumnDefinitions.Add(done);
        bar.ColumnDefinitions.Add(rest);
        var fill = new Border { Background = new SolidColorBrush(NewDot), CornerRadius = new CornerRadius(2) };
        bar.Children.Add(fill);
        info.Children.Add(bar);
        // Size unknown: a running bar, so it is visible that the download goes on and is not stuck.
        var busy = new ProgressBar
        {
            IsIndeterminate = true, Height = 4, MinHeight = 4, Margin = new Thickness(0, 5, 0, 0), Foreground = new SolidColorBrush(NewDot),
            Background = new SolidColorBrush(Track), Visibility = Visibility.Collapsed,
        };
        info.Children.Add(busy);
        Grid.SetColumn(info, 1);
        grid.Children.Add(info);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
        Grid.SetColumn(buttons, 2);
        grid.Children.Add(buttons);

        var hover = new Border { CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Hover), IsHitTestVisible = false };
        var row = new HandGrid { Margin = new Thickness(0, 0, 0, 2), Background = new SolidColorBrush(Colors.Transparent) };
        grid.Padding = new Thickness(10, 8, 8, 8);
        row.Children.Add(hover);
        row.Children.Add(grid);
        Motion.AttachHover(row, hover);

        var lastState = (DownloadState?)null;
        void Refresh(bool buttonsToo)
        {
            var active = d.IsActive;
            var unknown = d.State == DownloadState.InProgress && !d.HasTotal;
            bar.Visibility = active && !unknown ? Visibility.Visible : Visibility.Collapsed;
            busy.Visibility = unknown ? Visibility.Visible : Visibility.Collapsed;
            var p = d.HasTotal ? d.Progress : 0;
            done.Width = new GridLength(p, GridUnitType.Star);
            rest.Width = new GridLength(1 - p, GridUnitType.Star);
            fill.Visibility = p > 0 ? Visibility.Visible : Visibility.Collapsed;
            dot.Visibility = d.IsNew ? Visibility.Visible : Visibility.Collapsed;
            status.Text = d.StatusText;
            var bad = d.State == DownloadState.Failed || d.State == DownloadState.Completed && !d.FileExists;
            status.Foreground = new SolidColorBrush(bad ? ErrorColor : Muted);
            name.FontWeight = d.IsNew ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal;
            name.Opacity = d.State is DownloadState.Cancelled or DownloadState.Failed || d.State == DownloadState.Completed && !d.FileExists ? 0.6 : 1;
            if (!buttonsToo && lastState == d.State) return;
            lastState = d.State;
            buttons.Children.Clear();
            switch (d.State)
            {
                case DownloadState.InProgress:
                    if (d.CanPause) buttons.Children.Add(Glyph("", L.T("downloads.pause"), () => Downloads.Pause(d)));
                    buttons.Children.Add(Glyph("", L.T("downloads.cancel_tip"), () => Downloads.Cancel(d)));
                    break;
                case DownloadState.Paused:
                    buttons.Children.Add(Glyph("", L.T("downloads.resume"), () => Downloads.Resume(d)));
                    buttons.Children.Add(Glyph("", L.T("downloads.cancel_tip"), () => Downloads.Cancel(d)));
                    break;
                case DownloadState.Completed when d.FileExists:
                    buttons.Children.Add(Glyph("", L.T("downloads.show_in_folder"), () => { Downloads.ShowInFolder(d); }));
                    break;
                default:
                    buttons.Children.Add(Glyph("", L.T("downloads.retry"), () => Downloads.Again(d)));
                    buttons.Children.Add(Glyph("", L.T("downloads.remove_from_list"), () => Downloads.Remove(d)));
                    break;
            }
            row.Opacity = 1;
        }
        // Subscribed only while the card is open: downloads live as long as the program runs.
        PropertyChangedEventHandler changed = (_, e) =>
        {
            if (e.PropertyName is nameof(DownloadRecord.StatusText) or nameof(DownloadRecord.IsNew) or nameof(DownloadRecord.FileExists)
                or nameof(DownloadRecord.IsActive) or nameof(DownloadRecord.HasTotal))
                DispatcherQueue.TryEnqueue(() => Refresh(false));
        };
        d.PropertyChanged += changed;
        _unsubscribe.Add(() => d.PropertyChanged -= changed);
        Refresh(true);

        row.Tapped += (_, e) =>
        {
            if (e.Handled || !d.FileExists) return;
            Hide();
            Downloads.OpenFile(d);
        };
        row.RightTapped += (_, e) =>
        {
            e.Handled = true;
            Hint.HideNow();
            Look.Menu(MenuOf(d)).ShowAt(row, new FlyoutShowOptions { Position = e.GetPosition(row), Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
        };
        return row;
    }

    private List<Look.MenuItem> MenuOf(DownloadRecord d) => new()
    {
        new(L.T("common.open"), false, () => { Hide(); Downloads.OpenFile(d); }) { Enabled = d.FileExists },
        new(L.T("downloads.show_in_folder"), false, () => Downloads.ShowInFolder(d)),
        Look.MenuItem.Separator,
        new(L.T("downloads.retry"), false, () => Downloads.Again(d)) { Enabled = d.Url.Length > 0 },
        new(L.T("common.copy_link"), false, () =>
        {
            try
            {
                var data = new Windows.ApplicationModel.DataTransfer.DataPackage();
                data.SetText(d.Url);
                CopyBuffer.Set(data, d.List?.Owner is { IsIncognito: true });
            }
            catch (Exception ex) { Journal.Log(ex); }
        }) { Enabled = d.Url.Length > 0 },
        Look.MenuItem.Separator,
        new(L.T("downloads.cancel_download"), false, () => Downloads.Cancel(d)) { Enabled = d.IsActive },
        new(L.T("downloads.remove_from_list"), false, () => Downloads.Remove(d)),
    };

    private FrameworkElement Glyph(string glyph, string tip, Action click)
    {
        var b = Look.IconButton(glyph, 30, 30, 13, "", () => click());
        Hint.Attach(b, tip, _owner, HintSide.Below);
        return b;
    }
}

/// <summary>File type icons from Windows (by extension; the file itself may not exist yet).</summary>
public static class FileIcons
{
    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPels, YPels, ClrUsed, ClrImportant;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr SHGetFileInfo(string path, uint attributes, ref SHFILEINFO info, uint size, uint flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(IntPtr icon);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(IntPtr hdc, int x, int y, IntPtr icon, int cx, int cy, uint step, IntPtr brush, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER bmi, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr hdc);

    /// <summary>File type icon (null: failed, the row shows an empty place).</summary>
    public static ImageSource? For(string path)
    {
        var ext = System.IO.Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) ext = ".file";
        if (Cache.TryGetValue(ext, out var cached)) return cached;
        ImageSource? result = null;
        try
        {
            var info = new SHFILEINFO();
            const uint SHGFI_ICON = 0x100, SHGFI_USEFILEATTRIBUTES = 0x10;
            SHGetFileInfo("x" + ext, 0x80, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_USEFILEATTRIBUTES);
            if (info.hIcon != IntPtr.Zero)
            {
                result = ToBitmap(info.hIcon, 32);
                DestroyIcon(info.hIcon);
            }
        }
        catch (Exception ex) { Journal.Log(ex); }
        return Cache[ext] = result;
    }

    /// <summary>The icon is drawn into a 32-bit picture with transparency and moved into WinUI.</summary>
    private static WriteableBitmap? ToBitmap(IntPtr icon, int size)
    {
        var dc = CreateCompatibleDC(IntPtr.Zero);
        var header = new BITMAPINFOHEADER { Size = Marshal.SizeOf<BITMAPINFOHEADER>(), Width = size, Height = -size, Planes = 1, BitCount = 32 };
        var dib = CreateDIBSection(dc, ref header, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero) { DeleteDC(dc); return null; }
        var old = SelectObject(dc, dib);
        try
        {
            DrawIconEx(dc, 0, 0, icon, size, size, 0, IntPtr.Zero, 0x3 /* DI_NORMAL */);
            var pixels = new byte[size * size * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            var bmp = new WriteableBitmap(size, size);
            using (var s = bmp.PixelBuffer.AsStream()) s.Write(pixels, 0, pixels.Length);
            bmp.Invalidate();
            return bmp;
        }
        finally
        {
            SelectObject(dc, old);
            DeleteObject(dib);
            DeleteDC(dc);
        }
    }
}
