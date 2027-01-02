using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.Web.WebView2.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// Card under a tab on hover (as in Vivaldi): a page snapshot at full width, below it title, site and used memory.
/// An ordinary window element over the page, lets the mouse through.
/// <para>
/// The snapshot is a deliberately rough JPEG downscaled to <see cref="ShotWidth"/> pixels; kept only in memory while the tab is open.
/// A hidden page does not render, so the open one is captured: after load, when the cursor comes onto the tab strip
/// and when the tab is left. Hover shows the ready snapshot at once.
/// </para>
/// </summary>
internal sealed class TabPreview
{
    private const double CardWidth = 300, Radius = 8;
    private const int ShotWidth = 360, ShotQuality = 20;
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(450), Grace = TimeSpan.FromMilliseconds(70), Glide = TimeSpan.FromMilliseconds(120),
        MemoryEvery = TimeSpan.FromSeconds(2);

    private readonly Grid _root, _host;
    private readonly Border _picture;
    private readonly TextBlock _title = new()
    {
        FontSize = 13, FontFamily = Look.UiFont, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = Look.Brush(Look.Text),
        TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis,
    };
    private readonly TextBlock _site = Line(), _memory = Line();
    /// <summary>Whose tab it is, for incognito and another profile.</summary>
    private readonly StackPanel _ownerRow = new() { Orientation = Orientation.Horizontal, Spacing = 6, Visibility = Visibility.Collapsed };
    private readonly StackPanel _memoryRow = new() { Orientation = Orientation.Horizontal, Spacing = 6 };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _showTimer, _hideTimer, _memoryTimer;
    private BrowserTab? _pending, _shown;
    private int _version;

    /// <param name="root">Root grid of the window: the card goes above everything already in it.</param>
    public TabPreview(Grid root)
    {
        _root = root;
        _picture = new Border { Height = 0, CornerRadius = new CornerRadius(Radius, Radius, 0, 0), Visibility = Visibility.Collapsed };
        _memoryRow.Children.Add(new FontIcon
        {
            Glyph = "\uE950", FontFamily = Look.IconFont, FontSize = 12, Foreground = Look.Brush(Secondary), VerticalAlignment = VerticalAlignment.Center,
        });
        _memoryRow.Children.Add(_memory);
        var text = new StackPanel { Margin = new Thickness(10, 8, 10, 9), Spacing = 3 };
        text.Children.Add(_title);
        text.Children.Add(_site);
        text.Children.Add(_ownerRow);
        text.Children.Add(_memoryRow);
        var stack = new StackPanel();
        stack.Children.Add(_picture);
        stack.Children.Add(text);
        var shadow = new Border();
        var card = new Border { Background = Look.Brush(Look.CardHover), CornerRadius = new CornerRadius(Radius), Child = stack };
        Glass.Attach(shadow, card, Radius, Look.CardHover, PanelShadow.Attach(shadow, Radius, Look.CardHover));
        _host = new Grid
        {
            Width = CardWidth, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        };
        _host.Children.Add(shadow);
        _host.Children.Add(card);
        Grid.SetRowSpan(_host, 4);
        Grid.SetColumnSpan(_host, 2);
        Canvas.SetZIndex(_host, 100);
        root.Children.Add(_host);

        _showTimer = root.DispatcherQueue.CreateTimer();
        _showTimer.IsRepeating = false;
        _showTimer.Tick += (_, _) => { if (_pending is { } tab) Show(tab); };
        _hideTimer = root.DispatcherQueue.CreateTimer();
        _hideTimer.IsRepeating = false;
        _hideTimer.Interval = Grace;
        _hideTimer.Tick += (_, _) => HideNow();
        _memoryTimer = root.DispatcherQueue.CreateTimer();
        _memoryTimer.Interval = MemoryEvery;
        _memoryTimer.Tick += (_, _) => { if (_shown is { } tab) _ = MeasureAsync(tab); };
    }

    private static readonly Windows.UI.Color Secondary = Windows.UI.Color.FromArgb(255, 0xB4, 0xB4, 0xB4);

