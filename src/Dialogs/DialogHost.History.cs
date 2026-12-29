using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;

namespace MyBrowser.Next;

// The "Clear history" dialog.
public sealed partial class DialogHost
{
    /// <summary>
    /// For what period to clear <paramref name="history"/>, with the number of records that will be deleted; null: cancelled.
    /// The last chosen period is remembered on this device (<see cref="AppConfig.ClearHistoryPeriod"/>), even if nothing was deleted.
    /// </summary>
    /// <param name="nowUtc">Periods are counted back from this moment: the number shown is exactly what will be deleted.</param>
    public async Task<HistoryPeriod?> ClearHistory(string? profile, BrowsingHistory history, DateTime nowUtc)
    {
        var chosen = Session.Config.ClearHistoryPeriod;
        var stack = new StackPanel();
        stack.Children.Add(Heading(L.T("history.clear_title")));
        stack.Children.Add(new TextBlock
        {
            Text = L.T("history.clear_which", ("profile", profile)), FontSize = 13, TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont,
            Foreground = new SolidColorBrush(Look.PopupMuted), Margin = new Thickness(0, 0, 0, 8),
        });

        var count = new TextBlock
        {
            FontSize = 13, TextWrapping = TextWrapping.Wrap, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.Text), Margin = new Thickness(0, 10, 0, 18),
        };
        var delete = ButtonOf(L.T("common.delete"), true, () => Finish(chosen, stack));
        var marks = new Dictionary<HistoryPeriod, (Ellipse Ring, Ellipse Dot)>();

        void Refresh()
        {
            foreach (var (period, (ring, dot)) in marks)
            {
                ring.Stroke = new SolidColorBrush(period == chosen ? Look.Accent : Look.PopupMuted);
                dot.Visibility = period == chosen ? Visibility.Visible : Visibility.Collapsed;
            }
            var n = history.Count(chosen, nowUtc);
            count.Text = n == 0 ? L.T("history.clear_nothing") : L.T("history.clear_count", ("count", n));
            Look.SetEnabled(delete, n > 0);
        }

        void Add(HistoryPeriod period, string text)
        {
            var ring = new Ellipse { Width = 16, Height = 16, StrokeThickness = 1.5 };
            var dot = new Ellipse { Width = 8, Height = 8, Fill = new SolidColorBrush(Look.Accent) };
            marks[period] = (ring, dot);
            var mark = new Grid { Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
            mark.Children.Add(ring);
            mark.Children.Add(dot);
            var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10, Margin = new Thickness(10, 0, 10, 0) };
            line.Children.Add(mark);
            line.Children.Add(new TextBlock
            {
                Text = text, FontSize = 14, FontFamily = Look.UiFont, Foreground = new SolidColorBrush(Look.Text), VerticalAlignment = VerticalAlignment.Center,
            });
            var hover = new Border { CornerRadius = new CornerRadius(8), Background = new SolidColorBrush(Look.CardHover) };
            var row = new HandGrid { Height = 34, Margin = new Thickness(-10, 0, -10, 0), Background = new SolidColorBrush(Microsoft.UI.Colors.Transparent) };
            row.Children.Add(hover);
            row.Children.Add(line);
            Motion.AttachHover(row, hover);
            row.Tapped += (_, e) =>
            {
                e.Handled = true;
                if (chosen == period) return;
                Session.Config.ClearHistoryPeriod = chosen = period;
                Session.SaveSoon();
                Refresh();
            };
            stack.Children.Add(row);
        }

        Add(HistoryPeriod.Hour, L.T("history.period.hour"));
        Add(HistoryPeriod.Day, L.T("history.period.day"));
        Add(HistoryPeriod.Week, L.T("history.period.week"));
        Add(HistoryPeriod.All, L.T("history.period.all"));
        stack.Children.Add(count);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(delete);
        buttons.Children.Add(ButtonOf(L.T("common.cancel"), false, () => Finish(null, stack)));
        stack.Children.Add(buttons);
        Refresh();

        // Pages open in other windows and records come from other devices while the dialog is up.
        void Changed() => DispatcherQueue.TryEnqueue(Refresh);
        history.Changed += Changed;
        try { return await Run(stack, _ => { }, () => (object?)null) as HistoryPeriod?; }
        finally { history.Changed -= Changed; }
    }
}
