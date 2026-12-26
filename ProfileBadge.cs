using System.IO;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;

namespace MyBrowser.Next;

/// <summary>Круглая аватарка профиля: картинка из его папки или буква на кружке цвета профиля (<see cref="ProfileColor"/>).</summary>
public static class ProfileBadge
{
    /// <summary>Масштаб монитора последнего показанного значка: следующий сразу грузится в нужном размере.</summary>
    private static double _lastScale = 1;

    /// <param name="visible">Правую часть закрывает иконка сайта (особая вкладка), видно только столько слева: буква — посередине видимого.</param>
    public static FrameworkElement Create(ProfileInfo p, double size, double? visible = null)
    {
        var path = ProfileStore.AvatarPath(p.Id);
        if (File.Exists(path))
        {
            var brush = new ImageBrush { Stretch = Stretch.UniformToFill };
            var circle = new Ellipse { Width = size, Height = size, Fill = brush };
            var pixels = 0;
            // Картинка (128×128) раскодируется сразу в тот размер в пикселях, в каком видна: если отдать её целиком,
            // видеокарта уменьшает в несколько раз без сглаживания, и мелкий значок выходит рваным.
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
            // Масштаб монитора известен, когда значок попал в окно; окно могут перенести на другой монитор.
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
                if (circle.IsLoaded || root == null) return; // переставили в другое место окна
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
                // Видимая часть круга слева скруглена, поэтому середина чуть правее.
                Margin = new Thickness(0, 0, visible is { } v ? Math.Max(0, size - v - 1) : 0, 0),
            },
        };
    }
}
