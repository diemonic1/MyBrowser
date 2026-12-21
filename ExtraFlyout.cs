using System.Numerics;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using WinRT.Interop;
using WinUIEx;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

/// <summary>
/// Список дополнительных приложений за кнопкой «⋯»: карточка с иконками в столбик рядом с кнопкой, на обеих панелях.
/// Своё окно (поверх всех, без фокуса, сквозное для мыши вне карточки): всплывающая панель — маленькое окно, список
/// не поместился бы в нём. Когда его открывать и закрывать — решает EdgeController (наведение на кнопку и на карточку).
/// </summary>
public sealed class ExtraFlyout : Window
{
    private const double Pad = 18, Inner = 6, SlideDistance = 10;

    private readonly nint _hwnd;
    private readonly Grid _scaled = new() { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
    private readonly Border _shadowHost = new() { IsHitTestVisible = false };
    private readonly Border _card = new();
    private readonly StackPanel _list = new();
    private readonly List<AppTile> _tiles = new();
    private volatile bool _shadowReady;
    private Native.RECT _hit;
    private Native.RECT _windowRect;
    private PixelFit _fit = null!;
    private int _version;

    public bool IsOpen { get; private set; }

    /// <summary>Приложение выбрано щелчком (список после этого закрывается).</summary>
    public event Action<Site>? SiteClicked;

    public ExtraFlyout()
    {
        Title = "MyBrowser — дополнительные приложения";
        SystemBackdrop = new TransparentTintBackdrop();
        _card.Child = _list;
        _scaled.Children.Add(_shadowHost);
        _scaled.Children.Add(_card);
        var root = new Grid { Background = new SolidColorBrush(Colors.Transparent) };
        root.Children.Add(_scaled);
        Content = root;
        _hwnd = WindowNative.GetWindowHandle(this);
        _fit = new PixelFit(_scaled);
        AppWindow.IsShownInSwitchers = false;
        if (AppWindow.Presenter is OverlappedPresenter op)
        {
            op.SetBorderAndTitleBar(false, false);
            op.IsResizable = false;
            op.IsMaximizable = false;
            op.IsMinimizable = false;
            op.IsAlwaysOnTop = true;
        }
        Native.MakeOverlay(_hwnd, noActivate: true);
        Native.SetClickThrough(_hwnd, true);
        // Список открыли на мониторе с другим масштабом: окно — обратно на посчитанное место.
        DpiGuard.Attach(_hwnd, () => IsOpen ? _windowRect : null);
        AppWindow.Show(false);
        Native.Cloak(_hwnd, true);
        Motion.SetOpacity(_scaled, 0);
    }

    /// <summary>Карточка (без места под тень) на экране — читает и поток хука мыши.</summary>
    public bool HitTest(Native.POINT p) => IsOpen && _hit.Contains(p);

    public Native.RECT CardRect => _hit;

    public void SetInteractive(bool on) => Native.SetClickThrough(_hwnd, !on);

    /// <summary>Иконка списка под курсором (файлы тащат над списком).</summary>
    public AppTile? TileAt(Native.POINT p) => IsOpen ? _tiles.FirstOrDefault(t => t.ScreenRect(_hwnd).Contains(p)) : null;

    /// <summary>
    /// Открывает список рядом с кнопкой <paramref name="anchor"/> (пиксели экрана) со стороны, куда смотрит панель.
    /// <paramref name="scale"/> — масштаб панели (у всплывающей — «размер панели», у боковой — 1).
    /// </summary>
    public void Open(IReadOnlyList<Site> extras, TileLook look, double scale, Native.Monitor m, Native.RECT anchor, EdgeSide side, double radius)
    {
        _version++;
        foreach (var t in _tiles) t.Detach();
        _tiles.Clear();
        _list.Children.Clear();
        var hint = side switch { EdgeSide.Right => HintSide.Left, _ => HintSide.Right };
        var l = look.ForFlyout(this, hint);
        foreach (var site in extras)
        {
            var tile = new AppTile(site, l);
            tile.Clicked += () => SiteClicked?.Invoke(site);
            tile.ContextRequested += AppMenu.Show;
            _tiles.Add(tile);
            _list.Children.Add(tile.Cell);
        }

        var cardW = l.CellWidth + 2 * Inner;
        var cardH = extras.Count * l.CellHeight + 2 * Inner;
        _card.Padding = new Thickness(Inner);
        _card.Width = cardW;
        _card.Height = cardH;
        _card.Margin = new Thickness(Pad);
        _card.CornerRadius = new CornerRadius(radius);
        _card.Background = new SolidColorBrush(ColorText.Lighten(look.PanelColor, 6));
        _shadowHost.Width = cardW;
        _shadowHost.Height = cardH;
        _shadowHost.Margin = _card.Margin;
        _shadowHost.HorizontalAlignment = HorizontalAlignment.Left;
        _shadowHost.VerticalAlignment = VerticalAlignment.Top;
        if (!_shadowReady)
        {
            _shadowReady = true;
            PanelShadow.Attach(_shadowHost, radius, ColorText.Lighten(look.PanelColor, 6));
        }

        var totalW = cardW + 2 * Pad;
        var totalH = cardH + 2 * Pad;
        _scaled.Width = totalW;
        _scaled.Height = totalH;
        _fit.Set(scale, m.Scale); // единица — scale × масштаб монитора, даже пока WinUI не заметил переезд

        // Место: рядом с кнопкой, со стороны экрана, куда смотрит панель; не за краем рабочей области.
        var f = scale * m.Scale;
        int cw = (int)Math.Ceiling(cardW * f), ch = (int)Math.Ceiling(cardH * f), gap = (int)Math.Round(8 * f), pad = (int)Math.Round(Pad * f);
        int cx, cy;
        var midX = (anchor.Left + anchor.Right) / 2;
        var midY = (anchor.Top + anchor.Bottom) / 2;
        switch (side)
        {
            case EdgeSide.Right: cx = anchor.Left - gap - cw; cy = midY - ch / 2; break;
            case EdgeSide.Top: cx = midX - cw / 2; cy = anchor.Bottom + gap; break;
            case EdgeSide.Bottom: cx = midX - cw / 2; cy = anchor.Top - gap - ch; break;
            default: cx = anchor.Right + gap; cy = midY - ch / 2; break;
        }
        var work = m.Work;
        cx = Math.Clamp(cx, work.Left, Math.Max(work.Left, work.Right - cw));
        cy = Math.Clamp(cy, work.Top, Math.Max(work.Top, work.Bottom - ch));
        _hit = new Native.RECT { Left = cx, Top = cy, Right = cx + cw, Bottom = cy + ch };
        _windowRect = new Native.RECT { Left = cx - pad, Top = cy - pad, Right = cx + cw + pad, Bottom = cy + ch + pad };
        Native.PlaceTopmost(_hwnd, _windowRect.Left, _windowRect.Top, _windowRect.Width, _windowRect.Height);
        DpiGuard.Recheck(_hwnd, _windowRect);
        Native.Cloak(_hwnd, false);

        IsOpen = true;
        var from = side switch
        {
            EdgeSide.Right => new Vector3((float)SlideDistance, 0, 0),
            EdgeSide.Top => new Vector3(0, (float)-SlideDistance, 0),
            EdgeSide.Bottom => new Vector3(0, (float)SlideDistance, 0),
            _ => new Vector3((float)-SlideDistance, 0, 0),
        };
        Motion.SetOpacity(_scaled, 0);
        Motion.SetTranslation(_scaled, from);
        Motion.Fade(_scaled, 1, Motion.Show);
        Motion.Translate(_scaled, Vector3.Zero, Motion.Show);
    }

    public void Dismiss()
    {
        if (!IsOpen) return;
        IsOpen = false;
        Hint.HideNow();
        SetInteractive(false);
        var v = ++_version;
        Motion.Fade(_scaled, 0, Motion.Hide, () =>
        {
            if (v == _version) Native.Cloak(_hwnd, true);
        });
    }

    public void Shutdown()
    {
        foreach (var t in _tiles) t.Detach();
        try { Dismiss(); Close(); } catch { /* выход */ }
    }
}
