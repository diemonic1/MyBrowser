using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

/// <summary>
/// Полоска под надписью об открытии профиля или инкогнито: сколько шагов сделано (<see cref="OpenProgress"/>), а при распаковке данных —
/// сколько файлов записано. Место под неё есть всегда: появление и уход ничего не сдвигают.
/// </summary>
internal sealed class LoadBar : Grid
{
    private const float BarWidth = 180;
    /// <summary>Как часто спрашивать, сколько сделано, — 14 раз в секунду. Между вопросами полоску ведёт композиция.</summary>
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(70);

    private readonly Border _fill;
    private readonly DispatcherQueueTimer _timer;
    /// <summary>Чьё открытие показывает; другой профиль или повторное открытие — другой объект, и полоска начинается заново.</summary>
    private OpenProgress? _progress;
    private double _shown;

    /// <summary>Полоска сдвинулась: вместе с шагом меняется и надпись.</summary>
    public event Action? Moved;

    public LoadBar()
    {
        Width = BarWidth;
        Height = 4;
        HorizontalAlignment = HorizontalAlignment.Center;
        IsHitTestVisible = false;
        _fill = new Border { Width = BarWidth, CornerRadius = new CornerRadius(2) };
        // Закрашенная часть выезжает слева из-под скруглённого края дорожки, поэтому не растягивается и её конец остаётся круглым.
        Children.Add(new Border { CornerRadius = new CornerRadius(2), Background = Look.Brush(DownloadsPanel.Track), Child = _fill });
        Motion.SetOpacity(this, 0);
        _timer = DispatcherQueue.CreateTimer();
        _timer.Interval = Step;
        _timer.Tick += (_, _) => Update();
    }

    /// <summary>Показывать ход <paramref name="progress"/>; null — нечего.</summary>
    public void Watch(OpenProgress? progress)
    {
        if (progress == _progress) return;
        _progress = progress;
        _shown = 0;
        Motion.SetOpacity(this, progress != null ? 1 : 0);
        if (progress == null) { _timer.Stop(); return; }
        _fill.Background = Look.Brush(Look.Accent);
        // Надпись могла появиться, когда часть шагов уже сделана: полоска начинается с них, а не догоняет.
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
