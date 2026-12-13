using System.Windows;
using Microsoft.Web.WebView2.Wpf;

namespace MyBrowser;

/// <summary>
/// Страница (WebView2), которая сообщает движку своё место, только когда оно на самом деле изменилось.
/// WPF (HwndHost) зовёт OnWindowPositionChanged после ЛЮБОЙ перекладки окна — добавилась вкладка, сменилась ширина
/// вкладок, у фоновой вкладки пришли заголовок или иконка, — даже если страница не сдвинулась ни на пиксель.
/// WebView2 на каждый такой вызов заново задаёт движку размер и зовёт NotifyParentWindowPositionChanged, и движок
/// изредка пропускает при этом кадр: открытая страница мигала (белым или чёрным — цветом окна под ней).
/// </summary>
public sealed class PageView : WebView2
{
    /// <summary>Что сообщили движку в прошлый раз: место внутри окна и где окно на экране.</summary>
    private (Rect Box, Point Screen)? _last;

    public PageView()
    {
        // Страницу показали после скрытия или перенесли в другое окно (то же место внутри нового окна —
        // это другое место на экране): следующее место сообщаем движку обязательно.
        IsVisibleChanged += (_, _) => _last = null;
        PresentationSource.AddSourceChangedHandler(this, (_, _) => _last = null);
    }

    protected override void OnWindowPositionChanged(Rect rcBoundingBox)
    {
        // Страницы движка ещё нет: сообщать некому — запоминать нечего (при её создании место сообщается заново).
        if (!HasPage)
        {
            _last = null;
            base.OnWindowPositionChanged(rcBoundingBox);
            return;
        }
        Point screen;
        try { screen = PointToScreen(new Point(0, 0)); }
        catch (InvalidOperationException) { screen = new Point(double.NaN, double.NaN); } // не в окне — сообщаем всегда
        var now = (rcBoundingBox, screen);
        if (_last == now) return;
        _last = now;
        base.OnWindowPositionChanged(rcBoundingBox);
    }

    /// <summary>Страница движка создана и жива (CoreWebView2 бросает исключение у закрытой страницы и после сбоя движка).</summary>
    private bool HasPage
    {
        get
        {
            try { return CoreWebView2 != null; }
            catch { return false; }
        }
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        _last = null;
        base.OnDpiChanged(oldDpi, newDpi);
    }
}
