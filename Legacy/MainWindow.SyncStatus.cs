using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace MyBrowser;

/// <summary>
/// Значок синхронизации закладок под аватаркой профиля (виден, только когда синхронизация включена) и его попап
/// с подробностями: этап, браузер, последняя сверка, что передано, ошибки, журнал.
/// Цвет значка: зелёный — всё синхронизировано, белый — идёт синхронизация (ждём 10 секунд, запускаем браузер,
/// сверяем, ждём отправки в облако), красный — ошибка.
/// </summary>
public partial class MainWindow
{
    private static readonly Brush SyncOkBrush = Frozen(Color.FromRgb(0x5B, 0xC4, 0x6A));

    private Brush SyncBrush(SyncPhase phase) => phase switch
    {
        SyncPhase.Synced => SyncOkBrush,
        SyncPhase.Error => (Brush)FindResource("BadgeBrush"),
        _ => (Brush)FindResource("TextBrush"),
    };

    private void UpdateSyncButton()
    {
        var phase = BookmarkSync.Phase;
        var visible = phase != SyncPhase.Off;
        if ((SyncButton.Visibility == Visibility.Visible) != visible)
            SyncButton.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;
        if (!visible)
        {
            if (_syncWindow != null) CloseSyncPopup();
            return;
        }
        var brush = SyncBrush(phase);
        if (SyncGlyph.Foreground != brush) SyncGlyph.Foreground = brush;
        var tip = $"Синхронизация закладок с «{BookmarkSync.Browser}»: {BookmarkSync.PhaseTitle.ToLowerInvariant()}";
        if (!Equals(SyncButton.ToolTip, tip)) SyncButton.ToolTip = tip;
        if (_syncWindow != null) FillSyncPopup();
    }

    // ───────────────────────────── попап ─────────────────────────────

    /// <summary>
    /// Попап — отдельное окно без рамки, как история и уведомления (не WPF Popup: прозрачный Popup поверх страницы
    /// заставлял её перерисовываться и мигать). Окно каждый раз новое и закрывается, а не прячется.
    /// </summary>
    private Window? _syncWindow;
    private StackPanel? _syncBody;
    private DispatcherTimer? _syncTick;
    private DateTime _syncClosedAt;
    private static bool _syncLogOpen;

    private void Sync_Click(object sender, RoutedEventArgs e)
    {
        if (_syncWindow != null) { CloseSyncPopup(); return; }
        if ((DateTime.UtcNow - _syncClosedAt).TotalMilliseconds < 300) return; // этот же щелчок только что закрыл попап
        OpenSyncPopup();
    }

    private void OpenSyncPopup()
    {
        _syncBody = new StackPanel { Margin = new Thickness(18, 14, 18, 16) };
        var layers = new Grid { Margin = new Thickness(0, 0, 14, 14) };
        layers.Children.Add(new Border
        {
            Background = Frozen(Color.FromRgb(0x1A, 0x1A, 0x1A)), CornerRadius = new CornerRadius(12), IsHitTestVisible = false,
            Effect = new System.Windows.Media.Effects.DropShadowEffect
            {
                BlurRadius = 18, ShadowDepth = 3, Opacity = 0.55, Color = Colors.Black,
                RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance,
            },
        });
        layers.Children.Add(new Border
        {
            Width = 400, Background = Frozen(Color.FromRgb(0x1A, 0x1A, 0x1A)), CornerRadius = new CornerRadius(12),
            BorderBrush = (Brush)FindResource("Line2Brush"), BorderThickness = new Thickness(1), Child = _syncBody,
        });
        var w = new Window
        {
            Owner = this, Title = "Синхронизация закладок", WindowStyle = WindowStyle.None, AllowsTransparency = true,
            Background = Brushes.Transparent, ShowInTaskbar = false, ResizeMode = ResizeMode.NoResize,
            SizeToContent = SizeToContent.WidthAndHeight, Content = layers,
        };
        w.Deactivated += (_, _) => { if (w == _syncWindow) CloseSyncPopup(); };
        w.PreviewKeyDown += (_, e) => { if (e.Key == Key.Escape) { e.Handled = true; CloseSyncPopup(); } };
        w.Closed += (_, _) => { if (_syncWindow == w) _syncWindow = null; };
        _syncWindow = w;
        // Содержимое — до показа: окно появляется сразу готовым, без перерисовки после открытия.
        FillSyncPopup();

        var x = SyncButton.TranslatePoint(new Point(SyncButton.ActualWidth, 0), RootGrid).X + 6;
        var y = SyncButton.TranslatePoint(new Point(0, 0), RootGrid).Y;
        var source = PresentationSource.FromVisual(RootGrid);
        var screen = RootGrid.PointToScreen(new Point(x, y));
        if (source?.CompositionTarget != null) screen = source.CompositionTarget.TransformFromDevice.Transform(screen);
        w.Left = screen.X;
        w.Top = screen.Y;
        w.Show();
        w.Activate();

        // Обратный отсчёт («отправка через 7 с») — раз в секунду, пока попап открыт.
        _syncTick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _syncTick.Tick += (_, _) => { if (_syncWindow != null) FillSyncPopup(); };
        _syncTick.Start();
    }

