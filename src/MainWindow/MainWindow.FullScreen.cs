using System.Numerics;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;

namespace MyBrowser.Next;

// F11 full screen: the short label "how to leave" and the panel with tabs, address and bookmarks that slides out when the cursor is pushed against
// the top edge. The full screen itself is in MainWindow.xaml.cs (UpdateFullScreen).
public sealed partial class MainWindow
{
    private static readonly TimeSpan FullScreenHintTime = TimeSpan.FromSeconds(2);

    private Grid _fullScreenHint = null!;
    private DispatcherQueueTimer? _fullScreenHintTimer;
    private int _fullScreenHintVersion;

    /// <summary>Built with the window, not on the first F11: glass follows only a card that is already loaded.</summary>
    private void BuildFullScreenHint()
    {
        const double radius = 12;
        var body = new Border
        {
            Background = new SolidColorBrush(Look.MenuBg), BorderBrush = new SolidColorBrush(Look.Line2), BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(radius), Padding = new Thickness(18, 10, 18, 11),
            Child = new TextBlock { Text = L.T("main_window.full_screen_exit"), FontSize = 14, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.Text) },
        };
        var shadow = new Border { IsHitTestVisible = false };
        Glass.Attach(shadow, body, radius, Look.MenuBg, PanelShadow.Attach(shadow, radius, Look.MenuBg));
        var hint = _fullScreenHint = new Grid
        {
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 18, 0, 0),
            IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        };
        hint.Children.Add(shadow);
        hint.Children.Add(body);
        Grid.SetRowSpan(hint, 4);
        Grid.SetColumnSpan(hint, 2);
        Root.Children.Add(hint);
    }

    private void ShowFullScreenHint()
    {
        var hint = _fullScreenHint;
        ++_fullScreenHintVersion;
        hint.Visibility = Visibility.Visible;
        Motion.SetOpacity(hint, 0);
        // Only fades: glass measures the card while it is shifted and, as nothing is laid out afterwards, stayed beside it.
        Motion.Fade(hint, 1, Motion.Show);
        if (_fullScreenHintTimer == null)
        {
            _fullScreenHintTimer = DispatcherQueue.CreateTimer();
            _fullScreenHintTimer.Interval = FullScreenHintTime;
            _fullScreenHintTimer.IsRepeating = false;
            _fullScreenHintTimer.Tick += (_, _) => FadeFullScreenHint();
        }
        _fullScreenHintTimer.Stop();
        _fullScreenHintTimer.Start();

        void FadeFullScreenHint()
        {
            var mine = _fullScreenHintVersion;
            Motion.Fade(hint, 0, TimeSpan.FromMilliseconds(250), () => { if (mine == _fullScreenHintVersion) hint.Visibility = Visibility.Collapsed; });
        }
    }

    /// <summary>Full screen is left: the label goes at once.</summary>
    private void HideFullScreenHint()
    {
        _fullScreenHintVersion++;
        _fullScreenHintTimer?.Stop();
        _fullScreenHint.Visibility = Visibility.Collapsed;
    }

    // ───────────────────────────── the panel at the top edge ─────────────────────────────

    private static readonly TimeSpan PeekTick = TimeSpan.FromMilliseconds(50), PeekShowDelay = TimeSpan.FromMilliseconds(200), PeekHideDelay = TimeSpan.FromMilliseconds(350);

    /// <summary>Opaque backing: the bars themselves are transparent and lie on the window frame, which the page covers in full screen.</summary>
    private Border _peekBack = null!;
    private bool _peek;
    private int _peekVersion;
    private DispatcherQueueTimer? _peekTimer;
    private DateTime? _peekSince;
    /// <summary>Opened by a key, not by the cursor: stays at least until then.</summary>
    private DateTime _peekUntil;

    private FrameworkElement[] PeekParts => [_peekBack, _titleBar, _toolbar, _bookmarksBar];

    /// <summary>Right above the page, below the bars: called after the page is added to the window and before them.</summary>
    private void BuildPeek()
    {
        _peekBack = new Border { BorderBrush = Look.Brush(Look.Line2), BorderThickness = new Thickness(0, 0, 0, 1), Visibility = Visibility.Collapsed };
        Grid.SetRowSpan(_peekBack, 3);
        Grid.SetColumnSpan(_peekBack, 2);
        Root.Children.Add(_peekBack);
    }

    /// <summary>F11 is on: watch the cursor. A page gives no mouse events to the window, so it is polled, as for the edge panel.</summary>
    private void WatchPeek(bool on)
    {
        if (!on)
        {
            _peekTimer?.Stop();
            HidePeek(animate: false);
            return;
        }
        if (_peekTimer == null)
        {
            _peekTimer = DispatcherQueue.CreateTimer();
            _peekTimer.Interval = PeekTick;
            _peekTimer.Tick += (_, _) => PeekTicked();
        }
        _peekSince = null;
        _peekTimer.Start();
    }

    private void PeekTicked()
    {
        if (_closed || !_browserFullScreen) { _peekTimer?.Stop(); return; }
        if (_fullScreenView != null || !Shown || !Native.GetWindowRect(_hwnd, out var window)) { _peekSince = null; return; }
        var p = Native.Cursor();
        var over = p.X >= window.Left && p.X < window.Right && p.Y >= window.Top;
        var now = DateTime.UtcNow;
        bool wanted;
        if (!_peek) wanted = over && p.Y <= window.Top + 1 && !Native.MouseButtonDown() && Native.GetForegroundWindow() == _hwnd;
        else
        {
            var height = (_peekBack.ActualHeight + 10) * (Root.XamlRoot?.RasterizationScale ?? 1);
            wanted = !(over && p.Y < window.Top + height) && now >= _peekUntil && !HoldsPeek();
        }
        if (!wanted) { _peekSince = null; return; }
        _peekSince ??= now;
        if (now - _peekSince < (_peek ? PeekHideDelay : PeekShowDelay)) return;
        if (_peek) HidePeek(animate: true); else ShowPeek();
    }

    /// <summary>The panel is in use though the cursor is not on it: typing an address, a drag, something opened from it.</summary>
    private bool HoldsPeek() =>
        Native.MouseButtonDown() || _drag != null || _panels.Count > 0 || _suggestShown || CardOpen || _dialogs is { IsOpen: true }
        || AddressFocused && Native.GetForegroundWindow() == _hwnd
        || Root.XamlRoot is { } root && VisualTreeHelper.GetOpenPopupsForXamlRoot(root).Any(x => x.Child is FlyoutPresenter or MenuFlyoutPresenter);

    /// <summary>One of the cards that open from the bars is over the page.</summary>
    private bool CardOpen => _history is { IsOpen: true } || _downloadsPanel is { IsOpen: true } || _notifyPanel is { IsOpen: true } || _extPanel is { IsOpen: true } || _extPopup != null;

    /// <summary>Slides the bars out over the page; the page does not move.</summary>
    /// <param name="byKey">There may be no cursor on it: give time to see it.</param>
    private void ShowPeek(bool byKey = false)
    {
        if (!_browserFullScreen || _fullScreenView != null) return;
        if (byKey) _peekUntil = DateTime.UtcNow.AddSeconds(1.5);
        if (_peek) return;
        _peek = true;
        _peekSince = null;
        var version = ++_peekVersion;
        HideFullScreenHint();
        var color = ColorText.Parse(_ui.FrameColor, Look.Bar);
        _peekBack.Background = Look.Brush(Windows.UI.Color.FromArgb(255, color.R, color.G, color.B));
        _peekBack.Visibility = _titleBar.Visibility = _toolbar.Visibility = Visibility.Visible;
        UpdateBookmarksBar();
        Root.UpdateLayout(); // the height of the panel, and tabs opened while the strip was hidden
        _strip.Relayout();
        var up = new Vector3(0, -(float)_peekBack.ActualHeight, 0);
        foreach (var part in PeekParts)
        {
            Motion.SetTranslation(part, up);
            // Set once more at the end: after an animation the element may still report the old place, and suggestions and folders are laid out by it.
            Motion.Translate(part, Vector3.Zero, Motion.Show, () => { if (version == _peekVersion) Motion.SetTranslation(part, Vector3.Zero); });
        }
    }

    private void HidePeek(bool animate)
    {
        if (!_peek) return;
        _peek = false;
        _peekSince = null;
        _peekUntil = default;
        var version = ++_peekVersion;
        CloseOverlays();
        // The keyboard must not stay in a hidden bar.
        if (Root.XamlRoot is { } root && FocusManager.GetFocusedElement(root) is DependencyObject focused && PeekParts.Any(x => IsInside(focused, x))) RejectAddressFocus();
        void Collapse()
        {
            if (version != _peekVersion) return; // opened again or full screen is left meanwhile
            foreach (var part in PeekParts)
            {
                part.Visibility = Visibility.Collapsed;
                Motion.SetTranslation(part, Vector3.Zero);
            }
        }
        if (!animate) { Collapse(); return; }
        var up = new Vector3(0, -(float)_peekBack.ActualHeight, 0);
        foreach (var part in PeekParts) Motion.Translate(part, up, Motion.Hide, part == _peekBack ? Collapse : null);
    }
}
