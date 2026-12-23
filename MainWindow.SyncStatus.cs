using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Значок синхронизации между устройствами на боковой панели и его окно: состояние, устройства, вкладки с других устройств.
// Зелёный — всё синхронизировано, жёлтый — идёт, красный — ошибка, серый — выключена (щелчок ведёт в её настройки).
// Кнопки убраны (ShowQuickButtons) — тем же цветом рисуется кольцо вокруг значка профиля. В меню профиля пункт есть всегда.
// Сама синхронизация — SyncHub.cs и Core/Sync.
public sealed partial class MainWindow
{
    private static readonly Color SyncOk = Color.FromArgb(255, 0x5B, 0xC4, 0x6A);
    private static readonly Color SyncBad = Color.FromArgb(255, 0xFF, 0x57, 0x57);

    private static readonly Color SyncBusy = Color.FromArgb(255, 0xF2, 0xC1, 0x4E);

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
    private List<DeviceTabs>? _syncTabs;

    private static Color SyncColor(SyncPhase phase) => phase switch
    {
        SyncPhase.Synced => SyncOk,
        SyncPhase.Error => SyncBad,
        SyncPhase.Off => Look.Muted,
        _ => SyncBusy,
    };

    /// <summary>Кнопка над приложениями боковой панели; зовётся из BuildSidebar.</summary>
    private Grid BuildSyncButton()
    {
        _syncButton = Look.IconButton("", 38, 34, 15, "", ToggleSyncPopup);
        _syncGlyph = (FontIcon)_syncButton.Children[^1];
        _syncButton.HorizontalAlignment = HorizontalAlignment.Center;
        Hint.Attach(_syncButton, () => "Синхронизация: " + SyncTitle().ToLowerInvariant(), this, () => SideHint);
        return _syncButton;
    }

    private void UpdateSyncButton()
    {
        var phase = SyncHub.Phase;
        var color = SyncColor(phase);
        _syncGlyph.Foreground = new SolidColorBrush(color);
        if (_syncMenuGlyph != null) _syncMenuGlyph.Foreground = new SolidColorBrush(color);
        _syncRing.Stroke = new SolidColorBrush(color);
        _syncRing.Visibility = SyncRingShown ? Visibility.Visible : Visibility.Collapsed;
        if (phase == SyncPhase.Off) _syncFlyout?.Hide();
        else if (_syncBody != null) FillSyncPopup();
    }

    /// <summary>Кнопки синхронизации нет — её состояние показывает кольцо вокруг значка профиля.</summary>
    private bool SyncRingShown => !_ui.ShowQuickButtons && SyncHub.Phase != SyncPhase.Off;

    /// <summary>Пункт меню профиля: стрелочки цвета состояния.</summary>
    private Look.MenuItem SyncMenuItem(Action click)
    {
        _syncMenuGlyph = new FontIcon
        {
            Glyph = _syncGlyph.Glyph, FontFamily = Look.IconFont, FontSize = 13, Foreground = new SolidColorBrush(SyncColor(SyncHub.Phase)),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
        };
        return new("Синхронизация", false, click) { Icon = _syncMenuGlyph, Tip = SyncTitle() };
    }

    private static string SyncTitle() => SyncHub.Phase switch
    {
        SyncPhase.Synced => "Синхронизировано",
        SyncPhase.Working => "Синхронизируется…",
        SyncPhase.Waiting => "Сейчас начнётся",
        SyncPhase.Error => "Не синхронизировано",
        _ => "Выключена",
    };

    // ───────────────────────────── окно ─────────────────────────────

