using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace MyBrowser.Next;

// Another profile's window (docs/ARCHITECTURE.md, item 77): an extra window whose page owner is OtherProfile.Context. "+", address bar, links,
// history and downloads in it are that profile's. No bookmarks, apps, notifications, extensions or sync; settings open in a regular window.
// The window, like each of its tabs, holds the profile itself; everything closed — the profile is released, sealed if it has a password. Not restored after restart.
public sealed partial class MainWindow
{
    /// <summary>Another profile's window.</summary>
    internal bool IsOther => _owner?.Other != null;

    /// <summary>This window's apps: another profile's window has none — they belong to the open one.</summary>
    private IReadOnlyList<Site> AppsHere => IsOther || Session.Profile == null ? [] : Apps.All;

    /// <summary>Whose a new window opened from this one is: from another profile's window — the same; null — a regular one.</summary>
    private ProfileInfo? SameOwner => IsOther ? WindowContext.Profile : null;

    // ───────────────────────────── open ─────────────────────────────

    /// <summary>"Open in another window" of a profile in the menu: one more window of that profile. Of the open one — a regular one, with a password — password first.</summary>
    private void OpenProfileWindow(ProfileInfo p)
    {
        if (App.IsExiting || App.IsSwitching || Session.Profile == null) return;
        if (p == Session.Profile) OpenWindow(from: this);
        else if (p.HasPassword && !OtherProfiles.IsUnlocked(p.Id)) _ = UnlockWindowAsync(p);
        else OpenWindow(from: this, profile: p);
    }

    private async Task UnlockWindowAsync(ProfileInfo p)
    {
        var seat = new object(); // holds the profile while it has neither window nor tab
        try
        {
            if (await OtherProfiles.UnlockAsync(p, seat, forWindow: true) is not { Other: { } other } context) return;
            try
            {
                // While the password was being typed, the program could be asked to exit: then the profile is just sealed.
                if (!App.IsExiting && !context.IsClosed) OpenWindow(from: _closed ? null : this, profile: p);
            }
            finally { other.Leave(seat); }
        }
        catch (Exception ex) { Journal.Log(ex); }
    }

    /// <summary>Right-click menu on a profile. The previous menu has closed by then: WinUI does not show two at once.</summary>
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

    // ───────────────────────────── appearance ─────────────────────────────

    private Border? _ownerChip;
    private Grid _ownerChipBadge = null!;
    private TextBlock _ownerChipName = null!;
    private string _ownerShown = "";

    /// <summary>Right of the address bar, in place of extension buttons — whose window this is: avatar and name on the profile color. Click — profile menu.</summary>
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

    /// <summary>The window profile's name, color and avatar — as they are now. Unchanged — nothing is redrawn.</summary>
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

    /// <summary>Title of a window with the start page: another profile's window shows its name.</summary>
    private string StartTitle => IsOther ? WindowContext.Name + TitleSuffix : "MyBrowser";

    /// <summary>Another profile's history is read from disk when first needed: the panel opens once it is read.</summary>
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

    // ───────────────────────────── close ─────────────────────────────

    /// <summary>Closes these windows. No others left on screen and the primary one is hidden by the cross — it is shown: otherwise the program would close with them.</summary>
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
    /// The engine of a profile without a password crashes again and again: nothing more can be opened in its windows. They close, and their tabs can be restored with
    /// Ctrl+Shift+T in a regular window.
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

    // ───────────────────────────── the profile is made the main one ─────────────────────────────

    private static readonly WindowHandover Handover = new();

    private IEnumerable<BrowserTab> SavedTabs() => _strip.Tabs.Where(t => !t.IsSettings && IsSaved(t.Url));

    /// <summary>
    /// This profile is about to open in regular windows: its own windows close, and tabs and places are remembered until <see cref="RestoreWindows"/> — there
    /// they return as regular windows. No waits: one replaces the other on screen.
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

    /// <summary>A different profile was opened, not the one whose windows were closed: their tabs go to Ctrl+Shift+T. With a password — nowhere.</summary>
    private static void DropHandover() => RememberIn(Primary, Handover.Drop(Session.Config.Profiles).Where(t => t.Profile != Session.Profile));
}
