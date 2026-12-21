using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Color = Windows.UI.Color;

namespace MyBrowser.Next;

// Этап 6б плана: значок синхронизации закладок на боковой панели (виден, только когда синхронизация включена) и его окно
// с подробностями: этап, браузер, последняя сверка, что передано, ошибки, журнал.
// Цвет значка: зелёный — всё синхронизировано, белый — идёт синхронизация, красный — ошибка.
// Сама синхронизация — BookmarkSync.cs (порт WPF-версии: таймеры DispatcherQueueTimer, вопрос — DialogHost).
public sealed partial class MainWindow
{
    private static readonly Color SyncOk = Color.FromArgb(255, 0x5B, 0xC4, 0x6A);
    private static readonly Color SyncBad = Color.FromArgb(255, 0xFF, 0x57, 0x57);

    private Grid _syncButton = null!;
    private FontIcon _syncGlyph = null!;
    private Flyout? _syncFlyout;
    private StackPanel? _syncBody;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _syncTick;
    private static bool _syncLogOpen;

    private static Color SyncColor(SyncPhase phase) => phase switch
    {
        SyncPhase.Synced => SyncOk,
        SyncPhase.Error => SyncBad,
        _ => Look.Text,
    };

    /// <summary>Кнопка над приложениями боковой панели; зовётся из BuildSidebar.</summary>
    private Grid BuildSyncButton()
    {
        _syncButton = Look.IconButton("", 38, 34, 15, "", ToggleSyncPopup);
        _syncGlyph = (FontIcon)_syncButton.Children[^1];
        _syncButton.HorizontalAlignment = HorizontalAlignment.Center;
        _syncButton.Visibility = Visibility.Collapsed;
        Hint.Attach(_syncButton, () => $"Синхронизация закладок с «{BookmarkSync.Browser}»: {BookmarkSync.PhaseTitle.ToLowerInvariant()}", this, () => HintSide.Right);
        return _syncButton;
    }

    private void StartBookmarkSync()
    {
        BookmarkSync.PhaseChanged += UpdateSyncButton;
        BookmarkSync.Start(Session.Bookmarks, DispatcherQueue, () => (Focused ?? this)._dialogs, () => Session.Profile?.Name);
        UpdateSyncButton();
    }

