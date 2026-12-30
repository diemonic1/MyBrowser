using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

// The short label "how to leave" when full screen is turned on by F11. The full screen itself is in MainWindow.xaml.cs (UpdateFullScreen).
public sealed partial class MainWindow
{
    private static readonly TimeSpan FullScreenHintTime = TimeSpan.FromSeconds(2);

    private Grid _fullScreenHint = null!;
    private DispatcherQueueTimer? _fullScreenHintTimer;
    private int _fullScreenHintVersion;

    /// <summary>Built with the window, not on the first F11: glass follows only a card that is already loaded.</summary>
    private void BuildFullScreenHint()
    {
        const double radius = 12;
        var body = new Border
        {
            Background = new SolidColorBrush(Look.MenuBg), BorderBrush = new SolidColorBrush(Look.Line2), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius), Padding = new Thickness(18, 10, 18, 11),
            Child = new TextBlock { Text = L.T("main_window.full_screen_exit"), FontSize = 14, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.Text) },
        };
        var shadow = new Border { IsHitTestVisible = false };
        Glass.Attach(shadow, body, radius, Look.MenuBg, PanelShadow.Attach(shadow, radius, Look.MenuBg));
        var hint = _fullScreenHint = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 18, 0, 0),
            IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        };
        hint.Children.Add(shadow);
        hint.Children.Add(body);
        Grid.SetRowSpan(hint, 4);
        Grid.SetColumnSpan(hint, 2);
        Root.Children.Add(hint);
    }

    private void ShowFullScreenHint()
    {
        var hint = _fullScreenHint;
        ++_fullScreenHintVersion;
        hint.Visibility = Visibility.Visible;
        Motion.SetOpacity(hint, 0);
        Motion.SetTranslation(hint, new Vector3(0, -8, 0));
        Motion.Fade(hint, 1, Motion.Show);
        Motion.Translate(hint, Vector3.Zero, Motion.Show);
        if (_fullScreenHintTimer == null)
        {
            _fullScreenHintTimer = DispatcherQueue.CreateTimer();
            _fullScreenHintTimer.Interval = FullScreenHintTime;
            _fullScreenHintTimer.IsRepeating = false;
            _fullScreenHintTimer.Tick += (_, _) => FadeFullScreenHint();
        }
        _fullScreenHintTimer.Stop();
        _fullScreenHintTimer.Start();

        void FadeFullScreenHint()
        {
            var mine = _fullScreenHintVersion;
            Motion.Fade(hint, 0, TimeSpan.FromMilliseconds(250), () => { if (mine == _fullScreenHintVersion) hint.Visibility = Visibility.Collapsed; });
        }
    }

    /// <summary>Full screen is left: the label goes at once.</summary>
    private void HideFullScreenHint()
    {
        _fullScreenHintVersion++;
        _fullScreenHintTimer?.Stop();
        _fullScreenHint.Visibility = Visibility.Collapsed;
    }
}
