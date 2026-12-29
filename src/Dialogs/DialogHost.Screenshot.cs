using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MyBrowser.Next;

public sealed partial class DialogHost
{
    /// <summary>The video card does not show a picture taller than 16384 pixels, so the large view is assembled from strips.</summary>
    private const int StripHeight = 4000;

    /// <summary>
    /// "Page screenshot" dialog: the shot is fitted whole, a click shows it large (by width, with scrolling) and back.
    /// Returns control when the dialog is already on screen; the inner task completes when it is closed.
    /// </summary>
    /// <param name="save">Saves the file and returns its path.</param>
    public async Task<Task> OpenScreenshotAsync(PageShot shot, Func<Task<string>> save, Func<Task> copy)
    {
        var scale = XamlRoot.RasterizationScale;
        var cardWidth = Math.Clamp(XamlRoot.Size.Width - 80, 360, 1000);
        var width = cardWidth - 42; // card margins and border
        var height = Math.Max(160, XamlRoot.Size.Height - 230);

        var fit = Math.Min(1, Math.Min(width * scale / shot.Width, height * scale / shot.Height));
        var whole = await StripsAsync(shot, fit, scale);
        FrameworkElement? large = null;
        var zoomable = Math.Min(1, width * scale / shot.Width) > fit * 1.05;

        var place = new Grid { Height = height, Background = new SolidColorBrush(Look.ContentBg), CornerRadius = new CornerRadius(8) };
        whole.HorizontalAlignment = HorizontalAlignment.Center;
        whole.VerticalAlignment = VerticalAlignment.Center;
        place.Children.Add(whole);

        var size = $"{shot.Width} × {shot.Height}" + (shot.Cut ? " · " + L.T("screenshot.cut") : "");
        var status = new TextBlock
        {
            Text = size + (zoomable ? " · " + L.T("screenshot.zoom_hint") : ""), FontSize = 12, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.PopupMuted),
            TextWrapping = TextWrapping.Wrap, MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center,
        };

        var busy = false;
        async Task Do(Func<Task> work, string failed)
        {
            if (busy) return;
            busy = true;
            try { await work(); }
            catch (Exception ex)
            {
                Journal.Log(ex);
                status.Text = failed;
            }
            finally { busy = false; }
        }

        if (zoomable)
            place.Tapped += (_, e) =>
            {
                e.Handled = true;
                _ = Do(async () =>
                {
                    if (large == null)
                    {
                        // On the right, room for the scrollbar.
                        var strips = await StripsAsync(shot, Math.Min(1, (width - 16) * scale / shot.Width), scale);
                        strips.HorizontalAlignment = HorizontalAlignment.Center;
                        large = new ScrollViewer { Content = strips, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Visibility = Visibility.Collapsed };
                        place.Children.Add(large);
                    }
                    var zoom = large.Visibility == Visibility.Collapsed;
                    large.Visibility = zoom ? Visibility.Visible : Visibility.Collapsed;
                    whole.Visibility = zoom ? Visibility.Collapsed : Visibility.Visible;
                }, L.T("screenshot.zoom_failed"));
            };

        string? saved = null;
        var stack = new StackPanel();
        var row = new Grid { Margin = new Thickness(0, 14, 0, 0), ColumnSpacing = 12 };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.Children.Add(status);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
        buttons.Children.Add(ButtonOf(L.T("common.save"), true, () => _ = Do(async () =>
        {
            // A second click does not breed copies.
            if (saved == null || !File.Exists(saved)) saved = await save();
            status.Text = L.T("screenshot.saved", ("file", saved));
        }, L.T("screenshot.save_failed"))));
        buttons.Children.Add(ButtonOf(L.T("common.copy"), false, () => _ = Do(async () =>
        {
            await copy();
            status.Text = L.T("screenshot.copied");
        }, L.T("screenshot.copy_failed"))));
        buttons.Children.Add(ButtonOf(L.T("common.close"), false, () => Finish(null, stack)));
        Grid.SetColumn(buttons, 1);
        row.Children.Add(buttons);

        stack.Children.Add(Heading(L.T("screenshot.title")));
        stack.Children.Add(place);
        stack.Children.Add(row);
        _nextWidth = cardWidth;
        _nextOfPage = true;
        return Run(stack, _ => { }, () => (object?)null);
    }

    /// <summary>The shot reduced <paramref name="k"/> times, in strips one under another, pixel for pixel on a screen with scale <paramref name="screen"/>.</summary>
    private static async Task<StackPanel> StripsAsync(PageShot shot, double k, double screen)
    {
        int w = Math.Max(1, (int)Math.Round(shot.Width * k)), h = Math.Max(1, (int)Math.Round(shot.Height * k));
        var pixels = await Task.Run(async () =>
        {
            using var stream = new InMemoryRandomAccessStream();
            await stream.WriteAsync(shot.Png.AsBuffer());
            stream.Seek(0);
            var decoder = await BitmapDecoder.CreateAsync(stream);
            var data = await decoder.GetPixelDataAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied,
                new BitmapTransform { ScaledWidth = (uint)w, ScaledHeight = (uint)h, InterpolationMode = BitmapInterpolationMode.Fant },
                ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
            return data.DetachPixelData();
        });
        var panel = new StackPanel();
        for (var y = 0; y < h; y += StripHeight)
        {
            var part = Math.Min(StripHeight, h - y);
            var bitmap = new WriteableBitmap(w, part);
            using (var buffer = bitmap.PixelBuffer.AsStream()) buffer.Write(pixels, y * w * 4, part * w * 4);
            bitmap.Invalidate();
            panel.Children.Add(new Image { Source = bitmap, Width = w / screen, Height = part / screen, Stretch = Stretch.Fill });
        }
        return panel;
    }
}
