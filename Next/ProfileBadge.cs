using System.IO;
using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Microsoft.UI.Xaml.Shapes;

namespace MyBrowser.Next;

/// <summary>Круглая аватарка профиля: картинка из его папки или буква на цветном кружке (как ProfileBadge в WPF-версии).</summary>
public static class ProfileBadge
{
    public static FrameworkElement Create(ProfileInfo p, double size)
    {
        var path = ProfileStore.AvatarPath(p.Id);
        if (File.Exists(path))
        {
            return new Ellipse
            {
                Width = size, Height = size,
                Fill = new ImageBrush { ImageSource = new BitmapImage { UriSource = new Uri(path), CreateOptions = BitmapCreateOptions.IgnoreImageCache }, Stretch = Stretch.UniformToFill },
            };
        }
        var name = p.Name.Trim();
        return new Border
        {
            Width = size, Height = size, CornerRadius = new CornerRadius(size / 2),
            Background = new SolidColorBrush(ColorText.ForName(name)),
            Child = new TextBlock
            {
                Text = name.Length > 0 ? name[..1].ToUpperInvariant() : "?", Foreground = new SolidColorBrush(Colors.White),
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = Math.Max(8, size * 0.5),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }
}
