using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MyBrowser.Next;

// Окно другого профиля (docs/ARCHITECTURE.md, п. 77): дополнительное окно, чей владелец страниц — OtherProfile.Context. «+», строка адреса, ссылки,
// история и загрузки в нём — того профиля. Закладок, приложений, уведомлений, расширений и синхронизации нет; настройки открываются в обычном окне.
// Окно, как и каждая его вкладка, само держит профиль; закрыли всё — профиль отпускается, с паролем — запечатывается. После перезапуска не возвращается.
public sealed partial class MainWindow
{
    /// <summary>Окно другого профиля.</summary>
    internal bool IsOther => _owner?.Other != null;

    /// <summary>Приложения этого окна: в окне другого профиля их нет — они открытого.</summary>
    private IReadOnlyList<Site> AppsHere => IsOther || Session.Profile == null ? [] : Apps.All;

    /// <summary>Чьим будет новое окно, открытое из этого: из окна другого профиля — его же; null — обычным.</summary>
    private ProfileInfo? SameOwner => IsOther ? WindowContext.Profile : null;

    // ───────────────────────────── открыть ─────────────────────────────

    /// <summary>«Открыть в другом окне» у профиля в меню: ещё одно окно этого профиля. Открытого — обычное, с паролем — сначала пароль.</summary>
    private void OpenProfileWindow(ProfileInfo p)
    {
        if (App.IsExiting || App.IsSwitching || Session.Profile == null) return;
        if (p == Session.Profile) OpenWindow(from: this);
        else if (p.HasPassword && !OtherProfiles.IsUnlocked(p.Id)) _ = UnlockWindowAsync(p);
        else OpenWindow(from: this, profile: p);
    }

