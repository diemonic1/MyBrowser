using System.IO;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;

namespace MyBrowser.Next;

/// <summary>Round profile avatar: the picture from its folder or a letter on a circle of the profile color (<see cref="ProfileColor"/>).</summary>
public static class ProfileBadge
{
    /// <summary>Monitor scale of the last shown icon: the next one is loaded in the needed size at once.</summary>
    private static double _lastScale = 1;

    /// <param name="visible">The right part is covered by the site icon (special tab), only this much on the left is visible: the letter is centered in the visible part.</param>
    public static FrameworkElement Create(ProfileInfo p, double size, double? visible = null)
    {
        var path = ProfileStore.AvatarPath(p.Id);
        if (File.Exists(path))
        {
            var brush = new ImageBrush { Stretch = Stretch.UniformToFill };
            var circle = new Ellipse { Width = size, Height = size, Fill = brush };
            var pixels = 0;
            // The picture (128×128) is decoded right at the pixel size it is seen at: given whole,
            // the video card shrinks it several times without smoothing, and a small icon comes out ragged.
            void Load(double scale)
            {
                var want = (int)Math.Ceiling(size * scale);
                if (want == pixels) return;
                pixels = want;
                brush.ImageSource = new BitmapImage
                {
                    CreateOptions = BitmapCreateOptions.IgnoreImageCache,
                    DecodePixelType = DecodePixelType.Physical, DecodePixelWidth = want, DecodePixelHeight = want,
                    UriSource = new Uri(path),
                };
            }
            Load(_lastScale);
            // The monitor scale is known once the icon is in a window; the window may be moved to another monitor.
            XamlRoot? root = null;
            void ScaleChanged(XamlRoot r, XamlRootChangedEventArgs e) => Load(_lastScale = r.RasterizationScale);
            circle.Loaded += (_, _) =>
            {
                if (root != null) root.Changed -= ScaleChanged;
                root = circle.XamlRoot;
                if (root == null) return;
                Load(_lastScale = root.RasterizationScale);
                root.Changed += ScaleChanged;
            };
            circle.Unloaded += (_, _) =>
            {
                if (circle.IsLoaded || root == null) return; // moved to another place in the window
                root.Changed -= ScaleChanged;
                root = null;
            };
            return circle;
        }
        var name = p.Name.Trim();
        var color = ProfileColor.Of(p);
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(ColorText.Parse(color, Colors.Gray)),
            Child = new TextBlock
            {
                Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?", Foreground = new SolidColorBrush(ProfileColor.NeedsDarkLetter(color) ? ColorHelper.FromArgb(255, 0x1A, 0x1A, 0x1A) : Colors.White),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = Math.Max(8, size * 0.5),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                // The visible part of the circle is rounded on the left, so the middle is a bit to the right.
                Margin = new Thickness(0, 0, visible is { } v ? Math.Max(0, size - v - 1) : 0, 0),
            },
        };
    }
}
