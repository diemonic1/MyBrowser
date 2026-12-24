using System.Numerics;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Text.Json;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

/// <summary>
/// Карточка под вкладкой при наведении: значок, название и маленький снимок страницы (как в Яндекс.Браузере).
/// Обычный элемент окна поверх страницы, мышь пропускает насквозь.
/// <para>
/// Снимок — намеренно грубый JPEG, уменьшенный до <see cref="ShotWidth"/> пикселей; хранится только в памяти, пока вкладка открыта.
/// Спрятанная страница не рисуется, поэтому снимается открытая: после загрузки, когда курсор пришёл на полосу вкладок
/// и когда со вкладки уходят. Наведение показывает готовый снимок сразу.
/// </para>
/// </summary>
internal sealed class TabPreview
{
    private const double ImageWidth = 300, Pad = 7, CardWidth = ImageWidth + 2 * Pad + 2;
    private const int ShotWidth = 360, ShotQuality = 20;
    private static readonly TimeSpan Delay = TimeSpan.FromMilliseconds(450), Grace = TimeSpan.FromMilliseconds(70), Glide = TimeSpan.FromMilliseconds(120);

    private readonly Grid _root, _host;
    private readonly Border _picture;
    private readonly Image _icon = new() { Width = 16, Height = 16, Margin = new Thickness(0, 1, 8, 0), VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock _title = new()
    {
        FontSize = 13, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Text), TextWrapping = TextWrapping.Wrap, MaxLines = 2,
        TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
    };
    private readonly Microsoft.UI.Dispatching.DispatcherQueueTimer _showTimer, _hideTimer;
    private BrowserTab? _pending, _shown;
    private int _version;

    /// <param name="root">Корневая сетка окна: карточка встаёт поверх всего, что в ней уже есть.</param>
    public TabPreview(Grid root)
    {
        _root = root;
        var head = new Grid { Margin = new Thickness(3, 1, 3, 1) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(_icon);
        Grid.SetColumn(_title, 1);
        head.Children.Add(_title);
        _picture = new Border { Width = ImageWidth, CornerRadius = new CornerRadius(5), Margin = new Thickness(0, 7, 0, 0), Visibility = Visibility.Collapsed };
        var stack = new StackPanel();
        stack.Children.Add(head);
        stack.Children.Add(_picture);
        var shadow = new Border();
        PanelShadow.Attach(shadow, 10, Look.MenuBg);
        _host = new Grid
        {
            Width = CardWidth, HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            Visibility = Visibility.Collapsed, IsHitTestVisible = false,
        };
        _host.Children.Add(shadow);
        _host.Children.Add(new Border
        {
            Background = Look.Brush(Look.MenuBg), BorderBrush = Look.Brush(Look.Line2), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(Pad), Child = stack,
        });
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
    }

    /// <summary>Курсор пришёл на вкладку: карточка появится чуть погодя, а если она уже на экране — сразу переедет сюда.</summary>
    public void Enter(BrowserTab tab)
    {
        _hideTimer.Stop();
        _pending = tab;
        if (_shown != null) { _showTimer.Stop(); Show(tab); return; }
        _showTimer.Interval = Delay;
        _showTimer.Start();
    }

    /// <summary>Курсор ушёл со вкладки: короткая пауза — вдруг он переходит на соседнюю.</summary>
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
            // Снимка нет или страница с тех пор сменилась — попробовать снять сейчас (спрятанная может и не ответить).
            if (tab.IsActive || tab.Shot == null || tab.ShotUrl != tab.Url) _ = RefreshAsync(tab);
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    private void Fill(BrowserTab tab)
    {
        _icon.Source = tab.Icon.Source;
        _icon.Visibility = tab.Icon.Source != null && !tab.IsSettings ? Visibility.Visible : Visibility.Collapsed;
        _title.Text = tab.TitleText.Text;
        _picture.Visibility = tab.Shot != null ? Visibility.Visible : Visibility.Collapsed;
        if (tab.Shot is not { } shot) { _picture.Background = null; return; }
        _picture.Height = Math.Clamp(ImageWidth * shot.PixelHeight / Math.Max(1, shot.PixelWidth), 110, 200);
        _picture.Background = new ImageBrush { ImageSource = shot, Stretch = Stretch.UniformToFill, AlignmentY = AlignmentY.Top };
    }

    private async Task RefreshAsync(BrowserTab tab)
    {
        if (await CaptureAsync(tab) && _shown == tab) Fill(tab);
    }

    /// <summary>
    /// Снимает страницу вкладки. Без clip и масштаба в запросе: с ними движок на миг меняет размер самой страницы, и она дёргается —
    /// поэтому снимок приходит целиком, но в плохом качестве, а уменьшаем его мы.
    /// </summary>
    public static async Task<bool> CaptureAsync(BrowserTab tab)
    {
        if (tab.Capturing || tab.Removed || tab.Settling || tab.IsSettings || tab.PendingUrl != null || tab.Url.Length == 0) return false;
        tab.Capturing = true;
        try
        {
            if (tab.View.CoreWebView2 is not { } cw) return false;
            var url = tab.Url;
            var call = cw.CallDevToolsProtocolMethodAsync("Page.captureScreenshot",
                "{\"format\":\"jpeg\",\"quality\":" + ShotQuality + ",\"optimizeForSpeed\":true}").AsTask();
            if (await Task.WhenAny(call, Task.Delay(2000)) != call)
            {
                _ = call.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted); // спрятанная страница не нарисовалась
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
        catch (Exception ex)
        {
            // Страницу закрыли или она ещё не готова — останется прежний снимок.
            DebugLog.Write("SHOT failed: " + ex.Message);
            return false;
        }
        finally { tab.Capturing = false; }
    }
}