    private async Task UnlockWindowAsync(ProfileInfo p)
    {
        var seat = new object(); // держит профиль, пока у него нет ни окна, ни вкладки
        try
        {
            if (await OtherProfiles.UnlockAsync(p, seat, forWindow: true) is not { Other: { } other } context) return;
            try
            {
                // Пока вводили пароль, программу могли попросить выйти: тогда профиль просто запечатается.
                if (!App.IsExiting && !context.IsClosed) OpenWindow(from: _closed ? null : this, profile: p);
            }
            finally { other.Leave(seat); }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Меню по правой кнопке на профиле. Прежнее меню к этому времени закрылось: два сразу WinUI не показывает.</summary>
    private void ShowProfileItemMenu(ProfileInfo p)
    {
        var (cursor, corner) = (Native.Cursor(), Native.ElementRect(Root, _hwnd));
        var k = Root.XamlRoot?.RasterizationScale ?? 1;
        var at = new Windows.Foundation.Point((cursor.X - corner.Left) / k, (cursor.Y - corner.Top) / k);
        DispatcherQueue.TryEnqueue(Microsoft.UI.Dispatching.DispatcherQueuePriority.Low, () =>
        {
            if (_closed || Root.XamlRoot == null) return;
            Hint.HideNow();
            Look.Menu([new(L.T("profiles.menu.open_in_window"), false, () => OpenProfileWindow(p)) { Glyph = "\uE737" }])
                .ShowAt(Root, new FlyoutShowOptions { Position = at, Placement = FlyoutPlacementMode.BottomEdgeAlignedLeft });
        });
    }

    // ───────────────────────────── вид ─────────────────────────────

    private Border? _ownerChip;
    private Grid _ownerChipBadge = null!;
    private TextBlock _ownerChipName = null!;
    private string _ownerShown = "";

    /// <summary>Справа от строки адреса, на месте кнопок расширений, — чьё это окно: аватарка и имя на цвете профиля. Щелчок — меню профилей.</summary>
    private void BuildOwnerChip(Grid bar)
    {
        if (!IsOther) return;
        _ownerChipBadge = new Grid { VerticalAlignment = VerticalAlignment.Center };
        _ownerChipName = new TextBlock
        {
            FontSize = 13, FontFamily = Look.UiFont, Foreground = Look.Brush(Look.Text), MaxWidth = 150, TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(7, 0, 0, 0),
        };
        var row = new StackPanel { Orientation = Orientation.Horizontal };
        row.Children.Add(_ownerChipBadge);
        row.Children.Add(_ownerChipName);
        _ownerChip = new Border
        {
            Height = 28, CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Padding = new Thickness(4, 0, 12, 0), Child = row,
        };
        var button = new HandGrid { Margin = new Thickness(8, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        button.Children.Add(_ownerChip);
        Motion.AttachPress(button);
        button.Tapped += (_, e) => { e.Handled = true; ShowProfileMenu(); };
        Hint.Attach(button, () => L.T("profiles.window_tip", ("name", WindowContext.Name)), this, () => HintSide.Below);
        Grid.SetColumn(button, 5);
        bar.Children.Add(button);
        ShowOwner();
    }

    /// <summary>Имя, цвет и аватарка профиля окна — такие, какие сейчас. Не менялись — ничего не перерисовывается.</summary>
    private void ShowOwner()
    {
        if (_owner is not { Other: not null, Profile: { } p } || _ownerChip == null) return;
        var avatar = ProfileStore.AvatarPath(p.Id);
        var color = ProfileColor.Of(p);
        var picture = File.Exists(avatar) ? File.GetLastWriteTimeUtc(avatar).Ticks.ToString() : p.Name + "|" + color;
        if (_ownerShown != picture)
        {
            _ownerShown = picture;
            _ownerChipBadge.Children.Clear();
            _ownerChipBadge.Children.Add(ProfileBadge.Create(p, 20));
            ShowProfileBadge(p);
        }
        _ownerChipName.Text = p.Name;
        var c = ColorText.Parse(color, Look.Muted);
        _ownerChip.Background = Look.Brush(Color.FromArgb(0x38, c.R, c.G, c.B));
        _ownerChip.BorderBrush = Look.Brush(Color.FromArgb(0xB0, c.R, c.G, c.B));
        if (_active == null) SetTitle(StartTitle);
    }

    /// <summary>Заголовок окна со стартовой страницей: у окна другого профиля — его имя.</summary>
    private string StartTitle => IsOther ? WindowContext.Name + TitleSuffix : "MyBrowser";

    /// <summary>История другого профиля читается с диска, когда понадобится впервые: панель открывается, как только прочитана.</summary>
    private async Task ShowHistoryWhenReadAsync()
    {
        try
        {
            if (_owner?.Other is not { } other) return;
            await other.ReadyAsync();
            if (!_closed && _owner?.Other == other && other.LiveHistory != null && _history is { IsOpen: false }) ToggleHistory();
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    // ───────────────────────────── закрыть ─────────────────────────────

    /// <summary>Закрывает эти окна. Других на экране не осталось, а основное спрятано крестиком — оно показывается: иначе программа закрылась бы вместе с ними.</summary>
    private static void CloseWindows(List<MainWindow> windows)
    {
        if (windows.Count == 0) return;
        if (!App.IsExiting && Primary is { _closedAway: true } p && !All.Any(w => !windows.Contains(w) && !w._closed && (w.AppWindow.IsVisible || w._inTray))) p.BringToFront();
        foreach (var w in windows)
            try { w.Close(); }
            catch (Exception ex) { Journal.Log(ex); }
    }

    private static List<MainWindow> WindowsOf(TabContext context) => All.Where(w => !w._closed && w._owner == context).ToList();

    /// <summary>
    /// Движок профиля без пароля падает раз за разом: в его окнах больше ничего не открыть. Они закрываются, а их вкладки можно вернуть через
    /// Ctrl+Shift+T в обычном окне.
    /// </summary>
    internal static void CloseBrokenWindows(TabContext context)
    {
        var windows = WindowsOf(context);
        if (context.Profile is { } p && OtherProfileTabs.CanRemember(p))
            RememberIn(Primary, windows.SelectMany(w => w._closedTabs.Where(t => t.Other == p).Select(t => (p, t.Url)).Concat(w.SavedTabs().Select(t => (p, t.Url)))));
        CloseWindows(windows);
    }

    private static void RememberIn(MainWindow? window, IEnumerable<(ProfileInfo Profile, string Url)> tabs)
    {
        if (window == null) return;
        foreach (var (p, url) in tabs) window._closedTabs.Add((url, TabContext.Open, p));
        if (window._closedTabs.Count > ClosedTabsMax) window._closedTabs.RemoveRange(0, window._closedTabs.Count - ClosedTabsMax);
    }

    // ───────────────────────────── профиль делают основным ─────────────────────────────

    private static readonly WindowHandover Handover = new();

    private IEnumerable<BrowserTab> SavedTabs() => _strip.Tabs.Where(t => !t.IsSettings && IsSaved(t.Url));

    /// <summary>
    /// Этот профиль сейчас откроется в обычных окнах: его собственные закрываются, а вкладки и места запоминаются до <see cref="RestoreWindows"/> — там
    /// они вернутся обычными окнами. Без ожиданий: на экране одно сменяется другим.
    /// </summary>
    internal static void HandOverWindows(ProfileInfo p)
    {
        var windows = All.Where(w => !w._closed && w._owner is { Other: not null } o && o.Profile == p).ToList();
        if (windows.Count == 0) return;
        foreach (var w in windows)
            try { Handover.Keep(p.Id, [w.StateNow()]); }
            catch (Exception ex) { Journal.Log(ex); }
        CloseWindows(windows);
    }

    private WindowState StateNow()
    {
        RememberPlace();
        var tabs = SavedTabs().ToList();
        return new WindowState
        {
            Place = _place, InTray = _inTray, Minimized = _presenter.State == Microsoft.UI.Windowing.OverlappedPresenterState.Minimized,
            Front = _lastActive == this, Active = _active != null ? tabs.IndexOf(_active) : -1,
            Tabs = tabs.Select(t => new TabState { Id = t.Id, Url = t.Url, Title = t.Title, Reaction = t.Reaction }).ToList(),
        };
    }

    /// <summary>Открыт другой профиль, а не тот, чьи окна закрыли: их вкладки — в Ctrl+Shift+T. С паролем — никуда.</summary>
    private static void DropHandover() => RememberIn(Primary, Handover.Drop(Session.Config.Profiles).Where(t => t.Profile != Session.Profile));
}
