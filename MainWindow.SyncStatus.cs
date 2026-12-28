using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Значок синхронизации между устройствами на боковой панели и его окно: состояние, устройства, журнал.
// Зелёный — синхронизировано всё, кроме истории и вкладок (они цвет не меняют), белый — есть неотправленные правки или идёт, красный — ошибка. Синхронизация выключена — ничего этого не видно.
// Кнопки убраны (ShowQuickButtons) — тем же цветом рисуется кольцо вокруг значка профиля. В меню профиля пункт есть и тогда.
// Сама синхронизация — SyncHub.cs и Core/Sync.
public sealed partial class MainWindow
{
    private static readonly Color SyncOk = Color.FromArgb(255, 0x5B, 0xC4, 0x6A);
    private static readonly Color SyncBad = Color.FromArgb(255, 0xFF, 0x57, 0x57);

    private static readonly Color SyncBusy = Color.FromArgb(255, 0xFF, 0xFF, 0xFF);

    private Grid _syncButton = null!;
    /// <summary>Значок пункта «Синхронизация» в меню профиля: пока меню открыто, цвет меняется вместе с состоянием.</summary>
    private FontIcon? _syncMenuGlyph;
    /// <summary>Кольцо состояния вокруг значка профиля (значок 22, между ними — зазор).</summary>
    private readonly Microsoft.UI.Xaml.Shapes.Ellipse _syncRing = new()
    {
        Width = 28, Height = 28, StrokeThickness = 1.5, IsHitTestVisible = false, Visibility = Visibility.Collapsed,
        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
    };
    private FontIcon _syncGlyph = null!;
    private Flyout? _syncFlyout;
    private StackPanel? _syncBody;
    private bool _syncLogOpen;
    /// <summary>«Последняя проверка» и всё остальное, что сейчас нарисовано в окне: пока оно открыто, проходы частые, а журнал не должен прыгать.</summary>
    private TextBlock? _syncLast;
    private string _syncShown = "";

    private static Color SyncColor(SyncPhase phase) => phase switch
    {
        SyncPhase.Synced => SyncOk,
        SyncPhase.Error => SyncBad,
        _ => SyncBusy,
    };

    /// <summary>Кнопка над приложениями боковой панели; зовётся из BuildSidebar.</summary>
    private Grid BuildSyncButton()
    {
        _syncButton = Look.IconButton("", 38, 34, 15, "", ToggleSyncPopup);
        _syncGlyph = (FontIcon)_syncButton.Children[^1];
        _syncButton.HorizontalAlignment = HorizontalAlignment.Center;
        Hint.Attach(_syncButton, () => L.T("sync.button_tip", ("status", SyncInline())), this, () => SideHint);
        return _syncButton;
    }

    private void UpdateSyncButton()
    {
        if (!IsRegular) return; // в окнах инкогнито и другого профиля ни кнопки, ни кольца, ни пункта меню
        var phase = SyncHub.Phase;
        var color = SyncColor(phase);
        _syncButton.Visibility = phase == SyncPhase.Off ? Visibility.Collapsed : Visibility.Visible;
        _syncGlyph.Foreground = new SolidColorBrush(color);
        if (_syncMenuGlyph != null) _syncMenuGlyph.Foreground = new SolidColorBrush(color);
        _syncRing.Stroke = new SolidColorBrush(color);
        _syncRing.Visibility = SyncRingShown ? Visibility.Visible : Visibility.Collapsed;
        if (phase == SyncPhase.Off) _syncFlyout?.Hide();
        else if (_syncBody != null)
        {
            if (_syncLast != null && SyncShown() == _syncShown) _syncLast.Text = SyncLastText();
            else FillSyncPopup();
        }
    }

    /// <summary>Кнопки синхронизации нет — её состояние показывает кольцо вокруг значка профиля.</summary>
    private bool SyncRingShown => IsRegular && !_ui.ShowQuickButtons && SyncHub.Phase != SyncPhase.Off;