    private void CloseSyncPopup()
    {
        _syncTick?.Stop();
        _syncTick = null;
        if (_syncWindow is not { } w) return;
        _syncWindow = null;
        _syncClosedAt = DateTime.UtcNow;
        Dispatcher.BeginInvoke(() => { try { w.Close(); } catch { /* уже */ } });
    }

    private TextBlock SyncText(string text, double size = 13, Brush? brush = null, FontWeight? weight = null, double bottom = 6) => new()
    {
        Text = text, FontSize = size, Foreground = brush ?? (Brush)FindResource("MutedBrush"), FontWeight = weight ?? FontWeights.Normal,
        TextWrapping = TextWrapping.Wrap, LineHeight = size * 1.4, Margin = new Thickness(0, 0, 0, bottom),
    };

    private void FillSyncPopup()
    {
        if (_syncBody is not { } body) return;
        body.Children.Clear();
        var phase = BookmarkSync.Phase;
        var text = (Brush)FindResource("TextBrush");

        body.Children.Add(SyncText("СИНХРОНИЗАЦИЯ ЗАКЛАДОК", 13.8, weight: FontWeights.SemiBold, bottom: 12));

        var head = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
        var glyph = new TextBlock
        {
            Text = phase == SyncPhase.Error ? "" : phase == SyncPhase.Synced ? "" : "",
            FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 20, Foreground = SyncBrush(phase),
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 10, 0),
        };
        DockPanel.SetDock(glyph, Dock.Left);
        head.Children.Add(glyph);
        head.Children.Add(new TextBlock
        {
            Text = BookmarkSync.PhaseTitle, FontSize = 15, FontWeight = FontWeights.SemiBold, Foreground = text,
            VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap,
        });
        body.Children.Add(head);
        body.Children.Add(SyncText(BookmarkSync.PhaseText, bottom: 12));

        var browser = $"«{BookmarkSync.Browser}» — " + (BookmarkSync.Connected
            ? BookmarkSync.BrowserStartedByUs ? "запущен в фоне, расширение подключено" : "расширение подключено"
            : BookmarkSync.BrowserStartedByUs ? "запускается в фоне" : "закрыт");
        body.Children.Add(SyncText("Браузер: " + browser, brush: text, bottom: 3));
        if (BookmarkSync.LastSyncUtc is { } last)
            body.Children.Add(SyncText($"Последняя сверка: {last.ToLocalTime():dd.MM.yyyy HH:mm:ss}", brush: text, bottom: 3));
        if (BookmarkSync.LastSummary is { } summary)
            body.Children.Add(SyncText(summary, bottom: 3));

        if (BookmarkSync.Log.Count > 0)
        {
            // Журнал свёрнут: раскрывается щелчком по строке (и остаётся раскрытым до перезапуска программы).
            var toggle = new Button
            {
                Style = (Style)FindResource("LinkButton"), HorizontalAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(-8, 10, 0, 4),
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = _syncLogOpen ? "\uE70D" : "\uE76C", FontFamily = (FontFamily)FindResource("IconFont"), FontSize = 10,
                            Foreground = (Brush)FindResource("MutedBrush"), VerticalAlignment = VerticalAlignment.Center,
                            Margin = new Thickness(0, 1, 6, 0),
                        },
                        SyncText($"Журнал ({BookmarkSync.Log.Count})", 12.5, bottom: 0),
                    },
                },
            };
            toggle.Click += (_, _) => { _syncLogOpen = !_syncLogOpen; FillSyncPopup(); };
            body.Children.Add(toggle);
            if (_syncLogOpen)
                foreach (var entry in BookmarkSync.Log.Take(15))
                {
                    var row = new DockPanel { Margin = new Thickness(0, 0, 0, 4) };
                    var time = SyncText(entry.Time.ToString("HH:mm:ss"), 12, bottom: 0);
                    time.Width = 58;
                    DockPanel.SetDock(time, Dock.Left);
                    row.Children.Add(time);
                    row.Children.Add(SyncText(entry.Text, 12, entry.IsError ? (Brush)FindResource("BadgeBrush") : text, bottom: 0));
                    body.Children.Add(row);
                }
        }

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
        var settings = new Button { Style = (Style)FindResource("DialogButton"), Content = "Настройки", Margin = new Thickness(0, 0, 8, 0) };
        settings.Click += (_, _) => { CloseSyncPopup(); OpenBookmarkSettings(); };
        var now = new Button
        {
            Style = (Style)FindResource("PrimaryButton"), Content = "Синхронизировать сейчас",
            IsEnabled = phase is SyncPhase.Synced or SyncPhase.Pending or SyncPhase.Error,
        };
        now.Click += (_, _) => BookmarkSync.SyncNow();
        buttons.Children.Add(settings);
        buttons.Children.Add(now);
        body.Children.Add(buttons);
    }
}