    private void ToggleSyncPopup()
    {
        Hint.HideNow();
        if (SyncHub.Phase == SyncPhase.Off)
        {
            OpenSettings("Синхронизация"); // показывать нечего — там её включают
            return;
        }
        var anchor = _ui.ShowQuickButtons ? _syncButton : _profileButton;
        _syncBody = new StackPanel { Width = 364, Margin = new Thickness(18, 14, 18, 16) };
        var flyout = new Flyout
        {
            Placement = !_ui.ShowSidebarPanel ? FlyoutPlacementMode.BottomEdgeAlignedRight
                : anchor == _syncButton ? FlyoutPlacementMode.RightEdgeAlignedTop : FlyoutPlacementMode.BottomEdgeAlignedLeft,
            AreOpenCloseAnimationsEnabled = false, ShouldConstrainToRootBounds = false,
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
        FillSyncPopup();
        flyout.Closed += (_, _) =>
        {
            _syncBody = null;
            _syncFlyout = null;
            _syncTabs = null;
        };
        _syncFlyout = flyout;
        flyout.ShowAt(anchor);
        _ = LoadSyncTabsAsync();
    }

    private TextBlock SyncText(string text, double size = 13, Color? color = null, bool bold = false, double bottom = 6) => new()
    {
        Text = text, FontSize = size, Foreground = new SolidColorBrush(color ?? Look.Muted), FontFamily = Look.UiFont,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.4, Margin = new Thickness(0, 0, 0, bottom),
    };

    private async Task LoadSyncTabsAsync()
    {
        try { _syncTabs = await SyncHub.TabsAsync(); }
        catch (Exception ex) { Journal.Log(ex); return; }
        if (_syncBody != null) FillSyncPopup();
    }

    private void FillSyncPopup()
    {
        if (_syncBody is not { } body) return;
        body.Children.Clear();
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
            body.Children.Add(SyncText(error + " Данные на этом устройстве целы; попробую снова сам.", bottom: 8));
        if (SyncHub.LastUtc is { } last)
            body.Children.Add(SyncText($"Последняя проверка: {last.ToLocalTime():HH:mm:ss}", bottom: 3));
        foreach (var d in SyncHub.Devices)
            body.Children.Add(SyncText($"«{d.Name}» — отправляло данные {d.Utc.ToLocalTime():dd.MM.yyyy HH:mm}", bottom: 3));
        foreach (var note in SyncHub.Notes) body.Children.Add(SyncText(note, color: SyncBad, bottom: 3));

        foreach (var device in _syncTabs ?? [])
        {
            if (device.Tabs.Count == 0) continue;
            body.Children.Add(SyncText($"Вкладки на «{device.Device}»", 12.5, Look.Text, bold: true, bottom: 4));
            ((TextBlock)body.Children[^1]).Margin = new Thickness(0, 10, 0, 4);
            foreach (var tab in device.Tabs.Take(40))
            {
                var label = SyncText(string.IsNullOrWhiteSpace(tab.Title) ? tab.Url : tab.Title, 13, Look.Text, bottom: 0);
                label.TextWrapping = TextWrapping.NoWrap;
                label.TextTrimming = TextTrimming.CharacterEllipsis;
                label.Margin = new Thickness(8, 5, 8, 5);
                var hover = new Border { CornerRadius = new CornerRadius(7), IsHitTestVisible = false, Background = new SolidColorBrush(Look.CardHover) };
                var row = new HandGrid { Background = new SolidColorBrush(Colors.Transparent), Margin = new Thickness(-8, 0, -8, 0) };
                row.Children.Add(hover);
                row.Children.Add(label);
                Motion.AttachHover(row, hover);
                var url = tab.Url;
                row.Tapped += (_, e) =>
                {
                    e.Handled = true;
                    _syncFlyout?.Hide();
                    OpenUrl(url);
                };
                body.Children.Add(row);
            }
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Spacing = 8 };
        buttons.Children.Add(FlyoutButton("Настройки", false, true, () =>
        {
            _syncFlyout?.Hide();
            OpenSettings("Синхронизация");
        }));
        buttons.Children.Add(FlyoutButton("Синхронизировать сейчас", true, phase != SyncPhase.Working, SyncHub.SyncNow));
        body.Children.Add(buttons);
    }

    /// <summary>Кнопка окна .</summary>
    private static FrameworkElement FlyoutButton(string text, bool primary, bool enabled, Action click)
    {
        var label = new TextBlock
        {
            Text = text, FontSize = 13, FontFamily = Look.UiFont, VerticalAlignment = VerticalAlignment.Center,
            Foreground = new SolidColorBrush(primary ? Color.FromArgb(255, 0x1A, 0x10, 0x16) : Look.Text),
            FontWeight = primary ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        };
        var hover = new Border
        {
            CornerRadius = new CornerRadius(9), IsHitTestVisible = false,
            Background = new SolidColorBrush(primary ? Color.FromArgb(0x30, 0, 0, 0) : Look.CardHover),
        };
        // Подсветка лежит под текстом: иначе непрозрачный CardHover прячет надпись при наведении.
        var inner = new Grid();
        inner.Children.Add(hover);
        inner.Children.Add(label);
        var face = new Border
        {
            CornerRadius = new CornerRadius(9), Padding = new Thickness(14, 0, 14, 0), Height = 34,
            Background = new SolidColorBrush(primary ? Look.Accent : Color.FromArgb(255, 0x20, 0x20, 0x20)),
            Child = inner,
        };
        var b = new HandGrid { Opacity = enabled ? 1 : 0.4, IsHitTestVisible = enabled };
        b.Children.Add(face);
        Motion.AttachHover(b, hover);
        Motion.AttachPress(face);
        b.Tapped += (_, e) => { e.Handled = true; click(); };
        return b;
    }
}