    /// <summary>Пункт меню профиля: стрелочки цвета состояния.</summary>
    private Look.MenuItem SyncMenuItem(Action click)
    {
        _syncMenuGlyph = new FontIcon
        {
            Glyph = _syncGlyph.Glyph, FontFamily = Look.IconFont, FontSize = 13, Foreground = new SolidColorBrush(SyncColor(SyncHub.Phase)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        return new(L.T("sync.title"), false, click) { Icon = _syncMenuGlyph, Tip = SyncTitle() };
    }

    /// <summary>Подсказка значка профиля; кольцо синхронизации показано — и её состояние.</summary>
    private string ProfileTip()
    {
        var profile = Session.Config.Profiles.Count > 1 ? L.T("main_window.profile_tip", ("name", Session.Profile?.Name))
            : L.T("main_window.profile_tip_single", ("name", Session.Profile?.Name));
        return SyncRingShown ? L.T("main_window.profile_tip_sync", ("profile", profile), ("status", SyncInline())) : profile;
    }

    private static string SyncTitle() => SyncHub.Phase switch
    {
        SyncPhase.Synced => L.T("sync.status.synced"),
        SyncPhase.Working => L.T("sync.status.working"),
        SyncPhase.Waiting => L.T("sync.status.waiting"),
        SyncPhase.Error => L.T("sync.status.error"),
        _ => L.T("sync.status.off"),
    };

    /// <summary>То же состояние внутри фразы: «Синхронизация: синхронизировано».</summary>
    private static string SyncInline() => SyncHub.Phase switch
    {
        SyncPhase.Synced => L.T("sync.status_inline.synced"),
        SyncPhase.Working => L.T("sync.status_inline.working"),
        SyncPhase.Waiting => L.T("sync.status_inline.waiting"),
        SyncPhase.Error => L.T("sync.status_inline.error"),
        _ => L.T("sync.status_inline.off"),
    };

    // ───────────────────────────── окно ─────────────────────────────

    private void ToggleSyncPopup()
    {
        Hint.HideNow();
        if (SyncHub.Phase == SyncPhase.Off) return; // выключили, пока меню профиля было открыто
        var anchor = _ui.ShowQuickButtons ? _syncButton : _profileButton;
        _syncBody = new StackPanel { Width = 364, Margin = new Thickness(18, 14, 18, 16) };
        var flyout = new Flyout
        {
            Placement = !_ui.ShowSidebarPanel ? FlyoutPlacementMode.BottomEdgeAlignedRight
                : anchor == _syncButton ? FlyoutPlacementMode.RightEdgeAlignedTop : FlyoutPlacementMode.BottomEdgeAlignedLeft,
            AreOpenCloseAnimationsEnabled = false, ShouldConstrainToRootBounds = true, // внутри окна: только так над кнопками курсор-рука (ARCHITECTURE.md, п. 38)
            Content = _syncBody,
        };
        var style = new Style(typeof(FlyoutPresenter));
        style.Setters.Add(new Setter(Control.BackgroundProperty, new SolidColorBrush(Color.FromArgb(255, 0x1A, 0x1A, 0x1A))));
        style.Setters.Add(new Setter(Control.BorderBrushProperty, new SolidColorBrush(Look.Line2)));
        style.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        style.Setters.Add(new Setter(Control.CornerRadiusProperty, new CornerRadius(12)));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(0)));
        style.Setters.Add(new Setter(FrameworkElement.MinWidthProperty, 0d));
        style.Setters.Add(new Setter(ScrollViewer.VerticalScrollBarVisibilityProperty, ScrollBarVisibility.Auto));
        flyout.FlyoutPresenterStyle = style;
        _syncLogOpen = false;
        FillSyncPopup();
        flyout.Closed += (_, _) =>
        {
            _syncBody = null;
            _syncLast = null;
            _syncFlyout = null;
            SyncHub.StopWatching();
        };
        _syncFlyout = flyout;
        flyout.ShowAt(anchor);
        SyncHub.Call(); // окно открыли — сразу сверяемся, вместе с вкладками и историей, и зовём другие устройства
    }

    private TextBlock SyncText(string text, double size = 13, Color? color = null, bool bold = false, double bottom = 6) => new()
    {
        Text = text, FontSize = size, Foreground = new SolidColorBrush(color ?? Look.Muted), FontFamily = Look.UiFont,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.4, Margin = new Thickness(0, 0, 0, bottom),
    };

    private static string SyncLastText() => L.T("sync.panel.last_check", ("time", SyncHub.LastUtc is { } last ? L.Date(last.ToLocalTime(), "HH:mm:ss") : ""));

    /// <summary>Всё, что показывает окно, кроме времени последней проверки.</summary>
    private static string SyncShown() => string.Join("\n", SyncHub.Devices.Select(d => $"{d.Name} {d.Utc:O}").Concat(SyncHub.Notes)
        .Concat([SyncHub.Phase.ToString(), SyncHub.Error ?? "", SyncHub.LogItems.Count.ToString(), SyncHub.LogItems.FirstOrDefault()?.Utc.ToString("O") ?? ""]));

