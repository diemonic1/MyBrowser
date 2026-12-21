using System.Runtime.CompilerServices;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

/// <summary>
/// Адрес ссылки под курсором — плашка внизу слева над страницей (LinkStatus WPF-версии), в оформлении программы:
/// во вкладках, на стартовой, в попапе приложения и в отдельном окне. Мышь проходит насквозь.
/// Адрес меняется и когда страницу крутят (ссылки проезжают под курсором), поэтому плашка обновляется, только когда он
/// перестал меняться на 70 мс, — иначе она мелькает. Прячется с небольшой задержкой, чтобы не мигать между ссылками.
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

    /// <summary>Плашка этого контейнера страниц (создаётся при первом обращении).</summary>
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
        Canvas.SetZIndex(_box, 1000); // страницы в контейнере переставляются наверх — плашка всё равно над ними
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

    /// <summary>Новый адрес под курсором (пусто — курсор ушёл со ссылки).</summary>
    public void Set(string? text)
    {
        _pending = text;
        _settle.Stop();
        _settle.Start();
    }

    /// <summary>Спрятать сразу (переключили вкладку).</summary>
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
        _text.MaxWidth = Math.Max(160, _host.ActualWidth * 0.6); // до 60 % страницы, как в WPF-версии
        if (!_shown) Motion.Fade(_box, 1, Motion.HoverIn);
        _shown = true;
    }
}
