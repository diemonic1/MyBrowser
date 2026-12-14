using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Дополнительные приложения: на обеих панелях они спрятаны за кнопкой «⋯» (горизонтальное троеточие).
/// Кнопка видна, только если такие приложения есть; на ней — сумма их непрочитанных.
/// </summary>
public sealed class ExtraApps : Notify
{
    public ObservableCollection<PinnedSite> Items { get; } = new();

    public ExtraApps()
    {
        Items.CollectionChanged += (_, e) =>
        {
            if (e.OldItems != null) foreach (PinnedSite s in e.OldItems) s.PropertyChanged -= OnSiteChanged;
            if (e.NewItems != null) foreach (PinnedSite s in e.NewItems) s.PropertyChanged += OnSiteChanged;
            if (e.Action == NotifyCollectionChangedAction.Reset)
                foreach (var s in Items) { s.PropertyChanged -= OnSiteChanged; s.PropertyChanged += OnSiteChanged; }
            Refresh();
        };
    }

    private void OnSiteChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PinnedSite.Badge) or nameof(PinnedSite.IsAlive) or nameof(PinnedSite.IsInPopup)) Refresh();
    }

    private void Refresh()
    {
        Raise(nameof(Badge));
        Raise(nameof(BadgeText));
        Raise(nameof(HasBadge));
        Raise(nameof(HasAny));
        Raise(nameof(AnyAlive));
        Raise(nameof(AnyInPopup));
    }

    public int Badge => Items.Sum(s => s.Badge);
    public string BadgeText => Badge > 99 ? "99+" : Badge.ToString();
    public bool HasBadge => Badge > 0;
    public bool HasAny => Items.Count > 0;
    /// <summary>Хотя бы одно дополнительное приложение загружено в память.</summary>
    public bool AnyAlive => Items.Any(s => s.IsAlive);
    public bool AnyInPopup => Items.Any(s => s.IsInPopup);
}

/// <summary>
/// Всплывающий список при наведении: открывается, когда курсор над кнопкой, и закрывается,
/// когда курсор ушёл и с кнопки, и со списка (с небольшой задержкой, чтобы успеть перейти).
/// </summary>
public sealed class HoverFlyout
{
    private readonly FrameworkElement _anchor;
    private readonly Popup _popup;
    private readonly DispatcherTimer _timer = new(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(80) };
    private DateTime? _outSince;

    public HoverFlyout(FrameworkElement anchor, Popup popup)
    {
        _anchor = anchor;
        _popup = popup;
        _anchor.MouseEnter += (_, _) => Open();
        // Пока открыто контекстное меню приложения из списка, список не закрывается (курсор при этом над меню).
        _popup.Opened += (_, _) =>
        {
            if (_popup.Child is not FrameworkElement c || _menuWired) return;
            _menuWired = true;
            c.ContextMenuOpening += (_, _) => _menuOpen = true;
            c.ContextMenuClosing += (_, _) => { _menuOpen = false; _outSince = null; };
        };
        _timer.Tick += (_, _) =>
        {
            if (!_popup.IsOpen) { _timer.Stop(); return; }
            if (Over()) { _outSince = null; return; }
            if ((_outSince ??= DateTime.UtcNow) < DateTime.UtcNow - TimeSpan.FromMilliseconds(350)) Close();
        };
    }

    public bool IsOpen => _popup.IsOpen;

    private bool _menuWired, _menuOpen;

    private bool Over()
    {
        if (_menuOpen) return true;
        var p = Native.Cursor();
        if (Native.ElementRect(_anchor) is { } a && a.Inflate(2).Contains(p)) return true;
        return _popup.Child is FrameworkElement c && Native.ElementRect(c) is { } r && r.Inflate(2).Contains(p);
    }

    /// <summary>Курсор над кнопкой «⋯» (в пикселях экрана).</summary>
    public bool AnchorContains(Native.POINT p) => Native.ElementRect(_anchor) is { } a && a.Contains(p);

    /// <summary>Курсор над списком (в пикселях экрана).</summary>
    public bool Contains(Native.POINT p) =>
        _popup.IsOpen && _popup.Child is FrameworkElement c && Native.ElementRect(c) is { } r && r.Inflate(4).Contains(p);

    public void Open()
    {
        _outSince = null;
        _popup.IsOpen = true;
        _timer.Start();
    }

    public void Close()
    {
        _popup.IsOpen = false;
        _timer.Stop();
    }
}

/// <summary>
/// Перетаскивание файлов над панелями: пока что-то тащат, событий мыши у окон нет, поэтому приложение под курсором
/// ищем по координатам, а подсветку под ним ставим сами.
/// </summary>
public static class DragHit
{
    /// <summary>Приложение списка (боковой или всплывающей панели), над иконкой которого курсор.</summary>
    public static PinnedSite? SiteAt(System.Windows.Controls.ItemsControl list, Native.POINT p)
    {
        if (!list.IsVisible) return null;
        foreach (var item in list.Items)
            if (item is PinnedSite site && list.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement cell
                && Native.ElementRect(cell) is { } r && r.Contains(p))
                return site;
        return null;
    }

    /// <summary>Подсвечивает иконку приложения так же, как при наведении курсора (null — снять подсветку).</summary>
    public static void Highlight(System.Windows.Controls.ItemsControl list, PinnedSite? site, System.Windows.Media.Brush brush)
    {
        foreach (var item in list.Items)
        {
            if (list.ItemContainerGenerator.ContainerFromItem(item) is not System.Windows.Controls.ContentPresenter cell) continue;
            if (cell.ContentTemplate?.FindName("Highlight", cell) is not System.Windows.Controls.Border b) continue;
            if (item == site && site != null) b.Background = brush;
            else b.ClearValue(System.Windows.Controls.Border.BackgroundProperty); // вернуть подсветку из шаблона (наведение мышью)
        }
    }
}