    private void FillSyncPopup()
    {
        if (_syncBody is not { } body) return;
        body.Children.Clear();
        _syncShown = SyncShown();
        _syncLast = null;
        var phase = SyncHub.Phase;
        var head = new Grid { Margin = new Thickness(0, 0, 0, 8) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(new FontIcon
        {
            Glyph = phase == SyncPhase.Error ? "\uE783" : phase == SyncPhase.Synced ? "\uE73E" : "\uE895",
            FontFamily = Look.IconFont, FontSize = 20, Foreground = new SolidColorBrush(SyncColor(phase)),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
        });
        var title = SyncText(SyncTitle(), 15, Look.Text, bold: true, bottom: 0);
        title.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, 1);
        head.Children.Add(title);
        body.Children.Add(head);
        if (SyncHub.Error is { } error)
            body.Children.Add(SyncText(L.T("sync.panel.error_text", ("error", error)), bottom: 8));
        if (SyncHub.LastUtc != null) body.Children.Add(_syncLast = SyncText(SyncLastText(), bottom: 3));
        foreach (var d in SyncHub.Devices)
            body.Children.Add(SyncText(L.T("sync.panel.device_sent", ("name", d.Name), ("time", L.Date(d.Utc.ToLocalTime(), "dd.MM.yyyy HH:mm"))), bottom: 3));
        foreach (var note in SyncHub.Notes) body.Children.Add(SyncText(note, color: SyncBad, bottom: 3));

        body.Children.Add(SyncLogHeader());
        if (_syncLogOpen) body.Children.Add(SyncLog());

        var settings = SyncSettingsButton();
        settings.HorizontalAlignment = HorizontalAlignment.Right;
        settings.Margin = new Thickness(0, 12, 0, 0);
        body.Children.Add(settings);
    }

    /// <summary>«Журнал синхронизации»: свёрнут, щелчок разворачивает.</summary>
    private FrameworkElement SyncLogHeader()
    {
        var label = SyncText(L.T("sync.journal.title"), 13, Look.Text, bottom: 0);
        label.VerticalAlignment = VerticalAlignment.Center;
        var arrow = new FontIcon
        {
            Glyph = _syncLogOpen ? "\uE70E" : "\uE70D", FontFamily = Look.IconFont, FontSize = 10, Foreground = new SolidColorBrush(Look.Muted),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
        };
        var hover = new Border { CornerRadius = new CornerRadius(8), IsHitTestVisible = false, Background = new SolidColorBrush(Look.CardHover), Margin = new Thickness(-10, 0, -10, 0) };
        var row = new HandGrid { Height = 34, Margin = new Thickness(0, 8, 0, 0), Background = new SolidColorBrush(Colors.Transparent) };
        row.Children.Add(hover);
        row.Children.Add(label);
        row.Children.Add(arrow);
        Motion.AttachHover(row, hover);
        row.Tapped += (_, e) =>
        {
            e.Handled = true;
            _syncLogOpen = !_syncLogOpen;
            FillSyncPopup();
        };
        return row;
    }

    private FrameworkElement SyncLog()
    {
        var list = new StackPanel { Margin = new Thickness(0, 4, 12, 0) };
        foreach (var r in SyncHub.LogItems)
        {
            var at = r.Utc.ToLocalTime();
            list.Children.Add(SyncText(at.Date == DateTime.Today ? L.T("sync.journal.today_at", ("time", L.Date(at, "HH:mm:ss"))) : L.Date(at, "dd.MM.yyyy, HH:mm:ss"), 12, Look.Text, bottom: 2));
            var lines = r.Lines();
            for (var i = 0; i < lines.Count; i++) list.Children.Add(SyncText(lines[i], 12.5, r.Error != null ? SyncBad : null, bottom: i == lines.Count - 1 ? 10 : 2));
        }
        if (list.Children.Count == 0) list.Children.Add(SyncText(L.T("sync.journal.empty")));
        return new ScrollViewer { Content = list, MaxHeight = 280, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
    }

    private FrameworkElement SyncSettingsButton()
    {
        var hover = new Border { CornerRadius = new CornerRadius(9), IsHitTestVisible = false, Background = new SolidColorBrush(Look.CardHover) };
        var b = new HandGrid { Height = 34, CornerRadius = new CornerRadius(9), Background = new SolidColorBrush(Color.FromArgb(255, 0x20, 0x20, 0x20)) };
        b.Children.Add(hover); // под текстом и во всю кнопку
        b.Children.Add(new TextBlock
        {
            Text = L.T("settings.title"), FontSize = 13, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.Text),
            Margin = new Thickness(14, 0, 14, 0), VerticalAlignment = VerticalAlignment.Center, IsHitTestVisible = false,
        });
        Motion.AttachHover(b, hover);
        Motion.AttachPress(b);
        b.Tapped += (_, e) =>
        {
            e.Handled = true;
            _syncFlyout?.Hide();
            OpenSettings("sync");
        };
        return b;
    }
}
