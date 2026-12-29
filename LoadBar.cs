using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

/// <summary>
/// Bar under the caption about opening a profile or incognito: how many steps are done (<see cref="OpenProgress"/>), and while unpacking data,
/// how many files are written. Its space is always reserved: appearing and leaving shift nothing.
/// </summary>
internal sealed class LoadBar : Grid
{
    private const float BarWidth = 180;
    /// <summary>How often to ask how much is done: 14 times a second. Between the queries the bar is driven by composition.</summary>
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(70);

    private readonly Border _fill;
    private readonly DispatcherQueueTimer _timer;
    /// <summary>Whose opening it shows; another profile or a repeated opening is another object, and the bar starts over.</summary>
    private OpenProgress? _progress;
    private double _shown;

    /// <summary>The bar has moved: the caption changes with the step.</summary>
    public event Action? Moved;

    public LoadBar()
    {
        Width = BarWidth;
        Height = 4;
        HorizontalAlignment = HorizontalAlignment.Center;
        IsHitTestVisible = false;
        _fill = new Border { Width = BarWidth, CornerRadius = new CornerRadius(2) };
        // The filled part slides out from under the rounded edge of the track, so it does not stretch and its end stays round.
        Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = Look.Brush(DownloadsPanel.Track), Child = _fill });
        Motion.SetOpacity(this, 0);
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = Step;
        _timer.Tick += (_, _) => Update();
    }

    /// <summary>Show the progress <paramref name="progress"/>; null means nothing to show.</summary>
    public void Watch(OpenProgress? progress)
    {
        if (progress == _progress) return;
        _progress = progress;
        _shown = 0;
        Motion.SetOpacity(this, progress != null ? 1 : 0);
        if (progress == null) { _timer.Stop(); return; }
        _fill.Background = Look.Brush(Look.Accent);
        // The caption may appear when some steps are already done: the bar starts from them instead of catching up.
        _shown = progress.Value;
        Motion.SetTranslation(_fill, At(_shown));
        _timer.Start();
    }

    private void Update()
    {
        if (_progress?.Value is not { } value || value - _shown < 0.002) return;
        _shown = value;
        Motion.Translate(_fill, At(value), TimeSpan.FromMilliseconds(160));
        Moved?.Invoke();
    }

    private static Vector3 At(double value) => new((float)(value - 1) * BarWidth, 0, 0);
}
