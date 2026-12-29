using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// URL of the link under the cursor: a small label at the bottom left over the page (LinkStatus of the WPF version), in the program's style:
/// in tabs, on the start page, in an app popup and in a separate window. The mouse passes through it.
/// The URL also changes while the page scrolls (links pass under the cursor), so the label updates only when it
/// has been stable for 70 ms, otherwise it flickers. It hides with a short delay so as not to blink between links.
/// </summary>
public sealed class LinkStatus
{
    private static readonly ConditionalWeakTable<Panel, LinkStatus> Hosts = new();

    private readonly Panel _host;
    private readonly Border _box;
    private readonly TextBlock _text;
    private readonly DispatcherQueueTimer _settle, _hide;
    private string? _pending;
    private bool _shown;

    /// <summary>The label of this page container (created on first access).</summary>
    public static LinkStatus For(Panel host) => Hosts.GetValue(host, h => new LinkStatus(h));

    public LinkStatus(Panel host)
    {
        _host = host;
        _text = new TextBlock
        {
            FontSize = 12, Foreground = new SolidColorBrush(Look.Text), TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        _box = new Border
        {
            Child = _text, Padding = new Thickness(9, 4, 10, 5), BorderThickness = new Thickness(0, 1, 1, 0),
            CornerRadius = new CornerRadius(0, 7, 0, 0), Background = new SolidColorBrush(Look.Bar),
            BorderBrush = new SolidColorBrush(Look.Line2), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Bottom,
        };
        Canvas.SetZIndex(_box, 1000); // pages in the container are moved to the top, the label still stays above them
        Motion.SetOpacity(_box, 0);
        host.Children.Add(_box);

        var queue = host.DispatcherQueue;
        _settle = queue.CreateTimer();
        _settle.Interval = TimeSpan.FromMilliseconds(70);
        _settle.IsRepeating = false;
        _settle.Tick += (_, _) => Apply();
        _hide = queue.CreateTimer();
        _hide.Interval = TimeSpan.FromMilliseconds(120);
        _hide.IsRepeating = false;
        _hide.Tick += (_, _) =>
        {
            _shown = false;
            Motion.Fade(_box, 0, Motion.HoverOut);
        };
    }

    /// <summary>New URL under the cursor (empty: the cursor left the link).</summary>
    public void Set(string? text)
    {
        _pending = text;
        _settle.Stop();
        _settle.Start();
    }

    /// <summary>Hide at once (the tab was switched).</summary>
    public void Clear()
    {
        _pending = null;
        _settle.Stop();
        _hide.Stop();
        _shown = false;
        Motion.Fade(_box, 0, Motion.HoverOut);
    }

    private void Apply()
    {
        if (string.IsNullOrEmpty(_pending))
        {
            if (_shown) _hide.Start();
            return;
        }
        _hide.Stop();
        _text.Text = _pending;
        _text.MaxWidth = Math.Max(160, _host.ActualWidth * 0.6); // up to 60% of the page, as in the WPF version
        if (!_shown) Motion.Fade(_box, 1, Motion.HoverIn);
        _shown = true;
    }
}