    private static TextBlock Line() => new()
    {
        FontSize = 12, FontFamily = Look.UiFont, Foreground = Look.Brush(Secondary),
        TextWrapping = TextWrapping.NoWrap, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };

    /// <summary>The cursor came onto a tab: the card appears a bit later, or moves here at once if already on screen.</summary>
    public void Enter(BrowserTab tab)
    {
        _hideTimer.Stop();
        _pending = tab;
        if (_shown != null) { _showTimer.Stop(); Show(tab); return; }
        _showTimer.Interval = Delay;
        _showTimer.Start();
    }

    /// <summary>The cursor left the tab: a short pause in case it goes to a neighbor.</summary>
    public void Leave(BrowserTab tab)
    {
        if (_pending != tab) return;
        _pending = null;
        _showTimer.Stop();
        if (_shown != null) _hideTimer.Start();
    }

    public void HideNow()
    {
        _pending = null;
        _showTimer.Stop();
        _hideTimer.Stop();
        _memoryTimer.Stop();
        if (_shown == null) return;
        _shown = null;
        var version = ++_version;
        Motion.Fade(_host, 0, Motion.Hide, () => { if (version == _version) _host.Visibility = Visibility.Collapsed; });
    }

    private void Show(BrowserTab tab)
    {
        if (tab.Removed || tab.Cell.XamlRoot == null) { HideNow(); return; }
        try
        {
            Fill(tab);
            var at = tab.Cell.TransformToVisual(_root).TransformPoint(new Windows.Foundation.Point(0, tab.Cell.ActualHeight + 4));
            var x = Math.Clamp(at.X + 3, 8, Math.Max(8, _root.ActualWidth - CardWidth - 8));
            var from = _host.Margin.Left;
            _host.Margin = new Thickness(x, at.Y, 0, 0);
            var moving = _shown != null;
            _shown = tab;
            _version++;
            _host.Visibility = Visibility.Visible;
            if (moving)
            {
                Motion.SetTranslation(_host, new Vector3((float)(from - x), 0, 0));
                Motion.Translate(_host, Vector3.Zero, Glide);
            }
            else
            {
                Motion.SetTranslation(_host, Vector3.Zero);
                Motion.SetOpacity(_host, 0);
            }
            Motion.Fade(_host, 1, Motion.HoverOut);
            _ = MeasureAsync(tab);
            _memoryTimer.Start();
            // No snapshot or the page changed since: try to capture now (a hidden one may not answer).
            if (tab.IsActive || tab.Shot == null || tab.ShotUrl != tab.Url) _ = RefreshAsync(tab);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void Fill(BrowserTab tab)
    {
        _title.Text = tab.TitleText.Text;
        _site.Text = tab.IsSettings || tab.Url.Length == 0 ? "" : MainWindow.BookmarkHost(tab.Url);
        _site.Visibility = _site.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        _ownerRow.Children.Clear();
        var owner = tab.Owner?.OwnerOf(tab);
        _ownerRow.Visibility = owner != null ? Visibility.Visible : Visibility.Collapsed;
        if (owner != null)
        {
            var name = Line();
            name.Text = owner.Name;
            name.MaxWidth = CardWidth - 42;
            _ownerRow.Children.Add(owner.Badge(14));
            _ownerRow.Children.Add(name);
        }
        FillMemory(tab);
        _picture.Visibility = tab.Shot != null ? Visibility.Visible : Visibility.Collapsed;
        if (tab.Shot is not { } shot) { _picture.Background = null; return; }
        _picture.Height = Math.Clamp(CardWidth * shot.PixelHeight / Math.Max(1, shot.PixelWidth), 110, 240);
        _picture.Background = new ImageBrush { ImageSource = shot, Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Top };
    }

    // ───────────────────────────── memory ─────────────────────────────

    private void FillMemory(BrowserTab tab)
    {
        _memoryRow.Visibility = tab.IsSettings ? Visibility.Collapsed : Visibility.Visible;
        _memory.Text = tab.PendingUrl != null ? L.T("tab_preview.not_loaded") : L.T("tab_preview.memory", ("size", tab.Memory > 0 ? Size(tab.Memory) : "…"));
    }

    private static string Size(long bytes)
    {
        var mb = bytes / 1048576d;
        return mb < 1024 ? L.T("units.megabytes", ("size", $"{mb:0}")) : L.T("units.gigabytes", ("size", $"{mb / 1024:0.0}"));
    }

    private async Task MeasureAsync(BrowserTab tab)
    {
        if (tab.IsSettings || tab.PendingUrl != null) return;
        try
        {
            if (await MemoryAsync(tab) is not (> 0 and var bytes)) return;
            tab.Memory = bytes;
            if (_shown == tab) FillMemory(tab);
        }
        catch { /* the page was closed while counting */ }
    }

    /// <summary>
    /// Memory of the processes running the tab page and its frames. The engine may keep several tabs of one site
    /// in one process; then each shows the whole of it.
    /// </summary>
    private static async Task<long> MemoryAsync(BrowserTab tab)
    {
        if (tab.Removed || tab.View.CoreWebView2 is not { } cw || cw.FrameId is not (not 0 and var main)) return 0;
        var pids = new List<int>();
        foreach (var process in await cw.Environment.GetProcessExtendedInfosAsync())
        {
            if (process.ProcessInfo.Kind != CoreWebView2ProcessKind.Renderer) continue;
            foreach (var frame in process.AssociatedFrameInfos)
            {
                var top = frame;
                while (top.ParentFrameInfo is { } parent) top = parent;
                if (top.FrameId != main) continue;
                pids.Add(process.ProcessInfo.ProcessId);
                break;
            }
        }
        return await Task.Run(() => pids.Sum(id =>
        {
            try
            {
                using var p = System.Diagnostics.Process.GetProcessById(id);
                return p.PrivateMemorySize64;
            }
            catch { return 0L; } // the process has already exited
        }));
    }

    // ───────────────────────────── snapshot ─────────────────────────────

    private async Task RefreshAsync(BrowserTab tab)
    {
        if (await CaptureAsync(tab) && _shown == tab) Fill(tab);
    }

    /// <summary>
    /// Captures the tab page. No clip or scale in the request: with them the engine resizes the page itself for a moment and it twitches,
    /// so the snapshot comes whole but in low quality, and we downscale it.
    /// </summary>
    public static async Task<bool> CaptureAsync(BrowserTab tab)
    {
        if (tab.Capturing || tab.Removed || tab.Settling || tab.Asleep || tab.IsSettings || tab.PendingUrl != null || tab.Url.Length == 0) return false;
        tab.Capturing = true;
        try
        {
            if (tab.View.CoreWebView2 is not { } cw) return false;
            var url = tab.Url;
            var call = cw.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
                "{\"format\":\"jpeg\",\"quality\":" + ShotQuality + ",\"optimizeForSpeed\":true}").AsTask();
            if (await Task.WhenAny(call, Task.Delay(2000)) != call)
            {
                _ = call.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted); // a hidden page did not render
                return false;
            }
            var json = await call;
            var jpeg = await Task.Run(() =>
            {
                using var doc = JsonDocument.Parse(json);
                return doc.RootElement.GetProperty("data").GetBytesFromBase64();
            });
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(jpeg.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0) return false;
            var w = (int)Math.Min(ShotWidth, decoder.PixelWidth);
            var h = Math.Max(1, (int)Math.Round(decoder.PixelHeight * (double)w / decoder.PixelWidth));
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore,
                new BitmapTransform { ScaledWidth = (uint)w, ScaledHeight = (uint)h, InterpolationMode = BitmapInterpolationMode.Linear },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            if (tab.Removed) return false;
            var px = data.DetachPixelData();
            var bitmap = new WriteableBitmap(w, h);
            using (var buffer = bitmap.PixelBuffer.AsStream()) buffer.Write(px, 0, Math.Min(px.Length, w * h * 4));
            bitmap.Invalidate();
            tab.Shot = bitmap;
            tab.ShotUrl = url;
            return true;
        }
        catch
        {
            // The page was closed or is not ready yet: the previous snapshot stays.
            return false;
        }
        finally { tab.Capturing = false; }
    }
}
