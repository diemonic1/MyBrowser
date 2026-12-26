using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MyBrowser.Next;

/// <summary>
/// Полоска под «Открываю данные сайтов…»: сколько данных профиля с паролем уже распаковано (<see cref="UnpackProgress"/>). Место под неё есть
/// всегда, видна она только пока идёт распаковка: появление и уход ничего не сдвигают. Дошла до конца — гаснет; распаковка сорвалась или из
/// профиля ушли — пропадает сразу.
/// </summary>
internal sealed class LoadBar : Grid
{
    private const float BarWidth = 180;
    /// <summary>Как часто спрашивать, сколько распаковано, — 14 раз в секунду. Между вопросами полоску ведёт композиция.</summary>
    private static readonly TimeSpan Step = TimeSpan.FromMilliseconds(70);

    private readonly Border _fill;
    private readonly DispatcherQueueTimer _timer;
    /// <summary>Чью распаковку показывает; другой профиль или повторное открытие — другой объект, и полоска начинается заново.</summary>
    private UnpackProgress? _progress;
    private double _shown;
    private bool _visible, _finished;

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

    /// <summary>Показывать ход <paramref name="progress"/>; null — нечего (распаковка кончилась, сорвалась, страница уже видна).</summary>
    public void Watch(UnpackProgress? progress)
    {
        if (progress == _progress) return;
        // Движок мог запуститься раньше очередного вопроса: полоска всё равно доходит до конца.
        if (progress == null && _visible && _progress is { Value: >= 1 }) Finish();
        else if (!_finished || progress != null) Reset();
        _progress = progress;
        if (progress == null) { _timer.Stop(); return; }
        _fill.Background = Look.Brush(Look.Accent);
        Update();
        _timer.Start();
    }

    private void Reset()
    {
        _visible = _finished = false;
        _shown = 0;
        Motion.SetOpacity(this, 0);
        Motion.SetTranslation(_fill, new Vector3(-BarWidth, 0, 0));
    }

    private void Update()
    {
        if (_finished || _progress?.Value is not { } value) return; // ещё ждёт запечатывания прошлого сеанса — только надпись
        if (!_visible)
        {
            _visible = true;
            Motion.Fade(this, 1, Motion.Show);
        }
        if (value >= 1) { Finish(); return; }
        if (value - _shown < 0.002) return;
        _shown = value;
        Move(value, 160);
    }

    private void Move(double value, int ms) => Motion.Translate(_fill, new Vector3((float)(value - 1) * BarWidth, 0, 0), TimeSpan.FromMilliseconds(ms));

    private async void Finish()
    {
        if (_finished) return;
        _finished = true;
        _timer.Stop();
        Move(1, 160);
        var of = _progress;
        await Task.Delay(220);
        // За это время могли открыть другой профиль — его полоску не гасить.
        if (_finished && (_progress == of || _progress == null)) Motion.Fade(this, 0, Motion.Hide);
    }
}