    private void UpdateSyncButton()
    {
        var phase = BookmarkSync.Phase;
        var visible = phase != SyncPhase.Off;
        var was = _syncButton.Visibility == Visibility.Visible;
        if (was != visible) _syncButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            _syncFlyout?.Hide();
            return;
        }
        _syncGlyph.Foreground = new SolidColorBrush(SyncColor(phase));
        if (_syncBody != null) FillSyncPopup();
    }

    // ───────────────────────────── окно ─────────────────────────────

    private void ToggleSyncPopup()
    {
        Hint.HideNow();
        _syncBody = new StackPanel { Width = 364, Margin = new Thickness(18, 14, 18, 16) };
        var flyout = new Flyout
        {
            Placement = FlyoutPlacementMode.RightEdgeAlignedTop, AreOpenCloseAnimationsEnabled = false, ShouldConstrainToRootBounds = false,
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
        // Обратный отсчёт («отправка через 7 с») — раз в секунду, пока окно открыто.
        _syncTick = DispatcherQueue.CreateTimer();
        _syncTick.Interval = TimeSpan.FromSeconds(1);
        _syncTick.Tick += (_, _) => { if (_syncBody != null) FillSyncPopup(); };
        flyout.Closed += (_, _) =>
        {
            _syncTick?.Stop();
            _syncTick = null;
            _syncBody = null;
            _syncFlyout = null;
        };
        _syncFlyout = flyout;
        flyout.ShowAt(_syncButton);
        _syncTick.Start();
    }

    private TextBlock SyncText(string text, double size = 13, Color? color = null, bool bold = false, double bottom = 6) => new()
    {
        Text = text, FontSize = size, Foreground = new SolidColorBrush(color ?? Look.Muted), FontFamily = Look.UiFont,
        FontWeight = bold ? Microsoft.UI.Text.FontWeights.SemiBold : Microsoft.UI.Text.FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.4, Margin = new Thickness(0, 0, 0, bottom),
    };

    private void FillSyncPopup()
    {
        if (_syncBody is not { } body) return;
        body.Children.Clear();
        var phase = BookmarkSync.Phase;
        body.Children.Add(SyncText("СИНХРОНИЗАЦИЯ ЗАКЛАДОК", 13.8, bold: true, bottom: 12));

        var head = new Grid { Margin = new Thickness(0, 0, 0, 6) };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.Children.Add(new FontIcon
        {
            Glyph = phase == SyncPhase.Error ? "" : phase == SyncPhase.Synced ? "" : "",
            FontFamily = Look.IconFont, FontSize = 20, Foreground = new SolidColorBrush(SyncColor(phase)),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
        });
        var title = new TextBlock
        {
            Text = BookmarkSync.PhaseTitle, FontSize = 15, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, Foreground = new SolidColorBrush(Look.Text),
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont,
        };
        Grid.SetColumn(title, 1);
        head.Children.Add(title);
        body.Children.Add(head);
        body.Children.Add(SyncText(BookmarkSync.PhaseText, bottom: 12));

        var browser = $"«{BookmarkSync.Browser}» — " + (BookmarkSync.Connected
            ? BookmarkSync.BrowserStartedByUs ? "запущен в фоне, расширение подключено" : "расширение подключено"
            : BookmarkSync.BrowserStartedByUs ? "запускается в фоне" : "закрыт");
        body.Children.Add(SyncText("Браузер: " + browser, color: Look.Text, bottom: 3));
        if (BookmarkSync.LastSyncUtc is { } last)
            body.Children.Add(SyncText($"Последняя сверка: {last.ToLocalTime():dd.MM.yyyy HH:mm:ss}", color: Look.Text, bottom: 3));
        if (BookmarkSync.LastSummary is { } summary)
            body.Children.Add(SyncText(summary, bottom: 3));

        if (BookmarkSync.Log.Count > 0)
        {
            // Журнал свёрнут: раскрывается щелчком по строке (и остаётся раскрытым до перезапуска программы).
            var toggle = new HandGrid { Margin = new Thickness(0, 10, 0, 4), HorizontalAlignment = HorizontalAlignment.Left, Background = new SolidColorBrush(Colors.Transparent) };
            var line = new StackPanel { Orientation = Orientation.Horizontal };
            line.Children.Add(new FontIcon
            {
                Glyph = _syncLogOpen ? "" : "", FontFamily = Look.IconFont, FontSize = 10, Foreground = new SolidColorBrush(Look.Muted),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 1, 6, 0),
            });
            line.Children.Add(SyncText($"Журнал ({BookmarkSync.Log.Count})", 12.5, bottom: 0));
            toggle.Children.Add(line);
            toggle.Tapped += (_, _) => { _syncLogOpen = !_syncLogOpen; FillSyncPopup(); };
            body.Children.Add(toggle);
            if (_syncLogOpen)
                foreach (var entry in BookmarkSync.Log.Take(15))
                {
                    var row = new Grid { Margin = new Thickness(0, 0, 0, 4) };
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(58) });
                    row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    row.Children.Add(SyncText(entry.Time.ToString("HH:mm:ss"), 12, bottom: 0));
                    var text = SyncText(entry.Text, 12, entry.IsError ? SyncBad : Look.Text, bottom: 0);
                    Grid.SetColumn(text, 1);
                    row.Children.Add(text);
                    body.Children.Add(row);
                }
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0), Spacing = 8 };
        buttons.Children.Add(FlyoutButton("Настройки", false, true, () =>
        {
            _syncFlyout?.Hide();
            OpenSettings("Закладки");
        }));
        buttons.Children.Add(FlyoutButton("Отключить", false, true, async () =>
        {
            _syncFlyout?.Hide();
            // Отключение всегда спрашивает подтверждение — как в настройках и в WPF-версии.
            var browser = BookmarkSync.Browser;
            if (await _dialogs.Choose("Отключить синхронизацию закладок?",
                    $"Закладки здесь и в «{browser}» останутся как есть, но дальше будут меняться отдельно. " +
                    "Импорт закладок снова станет доступен. Включить заново можно кнопкой в расширении.", "Отключить") == 0)
                BookmarkSync.Disable();
        }));
        buttons.Children.Add(FlyoutButton("Синхронизировать сейчас", true, phase is SyncPhase.Synced or SyncPhase.Pending or SyncPhase.Error, BookmarkSync.SyncNow));
        body.Children.Add(buttons);
    }

    /// <summary>Кнопка окна (DialogButton / PrimaryButton WPF-версии).</summary>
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

    /// <summary>Пока синхронизация включена, импорт мог бы перепутать закладки в обоих браузерах — объясняем и не импортируем.</summary>
    private bool ImportBlockedBySync()
    {
        if (!BookmarkSync.IsEnabled) return false;
        _ = _dialogs.Info("Импорт недоступен",
            $"Закладки синхронизируются с «{BookmarkSync.Browser}». Пока синхронизация включена, импорт закладок недоступен: " +
            "он мог бы перепутать закладки в обоих браузерах. Чтобы импортировать, отключите синхронизацию (значок синхронизации на боковой панели).");
        return true;
    }
}
